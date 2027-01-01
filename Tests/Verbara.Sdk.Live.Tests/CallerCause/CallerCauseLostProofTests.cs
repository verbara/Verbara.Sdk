using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Bridges;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The connected calls whose caller's own cause must not decide the ending, because the session engine may not have seen
/// them whole or may have missed one of their markers: a reconnect or a dropped event while the call is open, a leg
/// joined from a snapshot or by the first attach's walk, a marker delivered while the engine was detached or before its
/// subscription, a replacement server under the same id, an originated call whose far end moves, and a fault of the
/// server's own observer. Each ends on the previous release's rule; the two calls that end while their caller waits in a
/// queue end on that caller's cause, as in the previous release.
/// </summary>
/// <remarks>
/// Synthetic frames written on the AMI session (<see cref="SyntheticCall"/>), over the real connection. In every case the
/// caller hangs up with 16 and the last leg with 21, so the previous rule reads <c>Failed</c>/21 and the caller's own
/// cause <c>Completed</c>/16.
/// </remarks>
public sealed class CallerCauseLostProofTests
{
    private const string Caller = "c-1";
    private const string Agent = "a-1";

    // The event buffer of the drop cases: room for a write and its fence while a dispatch runs, so only DropAsync drops.
    private const int Capacity = 4;

    private static async Task ConnectedCallAsync(CallerCauseRig rig)
    {
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
    }

