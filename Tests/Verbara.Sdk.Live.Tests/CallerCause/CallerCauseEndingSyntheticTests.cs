using FluentAssertions;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Tests.Harness;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The ending of a connected inbound call whose caller and last leg leave with different causes, over the real
/// connection. A call the session engine saw whole, from its creating channel's ringing arrival on, ends on its caller's
/// own cause (16 completes it, any other defined cause fails it, 0 decides nothing); every call without that proof keeps
/// the previous release's rule, the last departure's cause.
/// </summary>
/// <remarks>
/// Synthetic frames written on the AMI session (<see cref="SyntheticCall"/>): no capture holds a caller that hangs up
/// with a cause other than 16 or 0 while the last leg leaves with 16, an <c>Events</c> or <c>Filter</c> action, a
/// faulting observer or handler, or a transfer shape other than the two measured.
/// </remarks>
public sealed class CallerCauseEndingSyntheticTests
{
    private const string Caller = "c-1";
    private const string Agent = "a-1";

    private static async Task ConnectedCallAsync(CallerCauseRig rig, string state = "4", string desc = "Ring")
    {
        await ArriveAsync(rig, Caller, state, desc);
        await ConnectAsync(rig, Caller, Agent);
    }

    [Fact]
    public async Task Ending_ShouldFollowTheCallersCause_WhenTheCallWasSeenWholeAndItsLastLegLeavesWithAnotherCause()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "the caller hung up with normal clearing, and the engine saw the call whole");
    }

    [Fact]
    public async Task Ending_ShouldStillFollowTheCallersCause_WhenTheSameServerIsAttachedAgainMidCall()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        rig.Attach();
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "an attach of the instance already installed changes nothing");
    }

    [Fact]
    public async Task Ending_ShouldFailWithTheCallersCause_WhenTheCallerLeavesWithAnotherCauseAndTheLastLegWith16()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await EndAsync(rig, Caller, Agent, callerCause: 17, agentCause: 16);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.UserBusy),
            "the caller's own defined cause decides, in both directions");
    }

    [Theory]
    [InlineData(16, CallSessionState.Completed, HangupCause.NormalClearing)]
    [InlineData(21, CallSessionState.Failed, HangupCause.CallRejected)]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheCallersCauseIsNotDefined(int agentCause,
        CallSessionState state, HangupCause cause)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await EndAsync(rig, Caller, Agent, callerCause: 0, agentCause: agentCause);

        rig.EndingOf(Caller).Should().Be((state, cause), "a caller cause of 0 decides nothing");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheCreatingChannelDidNotArriveRinging()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig, state: "0", desc: "Down");

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a creating channel that did not arrive ringing may be an originate whose dial report was withheld");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheCallsFirstLegIsNotItsCreatingChannel()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        // A leg of a call already in progress opens the session: its Linkedid names an older channel.
        await ArriveAsync(rig, Caller, linkedId: "older-1");
        await ConnectAsync(rig, Caller, Agent, linkedId: "older-1");

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21, linkedId: "older-1");

        rig.EndingOf("older-1").Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "the engine did not see the call's creation");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheCallWasOriginated()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await rig.SendAsync("DialBegin", ("DestChannel", Chan(Caller)), ("DestUniqueid", Caller),
            ("DestLinkedid", Caller), ("DialString", "x@loop"));
        await ConnectAsync(rig, Caller, Agent);

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a dial naming no dialing channel marks the call originated");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnOriginatesDialNamesALegThatJoinedTheCall()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);
        await rig.SendAsync("DialBegin", ("DestChannel", Chan(Agent)), ("DestUniqueid", Agent),
            ("DestLinkedid", Caller), ("DialString", "x@loop"));

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a dial naming no dialing channel and a leg of the call marks the call originated");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheServerRunsOverAWrapperOfTheConnection()
    {
        await using var rig = await CallerCauseRig.StartAsync(wrapped: true);
        await ConnectedCallAsync(rig);

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a wrapper hides the connection's readings, and an unavailable reading is never proof");
    }

    public static TheoryData<string> SessionShapingActions => new() { "Filter", "Events", "filter-raw" };

    private static ManagerAction Shaping(string kind) => kind switch
    {
        "Filter" => new FilterAction { Operation = "Add", Filter = "!Event: Newexten" },
        "Events" => new EventsAction { EventMask = "on" },
        _ => new RawAction("filter"),
    };

    [Theory]
    [MemberData(nameof(SessionShapingActions))]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnActionThatShapesTheSessionIsSentDuringTheCall(string kind)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await rig.Run.Connection.SendActionAsync(Shaping(kind), TestContext.Current.CancellationToken).AsTask().WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "an action that can change what Asterisk sends on the session is never proof");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAFilterWasSentOnTheSessionBeforeTheCallArrived()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await rig.Run.Connection.SendActionAsync(Shaping("Filter"), TestContext.Current.CancellationToken).AsTask().WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await ConnectedCallAsync(rig);

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "the filter still applies to the session the call arrives on");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheCallersCause_WhenAFilterWasSentOnAnEarlierAmiSession()
    {
        var second = new BootingAsterisk { BootedAtLogin = true };
        await using var rig = await CallerCauseRig.StartAsync(second: second);
        await rig.Run.Connection.SendActionAsync(Shaping("Filter"), TestContext.Current.CancellationToken).AsTask().WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        rig.Peer.CloseSession();
        rig.Run.ReleaseSecondPeer();
        await rig.Run.Reconnected.WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);
        await rig.Run.ServerLog.Logged("[LIVE] State loaded", 2).WaitAsync(CallerCauseRig.Bound, TestContext.Current.CancellationToken);

        rig.Peer = second;
        await ConnectedCallAsync(rig);
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "a reconnect opens a new AMI session, with no filter on it");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnObserverOfTheConnectionThrowsDuringTheCall()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);
        using var thrower = rig.Run.Connection.Subscribe(new ThrowingObserver("a4-boom"));

        await rig.SendAsync("UserEvent", ("Privilege", "user,all"), ("UserEvent", "a4-boom"));
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "an observer that threw lost an event, which no other reading shows");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenASessionHandlerOfTheAttachmentThrowsForAnotherCall()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);
        var ours = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!.SessionId;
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
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "one handler fault cannot be pinned to the call it cost, so every call open on the attachment loses the proof");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnOriginatesDialNamesAChannelNoCallHolds()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await rig.SendAsync("DialBegin", ("DestChannel", Chan("nobody")), ("DestUniqueid", "nobody"),
            ("DestLinkedid", "nobody"), ("DialString", "x@loop"));
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a marker the engine could not place reads like no marker");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnAttendedTransferMatchesNoCall()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await AttendedTransferAsync(rig, "Success", "Bridge", "nobody-1", "nobody-2", "nobody-3", "br-none", "br-none2");
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected));
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheAttachmentIsDetachedAndAttachedAgainMidCall()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        rig.Detach();
        await AttendedTransferAsync(rig, "Success", "Bridge", Caller, Caller, "x-9", Bridge(Caller), "br-2");
        rig.Attach();
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "a detach clears the proof for good: the engine may have missed what was delivered meanwhile");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnotherLegOfTheCallJoinsAQueue()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Agent)), ("Uniqueid", Agent), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"));
        await rig.SendAsync("QueueCallerLeave", ("Channel", Chan(Agent)), ("Uniqueid", Agent), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "0"));
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "the caller moved off the creating channel");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheCallersCause_WhenTheCreatingChannelItselfWaitsInAQueueAndIsAnswered()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await rig.SendAsync("QueueCallerJoin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "1"));
        await ConnectAsync(rig, Caller, Agent);
        await rig.SendAsync("QueueCallerLeave", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("Queue", "q1"), ("Position", "1"), ("Count", "0"));
        await rig.SendAsync("AgentConnect", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(Agent)), ("DestUniqueid", Agent), ("DestLinkedid", Caller), ("Queue", "q1"),
            ("Interface", "PJSIP/agent1"), ("MemberName", "agent1"), ("HoldTime", "1"), ("RingTime", "1"));
        var state = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)?.State;

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        state.Should().Be(CallSessionState.Connected, "premise: the queue's member answered the call");

        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing),
            "the creating channel is the one that waited and was answered, so it is still the caller");
    }

    [Fact]
    public async Task Restore_ShouldCarryNoProof_WhenACallSeenWholeIsSavedAndReadBack()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);
        var live = rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller)!;

        var restored = Verbara.Sdk.Sessions.Serialization.CallSessionSnapshot.FromSession(live).ToSession();

        live.CallerCauseProof.Should().NotBeNull("premise: the live call holds its proof");
        restored.CallerCauseProof.Should().BeNull("the proof is never stored, so a restored call keeps the previous rule");
    }

    public static TheoryData<string, string, bool, bool> UnmeasuredTransferShapes => new()
    {
        { "Success", "Threeway", true, true },
        { "Success", "App", true, true },
        { "Success", "Link", true, true },
        { "Fail", "Bridge", true, true },
        { "Success", "Bridge", false, true },
        { "Success", "Bridge", true, false },
    };

    [Theory]
    [MemberData(nameof(UnmeasuredTransferShapes))]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenAnAttendedTransferHasAShapeNotKnownToKeepTheCaller(
        string result, string destType, bool transfererIds, bool transfereeIsCaller)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await AttendedTransferAsync(rig, result, destType, transfererIds ? Agent : null, transfererIds ? "a-2" : null,
            transfereeIsCaller ? Caller : "x-9", Bridge(Caller), "br-2");
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "only the measured agent's transfer of the caller is known to keep the caller");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheCallersCause_WhenAnAgentsAttendedTransferKeepsTheCaller()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);

        await AttendedTransferAsync(rig, "Success", "Bridge", Agent, "a-2", Caller, Bridge(Caller), "br-2");
        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.NormalClearing),
            "the measured shape keeps the caller, so its cause decides; the call is still transferring when it ends, and a "
            + "transferring call ends failed whatever its cause, as in the previous release");
    }

    [Fact]
    public async Task Ending_ShouldFollowTheLastDeparture_WhenTheConversationGoesOnWithoutTheCaller()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ConnectedCallAsync(rig);
        await rig.SendAsync("Newchannel", ("Channel", Chan("t-1")), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("CallerIDNum", "1002"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", "t-1"),
            ("Linkedid", "t-1"));
        await EnterAsync(rig, Caller, "t-1");

        await EndAsync(rig, Caller, Agent, callerCause: 16, agentCause: 21);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.CallRejected),
            "two channels other than the caller were still bridged with one of its legs when it left");
    }

    private static Task AttendedTransferAsync(CallerCauseRig rig, string result, string destType, string? orig,
        string? second, string transferee, string origBridge, string secondBridge)
    {
        var fields = new List<(string, string)>
        {
            ("Result", result), ("OrigBridgeUniqueid", origBridge), ("SecondBridgeUniqueid", secondBridge),
            ("DestType", destType), ("TransfereeUniqueid", transferee), ("TransfereeChannel", Chan(transferee)),
            ("IsExternal", "No"),
        };
        if (orig is not null)
            fields.AddRange([("OrigTransfererUniqueid", orig), ("OrigTransfererChannel", Chan(orig))]);
        if (second is not null)
            fields.AddRange([("SecondTransfererUniqueid", second), ("SecondTransfererChannel", Chan(second))]);
        return rig.SendAsync("AttendedTransfer", [.. fields]);
    }

    private sealed class ThrowingObserver(string userEvent) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent { UserEvent: var name } && name == userEvent)
                throw new InvalidOperationException("an observer fault");
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
