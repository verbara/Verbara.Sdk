using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Postgres;
using Verbara.Sdk.Sessions.Postgres.Tests;
using Verbara.Sdk.Sessions.Redis;
using Verbara.Sdk.Sessions.Redis.Tests;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The save points and the restores of a call's stored record, driven through the session manager on the real Redis
/// and Postgres stores: the events go through the connection, the server and the manager, the manager's own writes reach
/// the store (nobody saves the call by hand), and the record read back from the store either holds what each report
/// changed or, registered on a fresh manager, moves and ends as the call it was saved from.
/// </summary>
/// <remarks>
/// The manager writes without waiting, so a test waits until every write it started has finished
/// (<see cref="SettlingStore.SettledAsync"/>) before it reads the store. Synthetic frames (<see cref="SyntheticCall"/>).
/// </remarks>
public abstract class ManagerRealStoreScenarios
{
    private const string Caller = "c-1";
    private const string Agent = "a-1";
    private const string Overflow = "o-1";

    /// <summary>A store of the kind under test, empty.</summary>
    private protected abstract SessionStoreBase NewStore();

    /// <summary>
    /// Forwards every write to the real store and counts the writes still running, so a test can wait until each write
    /// the manager started has reached the store.
    /// </summary>
    private sealed class SettlingStore(SessionStoreBase inner) : SessionStoreBase
    {
        private readonly Lock _gate = new();
        private int _running;
        private TaskCompletionSource? _settled;

        public SessionStoreBase Inner => inner;

        public override async ValueTask SaveAsync(CallSession session, CancellationToken ct)
        {
            lock (_gate)
                _running++;
            try
            {
                await inner.SaveAsync(session, ct).ConfigureAwait(false);
            }
            finally
            {
                TaskCompletionSource? settled = null;
                lock (_gate)
                {
                    if (--_running == 0)
                    {
                        settled = _settled;
                        _settled = null;
                    }
                }

                settled?.TrySetResult();
            }
        }

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) => inner.GetAsync(sessionId, ct);

