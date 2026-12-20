using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk.Sessions.Serialization;

namespace Verbara.Sdk.Sessions.Tests;

/// <summary>
/// A call that ends while it is on hold gets no end of hold from Asterisk: the held channel hangs up, the far party hangs
/// up, or the held channel is hung up by a manager action, and no <c>Unhold</c> comes before or after the
/// <c>Hangup</c>. The hold clock stops where the call ends, on every route that ends a call, so a completed call's hold
/// time and talk time are fixed values. An end of hold that did arrive before the ending is counted once.
/// </summary>
/// <remarks>
/// Each test reads the times again only after the wall clock has moved past the ending, so a hold clock still running
/// reads more the second time, whatever the clock's resolution.
/// </remarks>
public sealed class CallSessionHoldClockTests
{
    private static readonly TimeSpan HeldFor = TimeSpan.FromSeconds(10);

    public static TheoryData<CallSessionState, CallSessionState> EndingTransitions => new()
    {
        { CallSessionState.OnHold, CallSessionState.Completed },
        { CallSessionState.OnHold, CallSessionState.Failed },
        { CallSessionState.Transferring, CallSessionState.Failed },
        { CallSessionState.Queued, CallSessionState.TimedOut },
        { CallSessionState.Queued, CallSessionState.Failed },
    };

    [Theory]
    [MemberData(nameof(EndingTransitions))]
    public void HoldTime_ShouldStopAtTheEnding_WhenTheCallEndsWithItsHoldClockRunning(
        CallSessionState from, CallSessionState ending)
    {
        var session = Connected();
        var holdStartedAt = StartHoldAgo(session, HeldFor);
        session.State = from;

        var ended = session.TryTransition(ending);

        ended.Should().BeTrue("premise: {0} may end as {1}", from, ending);
        ShouldBeStoppedAtTheEnding(session, holdStartedAt, TimeSpan.Zero);
    }

    [Fact]
    public void HoldTime_ShouldStopAtTheEnding_WhenAConnectedCallEndsWhileWaitingInALaterQueue()
    {
        var session = Connected();
        var holdStartedAt = StartHoldAgo(session, HeldFor);
        session.State = CallSessionState.Queued;

        var ended = session.TryCompleteConnectedWhileWaiting();

        ended.Should().BeTrue("premise: a connected call waiting in a later queue completes");
        ShouldBeStoppedAtTheEnding(session, holdStartedAt, TimeSpan.Zero);
    }

    [Fact]
    public void HoldTime_ShouldStopAtTheEnding_WhenACallAnsweredInItsInitialStateEndsOnHold()
    {
        var session = NewSession();
        session.RecordAnswerInInitialState(DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30));
        var holdStartedAt = StartHoldAgo(session, HeldFor);

        var ended = session.TryCompleteAnsweredInInitialState();

