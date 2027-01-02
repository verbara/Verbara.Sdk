using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Channels;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The caller's answer is read as the PBX's only when the session engine saw the call whole up to it: the answering
/// channel created the call, arrived ringing under an installed attachment and is still its caller, every dial that
/// named it ended unanswered, no queue visit of it is open, and the proof the call opened with is unchanged. Any other
/// answer is handled as in the previous release, and the call has no PBX answer time. A call read as PBX-answered ends
/// with no connected time only while the proof still holds at its ending.
/// </summary>
/// <remarks>
/// Synthetic frames written on the AMI session (<see cref="SyntheticCall"/>), over the real connection. Each case that
/// loses the proof ends as the previous release ends it on the same input: those expectations are the previous
/// release's.
/// </remarks>
public sealed class PbxAnswerProofTests
{
    private const string Caller = "c-1";
    private const string Agent = "a-1";
    private const string Other = "a-2";

    // The event buffer of the drop cases: room for a write and its fence while a dispatch runs, so only DropAsync drops.
    private const int Capacity = 4;

    private static Task AnswerAsync(CallerCauseRig rig, string uid = Caller, string? linkedId = null) =>
        rig.SendAsync("Newstate", ("Channel", Chan(uid)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", uid), ("Linkedid", linkedId ?? uid));

    private static Task DialBeginAsync(CallerCauseRig rig, string dest) =>
        rig.SendAsync("DialBegin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(dest)), ("DestUniqueid", dest), ("DestLinkedid", Caller), ("DialString", dest));

    private static Task DialEndAsync(CallerCauseRig rig, string dest, string status) =>
        rig.SendAsync("DialEnd", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(dest)), ("DestUniqueid", dest), ("DestLinkedid", Caller), ("DialStatus", status));

    private static Task LegAsync(CallerCauseRig rig, string uid, string state = "0", string desc = "Down") =>
        rig.SendAsync("Newchannel", ("Channel", Chan(uid)), ("ChannelState", state), ("ChannelStateDesc", desc),
            ("CallerIDNum", "1001"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", uid),
            ("Linkedid", Caller));

    private static (string, string)[] NoCallerDial(string dest, string? status = null) => status is null
        ? [("DestChannel", Chan(dest)), ("DestUniqueid", dest), ("DestLinkedid", dest), ("DialString", "x@loop")]
        : [("DestChannel", Chan(dest)), ("DestUniqueid", dest), ("DestLinkedid", dest), ("DialStatus", status)];

    private static CallSession Live(CallerCauseRig rig) => rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!;

    private static int ConnectedEvents(CallerCauseRig rig, CallSession call) =>
        rig.Events.OfType<CallConnectedEvent>().Count(e => e.SessionId == call.SessionId);

    private static StatusChannel Listed(string uid, int state) => new(uid, Chan(uid), Caller, state);

    private static Task AdmitExistingAsync(CallerCauseRig rig) =>
        rig.Manager.AdmitExistingCalls(CallerCauseRig.ServerId, TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);

    /// <summary>The previous release's ending of a call answered in its initial state: completed, its answer back-filled.</summary>
    private static void ShouldEndWithTheBackFill(CallSession call, string because)
    {
        using var scope = new AssertionScope();
        call.State.Should().Be(CallSessionState.Completed, because);
        call.ConnectedAt.Should().NotBeNull(because);
        call.ConnectedAt.Should().Be(call.AnsweredInInitialStateAt, because);
        call.TalkTime.Should().NotBeNull(because);
    }

    // --- Seen whole ---

    [Theory]
    [InlineData(16, HangupCause.NormalClearing)]
    [InlineData(0, HangupCause.NotDefined)]
    public async Task Ending_ShouldCarryThePbxAnswerAndNoConnectedTime_WhenTheCallWasSeenWholeAndThePbxHangsItUp(int sent,
        HangupCause expected)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await AnswerAsync(rig);
        var live = Live(rig);
        var answered = (live.State, live.PbxAnsweredAt);

        await HangupAsync(rig, Caller, sent);

        var call = rig.Ended(Caller);
        var ended = rig.Events.OfType<CallEndedEvent>().Single(e => e.SessionId == call.SessionId);
        using var scope = new AssertionScope();
        answered.State.Should().Be(CallSessionState.Created, "the PBX's answer moves no state");
        answered.PbxAnsweredAt.Should().NotBeNull("the call was seen whole up to its caller's answer");
        call.State.Should().Be(CallSessionState.Completed);
        call.HangupCause.Should().Be(expected, "the cause is the one Asterisk sent");
        call.PbxAnsweredAt.Should().Be(call.AnsweredInInitialStateAt);
        call.ConnectedAt.Should().BeNull("only the PBX answered");
        ended.TalkTime.Should().BeNull("the call-ended event carries no talk time");
        ConnectedEvents(rig, call).Should().Be(0);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(0)]
    public async Task Ending_ShouldBeFailed_WhenThePbxAnswersAfterADialNobodyAnsweredWhateverTheCallersCause(int cause)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await LegAsync(rig, Agent);
        await DialBeginAsync(rig, Agent);
        await DialEndAsync(rig, Agent, "NOANSWER");
        await HangupAsync(rig, Agent, 0, Caller);
        await AnswerAsync(rig);
        var live = Live(rig);
        var answered = (live.State, live.PbxAnsweredAt is not null);

        await HangupAsync(rig, Caller, cause);

        var call = rig.Ended(Caller);
        using var scope = new AssertionScope();
        answered.Should().Be((CallSessionState.Dialing, true), "the answer after the unanswered dial is the PBX's");
        call.State.Should().Be(CallSessionState.Failed);
        call.ConnectedAt.Should().BeNull();
        call.TalkTime.Should().BeNull();
        ConnectedEvents(rig, call).Should().Be(0);
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenAnotherDialOfTheCallerIsStillOpenAfterOneOfItsDialsEndedTwice()
    {
        // app_queue reports two ends (NOANSWER, then CANCEL) for a member it gave up on: a dial is closed by its own
        // pair, so the second end of one destination does not close another destination's dial.
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await LegAsync(rig, Agent);
        await LegAsync(rig, Other);
        await DialBeginAsync(rig, Agent);
        await DialBeginAsync(rig, Other);
        await DialEndAsync(rig, Agent, "NOANSWER");
        await DialEndAsync(rig, Agent, "CANCEL");

        await AnswerAsync(rig);

        var live = Live(rig);
        using var scope = new AssertionScope();
        live.PbxAnsweredAt.Should().BeNull("the dial to the second destination is still open");
        live.State.Should().Be(CallSessionState.Connected, "the answer is handled as in the previous release");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeRead_WhenAnOpenDialWasReportedAgainAfterTheFirstEndedAndEveryDialEnded()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await LegAsync(rig, Agent);
        await LegAsync(rig, Other);
        await DialBeginAsync(rig, Agent);
        await DialBeginAsync(rig, Other);
        await DialEndAsync(rig, Agent, "NOANSWER");
        await DialBeginAsync(rig, Other);
        await DialEndAsync(rig, Other, "NOANSWER");

        await AnswerAsync(rig);

        var live = Live(rig);
        using var scope = new AssertionScope();
        live.PbxAnsweredAt.Should().NotBeNull("every dial of the caller ended unanswered, however often one was reported");
        live.ConnectedAt.Should().BeNull("only the PBX answered");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenADialOfTheCallerWasAnswered()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);

        Live(rig).PbxAnsweredAt.Should().BeNull("the caller answered once its dial was answered");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenTheCallerAnswersWhileItsQueueVisitIsOpen()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"));

        await AnswerAsync(rig);

        var live = Live(rig);
        using var scope = new AssertionScope();
        live.PbxAnsweredAt.Should().BeNull("the queue the caller waits in may still answer it");
        live.State.Should().Be(CallSessionState.Queued, "the answer is handled as in the previous release");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenAnotherChannelOfTheCallAnswers()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await LegAsync(rig, Agent);

        await AnswerAsync(rig, Agent, Caller);

        var live = Live(rig);
        using var scope = new AssertionScope();
        live.PbxAnsweredAt.Should().BeNull("only the caller's own channel answers for the PBX");
        live.AnsweredInInitialStateAt.Should().NotBeNull("the answer is recorded as in the previous release");
    }

    private static Task JoinAsync(CallerCauseRig rig) =>
        rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"));

    private static Task LeaveAsync(CallerCauseRig rig) =>
        rig.SendAsync("QueueCallerLeave", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "0"));

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenTheCallerAnswersAfterItsQueuesMemberConnectedIt()
    {
        // On the wire the member's dial, placed from the caller's channel, also ends answered; without it the call's
        // connection alone keeps a later answer from being the PBX's.
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await LegAsync(rig, Agent, state: "6", desc: "Up");
        await JoinAsync(rig);
        await rig.SendAsync("AgentConnect", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(Agent)), ("DestUniqueid", Agent), ("DestLinkedid", Caller), ("Queue", "q1"),
            ("Interface", "PJSIP/agent3"), ("MemberName", "agent3"), ("HoldTime", "1"), ("RingTime", "1"));
        await LeaveAsync(rig);
        var connected = Live(rig).State;