        /// <summary>Completes once no write is running; every write a handler starts is started before it returns.</summary>
        public Task SettledAsync()
        {
            lock (_gate)
            {
                if (_running == 0)
                    return Task.CompletedTask;
                _settled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _settled.Task;
            }
        }
    }

    private async Task<(CallerCauseRig Rig, SettlingStore Store)> StartAsync()
    {
        var store = new SettlingStore(NewStore());
        return (await CallerCauseRig.StartAsync(store: store), store);
    }

    /// <summary>The record the store holds for the live call of <paramref name="linkedId"/>, once every write has finished.</summary>
    private static async Task<CallSession> StoredAsync(SettlingStore store, CallerCauseRig rig, string linkedId = Caller)
    {
        await store.SettledAsync().WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        var live = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, linkedId)
            ?? rig.Ended(linkedId);
        return await store.Inner.GetAsync(live.SessionId, CancellationToken.None)
            ?? throw new InvalidOperationException("premise: the manager saved the call");
    }

    /// <summary>
    /// A fresh rig whose server already lists <paramref name="channels"/>, with <paramref name="restored"/> registered on
    /// its manager before it attaches, as a host restores its calls at start-up.
    /// </summary>
    private static async Task<CallerCauseRig> RestoreAsync(CallSession restored, params string[] channels)
    {
        var after = await CallerCauseRig.StartAsync(attach: false);
        try
        {
            await ArriveAsync(after, channels[0]);
            foreach (var other in channels.Skip(1))
                await after.SendAsync("Newchannel", ("Channel", Chan(other)), ("ChannelState", "6"),
                    ("ChannelStateDesc", "Up"), ("CallerIDNum", "1001"), ("Context", "agents"), ("Exten", "s"),
                    ("Priority", "1"), ("Uniqueid", other), ("Linkedid", channels[0]));
            after.Manager.RegisterReconstructedSession(restored).Should().BeTrue("premise: the restored call registers");
            after.Attach();
            await after.FenceAsync();
            return after;
        }
        catch
        {
            await after.DisposeAsync();
            throw;
        }
    }

    private static Task JoinAsync(CallerCauseRig rig) =>
        rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"), ("Context", "from-pstn"), ("Exten", "600"),
            ("Priority", "3"));

    private static Task AbandonAsync(CallerCauseRig rig) =>
        rig.SendAsync("QueueCallerAbandon", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("OriginalPosition", "1"), ("HoldTime", "3"));

    private static Task LeaveQueueAsync(CallerCauseRig rig) =>
        rig.SendAsync("QueueCallerLeave", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "0"), ("Context", "from-pstn"), ("Exten", "600"),
            ("Priority", "3"));

    private static Task HoldAsync(CallerCauseRig rig, string uid, bool held) =>
        rig.SendAsync(held ? "Hold" : "Unhold", ("Channel", Chan(uid)), ("Uniqueid", uid), ("Linkedid", Caller));

    private static Task StepAsync(CallerCauseRig rig) =>
        rig.SendAsync("Newexten", ("Channel", Chan(Caller)), ("Context", "from-pstn"), ("Extension", "600"),
            ("Exten", "600"), ("Priority", "3"), ("Application", "Wait"), ("AppData", "1"), ("Uniqueid", Caller),
            ("Linkedid", Caller));

    /// <summary>The connected call's agent leaves and hangs up; the caller, alone, takes its next dialplan step.</summary>
    private static async Task LeftAloneAsync(CallerCauseRig rig)
    {
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);
        await LeaveBridgeAsync(rig, Caller, Caller);
        await StepAsync(rig);
    }

    [Fact]
    public async Task AbandonReport_ShouldBeInTheStoredRecord_WhenTheManagerHandlesIt()
    {
        var (rig, store) = await StartAsync();
        await using var _ = rig;
        await ArriveAsync(rig, Caller);
        await JoinAsync(rig);

        await AbandonAsync(rig);

        (await StoredAsync(store, rig)).QueueVisitAbandonReported.Should().BeTrue();
    }

    [Fact]
    public async Task QueueLeave_ShouldStoreTheCallLeftAlone_WhenItEndsAConnectedCallsVisitUnanswered()
    {
        var (rig, store) = await StartAsync();
        await using var _ = rig;
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);
        await JoinAsync(rig);
        await AbandonAsync(rig);

        await LeaveQueueAsync(rig);

        var stored = await StoredAsync(store, rig);
        using var scope = new AssertionScope();
        stored.QueueVisitLeft.Should().BeTrue();
        stored.State.Should().Be(CallSessionState.LeftAlone, "a connected call is left alone at the unanswered leave");
        stored.LeftAloneAt.Should().Be(rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!.LeftAloneAt);
        stored.StateBeforeQueueVisit.Should().Be(CallSessionState.Connected);
        stored.HasBeenConnected.Should().BeTrue();
    }

    [Fact]
    public async Task LeftAloneEntry_ShouldBeInTheStoredRecord_WhenTheCallersDialplanCarriesOnAfterTheBridgeEmpties()
    {
        var (rig, store) = await StartAsync();
        await using var _ = rig;

        await LeftAloneAsync(rig);

        var stored = await StoredAsync(store, rig);
        using var scope = new AssertionScope();
        stored.State.Should().Be(CallSessionState.LeftAlone);
        stored.LeftAloneAt.Should().Be(rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!.LeftAloneAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldChannels_ShouldBeInTheStoredRecord_WhenAHoldOrItsEndChangesThem(bool unheld)
    {
        var (rig, store) = await StartAsync();
        await using var _ = rig;
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await HoldAsync(rig, Caller, held: true);
        await HoldAsync(rig, Agent, held: true);

        if (unheld)
            await HoldAsync(rig, Caller, held: false);

        var stored = await StoredAsync(store, rig);
        using var scope = new AssertionScope();
        stored.IsHeldChannel(Agent).Should().BeTrue("the agent's hold is saved when it joins the running one");
        stored.IsHeldChannel(Caller).Should().Be(!unheld, "the caller's end of hold is saved when it leaves the set");
        stored.IsHoldRunning.Should().BeTrue("the agent is still held");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeInTheStoredRecord_WhenTheCallIsAnsweredInItsInitialState()
    {
        var (rig, store) = await StartAsync();
        await using var _ = rig;
        await ArriveAsync(rig, Caller);

        await rig.SendAsync("Newstate", ("Channel", Chan(Caller)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", Caller), ("Linkedid", Caller));

        var stored = await StoredAsync(store, rig);
        var live = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!;
        using var scope = new AssertionScope();
        stored.AnsweredInInitialStateAt.Should().NotBeNull();
        stored.PbxAnsweredAt.Should().NotBeNull();
        stored.PbxAnsweredAt.Should().Be(live.PbxAnsweredAt);
    }

    [Fact]
    public async Task CallersCause_ShouldBeInTheStoredRecord_WhenTheCallerLeavesBeforeTheOtherLegs()
    {
        var (rig, store) = await StartAsync();
        await using var _ = rig;
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);

        await LeaveBridgeAsync(rig, Caller, Caller);
        await HangupAsync(rig, Caller, 17, Caller);

        (await StoredAsync(store, rig)).CallerHangupCause.Should().Be(HangupCause.UserBusy);
    }

    /// <summary>
    /// Spec scenario "A restored call back from an unanswered visit": a call never connected, saved by the manager at the
    /// leave of a queue visit that ended unanswered and before its caller reported anything, then restored; a dial of
    /// its caller's channel that an endpoint answers connects it once, naming no queue.
    /// </summary>
    [Fact]
    public async Task RestoredCall_ShouldConnectOnceNamingNoQueue_WhenItIsBackFromAnUnansweredVisitAndADialAnswers()
    {
        CallSession restored;
        var (rig, store) = await StartAsync();
        await using (rig)
        {
            await ArriveAsync(rig, Caller);
            await JoinAsync(rig);
            await AbandonAsync(rig);
            await LeaveQueueAsync(rig);
            restored = await StoredAsync(store, rig);
        }

        var stateAtRestore = restored.State;
        var unansweredAtRestore = restored.QueueVisitEndedUnanswered;
        await using var after = await RestoreAsync(restored, Caller);
        await after.SendAsync("Newchannel", ("Channel", Chan(Overflow)), ("ChannelState", "0"),
            ("ChannelStateDesc", "Down"), ("CallerIDNum", "1002"), ("Context", "overflow"), ("Exten", "s"),
            ("Priority", "1"), ("Uniqueid", Overflow), ("Linkedid", Caller));
        await after.SendAsync("DialBegin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(Overflow)), ("DestUniqueid", Overflow), ("DestLinkedid", Caller),
            ("DialString", Overflow));
        await after.SendAsync("Newstate", ("Channel", Chan(Overflow)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", Overflow), ("Linkedid", Caller));
        await after.SendAsync("DialEnd", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(Overflow)), ("DestUniqueid", Overflow), ("DestLinkedid", Caller),
            ("DialStatus", "ANSWER"));
        await after.SendAsync("BridgeCreate", ("BridgeUniqueid", Bridge(Caller)), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("BridgeNumChannels", "0"));
        await EnterAsync(after, Caller, Overflow);
        await EnterAsync(after, Caller, Caller);
        await HangupAsync(after, Caller, 16, Caller);
        await HangupAsync(after, Overflow, 16, Caller);

        using var scope = new AssertionScope();
        stateAtRestore.Should().Be(CallSessionState.Queued, "premise: the call returns from the visit at its next report");
        unansweredAtRestore.Should().BeTrue("premise: the stored record holds the unanswered visit");
        restored.HasBeenConnected.Should().BeTrue("the dial's answer connects the restored call");
        after.Events.OfType<CallConnectedEvent>().Should().ContainSingle("the connection is announced once")
            .Which.QueueName.Should().BeNull("the connection answers no queue visit");
        after.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
    }

    /// <summary>
    /// Spec scenario "A restored call held by two channels": both channels of the call on hold, saved by the manager and
    /// restored; the end of one hold leaves the call on hold with its hold time running, and only the other's ends it.
    /// </summary>
    [Fact]
    public async Task RestoredCall_ShouldStayOnHold_WhenOneOfItsTwoHeldChannelsEndsItsHold()
    {
        CallSession restored;
        var (rig, store) = await StartAsync();
        await using (rig)
        {
            await ArriveAsync(rig, Caller);
            await ConnectAsync(rig, Caller, Agent);
            await HoldAsync(rig, Caller, held: true);
            await HoldAsync(rig, Agent, held: true);
            restored = await StoredAsync(store, rig);
        }

        var stateAtRestore = restored.State;
        await using var after = await RestoreAsync(restored, Caller, Agent);

        await HoldAsync(after, Agent, held: false);
        var afterOne = (restored.State, restored.IsHoldRunning);
        await HoldAsync(after, Caller, held: false);

        using var scope = new AssertionScope();
        stateAtRestore.Should().Be(CallSessionState.OnHold, "premise: the stored call is on hold");
        afterOne.Should().Be((CallSessionState.OnHold, true), "the caller's hold still runs");
        restored.State.Should().Be(CallSessionState.Connected, "the last held channel's end of hold resumes the call");
        restored.IsHoldRunning.Should().BeFalse();
    }

    /// <summary>
    /// Spec scenario "A restored left-alone call ends on its caller's cause", on the record the manager itself saved at
    /// the left-alone entry.
    /// </summary>
    [Theory]
    [InlineData(16, CallSessionState.Completed)]
    [InlineData(17, CallSessionState.Failed)]
    public async Task RestoredCall_ShouldEndAsTheLiveCall_WhenItWasLeftAlone(int cause, CallSessionState ending)
    {
        CallSession restored;
        var (rig, store) = await StartAsync();
        await using (rig)
        {
            await LeftAloneAsync(rig);
            restored = await StoredAsync(store, rig);
        }

        var stateAtRestore = restored.State;
        await using var after = await RestoreAsync(restored, Caller);

        await HangupAsync(after, Caller, cause, Caller);

        using var scope = new AssertionScope();
        stateAtRestore.Should().Be(CallSessionState.LeftAlone, "premise: the stored record holds the left-alone state");
        after.EndingOf(Caller).Should().Be((ending, (HangupCause)cause));
    }
}

/// <summary>The manager-driven save points and restores on the real Redis store (Testcontainers).</summary>
[Collection("Redis")]
[Trait("Category", "Integration")]
public sealed class RedisManagerStoreTests(RedisFixture fixture) : ManagerRealStoreScenarios, IAsyncLifetime
{
    public ValueTask InitializeAsync() => new(fixture.FlushAsync());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private protected override SessionStoreBase NewStore() =>
        new RedisSessionStore(fixture.Redis, Options.Create(new RedisSessionStoreOptions { KeyPrefix = "mgr:" }));
}

/// <summary>The manager-driven save points and restores on the real Postgres store (Testcontainers).</summary>
[Collection("Postgres")]
[Trait("Category", "Integration")]
public sealed class PostgresManagerStoreTests(PostgresFixture fixture) : ManagerRealStoreScenarios, IAsyncLifetime
{
    public ValueTask InitializeAsync() => new(fixture.FlushAsync());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private protected override SessionStoreBase NewStore() =>
        new PostgresSessionStore(fixture.DataSource, Options.Create(new PostgresSessionStoreOptions()));
}