        ended.Should().BeTrue("premise: an answered call still in its initial state completes");
        ShouldBeStoppedAtTheEnding(session, holdStartedAt, TimeSpan.Zero);
    }

    [Fact]
    public void HoldTime_ShouldStopAtTheEnding_WhenAnUntrackedCallOnHoldIsEnded()
    {
        var session = Connected();
        var holdStartedAt = StartHoldAgo(session, HeldFor);
        session.State = CallSessionState.OnHold;

        var ended = session.TryEndUntracked();

        ended.Should().BeTrue("premise: an untracked call on hold is ended");
        session.State.Should().Be(CallSessionState.Completed);
        ShouldBeStoppedAtTheEnding(session, holdStartedAt, TimeSpan.Zero);
    }

    [Fact]
    public void HoldTime_ShouldCountTheHoldOnce_WhenItsEndArrivedBeforeTheEnding()
    {
        var session = Connected();
        StartHoldAgo(session, HeldFor);
        session.State = CallSessionState.OnHold;
        session.EndHold();
        session.TryTransition(CallSessionState.Connected);
        var counted = session.HoldTime;

        session.TryTransition(CallSessionState.Completed);
        WaitPast(session.CompletedAt!.Value);

        using var scope = new AssertionScope();
        session.HoldTime.Should().Be(counted, "the hold ended before the call did, and the ending adds nothing to it");
        session._holdStartedAt.Should().BeNull();
        session.TalkTime.Should().Be(session.CompletedAt!.Value - session.ConnectedAt!.Value - counted);
    }

    [Fact]
    public void HoldTime_ShouldNotGrow_WhenAnEndOfHoldArrivesAfterTheEnding()
    {
        var session = Connected();
        var holdStartedAt = StartHoldAgo(session, HeldFor);
        session.State = CallSessionState.OnHold;
        session.TryTransition(CallSessionState.Completed);
        var atTheEnding = session.HoldTime;
        WaitPast(session.CompletedAt!.Value);

        session.EndHold();

        using var scope = new AssertionScope();
        session.HoldTime.Should().Be(atTheEnding, "the ending already stopped the hold, so a late end of it counts nothing");
        session.HoldTime.Should().Be(session.CompletedAt!.Value - holdStartedAt);
    }

    [Fact]
    public void HoldTime_ShouldStayFixed_WhenACompletedCallIsRestoredFromARecordWithItsHoldClockRunning()
    {
        // A record written before the ending stopped the clock: completed, and its hold start still set.
        var completedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5);
        var holdStartedAt = completedAt - HeldFor;
        var snapshot = new CallSessionSnapshot
        {
            SessionId = "s-1", LinkedId = "l-1", ServerId = "srv-1", State = CallSessionState.Completed,
            CreatedAt = holdStartedAt - TimeSpan.FromMinutes(1),
            ConnectedAt = holdStartedAt - TimeSpan.FromSeconds(30),
            CompletedAt = completedAt,
            HoldStartedAt = holdStartedAt,
            AccumulatedHoldTime = TimeSpan.FromSeconds(3),
        };

        var restored = snapshot.ToSession();
        var first = restored.HoldTime;
        WaitPast(DateTimeOffset.UtcNow);
        var later = restored.HoldTime;
        restored.EndHold();

        using var scope = new AssertionScope();
        first.Should().Be(HeldFor + TimeSpan.FromSeconds(3), "a completed call's hold ends where the call ended");
        later.Should().Be(first);
        restored.HoldTime.Should().Be(first, "an end of hold reported after the ending counts nothing past it");
        restored.TalkTime.Should().Be(TimeSpan.FromSeconds(30) + HeldFor - first);
    }

    [Fact]
    public void HoldTime_ShouldBeTheAccumulatedTime_WhenARestoredRecordsHoldStartedAfterItsEnding()
    {
        // A record whose hold start is later than its ending: a node whose clock ran ahead wrote the hold's start.
        var completedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5);
        var accumulated = TimeSpan.FromSeconds(3);
        var snapshot = new CallSessionSnapshot
        {
            SessionId = "s-1", LinkedId = "l-1", ServerId = "srv-1", State = CallSessionState.Completed,
            CreatedAt = completedAt - TimeSpan.FromMinutes(2),
            ConnectedAt = completedAt - TimeSpan.FromMinutes(1),
            CompletedAt = completedAt,
            HoldStartedAt = completedAt + HeldFor,
            AccumulatedHoldTime = accumulated,
        };

        var restored = snapshot.ToSession();
        var read = restored.HoldTime;
        restored.EndHold();

        using var scope = new AssertionScope();
        read.Should().Be(accumulated, "a hold that starts after the ending runs for no time");
        restored.HoldTime.Should().Be(accumulated, "ending that hold at the ending adds nothing, and takes nothing away");
        restored.TalkTime.Should().Be(TimeSpan.FromMinutes(1) - accumulated);
    }

    [Fact]
    public void HoldTime_ShouldBeTheAccumulatedTime_WhenTheEndingIsSetBeforeTheRunningHoldStarted()
    {
        var session = Connected();
        var holdStartedAt = StartHoldAgo(session, HeldFor);
        session.State = CallSessionState.OnHold;
        session.CompletedAt = holdStartedAt - TimeSpan.FromSeconds(1);

        var ended = session.TryTransition(CallSessionState.Completed);

        using var scope = new AssertionScope();
        ended.Should().BeTrue("premise: a call on hold may complete");
        session.CompletedAt.Should().Be(holdStartedAt - TimeSpan.FromSeconds(1), "premise: the ending set first is kept");
        session.HoldTime.Should().Be(TimeSpan.Zero, "a hold that starts after the ending runs for no time");
        session._holdStartedAt.Should().BeNull("the ending stopped the hold clock");
    }

    [Fact]
    public void Snapshot_ShouldCarryNoRunningHold_WhenTheCallEndedOnHold()
    {
        var session = Connected();
        var holdStartedAt = StartHoldAgo(session, HeldFor);
        session.State = CallSessionState.OnHold;
        session.TryTransition(CallSessionState.Completed);

        var snapshot = CallSessionSnapshot.FromSession(session);
        var restored = snapshot.ToSession();
        WaitPast(DateTimeOffset.UtcNow);

        using var scope = new AssertionScope();
        snapshot.HoldStartedAt.Should().BeNull("the ending stopped the hold clock");
        snapshot.AccumulatedHoldTime.Should().Be(session.CompletedAt!.Value - holdStartedAt);
        restored.HoldTime.Should().Be(session.HoldTime);
    }

    [Fact]
    public void HoldTime_ShouldRunFromTheFirstHold_WhenASecondChannelIsHeldWhileTheFirstHoldRuns()
    {
        var session = Connected();
        var firstHoldStart = StartHoldAgo(session, HeldFor);

        session.StartHold("held-2");

        using var scope = new AssertionScope();
        session._holdStartedAt.Should().Be(firstHoldStart, "the second hold joins the running one, which it does not restart");
        session.HoldTime.Should().BeGreaterThanOrEqualTo(HeldFor);
    }

    [Fact]
    public void EndHoldOf_ShouldStopTheClockOnlyAtTheLastHeldChannel_WhenTwoChannelsAreHeld()
    {
        var session = Connected();
        var firstHoldStart = StartHoldAgo(session, HeldFor);
        session.StartHold("held-2");

        var firstStopped = session.EndHoldOf("held-1");
        var runningAfterFirst = session._holdStartedAt;
        var lastStopped = session.EndHoldOf("held-2");
        var stoppedAt = DateTimeOffset.UtcNow;

        using var scope = new AssertionScope();
        firstStopped.Should().BeFalse("the other channel is still held");
        runningAfterFirst.Should().Be(firstHoldStart);
        lastStopped.Should().BeTrue("no channel of the call is held any more");
        session._holdStartedAt.Should().BeNull();
        session.HoldTime.Should().BeGreaterThanOrEqualTo(HeldFor).And.BeLessThanOrEqualTo(stoppedAt - firstHoldStart);
    }

    [Fact]
    public void EndHoldOf_ShouldEndNothing_WhenTheChannelIsNotHeld()
    {
        var session = Connected();
        var firstHoldStart = StartHoldAgo(session, HeldFor);

        var stopped = session.EndHoldOf("not-held");

        using var scope = new AssertionScope();
        stopped.Should().BeFalse();
        session._holdStartedAt.Should().Be(firstHoldStart, "the end of a hold that is not running ends nothing");
    }

    [Fact]
    public void EndHoldOf_ShouldEndTheHold_WhenTheHeldChannelsOfARestoredRecordAreNotKnown()
    {
        var holdStartedAt = DateTimeOffset.UtcNow - HeldFor;
        var restored = new CallSessionSnapshot
        {
            SessionId = "s-1", LinkedId = "l-1", ServerId = "srv-1", State = CallSessionState.OnHold,
            CreatedAt = holdStartedAt - TimeSpan.FromMinutes(1), ConnectedAt = holdStartedAt - TimeSpan.FromSeconds(30),
            HoldStartedAt = holdStartedAt,
        }.ToSession();

        var stopped = restored.EndHoldOf("any-channel");

        using var scope = new AssertionScope();
        stopped.Should().BeTrue("a record of the previous release names no held channel, so any end of hold ends it, as before");
        restored._holdStartedAt.Should().BeNull();
    }

    private static CallSession NewSession() => new("s-1", "l-1", "srv-1", CallDirection.Inbound);

    private static CallSession Connected()
    {
        var session = NewSession();
        session.TryTransition(CallSessionState.Dialing);
        session.TryTransition(CallSessionState.Connected);
        session.ConnectedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30);
        return session;
    }

    private static DateTimeOffset StartHoldAgo(CallSession session, TimeSpan ago)
    {
        session.StartHold("held-1");
        var startedAt = DateTimeOffset.UtcNow - ago;
        session._holdStartedAt = startedAt;
        return startedAt;
    }

    private static void ShouldBeStoppedAtTheEnding(CallSession session, DateTimeOffset holdStartedAt, TimeSpan before)
    {
        var completedAt = session.CompletedAt;
        completedAt.Should().NotBeNull("premise: the call has ended");
        var atTheEnding = session.HoldTime;
        var talkAtTheEnding = session.TalkTime;
        WaitPast(completedAt!.Value);

        using var scope = new AssertionScope();
        atTheEnding.Should().Be(before + (completedAt.Value - holdStartedAt), "the hold ends where the call ended");
        session.HoldTime.Should().Be(atTheEnding, "an ended call's hold time no longer grows");
        session.TalkTime.Should().Be(talkAtTheEnding, "an ended call's talk time no longer shrinks");
        CallSessionSnapshot.FromSession(session).HoldStartedAt.Should().BeNull(
            "the record a store keeps of the ended call carries no running hold");
        if (session.TalkTime is { } talk)
            talk.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero, "the hold started after the call connected");
    }

    /// <summary>Spins until the wall clock reads later than <paramref name="instant"/>.</summary>
    private static void WaitPast(DateTimeOffset instant)
    {
        var spin = new SpinWait();
        while (DateTimeOffset.UtcNow <= instant)
            spin.SpinOnce();
    }
}
