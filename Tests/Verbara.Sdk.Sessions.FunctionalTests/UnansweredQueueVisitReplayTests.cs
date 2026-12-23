using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions.FunctionalTests.Infrastructure;

namespace Verbara.Sdk.Sessions.FunctionalTests;

/// <summary>
/// Replays the connected-signal-matrix captures of a queue visit that ends unanswered
/// (<c>Recordings/asterisk-ami/connected-signal-matrix-unanswered-*</c>): app_queue reports the visit abandoned
/// (<c>QueueCallerAbandon</c>), then the caller leaving (<c>QueueCallerLeave</c>), and the dialplan goes on with the
/// caller's channel. A call that was connected before the visit is left alone at the leave
/// (<see cref="CallSessionState.LeftAlone"/>, one <see cref="CallLeftAloneEvent"/>), whatever state it had before the
/// visit; a dial that answers it connects it again with one <see cref="CallConnectedEvent"/>. A call never connected
/// waits in <see cref="CallSessionState.Queued"/> until its caller's next report and is back, from it, in the state it
/// had before the visit.
/// </summary>
/// <remarks>
/// Each call is replayed as <see cref="SignalMatrix"/> replays it: every live frame of the step, in capture order, to a
/// fresh server and manager. The checkpoints are the capture's own: <c>answered</c>, <c>left</c> (after the queue's
/// leave), <c>held</c> (after the caller's hold) and <c>up</c> (after the overflow dial's answer).
/// </remarks>
public sealed class UnansweredQueueVisitReplayTests
{
    [Fact]
    public async Task CallSession_ShouldBeLeftAloneNotTransferring_WhenAQueueATransferSentTheCapturedCallToTimesOut()
    {
        var run = await SignalMatrix.LiveAsync(AmiCaptureReplay.UnansweredVisitCapture23, "requeue-timeout-01");

        using var scope = new AssertionScope();
        scope.AddReportable("run", run.Describe);
        run.Swallowed.Should().Be(0, "no observer throws");
        run.Transferred.Should().Be(1, "premise: agent1 blind-transfers the caller into q-tmo");
        run.StateAt("left").Should().Be(CallSessionState.LeftAlone,
            "a call that was connected is left alone at the leave of a visit that ended unanswered, not transferring");
        run.StatesWhenLeftAlone.Should().Equal([CallSessionState.LeftAlone],
            "the entry is announced once, and the subscriber finds the call left alone");
        run.StateAt("held").Should().Be(CallSessionState.LeftAlone, "a hold while left alone moves no state");
        run.Held.Should().Be(0, "a hold while the call is alone publishes no held notification");
        run.Resumed.Should().Be(0);
        run.Announcements.Should().ContainSingle("only q-first's member answered the call")
            .Which.Event.QueueName.Should().Be("q-first");
    }

    [Fact]
    public async Task CallSession_ShouldEndCompletedOnTheCallersCauseAndCountTheHold_WhenACapturedCallLeftAloneAfterATransferHangsUp()
    {
        var run = await SignalMatrix.LiveAsync(AmiCaptureReplay.UnansweredVisitCapture23, "requeue-timeout-01");

        using var scope = new AssertionScope();
        scope.AddReportable("run", run.Describe);
        run.StateAt("held").Should().Be(CallSessionState.LeftAlone, "premise: the call is left alone");
        run.Session!.State.Should().Be(CallSessionState.Completed,
            "a left-alone call ends on its caller's own cause, which is normal clearing");
        run.Session.HangupCause.Should().Be(HangupCause.NormalClearing, "the caller's own cause");
        run.Endings.Should().ContainSingle("the call ends once")
            .Which.FinalState.Should().Be(CallSessionState.Completed);
        run.Session.HoldTime.Should().BeGreaterThan(TimeSpan.Zero,
            "the caller's hold while left alone counts until the ending (the previous release counted none)");
        run.Session.TalkTime.Should().Be(run.Session.CompletedAt!.Value - run.Session.ConnectedAt!.Value
            - run.Session.HoldTime, "the talk time falls by the hold time");
    }