        await AnswerAsync(rig);

        using var scope = new AssertionScope();
        connected.Should().Be(CallSessionState.Connected, "premise: the queue's member answered the call");
        Live(rig).PbxAnsweredAt.Should().BeNull("someone answered the call before its caller's channel did");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenTheCallersDialToAQueueMemberEndedAnsweredAndTheQueueGaveUp()
    {
        // app_queue reports the member's answer on the caller's dial before it connects the member, and can still give
        // up in between: the call is not connected, but someone did answer it.
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await JoinAsync(rig);
        await LegAsync(rig, Agent);
        await DialBeginAsync(rig, Agent);
        await DialEndAsync(rig, Agent, "ANSWER");
        await LeaveAsync(rig);
        var premise = (Live(rig).State, Live(rig).HasBeenConnected);

        await AnswerAsync(rig);

        using var scope = new AssertionScope();
        premise.Should().Be((CallSessionState.Queued, false), "premise: the queue never connected the call");
        Live(rig).PbxAnsweredAt.Should().BeNull("a dial of the caller's channel ended answered");
    }

    // --- The proof at the answer ---

    [Fact]
    public async Task Ending_ShouldKeepTheFarEndsConnection_WhenTheBufferDropsOnlyTheOriginatesDialWithNoCaller()
    {
        await using var rig = await CallerCauseRig.StartAsync(eventPumpCapacity: Capacity);
        await ArriveAsync(rig, Caller, state: "0", desc: "Down");

        var dropped = await DropAsync(rig, "DialBegin", NoCallerDial(Caller));
        await AnswerAsync(rig);
        await rig.SendAsync("DialEnd", NoCallerDial(Caller, "ANSWER"));
        await HangupAsync(rig, Caller, 16);

        var call = rig.Ended(Caller);
        using var scope = new AssertionScope();
        dropped.Should().Be(1, "premise: the full buffer refused only the originate's dial");
        call.PbxAnsweredAt.Should().BeNull("the creating channel did not arrive ringing, and an event was lost");
        ShouldEndWithTheBackFill(call, "the far end's answer is the call's connected time, as in the previous release");
    }

