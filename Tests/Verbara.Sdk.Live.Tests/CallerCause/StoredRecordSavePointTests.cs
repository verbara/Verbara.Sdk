using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Serialization;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// Every report that changes a member of the call's stored record has the manager save the call: the record a restore
/// reads holds the queue leave, the abandon report, the answer in the initial state, the PBX's answer and the caller's
/// recorded cause as soon as each is handled, without anyone saving the call by hand.
/// </summary>
/// <remarks>
/// The store keeps only the serialized record of each save, as the Redis and Postgres stores do, through the same
/// serializer; a test restores the last record written. Synthetic frames (<see cref="SyntheticCall"/>).
/// </remarks>
public sealed class StoredRecordSavePointTests
{
    private const string Caller = "c-1";
    private const string Agent = "a-1";

    /// <summary>A store that keeps the last record written for each call, serialized.</summary>
    internal sealed class SerializingStore : SessionStoreBase
    {
        private readonly ConcurrentDictionary<string, string> _records = new(StringComparer.Ordinal);

        public override ValueTask SaveAsync(CallSession session, CancellationToken ct)
        {
            CallSessionSnapshot snapshot;
            lock (session.SyncRoot)
                snapshot = CallSessionSnapshot.FromSession(session);
            _records[session.SessionId] = JsonSerializer.Serialize(snapshot, SessionJsonContext.Default.CallSessionSnapshot);
            return ValueTask.CompletedTask;
        }

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult(_records.TryGetValue(sessionId, out var json)
                ? JsonSerializer.Deserialize(json, SessionJsonContext.Default.CallSessionSnapshot)!.ToSession()
                : null);
    }