    [Fact]
    public async Task CallSession_ShouldBeLeftAloneAndCountTheHold_WhenAQueueTheCapturedAnsweredCallJoinedTimesOut()
    {
        var run = await SignalMatrix.LiveAsync(AmiCaptureReplay.UnansweredVisitCapture22, "aq-timeout-hold-01");

        using var scope = new AssertionScope();
        scope.AddReportable("run", run.Describe);
        run.Swallowed.Should().Be(0, "no observer throws");
        run.StateAt("answered").Should().Be(CallSessionState.Connected, "premise: agent3's answer connected the call");
        run.StateAt("left").Should().Be(CallSessionState.LeftAlone,
            "the call is left alone at the leave of the visit that ended unanswered");
        run.StatesWhenLeftAlone.Should().Equal([CallSessionState.LeftAlone, CallSessionState.LeftAlone],
            "agent3 hangs up and the caller's dialplan carries on into the queue (the first entry), and the visit ends "
            + "unanswered (the second, at the leave); each entry is announced once");
        run.StatesWhenQueued.Should().Equal([CallSessionState.Queued], "the queue join moves the left-alone call to queued");
        run.StateAt("held").Should().Be(CallSessionState.LeftAlone, "the caller's hold while left alone moves nothing");
        run.Held.Should().Be(0, "a hold while left alone publishes no held notification");
        run.Announcements.Should().ContainSingle("only agent3's answer connected the call");
        run.Session!.State.Should().Be(CallSessionState.Completed, "the caller hangs up with normal clearing");
        run.Session.HoldTime.Should().BeGreaterThan(TimeSpan.Zero,
            "the caller's hold counts from the hold to the ending");
        run.Endings.Should().ContainSingle("the call ends once");
    }

