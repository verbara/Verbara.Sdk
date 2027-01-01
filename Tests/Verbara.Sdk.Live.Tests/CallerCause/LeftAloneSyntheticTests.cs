using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using static Verbara.Sdk.Live.Tests.CallerCause.SyntheticCall;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The left-alone state over the real connection, on synthetic frames: what enters it, what leaves it, what moves
/// nothing while in it, and how it ends.
/// </summary>
/// <remarks>
/// Synthetic frames written on the AMI session (<see cref="SyntheticCall"/>): the captured shapes are replayed by
/// <see cref="LeftAloneReplayTests"/>; these cover the reports a left-alone call can receive that no capture holds in
/// that state (a hold and its end, an answer, a bridge entered alone, a dial answered, a cause other than 16 or 0).
/// </remarks>
public sealed class LeftAloneSyntheticTests
{
    private const string Caller = "c-1";
    private const string Agent = "a-1";
    private const string Second = "a-2";

    private static CallSession Live(CallerCauseRig rig) =>
        rig.Manager.GetByLinkedId(CallerCauseRig.ServerId, Caller) ?? throw new InvalidOperationException("premise: the call is live");

    private static List<string> Published(CallerCauseRig rig, string sessionId) =>
        rig.Events.Where(e => e.SessionId == sessionId).Select(e => e.GetType().Name).ToList();

    private static Task StepAsync(CallerCauseRig rig, string uid, string exten = "600", int priority = 3,
        string application = "Wait") =>
        rig.SendAsync("Newexten", ("Channel", Chan(uid)), ("Context", "from-pstn"), ("Extension", exten),
            ("Exten", exten), ("Priority", priority.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("Application", application), ("AppData", "1"), ("Uniqueid", uid), ("Linkedid", Caller));

    /// <summary>A connected call whose agent hangs up first: the caller leaves the bridge empty.</summary>
    private static async Task AgentHangsUpFirstAsync(CallerCauseRig rig)
    {
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);
        await LeaveBridgeAsync(rig, Caller, Caller);
    }

    private static async Task<CallSession> LeftAloneCallAsync(CallerCauseRig rig)
    {
        await AgentHangsUpFirstAsync(rig);
        await StepAsync(rig, Caller);
        var call = Live(rig);
        call.State.Should().Be(CallSessionState.LeftAlone, "premise: the caller's dialplan carried on alone");
        return call;
    }

    [Fact]
    public async Task LeftAlone_ShouldBeEnteredAtTheCallersNextStep_WhenItLeavesTheBridgeEmpty()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await AgentHangsUpFirstAsync(rig);
        var beforeStep = Live(rig).State;

        await StepAsync(rig, Caller);