    private static async Task<CallSession> RestoredAsync(SerializingStore store, CallerCauseRig rig, string linkedId)
    {
        var live = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, linkedId)!;
        return (await store.GetAsync(live.SessionId, CancellationToken.None))!;
    }

    private static Task JoinAsync(CallerCauseRig rig) =>
        rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"), ("Context", "from-pstn"), ("Exten", "600"),
            ("Priority", "3"));

    private static Task AbandonAsync(CallerCauseRig rig) =>
        rig.SendAsync("QueueCallerAbandon", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("OriginalPosition", "1"), ("HoldTime", "3"));

    private static Task LeaveAsync(CallerCauseRig rig) =>
        rig.SendAsync("QueueCallerLeave", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "0"), ("Context", "from-pstn"), ("Exten", "600"),
            ("Priority", "3"));

    [Fact]
    public async Task AbandonReport_ShouldBeInTheStoredRecord_WhenItIsHandled()
    {
        var store = new SerializingStore();
        await using var rig = await CallerCauseRig.StartAsync(store: store);
        await ArriveAsync(rig, Caller);
        await JoinAsync(rig);

        await AbandonAsync(rig);

        (await RestoredAsync(store, rig, Caller)).QueueVisitAbandonReported.Should().BeTrue();
    }

    [Fact]
    public async Task QueueLeave_ShouldBeInTheStoredRecord_WhenItEndsTheVisitUnanswered()
    {
        var store = new SerializingStore();
        await using var rig = await CallerCauseRig.StartAsync(store: store);
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);
        await JoinAsync(rig);
        await AbandonAsync(rig);

        await LeaveAsync(rig);

        var restored = await RestoredAsync(store, rig, Caller);
        restored.QueueVisitLeft.Should().BeTrue();
        restored.State.Should().Be(CallSessionState.LeftAlone, "a connected call is left alone at the unanswered leave");
        restored.LeftAloneAt.Should().Be(rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!.LeftAloneAt);
        restored.StateBeforeQueueVisit.Should().Be(CallSessionState.Connected);
        restored.HasBeenConnected.Should().BeTrue();
    }

    [Fact]
    public async Task LeftAloneEntry_ShouldBeInTheStoredRecord_WhenTheCallersDialplanCarriesOnAfterTheBridgeEmpties()
    {
        var store = new SerializingStore();
        await using var rig = await CallerCauseRig.StartAsync(store: store);
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);
        await LeaveBridgeAsync(rig, Caller, Caller);

        await rig.SendAsync("Newexten", ("Channel", Chan(Caller)), ("Context", "from-pstn"), ("Extension", "600"),
            ("Exten", "600"), ("Priority", "3"), ("Application", "Wait"), ("AppData", "1"), ("Uniqueid", Caller),
            ("Linkedid", Caller));

        var restored = await RestoredAsync(store, rig, Caller);
        restored.State.Should().Be(CallSessionState.LeftAlone);
        restored.LeftAloneAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldChannels_ShouldBeInTheStoredRecord_WhenAHoldOrItsEndChangesThem(bool unheld)
    {
        var store = new SerializingStore();
        await using var rig = await CallerCauseRig.StartAsync(store: store);
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await rig.SendAsync("Hold", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller));
        await rig.SendAsync("Hold", ("Channel", Chan(Agent)), ("Uniqueid", Agent), ("Linkedid", Caller));

        if (unheld)
            await rig.SendAsync("Unhold", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller));

        var restored = await RestoredAsync(store, rig, Caller);
        restored.IsHeldChannel(Agent).Should().BeTrue("the agent's hold is saved when it joins the running one");
        restored.IsHeldChannel(Caller).Should().Be(!unheld, "the caller's end of hold is saved when it leaves the set");
        restored.IsHoldRunning.Should().BeTrue("the agent is still held");
    }

    [Fact]
    public async Task AnswerInTheInitialState_ShouldBeInTheStoredRecord_WhenItIsHandled()
    {
        var store = new SerializingStore();
        await using var rig = await CallerCauseRig.StartAsync(store: store);
        await ArriveAsync(rig, Caller);

        await rig.SendAsync("Newstate", ("Channel", Chan(Caller)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", Caller), ("Linkedid", Caller));

        (await RestoredAsync(store, rig, Caller)).AnsweredInInitialStateAt.Should().NotBeNull();
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeInTheStoredRecord_WhenItIsHandled()
    {
        var store = new SerializingStore();
        await using var rig = await CallerCauseRig.StartAsync(store: store);
        await ArriveAsync(rig, Caller);

        await rig.SendAsync("Newstate", ("Channel", Chan(Caller)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", Caller), ("Linkedid", Caller));

        var restored = await RestoredAsync(store, rig, Caller);
        restored.PbxAnsweredAt.Should().NotBeNull();
        restored.PbxAnsweredAt.Should().Be(rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!.PbxAnsweredAt);
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeInTheStoredRecord_WhenItFollowsADialNobodyAnswered()
    {
        var store = new SerializingStore();
        await using var rig = await CallerCauseRig.StartAsync(store: store);
        await ArriveAsync(rig, Caller);
        await rig.SendAsync("DialBegin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(Agent)), ("DestUniqueid", Agent), ("DestLinkedid", Caller), ("DialString", Agent));
        await rig.SendAsync("DialEnd", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(Agent)), ("DestUniqueid", Agent), ("DestLinkedid", Caller), ("DialStatus", "NOANSWER"));

        await rig.SendAsync("Newstate", ("Channel", Chan(Caller)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", Caller), ("Linkedid", Caller));

        var restored = await RestoredAsync(store, rig, Caller);
        restored.State.Should().Be(CallSessionState.Dialing);
        restored.PbxAnsweredAt.Should().NotBeNull();
    }

    [Fact]
    public async Task CallersCause_ShouldBeInTheStoredRecord_WhenTheCallerLeavesBeforeTheOtherLegs()
    {
        var store = new SerializingStore();
        await using var rig = await CallerCauseRig.StartAsync(store: store);
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);

        await LeaveBridgeAsync(rig, Caller, Caller);
        await HangupAsync(rig, Caller, 17, Caller);

        (await RestoredAsync(store, rig, Caller)).CallerHangupCause.Should().Be(HangupCause.UserBusy);
    }
}