    private static StatusChannel Listed(string uid, string linkedId, int state = 6, string? bridge = null) =>
        new(uid, Chan(uid), linkedId, state, bridge);

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheConnectionReconnectsWhileTheCallIsOpen()
    {
        var second = new BootingAsterisk
        {
            BootedAtLogin = true,
            StatusChannels = [Listed(Caller, Caller, bridge: Bridge(Caller)), Listed(Agent, Caller, bridge: Bridge(Caller))],
        };
        await using var rig = await CallerCauseRig.StartAsync(second: second);
        await ConnectedCallAsync(rig);
        var proven = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!.CallerCauseProof is not null;

        rig.Peer.CloseSession();
        rig.Run.ReleaseSecondPeer();
        await rig.Run.Reconnected.WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await rig.Run.ServerLog.Logged("[LIVE] State loaded", 2).WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        rig.Peer = second;
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        proven.Should().BeTrue("premise: the call held its proof before the reconnect");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "an event of the call may have been lost while the connection was down");
    }

    public static TheoryData<string> DroppedMarkers => new() { "originate", "transfer" };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnOlderLegFromASnapshotJoinsTheCall(bool liveLegFirst)
    {
        var peer = new BootingAsterisk { BootedAtLogin = true, StatusChannels = [Listed(OlderLeg, Caller)] };
        await using var rig = await CallerCauseRig.StartAsync(first: peer);
        if (!liveLegFirst)
            await AdmitExistingAsync(rig);
        await ArriveAsync(rig, Caller);
        if (liveLegFirst)
            await AdmitExistingAsync(rig);
        await ConnectAsync(rig, Caller, Agent);
        var joined = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)?.Participants
            .Any(p => p.UniqueId == OlderLeg);

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);
        await HangupAsync(rig, OlderLeg, 21, Caller);

        using var scope = new AssertionScope();
        joined.Should().BeTrue("premise: the snapshot's leg is a participant of the call");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a leg the engine did not watch arrive means the call was not seen whole, whichever was admitted first");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheFirstAttachsWalkJoinsALegLiveSawBeforeTheAttach()
    {
        await using var rig = await CallerCauseRig.StartAsync(attach: false);
        await LegSeenBeforeAttachAsync(rig);
        rig.Attach();
        await ArriveAsync(rig, Caller);
        await AdmitExistingAsync(rig);
        await AnswerByOlderLegAsync(rig);
        var call = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller);
        var premise = (call?.State, call?.Participants.Any(p => p.UniqueId == OlderLeg));

        await EndAsync(rig, Caller, OlderLeg, callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        premise.Should().Be((CallSessionState.Connected, true), "premise: the walk joined the leg, which answered the call");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "the leg arrived before the engine was attached, so the call was not seen whole");
    }

    [Fact]
    public async Task Ending_ShouldBeTheCallersOwn_WhenALegLiveSawBeforeTheAttachIsNeverWalked()
    {
        // With no walk, the engine never joins the leg: the caller is the call's only and last departure, so the previous
        // rule and the caller's own cause read the same ending. Pinned so a later join of such a leg is a visible change.
        await using var rig = await CallerCauseRig.StartAsync(attach: false);
        await LegSeenBeforeAttachAsync(rig);
        rig.Attach();
        await ArriveAsync(rig, Caller);
        await AnswerByOlderLegAsync(rig);
        var call = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller);
        var premise = (call?.State, call?.Participants.Any(p => p.UniqueId == OlderLeg));

        await EndAsync(rig, Caller, OlderLeg, callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        premise.Should().Be((CallSessionState.Connected, false), "premise: the leg answered, and the engine never joined it");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "the caller is the call's last departure, under either rule");
    }

    private const string OlderLeg = "o-1";

    /// <summary>Live sees the leg before the engine attaches; the table did not take it from a snapshot.</summary>
    private static Task LegSeenBeforeAttachAsync(CallerCauseRig rig) =>
        rig.SendAsync("Newchannel", ("Channel", Chan(OlderLeg)), ("ChannelState", "0"), ("ChannelStateDesc", "Down"),
            ("CallerIDNum", "1001"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", OlderLeg),
            ("Linkedid", Caller));

    /// <summary>The caller dials the leg seen before the attach, which answers, and both are bridged.</summary>
    private static async Task AnswerByOlderLegAsync(CallerCauseRig rig)
    {
        await rig.SendAsync("DialBegin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(OlderLeg)), ("DestUniqueid", OlderLeg), ("DestLinkedid", Caller), ("DialString", OlderLeg));
        await rig.SendAsync("Newstate", ("Channel", Chan(OlderLeg)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", OlderLeg), ("Linkedid", Caller));
        await rig.SendAsync("DialEnd", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(OlderLeg)), ("DestUniqueid", OlderLeg), ("DestLinkedid", Caller), ("DialStatus", "ANSWER"));
        await rig.SendAsync("Newstate", ("Channel", Chan(Caller)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", Caller), ("Linkedid", Caller));
        await rig.SendAsync("BridgeCreate", ("BridgeUniqueid", Bridge(Caller)), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("BridgeNumChannels", "0"));
        await EnterAsync(rig, Caller, OlderLeg);
        await EnterAsync(rig, Caller, Caller);
    }

    [Theory]
    [MemberData(nameof(DroppedMarkers))]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheEventBufferDropsAMarkerOfTheCall(string marker)
    {
        await using var rig = await CallerCauseRig.StartAsync(eventPumpCapacity: Capacity);
        await ConnectedCallAsync(rig);

        var dropped = await DropAsync(rig, marker == "originate" ? OriginateDial(Caller) : ExcludedTransfer());
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        dropped.Should().Be(1, "premise: the full buffer refused the marker, and the connection stayed up");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "the dropped event may have been the call's marker");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheServerRunsOverAWrapperWhoseConnectionDropsAMarker()
    {
        await using var rig = await CallerCauseRig.StartAsync(wrapped: true, eventPumpCapacity: Capacity);
        await ConnectedCallAsync(rig);

        var dropped = await DropAsync(rig, OriginateDial(Caller));
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        dropped.Should().Be(1, "premise: the inner connection's buffer refused the marker");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a wrapper hides the drop as it hides every reading");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnOriginatesDialIsDeliveredWhileTheEngineIsDetached()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        rig.Detach();
        await rig.SendAsync("DialBegin", OriginateDial(Caller));
        rig.Attach();
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "the engine missed the originate's marker while it was detached");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnOriginatedCallArrivesInTheAttachWindow()
    {
        await using var rig = await CallerCauseRig.StartAsync(attach: false);
        var injected = false;
        rig.Manager.StepHook = (step, _, _) =>
        {
            if (step != HandlerStep.AttachmentArrivalSubscribed || injected) return;
            injected = true;
            // After the arrival subscription, before the dial subscriptions and the attachment's install: the creating
            // channel is admitted ringing and its originate's dial is raised to no engine handler.
            rig.Server.Channels.OnNewChannel(Caller, Chan(Caller), ChannelState.Ring, "5550100", null, "from-pstn",
                "600", 1, Caller);
            rig.Server.Channels.OnDialBeginReported(null, Caller, Chan(Caller));
        };
        rig.Attach();
        rig.Manager.StepHook = null;
        await ConnectAsync(rig, Caller, Agent);

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        injected.Should().BeTrue("premise: the call arrived in the attach window");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a call that arrived before the attachment was installed was not seen whole");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnotherServerInstanceReplacesTheAttachmentUnderTheSameId()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);
        var before = rig.Server.ReadSessionLossMark();
        rig.Detach();

        var peer = new BootingAsterisk
        {
            BootedAtLogin = true,
            StatusChannels = [Listed(Caller, Caller, bridge: Bridge(Caller)), Listed(Agent, Caller, bridge: Bridge(Caller))],
        };
        await using var other = await Run.StartAsync(peer);
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);
        var after = other.Server.ReadSessionLossMark();
        var sessionId = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!.SessionId;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var endings = rig.Manager.Events.Subscribe(new Ended(sessionId, ended));
        foreach (var (type, fields) in EndFrames(Caller, Agent, callerCause: 16, agentCause: 21))
            (await peer.SendEventAsync(type, fields)).Should().BeTrue();
        await other.Connection.SendActionAsync(new PingAction(), TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await ended.Task.WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);

        using var scope = new AssertionScope();
        after?.Session.Should().Be(before?.Session, "premise: the new connection is on its first AMI session too");
        after?.DroppedBefore.Should().Be(before?.DroppedBefore, "premise: neither dropped anything");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "another server instance is another stream, whatever its loss mark reads");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheFarEndOfAnOriginatedCallIsQueuedAndAnswered()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        const string far = "b-1";
        const string member = "m-1";
        await ArriveAsync(rig, Caller, state: "0", desc: "Down");
        await rig.SendAsync("DialBegin", OriginateDial(Caller));
        await ConnectAsync(rig, Caller, far);
        // The originated party leaves; its far end is blind-transferred into a queue and answered there.
        await LeaveBridgeAsync(rig, Caller, Caller);
        await HangupAsync(rig, Caller, 16, Caller);
        await rig.SendAsync("QueueCallerJoin", ("Channel", Chan(far)), ("Uniqueid", far), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"));
        await rig.SendAsync("Newchannel", ("Channel", Chan(member)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("CallerIDNum", "1003"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", member),
            ("Linkedid", Caller));
        await rig.SendAsync("QueueCallerLeave", ("Channel", Chan(far)), ("Uniqueid", far), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "0"));
        await rig.SendAsync("AgentConnect", ("Channel", Chan(far)), ("Uniqueid", far), ("Linkedid", Caller),
            ("DestChannel", Chan(member)), ("DestUniqueid", member), ("DestLinkedid", Caller), ("Queue", "q1"),
            ("Interface", "PJSIP/agent3"), ("MemberName", "agent3"), ("HoldTime", "1"), ("RingTime", "1"));

        await HangupAsync(rig, far, 16, Caller);
        await HangupAsync(rig, member, 21, Caller);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "an originated call keeps the previous rule, whichever party its far end becomes");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheWaitingCallersCause_WhenAnOriginatedConnectedCallEndsWhileQueued()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        const string member = "m-1";
        await ArriveAsync(rig, Caller, state: "0", desc: "Down");
        await rig.SendAsync("DialBegin", OriginateDial(Caller));
        await ConnectAsync(rig, Caller, Agent);
        // The agent blind-transfers the originated party into a queue, where a member's leg rings.
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);
        await LeaveBridgeAsync(rig, Caller, Caller);
        await rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"));
        await rig.SendAsync("Newchannel", ("Channel", Chan(member)), ("ChannelState", "5"), ("ChannelStateDesc", "Ringing"),
            ("CallerIDNum", "1003"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", member),
            ("Linkedid", Caller));
        var state = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)?.State;

        await HangupAsync(rig, Caller, 16, Caller);
        await HangupAsync(rig, member, 0, Caller);

        using var scope = new AssertionScope();
        state.Should().Be(CallSessionState.Queued, "premise: the connected call waits in the queue");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "a connected call that ends while its caller waits in a queue ends on that caller's cause, as before");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheWaitingCallersCause_WhenAReloadOpenedTheConnectedCallAndItWaitsInAQueue()
    {
        const string member = "m-1";
        var peer = new BootingAsterisk
        {
            BootedAtLogin = true,
            StatusChannels = [Listed(Caller, Caller)],
        };
        await using var rig = await CallerCauseRig.StartAsync(first: peer);
        await AdmitExistingAsync(rig);
        var opened = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller);
        var premise = (opened?.State, opened?.CallerCauseProof is null);
        // The caller is reported waiting in the queue it was listed in.
        await rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", BootingAsterisk.QueueName), ("Position", "1"), ("Count", "1"));
        var waiting = opened?.State;
        await rig.SendAsync("Newchannel", ("Channel", Chan(member)), ("ChannelState", "5"), ("ChannelStateDesc", "Ringing"),
            ("CallerIDNum", "1003"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", member),
            ("Linkedid", Caller));

        await HangupAsync(rig, Caller, 16, Caller);
        await HangupAsync(rig, member, 0, Caller);

        using var scope = new AssertionScope();
        premise.Should().Be((CallSessionState.Connected, true), "premise: the snapshot opened the call connected, with no proof");
        waiting.Should().Be(CallSessionState.Queued, "premise: the connected call waits in the queue");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "the waiting caller's cause decides, not the last departure: the fallback is the previous rule for that state");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheServersOwnObserverThrowsOnTheCallsTransfer(bool throws)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);
        var faultsBefore = ObserverFaults(rig);
        rig.Server.Bridges.TransitionObserver = (point, bridge) =>
        {
            if (throws && point == BridgeTransitionPoint.LiveMembershipApplied && bridge.BridgeUniqueid == "br-2")
                throw new InvalidOperationException("the server's observer faults on the transfer");
        };

        // The measured agent's transfer: the caller enters the transfer's bridge, then the transfer is reported.
        await LeaveBridgeAsync(rig, Caller, Caller);
        await rig.SendAsync("BridgeCreate", ("BridgeUniqueid", "br-2"), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("BridgeNumChannels", "0"));
        await EnterAsync(rig, Caller, Caller, bridge: "br-2");
        rig.Server.Bridges.TransitionObserver = null;
        await rig.SendAsync("AttendedTransfer", TransferFields("Success", "Bridge", Agent, "a-2", Caller));
        var faults = ObserverFaults(rig) - faultsBefore;
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        using var scope = new AssertionScope();
        faults.Should().Be(throws ? 1 : 0, "premise: the server's observer threw only when the test made it");
        rig.EndingOf(Caller).Should().Be(throws
                ? (CallSessionState.Failed, HangupCause.CallRejected)
                : (CallSessionState.Completed, HangupCause.NormalClearing),
            "a fault of the server's own observer lost part of an event, so the caller's cause decides only without it");
    }

    private static Task AdmitExistingAsync(CallerCauseRig rig) =>
        rig.Manager.AdmitExistingCalls(CallerCauseRig.ServerId, TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);

    /// <summary>The <c>DialBegin</c> of an originate: no dialing channel, the call's creating channel as its destination.</summary>
    private static (string, string)[] OriginateDial(string dest) =>
        [("DestChannel", Chan(dest)), ("DestUniqueid", dest), ("DestLinkedid", dest), ("DialString", "x@loop")];

    /// <summary>The caller's own attended transfer: a shape not known to keep the caller.</summary>
    private static (string, string)[] ExcludedTransfer() => TransferFields("Success", "Bridge", Caller, "x-2", Agent);

    private static (string, string)[] TransferFields(string result, string destType, string orig, string second,
        string transferee) =>
    [
        ("Result", result), ("OrigBridgeUniqueid", Bridge(Caller)), ("SecondBridgeUniqueid", "br-2"),
        ("DestType", destType), ("TransfereeUniqueid", transferee), ("TransfereeChannel", Chan(transferee)),
        ("IsExternal", "No"), ("OrigTransfererUniqueid", orig), ("OrigTransfererChannel", Chan(orig)),
        ("SecondTransfererUniqueid", second), ("SecondTransfererChannel", Chan(second)),
    ];

    /// <summary>
    /// Holds the connection's dispatch, fills the buffer (<see cref="Capacity"/>) behind it and sends the marker of
    /// <paramref name="fields"/>, which the full buffer refuses; returns how many events the connection has dropped once the held
    /// dispatch is released and the queued event delivered, beyond those it had dropped before (a rig's start-up burst may
    /// have filled the small buffer once already).
    /// </summary>
    internal static async Task<long> DropAsync(CallerCauseRig rig, (string, string)[] fields)
    {
        var droppedBefore = rig.Run.Server.ReadCurrentEventLossEpoch().DroppedBefore;
        var type = fields.Any(f => f.Item1 == "Result") ? "AttendedTransfer" : "DialBegin";
        using var gate = new DispatchGate();
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var held = rig.Run.Connection.Subscribe(gate);
        using var tail = rig.Run.Connection.Subscribe(new Tail("queued-before-drop", queued));
        await rig.Peer.SendEventAsync("UserEvent", DispatchGate.Frame());
        await gate.Held.WaitAsync(CallerCauseRig.Bound);
        for (var i = 1; i < Capacity; i++)
            await rig.Peer.SendEventAsync("UserEvent", [new("Privilege", "user,all"), new("UserEvent", "filler")]);
        await rig.Peer.SendEventAsync("UserEvent", [new("Privilege", "user,all"), new("UserEvent", "queued-before-drop")]);
        await rig.Peer.SendEventAsync(type, fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));
        await rig.Run.Connection.SendActionAsync(new PingAction()).AsTask().WaitAsync(CallerCauseRig.Bound);
        gate.Release();
        await queued.Task.WaitAsync(CallerCauseRig.Bound);
        await rig.FenceAsync();
        return rig.Run.Server.ReadCurrentEventLossEpoch().DroppedBefore - droppedBefore;
    }

    private static long ObserverFaults(CallerCauseRig rig) =>
        rig.Run.Server.ReadConnectionGuards(1)?.ObserverFaults ?? throw new InvalidOperationException("premise: the SDK's connection");

    private static IEnumerable<(string Type, KeyValuePair<string, string>[] Fields)> EndFrames(string caller, string agent,
        int callerCause, int agentCause)
    {
        static KeyValuePair<string, string>[] F(params (string, string)[] fields) =>
            [.. fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))];
        string C(int cause) => cause.ToString(System.Globalization.CultureInfo.InvariantCulture);
        yield return ("Hangup", F(("Channel", Chan(caller)), ("Uniqueid", caller), ("Linkedid", caller),
            ("Cause", C(callerCause)), ("Cause-txt", "x")));
        yield return ("Hangup", F(("Channel", Chan(agent)), ("Uniqueid", agent), ("Linkedid", caller),
            ("Cause", C(agentCause)), ("Cause-txt", "x")));
    }

    private sealed class Ended(string sessionId, TaskCompletionSource reached) : IObserver<SessionDomainEvent>
    {
        public void OnNext(SessionDomainEvent value)
        {
            if (value is CallEndedEvent ended && ended.SessionId == sessionId)
                reached.TrySetResult();
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }

    private sealed class Tail(string userEvent, TaskCompletionSource reached) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent { UserEvent: var name } && name == userEvent)
                reached.TrySetResult();
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