        using var scope = new AssertionScope();
        beforeStep.Should().Be(CallSessionState.Connected, "the leave alone enters nothing: the step decides");
        Live(rig).State.Should().Be(CallSessionState.LeftAlone);
        rig.Delivered.Where(d => d.Event is CallLeftAloneEvent).Select(d => d.State)
            .Should().Equal([CallSessionState.LeftAlone], "one notification, delivered with the call left alone");
        rig.Events.OfType<CallLeftAloneEvent>().Single().Epoch.Should().NotBeNull("it carries its server's loss mark");
    }

    [Fact]
    public async Task LeftAlone_ShouldNotBeEntered_WhenTheCallersNextStepIsTheHangupExtension()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await AgentHangsUpFirstAsync(rig);

        await StepAsync(rig, Caller, exten: "h", priority: 1, application: "NoOp");
        await StepAsync(rig, Caller, exten: "h", priority: 2, application: "Hangup");
        await HangupAsync(rig, Caller, 16);

        using var scope = new AssertionScope();
        rig.Events.OfType<CallLeftAloneEvent>().Should().BeEmpty("the h extension is the hang-up's, not the dialplan going on");
        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
    }

    public static TheoryData<string> HangupSignals => new("SoftHangupRequest", "HangupRequest", "HangupHandlerRun");

    /// <summary>A report that the channel's hang-up has begun: a requested hang-up, or its hang-up handler running.</summary>
    private static Task HangupSignalAsync(CallerCauseRig rig, string signal, string uid) => signal switch
    {
        "HangupHandlerRun" => rig.SendAsync(signal, ("Channel", Chan(uid)), ("Uniqueid", uid), ("Linkedid", Caller),
            ("Handler", "on-hangup,s,1")),
        _ => rig.SendAsync(signal, ("Channel", Chan(uid)), ("Uniqueid", uid), ("Linkedid", Caller), ("Cause", "16")),
    };

    /// <summary>A hang-up handler's steps: its own context and extension, never <c>h</c>.</summary>
    private static async Task HandlerStepsAsync(CallerCauseRig rig)
    {
        await StepAsync(rig, Caller, exten: "s", priority: 1, application: "NoOp");
        await StepAsync(rig, Caller, exten: "s", priority: 2, application: "Return");
    }

    [Theory]
    [MemberData(nameof(HangupSignals))]
    public async Task LeftAlone_ShouldNotBeEntered_WhenTheCallersHangupBeginsAfterItsLeaveAndBeforeItsNextStep(string signal)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await AgentHangsUpFirstAsync(rig);

        await HangupSignalAsync(rig, signal, Caller);
        await HandlerStepsAsync(rig);
        var beforeHangup = Live(rig).State;
        await HangupAsync(rig, Caller, 16);

        using var scope = new AssertionScope();
        beforeHangup.Should().Be(CallSessionState.Connected, "a step of the caller's hang-up is not the dialplan going on");
        rig.Events.OfType<CallLeftAloneEvent>().Should().BeEmpty("the caller's {0} came before its next step", signal);
        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
    }

    /// <summary>
    /// The report that the caller's hang-up has begun arrives before its bridge leave: Live keeps it on the channel, so
    /// the leave that empties the bridge marks nothing, whatever the order the two reach the engine in.
    /// </summary>
    [Theory]
    [MemberData(nameof(HangupSignals))]
    public async Task LeftAlone_ShouldNotBeEntered_WhenTheCallersHangupBeganBeforeItLeftTheBridge(string signal)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);

        await HangupSignalAsync(rig, signal, Caller);
        await LeaveBridgeAsync(rig, Caller, Caller);
        await HandlerStepsAsync(rig);
        var beforeHangup = Live(rig).State;
        await HangupAsync(rig, Caller, 16);

        using var scope = new AssertionScope();
        beforeHangup.Should().Be(CallSessionState.Connected, "the caller's hang-up had begun before its leave");
        rig.Events.OfType<CallLeftAloneEvent>().Should().BeEmpty();
        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
    }

    [Theory]
    [MemberData(nameof(HangupSignals))]
    public async Task LeftAlone_ShouldBeEntered_WhenTheHangupThatBeganIsAnotherChannels(string signal)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await HangupSignalAsync(rig, signal, Agent);
        await LeaveBridgeAsync(rig, Caller, Agent);
        await HangupAsync(rig, Agent, 16, Caller);
        await LeaveBridgeAsync(rig, Caller, Caller);
        await HangupSignalAsync(rig, signal, Agent);

        await StepAsync(rig, Caller);

        using var scope = new AssertionScope();
        Live(rig).State.Should().Be(CallSessionState.LeftAlone, "only the caller's own hang-up makes its step the hang-up's");
        rig.Events.OfType<CallLeftAloneEvent>().Should().ContainSingle();
    }

    [Theory]
    [MemberData(nameof(HangupSignals))]
    public async Task LeftAlone_ShouldStay_WhenTheCallersHangupBeginsAfterItWasLeftAlone(string signal)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var call = await LeftAloneCallAsync(rig);

        await HangupSignalAsync(rig, signal, Caller);
        await HandlerStepsAsync(rig);
        var beforeHangup = Live(rig).State;
        await HangupAsync(rig, Caller, 16);

        using var scope = new AssertionScope();
        beforeHangup.Should().Be(CallSessionState.LeftAlone, "a hang-up that begins after the entry does not undo it");
        rig.Events.OfType<CallLeftAloneEvent>().Should().ContainSingle(e => e.SessionId == call.SessionId);
        rig.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
    }

    [Fact]
    public async Task LeftAlone_ShouldNotBeEntered_WhenTheBridgeTheCallerLeavesStillHoldsSomeone()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);

        await LeaveBridgeAsync(rig, Caller, Caller);
        await StepAsync(rig, Caller);

        using var scope = new AssertionScope();
        Live(rig).State.Should().Be(CallSessionState.Connected, "the agent is still in the bridge");
        rig.Events.OfType<CallLeftAloneEvent>().Should().BeEmpty();
    }

    /// <summary>
    /// The leave that empties the bridge is the agent's, after the caller left it while the agent was still there: only
    /// the caller's own leave of an empty bridge marks the call, so the caller's next step, which the engine is handed as
    /// the first step since it attached, leaves nothing alone.
    /// </summary>
    [Fact]
    public async Task LeftAlone_ShouldNotBeEntered_WhenTheChannelThatLeavesTheBridgeEmptyIsNotTheCallers()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await ArriveAsync(rig, Caller);
        await ConnectAsync(rig, Caller, Agent);
        await LeaveBridgeAsync(rig, Caller, Caller);
        await LeaveBridgeAsync(rig, Caller, Agent);

        await StepAsync(rig, Caller);

        using var scope = new AssertionScope();
        rig.Server.Bridges.GetBridgeForChannel(Agent).Should().BeNull("premise: the agent's leave emptied the bridge");
        Live(rig).State.Should().Be(CallSessionState.Connected, "the caller left a bridge the agent was still in");
        rig.Events.OfType<CallLeftAloneEvent>().Should().BeEmpty();
    }

    [Fact]
    public async Task LeftAlone_ShouldNotBeEntered_WhenTheCallerEntersAnotherBridgeBeforeItsNextStep()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await AgentHangsUpFirstAsync(rig);

        await rig.SendAsync("BridgeCreate", ("BridgeUniqueid", "br-2"), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("BridgeNumChannels", "0"));
        await EnterAsync(rig, Caller, Caller, "br-2");
        await StepAsync(rig, Caller);

        rig.Events.OfType<CallLeftAloneEvent>().Should().BeEmpty("the caller's next own report after the leave was a bridge entry");
    }

    [Fact]
    public async Task LeftAlone_ShouldMoveNothing_WhenTheCallersChannelAnswersHoldsOrEntersAnEmptyBridge()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var call = await LeftAloneCallAsync(rig);
        var before = Published(rig, call.SessionId).Count;

        await rig.SendAsync("Newstate", ("Channel", Chan(Caller)), ("ChannelState", "6"), ("ChannelStateDesc", "Up"),
            ("Uniqueid", Caller), ("Linkedid", Caller));
        await rig.SendAsync("Hold", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("MusicClass", "default"));
        var held = Live(rig).HoldTime;
        await rig.SendAsync("Unhold", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller));
        var afterUnhold = Live(rig).HoldTime;
        await rig.SendAsync("BridgeCreate", ("BridgeUniqueid", "br-alone"), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("BridgeNumChannels", "0"));
        await EnterAsync(rig, Caller, Caller, "br-alone");
        var settled = Live(rig).HoldTime;

        using var scope = new AssertionScope();
        Live(rig).State.Should().Be(CallSessionState.LeftAlone, "nobody is with the caller");
        Published(rig, call.SessionId).Count.Should().Be(before, "no held, resumed or connected notification");
        afterUnhold.Should().BeGreaterThan(TimeSpan.Zero, "the hold reported while left alone counts");
        afterUnhold.Should().BeGreaterThanOrEqualTo(held);
        settled.Should().Be(afterUnhold, "the caller's own end of hold stopped the clock: it counts exactly that interval");
    }

    [Fact]
    public async Task LeftAlone_ShouldBeConnectedAndAnnouncedOnce_WhenTheCallersDialIsAnswered()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        var call = await LeftAloneCallAsync(rig);
        var leftAt = rig.Events.OfType<CallLeftAloneEvent>().Single().Timestamp;

        await rig.SendAsync("Newchannel", ("Channel", Chan(Second)), ("ChannelState", "0"), ("ChannelStateDesc", "Down"),
            ("CallerIDNum", "1002"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", Second),
            ("Linkedid", Caller));
        await rig.SendAsync("DialBegin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(Second)), ("DestUniqueid", Second), ("DestLinkedid", Caller), ("DialString", Second));
        var whileDialing = Live(rig).State;
        await rig.SendAsync("DialEnd", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
            ("DestChannel", Chan(Second)), ("DestUniqueid", Second), ("DestLinkedid", Caller), ("DialStatus", "ANSWER"));

        var connected = rig.Delivered.Where(d => d.Event is CallConnectedEvent).ToList();
        using var scope = new AssertionScope();
        whileDialing.Should().Be(CallSessionState.LeftAlone, "a dial of a left-alone call moves nothing until it answers");
        connected.Should().HaveCount(2, "the first agent's answer, then the second dial's");
        var again = (CallConnectedEvent)connected[^1].Event;
        connected[^1].State.Should().Be(CallSessionState.Connected, "the subscriber finds the call connected");
        again.QueueName.Should().BeNull();
        again.AgentId.Should().BeNull();
        again.AgentInterface.Should().BeNull();
        again.WaitTime.Should().Be(again.Timestamp - leftAt, "the wait runs from the instant the call was left alone");
        call.ConnectedAt.Should().BeBefore(leftAt, "the call's connected time stays its first connection's");
    }

    [Fact]
    public async Task LeftAlone_ShouldBeConnected_WhenTheCallerEntersABridgeWhereSomeoneAlreadyIs()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await LeftAloneCallAsync(rig);

        await rig.SendAsync("BridgeCreate", ("BridgeUniqueid", "br-conf"), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("BridgeNumChannels", "0"));
        await rig.SendAsync("BridgeEnter", ("BridgeUniqueid", "br-conf"), ("BridgeType", "basic"),
            ("BridgeTechnology", "simple_bridge"), ("Channel", "PJSIP/other-1"), ("Uniqueid", "other-1"),
            ("Linkedid", "other-1"));
        var afterOther = Live(rig).State;
        await EnterAsync(rig, Caller, Caller, "br-conf");

        using var scope = new AssertionScope();
        afterOther.Should().Be(CallSessionState.LeftAlone, "another channel's entry leaves the caller alone");
        Live(rig).State.Should().Be(CallSessionState.Connected);
        rig.Events.OfType<CallConnectedEvent>().Should().HaveCount(2);
    }

    [Theory]
    [InlineData(16, CallSessionState.Completed, HangupCause.NormalClearing)]
    [InlineData(17, CallSessionState.Failed, HangupCause.UserBusy)]
    public async Task Ending_ShouldFollowTheCallersOwnCause_WhenALeftAloneCallsCallerHangsUp(int cause,
        CallSessionState state, HangupCause expected)
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await LeftAloneCallAsync(rig);

        await HangupAsync(rig, Caller, cause);

        using var scope = new AssertionScope();
        rig.EndingOf(Caller).Should().Be((state, expected));
        rig.Events.OfType<CallEndedEvent>().Should().ContainSingle().Which.FinalState.Should().Be(state);
    }

    [Fact]
    public async Task Ending_ShouldBeFailedWithCause0_WhenALeftAloneCallersCause0PrecedesAnotherLegsNormalClearing()
    {
        await using var rig = await CallerCauseRig.StartAsync();
        await LeftAloneCallAsync(rig);
        await rig.SendAsync("Newchannel", ("Channel", Chan(Second)), ("ChannelState", "0"), ("ChannelStateDesc", "Down"),
            ("CallerIDNum", "1002"), ("Context", "agents"), ("Exten", "s"), ("Priority", "1"), ("Uniqueid", Second),
            ("Linkedid", Caller));

        await HangupAsync(rig, Caller, 0);
        await HangupAsync(rig, Second, 16, Caller);

        rig.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.NotDefined),
            "a left-alone call keeps the previous rule's waiting-caller cause, 0 included");
    }
    /// <summary>
    /// A left-alone call saved through the stores' serializer and registered on a restarted process's manager moves and
    /// ends as the live call: its caller's cause decides the ending, and its caller's dial answer connects it again.
    /// </summary>
    [Theory]
    [InlineData("hangup-16")]
    [InlineData("hangup-17")]
    [InlineData("dial-answer")]
    public async Task LeftAlone_ShouldMoveAndEndAsTheLiveCall_WhenTheCallIsRestoredThroughTheStore(string next)
    {
        var store = new StoredRecordSavePointTests.SerializingStore();
        CallSession restored;
        await using (var rig = await CallerCauseRig.StartAsync(store: store))
        {
            await LeftAloneCallAsync(rig);
            restored = (await store.GetAsync(Live(rig).SessionId, CancellationToken.None))!;
        }

        await using var after = await CallerCauseRig.StartAsync(attach: false);
        await ArriveAsync(after, Caller);
        after.Manager.RegisterReconstructedSession(restored).Should().BeTrue();
        after.Attach();
        await after.FenceAsync();
        var stateAtRestore = restored.State;

        switch (next)
        {
            case "hangup-16":
                await HangupAsync(after, Caller, 16);
                break;
            case "hangup-17":
                await HangupAsync(after, Caller, 17);
                break;
            default:
                await after.SendAsync("Newchannel", ("Channel", Chan(Second)), ("ChannelState", "0"),
                    ("ChannelStateDesc", "Down"), ("CallerIDNum", "1002"), ("Context", "agents"), ("Exten", "s"),
                    ("Priority", "1"), ("Uniqueid", Second), ("Linkedid", Caller));
                await after.SendAsync("DialBegin", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
                    ("DestChannel", Chan(Second)), ("DestUniqueid", Second), ("DestLinkedid", Caller), ("DialString", Second));
                await after.SendAsync("DialEnd", ("Channel", Chan(Caller)), ("Uniqueid", Caller), ("Linkedid", Caller),
                    ("DestChannel", Chan(Second)), ("DestUniqueid", Second), ("DestLinkedid", Caller), ("DialStatus", "ANSWER"));
                break;
        }

        using var scope = new AssertionScope();
        stateAtRestore.Should().Be(CallSessionState.LeftAlone, "premise: the stored record holds the left-alone state");
        switch (next)
        {
            case "hangup-16":
                after.EndingOf(Caller).Should().Be((CallSessionState.Completed, HangupCause.NormalClearing));
                break;
            case "hangup-17":
                after.EndingOf(Caller).Should().Be((CallSessionState.Failed, HangupCause.UserBusy));
                break;
            default:
                restored.State.Should().Be(CallSessionState.Connected);
                after.Events.OfType<CallConnectedEvent>().Should().ContainSingle()
                    .Which.WaitTime.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero, "the wait runs from the stored left-alone time");
                break;
        }
    }
}