    [Fact]
    public async Task Ending_ShouldBackFillTheAnswer_WhenTheConnectionDropsAnEventBetweenTheCallsOpenAndItsAnswer()
    {
        await using var rig = await CallerCauseRig.StartAsync(eventPumpCapacity: Capacity);
        await ArriveAsync(rig, Caller);

        var dropped = await DropAsync(rig, "UserEvent", [("Privilege", "user,all"), ("UserEvent", "lost")]);
        await AnswerAsync(rig);
        await HangupAsync(rig, Caller, 16);

        var call = rig.Ended(Caller);
        using var scope = new AssertionScope();
        dropped.Should().Be(1, "premise: the full buffer refused one event, and the connection stayed up");
        call.PbxAnsweredAt.Should().BeNull("the lost event may have been a dial naming the caller");
        ShouldEndWithTheBackFill(call, "the previous release's ending");
    }

    [Fact]
    public async Task Ending_ShouldBackFillTheAnswer_WhenTheConnectionReconnectsBetweenTheCallsOpenAndItsAnswer()
    {
        var second = new BootingAsterisk { BootedAtLogin = true, StatusChannels = [Listed(Caller, 4)] };
        await using var rig = await CallerCauseRig.StartAsync(second: second);
        await ArriveAsync(rig, Caller);

        rig.Peer.CloseSession();
        rig.Run.ReleaseSecondPeer();
        await rig.Run.Reconnected.WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await rig.Run.ServerLog.Logged("[LIVE] State loaded", 2).WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        rig.Peer = second;
        await AnswerAsync(rig);
        await HangupAsync(rig, Caller, 16);

        var call = rig.Ended(Caller);
        call.PbxAnsweredAt.Should().BeNull("an event of the call may have been lost while the connection was down");
        ShouldEndWithTheBackFill(call, "the previous release's ending");
    }