    /// <summary>
    /// The previous release's declared limit, retired: a call left alone after an unanswered visit is no longer
    /// connected, so the overflow dial's answer is a new connection, announced once and naming no queue and no member.
    /// </summary>
    [Fact]
    public async Task CallConnectedEvent_ShouldBePublishedOnce_WhenAnOverflowDialAnswersACapturedCallLeftAloneAfterAQueue()
    {
        var run = await SignalMatrix.LiveAsync(AmiCaptureReplay.UnansweredVisitCapture24, "aq-timeout-dial-01");

        using var scope = new AssertionScope();
        scope.AddReportable("run", run.Describe);
        run.Swallowed.Should().Be(0, "no observer throws");
        run.StateAt("left").Should().Be(CallSessionState.LeftAlone, "the call is left alone at the leave");
        run.StatesWhenLeftAlone.Should().Equal([CallSessionState.LeftAlone, CallSessionState.LeftAlone],
            "agent3 hangs up and the caller's dialplan carries on into the queue (the first entry), and the visit ends "
            + "unanswered (the second, at the leave)");
        run.StateAt("up").Should().Be(CallSessionState.Connected, "the overflow dial's answer connects the call again");
        (run.Announcements.Count - run.AnnouncementsAt("left")).Should().Be(1,
            "the overflow dial's answer is announced once (the previous release announced none)");
        var again = run.Announcements[^1];
        again.State.Should().Be(CallSessionState.Connected, "the subscriber finds the call connected");
        again.Event.QueueName.Should().BeNull("the connection answers no queue visit");
        again.Event.AgentId.Should().BeNull("no agent's connect made it");
        again.Event.AgentInterface.Should().BeNull("no queue member made it");
        again.Event.WaitTime.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero,
            "the wait runs from the instant the call was left alone");
        run.Announcements.Should().HaveCount(2, "agent3's answer, then the overflow dial's");
        run.Session!.State.Should().Be(CallSessionState.Completed, "the call ends normally");
        run.Endings.Should().ContainSingle("the call ends once");
    }

    /// <summary>
    /// A restricted-connection control, written from the capture: the same call with every <c>Newexten</c> removed, as an
    /// AMI user without the <c>dialplan</c> class hears it. The entry at the unanswered visit's leave reads only the
    /// queue's reports, so it still happens there, once; the entry by the bridge leave, which needs the step, does not.
    /// </summary>
    [Fact]
    public async Task CallLeftAloneEvent_ShouldBePublishedOnceAtTheLeave_WhenTheCapturedCallArrivesWithNoDialplanSteps()
    {
        var call = await SignalMatrix.ReadAsync(AmiCaptureReplay.UnansweredVisitCapture24, "aq-timeout-dial-01");
        var restricted = call with
        {
            Frames = call.Frames.Where(f => !string.Equals(f.EventType, "Newexten", StringComparison.OrdinalIgnoreCase)).ToList(),
        };
        restricted.Frames.Count.Should().BeLessThan(call.Frames.Count, "premise: the capture holds dialplan steps");

        var run = await SignalMatrix.LiveAsync(restricted);

        using var scope = new AssertionScope();
        scope.AddReportable("run", run.Describe);
        run.StatesWhenQueued.Should().Equal([CallSessionState.Queued], "premise: the call joined the queue from connected");
        run.StateAt("left").Should().Be(CallSessionState.LeftAlone, "the leave of the unanswered visit needs no step");
        run.StatesWhenLeftAlone.Should().Equal([CallSessionState.LeftAlone], "exactly one entry, at the leave");
        run.StateAt("up").Should().Be(CallSessionState.Connected, "the overflow dial's answer connects it again");
    }

    [Fact]
    public async Task CallConnectedEvent_ShouldBePublishedOnce_WhenAnOverflowDialAnswersACapturedCallThatTimedOutOfAQueue()
    {
        var call = await SignalMatrix.ReadAsync(AmiCaptureReplay.UnansweredVisitCapture22, "q-timeout-dial-01");
        var (run, queue) = await SignalMatrix.LiveCountingAsync(call, "q-tmo");

        using var scope = new AssertionScope();
        scope.AddReportable("run", run.Describe);
        scope.AddReportable("queue", () => queue.ToString());
        run.Swallowed.Should().Be(0, "no observer throws");
        run.StateAt("left").Should().Be(CallSessionState.Queued,
            "a call never connected waits until its caller reports again after the unanswered exit");
        run.StatesWhenLeftAlone.Should().BeEmpty("a call never connected is never left alone");
        var announcement = run.Announcements.Should().ContainSingle(
            "the overflow dial's answer is the call's one connection, and it is announced once").Subject;
        announcement.Event.QueueName.Should().BeNull("the connection answers no queue visit");
        announcement.Event.AgentInterface.Should().BeNull("no queue member made the connection");
        announcement.Event.AgentId.Should().BeNull("no agent's connect made the connection");
        announcement.State.Should().Be(CallSessionState.Connected, "the subscriber finds the call connected");
        announcement.ConnectedAt.Should().Be(announcement.Event.Timestamp,
            "the call's connected time is its first announcement's timestamp");
        run.StateAt("up").Should().Be(CallSessionState.Connected, "the overflow dial connected the call");
        run.Session!.QueueName.Should().Be("q-tmo", "the call keeps naming the last queue it joined");
        run.Session.State.Should().Be(CallSessionState.Completed, "a connected call that hangs up normally completed");
        run.Endings.Should().ContainSingle("the call ends once");
        queue.Abandoned.Should().Be(1, "the visit q-tmo timed out of is counted abandoned");
        queue.Answered.Should().Be(0, "the overflow dial's answer is not the queue's");
        queue.Waiting.Should().Be(0, "the visit left the queue");
    }

    /// <summary>
    /// The reload arm's baseline, read from this branch: a reload taken after the leave opens the call from its
    /// channels, not in any queue, and the overflow dial's answer connects it from ringing.
    /// </summary>
    [Fact]
    public async Task CallConnectedEvent_ShouldBePublishedOnce_WhenAReloadAfterTheTimeoutOpensTheCapturedCall()
    {
        var run = await SignalMatrix.ReloadAsync(AmiCaptureReplay.UnansweredVisitCapture22, "q-timeout-dial-01");

        using var scope = new AssertionScope();
        scope.AddReportable("run", run.Describe);
        run.Swallowed.Should().Be(0, "no observer throws");
        run.StateAt("reloaded").Should().Be(CallSessionState.Ringing, "premise: the reload finds the call's channels ringing");
        run.Announcements.Should().ContainSingle("the overflow dial's answer connects the reloaded call once")
            .Which.Event.QueueName.Should().BeNull("the connection answers no queue visit");
        run.Session!.State.Should().Be(CallSessionState.Completed, "the call ends normally");
        run.Endings.Should().ContainSingle("the call ends once");
    }
}