    [Theory]
    [InlineData(16, HangupCause.NormalClearing)]
    [InlineData(0, HangupCause.NotDefined)]
    public async Task Ending_ShouldKeepThePbxAnswerAndBackFillIt_WhenTheConnectionReconnectsAfterThePbxsAnswer(int sent,
        HangupCause expected)
    {
        var second = new BootingAsterisk { BootedAtLogin = true, StatusChannels = [Listed(Caller, 6)] };
        await using var rig = await CallerCauseRig.StartAsync(second: second);
        await ArriveAsync(rig, Caller);
        await AnswerAsync(rig);
        var answered = Live(rig).PbxAnsweredAt;

        rig.Peer.CloseSession();
        rig.Run.ReleaseSecondPeer();
        await rig.Run.Reconnected.WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await rig.Run.ServerLog.Logged("[LIVE] State loaded", 2).WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        rig.Peer = second;
        await HangupAsync(rig, Caller, sent);

        var call = rig.Ended(Caller);
        using var scope = new AssertionScope();
        answered.Should().NotBeNull("premise: the call was seen whole up to its caller's answer");
        call.PbxAnsweredAt.Should().Be(answered, "the answer was read before the connection went down");
        call.HangupCause.Should().Be(expected, "the cause is the one Asterisk sent");
        ShouldEndWithTheBackFill(call, "a dial that connected the call may have been lost while the connection was down");
    }

    [Fact]
    public async Task Answer_ShouldConnectTheCall_WhenAReloadAdmitsARingingOriginateAndItsFarEndAnswers()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true, StatusChannels = [Listed(Caller, 5)] };
        await using var rig = await CallerCauseRig.StartAsync(first: peer);
        await AdmitExistingAsync(rig);

        await AnswerAsync(rig);

        var live = Live(rig);
        using var scope = new AssertionScope();
        live.State.Should().Be(CallSessionState.Connected, "the previous release connects a ringing call on its answer");
        ConnectedEvents(rig, live).Should().Be(1);
        live.PbxAnsweredAt.Should().BeNull("a call a reload found was never seen whole");
    }

    [Fact]
    public async Task Ending_ShouldCarryATalkTime_WhenAReloadAdmitsADownOriginateThatAnswersAndHangsUpNormally()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true, StatusChannels = [Listed(Caller, 0)] };
        await using var rig = await CallerCauseRig.StartAsync(first: peer);
        await AdmitExistingAsync(rig);

        await AnswerAsync(rig);
        await HangupAsync(rig, Caller, 16);

        var call = rig.Ended(Caller);
        call.PbxAnsweredAt.Should().BeNull("a call a reload found was never seen whole");
        ShouldEndWithTheBackFill(call, "the previous release's ending");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenAReloadAdmitsAnInboundCallerInsideADial()
    {
        var peer = new BootingAsterisk { BootedAtLogin = true, StatusChannels = [Listed(Caller, 4), Listed(Agent, 5)] };
        await using var rig = await CallerCauseRig.StartAsync(first: peer);
        await AdmitExistingAsync(rig);

        await DialEndAsync(rig, Agent, "NOANSWER");
        await HangupAsync(rig, Agent, 0, Caller);
        await AnswerAsync(rig);

        var live = Live(rig);
        using var scope = new AssertionScope();
        live.PbxAnsweredAt.Should().BeNull("the dial began before the engine saw the call");
        live.State.Should().Be(CallSessionState.Connected, "the answer is handled as in the previous release");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenTheFirstAttachsWalkAdmitsAnInboundCallerInsideADial()
    {
        await using var rig = await CallerCauseRig.StartAsync(attach: false);
        await ArriveAsync(rig, Caller);
        await LegAsync(rig, Agent);
        await DialBeginAsync(rig, Agent);
        rig.Attach();
        await AdmitExistingAsync(rig);
        var admitted = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller) is not null;

        await DialEndAsync(rig, Agent, "NOANSWER");
        await HangupAsync(rig, Agent, 0, Caller);
        await AnswerAsync(rig);

        using var scope = new AssertionScope();
        admitted.Should().BeTrue("premise: the walk admitted the call");
        Live(rig).PbxAnsweredAt.Should().BeNull("the caller arrived before the engine was attached");
    }

    [Fact]
    public async Task Ending_ShouldBackFillTheAnswer_WhenTheAttachmentIsDetachedAndAttachedAgainBeforeTheAnswer()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);

        rig.Detach();
        rig.Attach();
        await AnswerAsync(rig);
        await HangupAsync(rig, Caller, 16);

        var call = rig.Ended(Caller);
        call.PbxAnsweredAt.Should().BeNull("the engine may have missed what was delivered while it was detached");
        ShouldEndWithTheBackFill(call, "the previous release's ending");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenAnotherServerInstanceReplacesTheAttachmentBeforeTheAnswer()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        rig.Detach();

        var peer = new BootingAsterisk { BootedAtLogin = true, StatusChannels = [Listed(Caller, 4)] };
        await using var other = await Run.StartAsync(peer);
        rig.Manager.AttachToServer(other.Server, CallerCauseRig.ServerId);
        // Subscribed after the attach, so the manager's own handler of the same notification has run when this one does:
        // the ping's answer travels apart from the event pump and orders nothing.
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnState(AsteriskChannel channel)
        {
            if (channel.UniqueId == Caller && channel.State == ChannelState.Up)
                answered.TrySetResult();
        }
        other.Server.Channels.ChannelStateChanged += OnState;
        (await peer.SendEventAsync("Newstate", [new("Channel", Chan(Caller)), new("ChannelState", "6"),
            new("ChannelStateDesc", "Up"), new("Uniqueid", Caller), new("Linkedid", Caller)])).Should().BeTrue();
        await answered.Task.WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        other.Server.Channels.ChannelStateChanged -= OnState;

        var live = Live(rig);
        using var scope = new AssertionScope();
        live.AnsweredInInitialStateAt.Should().NotBeNull("premise: the replacement delivered the caller's answer");
        live.PbxAnsweredAt.Should().BeNull("another server instance is another stream");
    }

    [Fact]
    public async Task Ending_ShouldBackFillTheAnswer_WhenTheServerRunsOverAWrapperOfTheConnection()
    {
        await using var rig = await CallerCauseRig.StartAsync(wrapped: true);
        await ArriveAsync(rig, Caller);

        await AnswerAsync(rig);
        await HangupAsync(rig, Caller, 16);

        var call = rig.Ended(Caller);
        call.PbxAnsweredAt.Should().BeNull("a wrapper hides the connection's readings");
        ShouldEndWithTheBackFill(call, "the previous release's ending");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ending_ShouldBackFillTheAnswer_WhenAFilterIsSentOnTheSessionBeforeTheAnswer(bool beforeTheCall)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        if (beforeTheCall)
            await SendFilterAsync(rig);
        await ArriveAsync(rig, Caller);
        if (!beforeTheCall)
            await SendFilterAsync(rig);

        await AnswerAsync(rig);
        await HangupAsync(rig, Caller, 16);

        var call = rig.Ended(Caller);
        call.PbxAnsweredAt.Should().BeNull("a filter can withhold the dial that names the caller");
        ShouldEndWithTheBackFill(call, "the previous release's ending");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenAHandlerOfTheAttachmentThrowsBeforeTheAnswer()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        var ours = Live(rig).SessionId;
        rig.Manager.StepHook = (step, _, id) =>
        {
            if (step == HandlerStep.DialBeginFound && id != ours)
                throw new InvalidOperationException("a handler fault");
        };
        await ArriveAsync(rig, "other-1");
        await rig.SendAsync("DialBegin", ("Channel", Chan("other-1")), ("Uniqueid", "other-1"), ("Linkedid", "other-1"),
            ("DestChannel", Chan("other-a")), ("DestUniqueid", "other-a"), ("DestLinkedid", "other-1"),
            ("DialString", "other-a"));
        rig.Manager.StepHook = null;

        await AnswerAsync(rig);

        Live(rig).PbxAnsweredAt.Should().BeNull("one handler fault cannot be pinned to the call it cost");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenAnObserverOfTheConnectionThrowsBeforeTheAnswer()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        using (rig.Run.Connection.Subscribe(new ThrowingObserver("pbx-boom")))
            await rig.SendAsync("UserEvent", ("Privilege", "user,all"), ("UserEvent", "pbx-boom"));

        await AnswerAsync(rig);

        Live(rig).PbxAnsweredAt.Should().BeNull("an observer that threw lost an event, which no other reading shows");
    }

    [Fact]
    public async Task Ending_ShouldKeepTheFarEndsConnection_WhenACapturedOriginatesDialIsNotDelivered()
    {
        var frames = ConferenceReliefCapture.Read("dial-and-transfer-ids-asterisk-22.12.0.raw");
        var dial = ConferenceReliefCapture.Of(frames, "o1-1").First(f => f.Is("DialBegin") && f.Header("Uniqueid") is null);
        var originated = dial.Header("DestUniqueid")!;
        await using var rig = await CallerCauseRig.StartAsync();

        await rig.ReplayAsync(frames, "o1-1", f => ReferenceEquals(f, dial) ? null : f.Text);

        var call = rig.Ended(originated);
        call.PbxAnsweredAt.Should().BeNull("the originated channel was created down, so it did not arrive ringing");
        ShouldEndWithTheBackFill(call, "the previous release's ending");
    }

    [Fact]
    public async Task PbxAnswer_ShouldBeAbsent_WhenAnotherParticipantOpenedAQueueVisitBeforeTheCallersAnswer()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await LegAsync(rig, Other);
        await rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Other)), ("Uniqueid", Other), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"));
        await rig.SendAsync("QueueCallerLeave", ("Channel", Chan(Other)), ("Uniqueid", Other), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "0"));

        await AnswerAsync(rig);

        Live(rig).PbxAnsweredAt.Should().BeNull("the call's caller moved off its creating channel");
    }

    // --- The proof at the ending ---

    [Theory]
    [InlineData(16, HangupCause.NormalClearing)]
    [InlineData(0, HangupCause.NotDefined)]
    public async Task Ending_ShouldKeepThePbxAnswerAndBackFillIt_WhenAnEventIsLostAfterThePbxsAnswer(int sent,
        HangupCause expected)
    {
        await using var rig = await CallerCauseRig.StartAsync(eventPumpCapacity: Capacity);
        await ArriveAsync(rig, Caller);
        await AnswerAsync(rig);
        var answered = Live(rig).PbxAnsweredAt;

        var dropped = await DropAsync(rig, "UserEvent", [("Privilege", "user,all"), ("UserEvent", "lost")]);
        await HangupAsync(rig, Caller, sent);

        var call = rig.Ended(Caller);
        using var scope = new AssertionScope();
        answered.Should().NotBeNull("premise: the answer was read as the PBX's");
        dropped.Should().Be(1, "premise: the full buffer refused one event, and the connection stayed up");
        call.HangupCause.Should().Be(expected);
        call.PbxAnsweredAt.Should().Be(answered, "the PBX answer time is kept");
        ShouldEndWithTheBackFill(call, "a lost dial or queue answer could have reached the call after the PBX's answer");
    }

    [Theory]
    [InlineData(16, HangupCause.NormalClearing)]
    [InlineData(0, HangupCause.NotDefined)]
    public async Task Ending_ShouldBackFillTheAnswer_WhenTheSameCallIsRestoredAfterThePbxsAnswer(int sent,
        HangupCause expected)
    {
        var store = new StoredRecordSavePointTests.SerializingStore();
        CallSession restored;
        await using (var rig = await CallerCauseRig.StartAsync(store: store))
        {
            await ArriveAsync(rig, Caller);
            await AnswerAsync(rig);
            restored = (await store.GetAsync(Live(rig).SessionId, CancellationToken.None))!;
        }

        // The restarted process: its server already lists the caller's channel when the stored call is registered.
        await using var after = await CallerCauseRig.StartAsync(attach: false);
        await ArriveAsync(after, Caller);
        after.Manager.RegisterReconstructedSession(restored).Should().BeTrue();
        after.Attach();
        await after.FenceAsync();
        var held = after.Manager.GetByChannelId(CallerCauseRig.ServerId, Caller);
        await HangupAsync(after, Caller, sent);

        var call = after.Ended(Caller);
        using var scope = new AssertionScope();
        held.Should().BeSameAs(restored, "premise: the restored call holds the caller's channel");
        call.Should().BeSameAs(restored, "premise: the restored call is the one that ends");
        call.HangupCause.Should().Be(expected);
        call.PbxAnsweredAt.Should().NotBeNull("a restored call keeps its PBX answer time");
        ShouldEndWithTheBackFill(call, "a restored call carries no proof, so it ends on the previous release's rule");
    }

    [Fact]
    public async Task Ending_ShouldBeFailedWithCause0_WhenTheRestoredRecordHoldsNoAnswer()
    {
        // What a record written by 2.11 or earlier holds for a call its dialplan answered: neither answer time.
        var store = new StoredRecordSavePointTests.SerializingStore();
        CallSession restored;
        await using (var rig = await CallerCauseRig.StartAsync(store: store))
        {
            await ArriveAsync(rig, Caller);
            restored = (await store.GetAsync(Live(rig).SessionId, CancellationToken.None))!;
        }

        await using var after = await CallerCauseRig.StartAsync(attach: false);
        await ArriveAsync(after, Caller);
        after.Manager.RegisterReconstructedSession(restored).Should().BeTrue();
        after.Attach();
        await after.FenceAsync();
        await HangupAsync(after, Caller, 0);

        var call = after.Ended(Caller);
        using var scope = new AssertionScope();
        call.Should().BeSameAs(restored, "premise: the restored call is the one that ends");
        call.State.Should().Be(CallSessionState.Failed, "no answer is on record, so nothing says that the call took place");
        call.HangupCause.Should().Be(HangupCause.NotDefined);
        call.ConnectedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ending_ShouldBeFailedWithCause0_WhenThePbxAnsweredCallWasQueuedAndNeverConnected(bool backInItsInitialState)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await AnswerAsync(rig);
        await JoinAsync(rig);
        if (backInItsInitialState)
        {
            await rig.SendAsync("QueueCallerAbandon", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
                ("Queue", "q1"), ("Position", "1"), ("OriginalPosition", "1"), ("HoldTime", "3"));
            await LeaveAsync(rig);
            await rig.SendAsync("Hold", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller));
        }
        var before = Live(rig).State;

        await HangupAsync(rig, Caller, 0);

        var call = rig.Ended(Caller);
        using var scope = new AssertionScope();
        before.Should().Be(backInItsInitialState ? CallSessionState.Created : CallSessionState.Queued, "premise");
        call.PbxAnsweredAt.Should().NotBeNull("premise: the dialplan answered it before it queued it");
        call.State.Should().Be(CallSessionState.Failed, "a call abandoned in a queue is not completed by a cause of 0");
        call.HangupCause.Should().Be(HangupCause.NotDefined);
        call.ConnectedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ending_ShouldBeFailedWithCause0AndKeepItsConnectedTime_WhenAConnectedCallsDecidingCauseIs0(bool waitingInAQueue)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        var connectedAt = Live(rig).ConnectedAt;
        if (waitingInAQueue)
        {
            await LeaveBridgeAsync(rig, Caller, Agent);
            await HangupAsync(rig, Agent, 16, Caller);
            await LeaveBridgeAsync(rig, Caller, Caller);
            await JoinAsync(rig);
            Live(rig).State.Should().Be(CallSessionState.Queued, "premise");
            await HangupAsync(rig, Caller, 0);
        }
        else
        {
            await EndAsync(rig, Caller, Agent, callerCause: 0, agentCause: 0);
        }

        var call = rig.Ended(Caller);
        using var scope = new AssertionScope();
        connectedAt.Should().NotBeNull("premise: the agent answered");
        call.State.Should().Be(CallSessionState.Failed, "the rule for a cause of 0 reaches only a call still in its initial state");
        call.HangupCause.Should().Be(HangupCause.NotDefined);
        call.ConnectedAt.Should().Be(connectedAt);
    }

    // --- A dial with no caller channel ---

    [Fact]
    public async Task OriginateDial_ShouldMoveNothing_WhenItBeginsAndEndsAnsweredWhileTheCallIsInItsInitialState()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller, state: "0", desc: "Down");
        var before = rig.Events.Count;

        await rig.SendAsync("DialBegin", NoCallerDial(Caller));
        await rig.SendAsync("DialEnd", NoCallerDial(Caller, "ANSWER"));

        using var scope = new AssertionScope();
        Live(rig).State.Should().Be(CallSessionState.Created);
        rig.Events.Count.Should().Be(before, "a dial with no caller channel publishes nothing");
    }

    private static async Task SendFilterAsync(CallerCauseRig rig) =>
        await rig.Run.Connection.SendActionAsync(new FilterAction { Operation = "Add", Filter = "!Event: Newexten" },
                TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);

    /// <summary>
    /// Holds the connection's dispatch, fills the buffer (<see cref="Capacity"/>) behind it and sends
    /// <paramref name="type"/> with <paramref name="fields"/>, which the full buffer refuses; returns how many events the
    /// connection dropped beyond those it had dropped before, once the held dispatch is released.
    /// </summary>
    private static async Task<long> DropAsync(CallerCauseRig rig, string type, (string, string)[] fields)
    {
        var droppedBefore = rig.Run.Server.ReadCurrentEventLossEpoch().DroppedBefore;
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

    private sealed class ThrowingObserver(string userEvent) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent { UserEvent: var name } && name == userEvent)
                throw new InvalidOperationException("an observer of the connection faults");
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
