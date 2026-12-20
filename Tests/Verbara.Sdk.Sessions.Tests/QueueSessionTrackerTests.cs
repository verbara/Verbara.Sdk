using System.Reactive.Subjects;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Manager;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Verbara.Sdk.Sessions.Tests;

public sealed class QueueSessionTrackerTests : IDisposable
{
    /// <summary>
    /// The instant every event's explicit timestamp is laid out from. Its value is arbitrary: the
    /// tracker measures a visit's wait between the timestamps its events carry, and no test reads the
    /// wall clock to do it.
    /// </summary>
    private static readonly DateTimeOffset T0 = new(2026, 9, 27, 9, 0, 0, TimeSpan.Zero);

    private readonly Subject<SessionDomainEvent> _events = new();
    private readonly QueueSessionTracker _sut;
    private readonly SessionOptions _options;

    public QueueSessionTrackerTests()
    {
        var manager = Substitute.For<ICallSessionManager>();
        manager.Events.Returns(_events);

        _options = new SessionOptions
        {
            QueueMetricsWindow = TimeSpan.FromMinutes(30),
            SlaThreshold = TimeSpan.FromSeconds(20)
        };

        _sut = new QueueSessionTracker(manager, Options.Create(_options));
    }

    public void Dispose()
    {
        _sut.Dispose();
        _events.Dispose();
    }

    [Fact]
    public void GetByQueueName_ShouldReturnNull_WhenQueueNotTracked()
    {
        _sut.GetByQueueName("nonexistent").Should().BeNull();
    }

    [Fact]
    public void OnCallQueued_ShouldCreateQueueSession_WhenNewQueue()
    {
        EmitQueued("session-1", "sales", T0);

        var queue = _sut.GetByQueueName("sales");
        queue.Should().NotBeNull();
        queue!.QueueName.Should().Be("sales");
    }

    [Fact]
    public void OnCallQueued_ShouldIncrementCallsOffered()
    {
        EmitQueued("session-1", "sales", T0);
        EmitQueued("session-2", "sales", T0.AddSeconds(1));

        var queue = _sut.GetByQueueName("sales");
        queue!.CallsOffered.Should().Be(2);
    }

    [Fact]
    public void OnCallQueued_ShouldIncrementCallsWaiting()
    {
        EmitQueued("session-1", "sales", T0);
        EmitQueued("session-2", "sales", T0.AddSeconds(1));

        var queue = _sut.GetByQueueName("sales");
        queue!.CallsWaiting.Should().Be(2);
    }

    [Fact]
    public void OnCallConnected_ShouldIncrementCallsAnswered_WhenQueueNamePresent()
    {
        EmitQueued("session-1", "support", T0);
        EmitConnected("session-1", "support", T0.AddSeconds(10), waitSinceCreated: TimeSpan.FromSeconds(10));

        var queue = _sut.GetByQueueName("support");
        queue!.CallsAnswered.Should().Be(1);
    }

    [Fact]
    public void OnCallConnected_ShouldDecrementCallsWaiting()
    {
        EmitQueued("session-1", "support", T0);
        EmitQueued("session-2", "support", T0.AddSeconds(1));
        EmitConnected("session-1", "support", T0.AddSeconds(5), waitSinceCreated: TimeSpan.FromSeconds(5));

        var queue = _sut.GetByQueueName("support");
        queue!.CallsWaiting.Should().Be(1);
    }

    /// <summary>
    /// Two visits of 15 s and 25 s. Each call spent time before it joined the queue, so the wait since
    /// it was created, which the event carries, is deliberately larger than its visit: the queue's
    /// figures are the visits'.
    /// </summary>
    [Fact]
    public void OnCallConnected_ShouldRecordWaitTime()
    {
        EmitQueued("session-1", "support", T0);
        EmitConnected("session-1", "support", T0.AddSeconds(15), waitSinceCreated: TimeSpan.FromSeconds(21));

        EmitQueued("session-2", "support", T0.AddSeconds(30));
        EmitConnected("session-2", "support", T0.AddSeconds(55), waitSinceCreated: TimeSpan.FromSeconds(33));

        var queue = _sut.GetByQueueName("support");
        queue!.TotalWaitTime.Should().Be(TimeSpan.FromSeconds(40), "the visits are 15 s and 25 s");
        queue.MaxWaitTime.Should().Be(TimeSpan.FromSeconds(25));
        queue.MinWaitTime.Should().Be(TimeSpan.FromSeconds(15));
        queue.AvgWaitTime.Should().Be(TimeSpan.FromSeconds(20));
    }

    /// <summary>A visit of 10 s, within the 20 s threshold, for a call created 25 s before it was connected.</summary>
    [Fact]
    public void OnCallConnected_ShouldIncrementCallsWithinSla_WhenWaitTimeBelowThreshold()
    {
        EmitQueued("session-1", "sales", T0);
        EmitConnected("session-1", "sales", T0.AddSeconds(10), waitSinceCreated: TimeSpan.FromSeconds(25));

        var queue = _sut.GetByQueueName("sales");
        queue!.CallsWithinSla.Should().Be(1);
    }

    /// <summary>
    /// A visit of 30 s, over the 20 s threshold. The event's since-created wait is set to 10 s, under
    /// the threshold, so the verdict shows which of the two the tracker judged.
    /// </summary>
    [Fact]
    public void OnCallConnected_ShouldNotIncrementSla_WhenWaitTimeAboveThreshold()
    {
        EmitQueued("session-1", "sales", T0);
        EmitConnected("session-1", "sales", T0.AddSeconds(30), waitSinceCreated: TimeSpan.FromSeconds(10));

        var queue = _sut.GetByQueueName("sales");
        queue!.CallsWithinSla.Should().Be(0);
    }

    /// <summary>A visit of exactly 20 s, the threshold, for a call created 30 s before it was connected.</summary>
    [Fact]
    public void OnCallConnected_ShouldIncrementSla_WhenWaitTimeEqualsThreshold()
    {
        EmitQueued("session-1", "sales", T0);
        EmitConnected("session-1", "sales", T0.AddSeconds(20), waitSinceCreated: TimeSpan.FromSeconds(30));

        var queue = _sut.GetByQueueName("sales");
        queue!.CallsWithinSla.Should().Be(1);
    }

    [Fact]
    public void OnCallEnded_ShouldIncrementCallsAbandoned_WhenTheVisitWasStillOpen()
    {
        EmitQueued("session-1", "sales", T0);
        EmitEnded("session-1");

        var queue = _sut.GetByQueueName("sales");
        queue!.CallsAbandoned.Should().Be(1);
    }

    [Fact]
    public void OnCallEnded_ShouldDecrementCallsWaiting_WhenTheVisitWasStillOpen()
    {
        EmitQueued("session-1", "sales", T0);
        EmitQueued("session-2", "sales", T0.AddSeconds(1));
        EmitEnded("session-1"); // abandoned

        var queue = _sut.GetByQueueName("sales");
        queue!.CallsWaiting.Should().Be(1);
    }

    [Fact]
    public void OnCallEnded_ShouldNotIncrementAbandoned_WhenCallWasAnswered()
    {
        EmitQueued("session-1", "sales", T0);
        EmitConnected("session-1", "sales", T0.AddSeconds(5), waitSinceCreated: TimeSpan.FromSeconds(5));
        EmitEnded("session-1"); // normal end after answer

        var queue = _sut.GetByQueueName("sales");
        queue!.CallsAbandoned.Should().Be(0);
    }

    [Fact]
    public void OnCallConnected_ShouldIgnore_WhenQueueNameIsNull()
    {
        // Direct call without queue — should not create any queue session
        _events.OnNext(new CallConnectedEvent("session-1", "server-1",
            DateTimeOffset.UtcNow, "agent-1", null, TimeSpan.FromSeconds(5)));

        _sut.ActiveQueues.Should().BeEmpty();
    }

    /// <summary>
    /// A call that spent 5.5 s since it was created, 2 s of them in the queue: the queue records the
    /// 2 s visit, not the IVR before it.
    /// </summary>
    [Fact]
    public void OnCallConnected_ShouldRecordTheVisitsWait_WhenAnIvrRanBeforeTheQueue()
    {
        EmitQueued("session-1", "support", T0);
        EmitConnected("session-1", "support", T0.AddSeconds(2), waitSinceCreated: TimeSpan.FromSeconds(5.5));

        var queue = _sut.GetByQueueName("support")!;
        queue.TotalWaitTime.Should().Be(TimeSpan.FromSeconds(2), "the only visit is 2 s long");
        queue.MaxWaitTime.Should().Be(TimeSpan.FromSeconds(2), "the only visit is 2 s long");
        queue.MinWaitTime.Should().Be(TimeSpan.FromSeconds(2), "the only visit is 2 s long");
    }

    /// <summary>
    /// A call waits 6 s in a first queue, is timed out of it and joins a second queue, which connects
    /// it 2 s later: the second queue's wait runs from its own join, not from the first queue's.
    /// </summary>
    [Fact]
    public void OnCallConnected_ShouldRecordTheWaitFromTheSecondQueuesJoin_WhenTheCallOverflowedIntoIt()
    {
        EmitQueued("session-1", "first", T0);
        EmitQueued("session-1", "second", T0.AddSeconds(6));
        EmitConnected("session-1", "second", T0.AddSeconds(8), waitSinceCreated: TimeSpan.FromSeconds(8));

        var second = _sut.GetByQueueName("second")!;
        second.TotalWaitTime.Should().Be(TimeSpan.FromSeconds(2), "the second queue connected the call 2 s after it joined");
        second.MaxWaitTime.Should().Be(TimeSpan.FromSeconds(2), "the second queue connected the call 2 s after it joined");
        second.MinWaitTime.Should().Be(TimeSpan.FromSeconds(2), "the second queue connected the call 2 s after it joined");
    }

    /// <summary>
    /// The tracker never saw the call join (it was built after the join, or the session was
    /// reconstructed), so it has no visit to measure: the answer takes the event's own wait since the call
    /// was created, and still counts, rather than being dropped from the queue's figures.
    /// </summary>
    [Fact]
    public void OnCallConnected_ShouldRecordTheEventsWait_WhenTheQueueJoinWasNotObserved()
    {
        EmitConnected("session-1", "support", T0.AddSeconds(30), waitSinceCreated: TimeSpan.FromSeconds(7));

        var queue = _sut.GetByQueueName("support")!;
        queue.CallsAnswered.Should().Be(1, "the queue connected the call");
        queue.TotalWaitTime.Should().Be(TimeSpan.FromSeconds(7), "with no join observed, the event's wait since the call was created stands in");
        queue.CallsWithinSla.Should().Be(1, "7 s is within the 20 s threshold");
    }

    /// <summary>
    /// Neither the tracker nor the manager knew when the visit began, so the event's wait is zero, which means unknown,
    /// not "answered at once": the answer takes the wait since the call was created instead, as the queue wait-time
    /// histogram does, and is not counted within the SLA on a wait nobody measured.
    /// </summary>
    [Fact]
    public void OnCallConnected_ShouldRecordTheWaitSinceTheCallWasCreated_WhenTheEventCarriesTheZeroOfAnUnknownVisitStart()
    {
        using var events = new Subject<SessionDomainEvent>();
        var manager = Substitute.For<ICallSessionManager>();
        manager.Events.Returns(events);
        manager.GetById("session-1").Returns(new CallSession("session-1", "linked-1", "server-1", CallDirection.Inbound)
        {
            CreatedAt = T0,
        });
        using var tracker = new QueueSessionTracker(manager, Options.Create(_options));

        events.OnNext(new CallConnectedEvent("session-1", "server-1", T0.AddSeconds(30), null, "support", TimeSpan.Zero));

        var queue = tracker.GetByQueueName("support")!;
        using var scope = new AssertionScope();
        queue.CallsAnswered.Should().Be(1, "the queue connected the call");
        queue.TotalWaitTime.Should().Be(TimeSpan.FromSeconds(30), "the call waited at most the 30 s since it was created");
        queue.MinWaitTime.Should().Be(TimeSpan.FromSeconds(30), "an unknown wait is not a wait of zero");
        queue.CallsWithinSla.Should().Be(0, "30 s is above the 20 s threshold, and an unknown wait is never counted within it");
    }

    /// <summary>
    /// The tracker did not see the visit open, but the manager knew when it began, so the event carries the visit's
    /// real wait. Only a zero means "unknown": a known wait stands as the event reports it, even while the manager
    /// still holds the call and could give the longer wait since it was created.
    /// </summary>
    [Fact]
    public void OnCallConnected_ShouldRecordTheEventsWait_WhenTheTrackerMissedTheVisitAndTheEventCarriesAKnownWait()
    {
        using var events = new Subject<SessionDomainEvent>();
        var manager = Substitute.For<ICallSessionManager>();
        manager.Events.Returns(events);
        manager.GetById("session-1").Returns(new CallSession("session-1", "linked-1", "server-1", CallDirection.Inbound)
        {
            CreatedAt = T0,
        });
        using var tracker = new QueueSessionTracker(manager, Options.Create(_options));

        events.OnNext(new CallConnectedEvent("session-1", "server-1", T0.AddSeconds(30), null, "support",
            TimeSpan.FromSeconds(7)));

        var queue = tracker.GetByQueueName("support")!;
        using var scope = new AssertionScope();
        queue.CallsAnswered.Should().Be(1, "the queue connected the call");
        queue.TotalWaitTime.Should().Be(TimeSpan.FromSeconds(7), "the event's known visit wait stands, not the 30 s since creation");
        queue.MinWaitTime.Should().Be(TimeSpan.FromSeconds(7), "the visit waited 7 s");
        queue.CallsWithinSla.Should().Be(1, "7 s is within the 20 s threshold");
    }

    /// <summary>
    /// The first queue's metrics window has expired when the caller joins a second queue while its visit in the first
    /// is still open (no leave was observed). That visit closes as abandoned in a new window, which does not carry the
    /// expired window's offer.
    /// </summary>
    [Fact]
    public void OnCallQueued_ShouldCloseTheStillOpenVisitInANewWindow_WhenTheFirstQueuesWindowHadExpired()
    {
        EmitQueued("session-1", "first", T0);
        var first = _sut.GetByQueueName("first")!;
        first.WindowStart = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(31);

        EmitQueued("session-1", "second", T0.AddSeconds(6));

        first.CallsOffered.Should().Be(0, "the offer belonged to the window that expired");
        first.CallsAbandoned.Should().Be(1, "the visit closed without a connection, in the new window");
        first.CallsWaiting.Should().Be(0, "the caller left the first queue");
    }

    [Fact]
    public void ActiveQueues_ShouldReturnAllTrackedQueues()
    {
        EmitQueued("session-1", "sales", T0);
        EmitQueued("session-2", "support", T0.AddSeconds(1));
        EmitQueued("session-3", "billing", T0.AddSeconds(2));

        _sut.ActiveQueues.Should().HaveCount(3);
        _sut.ActiveQueues.Select(q => q.QueueName)
            .Should().BeEquivalentTo("sales", "support", "billing");
    }

    [Fact]
    public void WindowExpiry_ShouldResetCounters_WhenWindowExceeded()
    {
        EmitQueued("session-1", "sales", T0);
        EmitConnected("session-1", "sales", T0.AddSeconds(10), waitSinceCreated: TimeSpan.FromSeconds(10));

        var queue = _sut.GetByQueueName("sales")!;
        queue.CallsOffered.Should().Be(1);
        queue.CallsAnswered.Should().Be(1);

        // Force window expiry by backdating WindowStart
        queue.WindowStart = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(31);

        // Next event should trigger reset
        EmitQueued("session-2", "sales", T0.AddSeconds(20));

        queue.CallsOffered.Should().Be(1, "counters reset then incremented by the new event");
        queue.CallsAnswered.Should().Be(0, "answered counter was reset");
        queue.CallsWaiting.Should().Be(1, "one caller currently waiting after reset");
    }

    // --- Helpers ---

    /// <summary>The call joins <paramref name="queueName"/> at <paramref name="at"/>, the event's timestamp.</summary>
    private void EmitQueued(string sessionId, string queueName, DateTimeOffset at)
    {
        _events.OnNext(new CallQueuedEvent(sessionId, "server-1", at, queueName, null));
    }

    /// <summary>
    /// <paramref name="queueName"/> connects the call at <paramref name="at"/>, the event's timestamp.
    /// <paramref name="waitSinceCreated"/> is the event's own <see cref="CallConnectedEvent.WaitTime"/>:
    /// the wait since the call was created, which is not the queue visit's.
    /// </summary>
    private void EmitConnected(string sessionId, string? queueName, DateTimeOffset at, TimeSpan waitSinceCreated)
    {
        _events.OnNext(new CallConnectedEvent(sessionId, "server-1", at, "agent-1", queueName, waitSinceCreated));
    }

    private void EmitEnded(string sessionId)
    {
        _events.OnNext(new CallEndedEvent(sessionId, "server-1",
            DateTimeOffset.UtcNow, HangupCause.NormalClearing, TimeSpan.FromSeconds(30), null));
    }
}

/// <summary>
/// The tracker over a manager that also tells it of Asterisk's reports on a visit (<see cref="IQueueVisitSource"/>):
/// the leave, the abandon report and a timeout. A visit is open (waiting), left (not waiting) or gone (connected or
/// closed), each counter moves at most once per visit, and every signal applies only to the visit its start names.
/// </summary>
public sealed class QueueSessionTrackerVisitSourceTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 2, 9, 0, 0, TimeSpan.Zero);
    private const string Queue = "sales";
    private const string Session = "session-1";

    private readonly VisitSourceManager _manager = new();
    private readonly QueueSessionTracker _sut;

    public QueueSessionTrackerVisitSourceTests()
    {
        _sut = new QueueSessionTracker(_manager, Options.Create(new SessionOptions
        {
            QueueMetricsWindow = TimeSpan.FromMinutes(30),
            SlaThreshold = TimeSpan.FromSeconds(20),
        }));
    }

    public void Dispose()
    {
        _sut.Dispose();
        _manager.Dispose();
    }

    [Fact]
    public void AbandonReport_ShouldCountTheVisitAbandonedOnce_AndTheLeaveShouldEndItsWait()
    {
        Queued(T0);

        _manager.AbandonReported(Signal(T0));
        var atTheReport = Tally();
        _manager.AbandonReported(Signal(T0));
        _manager.Left(Signal(T0, abandonReported: true));
        var atTheLeave = Tally();
        Ended();

        using var scope = new AssertionScope();
        atTheReport.Should().Be((1, 0, 1, 0, 1),
            "app_queue counts the abandon at its report, which comes just before the leave");
        atTheLeave.Should().Be((1, 0, 1, 0, 0), "the leave ends the wait; a second report counts nothing");
        Tally().Should().Be((1, 0, 1, 0, 0), "the hang-up after a left visit counts nothing");
    }

    [Fact]
    public void Leave_ShouldCountNothingButTheEndOfTheWait_WhenNoAbandonWasReportedAndNoEventWasLost()
    {
        Queued(T0);

        _manager.Left(Signal(T0));
        var atTheLeave = Tally();
        Ended();

        using var scope = new AssertionScope();
        atTheLeave.Should().Be((1, 0, 0, 0, 0), "a key exit: neither answered nor abandoned");
        Tally().Should().Be((1, 0, 0, 0, 0), "the hang-up does not make it an abandon");
    }

    [Fact]
    public void Leave_ShouldCountTheVisitAbandonedAtTheEnd_WhenNoAbandonWasReportedButEventsMayHaveBeenLost()
    {
        Queued(T0);

        _manager.Left(Signal(T0, eventsMayHaveBeenLost: true));
        var atTheLeave = Tally();
        Ended();

        using var scope = new AssertionScope();
        atTheLeave.Should().Be((1, 0, 0, 0, 0), "the leave ends the wait; the queue may still connect the caller");
        Tally().Should().Be((1, 0, 1, 0, 0),
            "with events lost since the visit opened, the missing abandon report is no evidence of a key exit");
    }

    [Fact]
    public void Connect_ShouldCountAnsweredAndNoAbandon_WhenItFollowsALeaveAfterWhichEventsMayHaveBeenLost()
    {
        Queued(T0);

        _manager.Left(Signal(T0, eventsMayHaveBeenLost: true));
        _manager.Events.OnNext(new CallConnectedEvent(Session, "server-1", T0.AddSeconds(9), "agent-1", Queue, TimeSpan.FromSeconds(9)));
        Ended();

        Tally().Should().Be((1, 1, 0, 0, 0), "the connection after the leave shows that no abandon report was lost");
    }

    [Fact]
    public void MissedLeave_ShouldCountTheVisitAbandonedAtOnce_WhenACompletedSnapshotNoLongerListsTheCaller()
    {
        Queued(T0);

        _manager.Left(new QueueVisitSignal(Session, Queue, T0, EventsMayHaveBeenLost: true, LeaveMissed: true));

        Tally().Should().Be((1, 0, 1, 0, 0), "a leave that was never received is past any connection");
    }

    [Fact]
    public void Timeout_ShouldCountTimedOutOnceAndNoSecondAbandon_WhenTheAbandonWasReportedFirst()
    {
        Queued(T0);

        _manager.AbandonReported(Signal(T0));
        _manager.Left(Signal(T0, abandonReported: true));
        _manager.TimedOut(Signal(T0));
        _manager.TimedOut(Signal(T0));
        Ended();

        Tally().Should().Be((1, 0, 1, 1, 0), "a timeout is one abandon, counted at the report, and one timeout");
    }

    [Fact]
    public void Timeout_ShouldCloseTheVisitAbandonedAndTimedOut_WhenItsLeaveWasNeverReceived()
    {
        Queued(T0);

        _manager.TimedOut(Signal(T0));

        Tally().Should().Be((1, 0, 1, 1, 0), "the timeout ends a visit whose leave and abandon report were lost");
    }

    [Fact]
    public void Signals_ShouldCountNothing_WhenTheyNameAnotherVisitOfTheSameCall()
    {
        Queued(T0);

        _manager.AbandonReported(Signal(T0.AddSeconds(-30)));
        _manager.Left(Signal(T0.AddSeconds(-30), abandonReported: true, eventsMayHaveBeenLost: true));
        _manager.TimedOut(Signal(T0.AddSeconds(-30)));

        Tally().Should().Be((1, 0, 0, 0, 1), "every signal was for an earlier visit, not the one waiting");
    }

    [Fact]
    public void ConnectAfterTheLeave_ShouldCountAnsweredWithTheVisitsOwnWait_AndNotEndTheWaitTwice()
    {
        Queued(T0);

        _manager.Left(Signal(T0));
        _manager.Events.OnNext(new CallConnectedEvent(Session, "server-1", T0.AddSeconds(7), "agent-1", Queue,
            WaitTime: TimeSpan.FromSeconds(40)));

        using var scope = new AssertionScope();
        Tally().Should().Be((1, 1, 0, 0, 0), "every answered visit is a join, a leave and a connect: one visit, answered");
        _sut.GetByQueueName(Queue)!.TotalWaitTime.Should().Be(TimeSpan.FromSeconds(7),
            "the wait runs from the visit's start to the connect, not from the call's creation");
    }

    [Fact]
    public void JoinOfAnotherQueue_ShouldCountNoAbandonInTheFirst_WhenItsVisitWasLeftWithNoAbandonReported()
    {
        Queued(T0);

        _manager.Left(Signal(T0));
        _manager.Events.OnNext(new CallQueuedEvent(Session, "server-1", T0.AddSeconds(5), "support", null));

        Tally().Should().Be((1, 0, 0, 0, 0), "\"press 1 for another department\" is no abandon of the first queue");
    }

    [Fact]
    public void CallEnded_ShouldRemoveTheVisit_WhateverItsState()
    {
        Queued(T0);
        _manager.Left(Signal(T0));

        Ended();

        VisitCount().Should().Be(0, "a call that ended keeps no visit in the tracker");
    }

    // --- A call released with its server: not an ending, counted neither answered nor abandoned ---

    [Fact]
    public void Release_ShouldDropThePendingAbandon_WhenTheCallIsReleasedAfterALeaveAfterWhichEventsMayHaveBeenLost()
    {
        Queued(T0);
        _manager.Left(Signal(T0, eventsMayHaveBeenLost: true));
        var atTheLeave = Tally();

        Released();
        var visitsAfterTheRelease = VisitCount();
        Ended();

        using var scope = new AssertionScope();
        atTheLeave.Should().Be((1, 0, 0, 0, 0), "premise: the leave ended the wait and left the abandon pending");
        visitsAfterTheRelease.Should().Be(0, "the release takes the visit out of the tracker");
        Tally().Should().Be((1, 0, 0, 0, 0),
            "the SDK observed neither an answer nor an abandon for a released call, so the pending abandon is dropped "
            + "and a later ending under the same session id finds nothing to close");
    }

    [Fact]
    public void Release_ShouldLeaveTheCounts_WhenTheReleasedCallsVisitWasAnswered()
    {
        Queued(T0);
        _manager.Left(Signal(T0));
        _manager.Events.OnNext(new CallConnectedEvent(Session, "server-1", T0.AddSeconds(9), "agent-1", Queue, TimeSpan.FromSeconds(9)));
        var atTheConnect = Tally();

        Released();

        using var scope = new AssertionScope();
        atTheConnect.Should().Be((1, 1, 0, 0, 0), "premise: the visit was answered");
        Tally().Should().Be((1, 1, 0, 0, 0), "a release after the answer neither undoes it nor counts anything");
        VisitCount().Should().Be(0, "the release takes the answered visit's entry out too");
    }

    [Fact]
    public void Release_ShouldCountNothing_WhenAVisitSignalForTheReleasedVisitArrivesAfterIt()
    {
        Queued(T0);

        Released();
        var atTheRelease = Tally();
        _manager.AbandonReported(Signal(T0));
        _manager.TimedOut(Signal(T0));
        _manager.Left(Signal(T0, abandonReported: true));

        using var scope = new AssertionScope();
        atTheRelease.Should().Be((1, 0, 0, 0, 0), "the released caller no longer waits, and nothing else is counted");
        Tally().Should().Be((1, 0, 0, 0, 0), "a late signal names no visit the tracker still holds");
    }

    [Fact]
    public void KeyExit_ShouldCountOneLeftByKey_AndNeitherAnsweredNorAbandoned()
    {
        Queued(T0);

        _manager.Left(Signal(T0, leftByKey: true));
        var atTheLeave = (Tally(), LeftByKey());
        Ended();

        using var scope = new AssertionScope();
        atTheLeave.Should().Be(((1, 0, 0, 0, 0), 1), "the leave the session judged a key exit is counted at the leave");
        (Tally(), LeftByKey()).Should().Be(((1, 0, 0, 0, 0), 1), "the hang-up in the dialplan after it adds nothing");
    }

    [Fact]
    public void KeyExit_ShouldCountOnce_WhenTheSameVisitsLeaveIsDeliveredTwice()
    {
        Queued(T0);

        _manager.Left(Signal(T0, leftByKey: true));
        _manager.Left(Signal(T0, leftByKey: true));

        LeftByKey().Should().Be(1, "a repeated leave of one visit counts once");
    }

    [Fact]
    public void Leave_ShouldCountNoKeyExit_WhenItIsNotJudgedOne()
    {
        Queued(T0);

        _manager.Left(Signal(T0));
        _manager.Events.OnNext(new CallConnectedEvent(Session, "server-1", T0.AddSeconds(5), "agent-1", Queue, TimeSpan.FromSeconds(5)));

        using var scope = new AssertionScope();
        LeftByKey().Should().Be(0, "a leave with its join's location is how every answered visit leaves");
        Tally().Should().Be((1, 1, 0, 0, 0));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void KeyExit_ShouldNotBeCounted_WhenTheLeaveCarriesAnAbandonAPossibleLossOrAMissedLeave(
        bool abandonReported, bool eventsMayHaveBeenLost, bool leaveMissed)
    {
        Queued(T0);

        _manager.Left(new QueueVisitSignal(Session, Queue, T0, abandonReported, eventsMayHaveBeenLost, leaveMissed,
            LeftByKey: true));
        Ended();

        LeftByKey().Should().Be(0, "a key exit is counted only on a leave with no abandon and no possible loss");
    }

    [Fact]
    public void AbandonReport_ShouldCountNothing_WhenItArrivesAfterAKeyExit()
    {
        Queued(T0);

        _manager.Left(Signal(T0, leftByKey: true));
        _manager.AbandonReported(Signal(T0));

        using var scope = new AssertionScope();
        LeftByKey().Should().Be(1);
        Tally().Should().Be((1, 0, 0, 0, 0), "a visit counted left by key is never also abandoned");
    }

    [Fact]
    public void Rates_ShouldLeaveKeyExitsOut_WhenTwoOfFourVisitsLeftByKey()
    {
        Queued(T0, "s1");
        _manager.Events.OnNext(new CallConnectedEvent("s1", "server-1", T0.AddSeconds(5), "agent-1", Queue, TimeSpan.FromSeconds(5)));
        Queued(T0, "s2");
        _manager.AbandonReported(Signal(T0, session: "s2"));
        _manager.Left(Signal(T0, session: "s2", abandonReported: true));
        Queued(T0, "s3");
        _manager.Left(Signal(T0, session: "s3", leftByKey: true));
        Queued(T0, "s4");
        _manager.Left(Signal(T0, session: "s4", leftByKey: true));

        var q = _sut.GetByQueueName(Queue)!;
        using var scope = new AssertionScope();
        q.CallsLeftByKey.Should().Be(2);
        q.AbandonRate.Should().Be(25.0, "key exits are offered and not abandoned");
        q.ServiceLevel.Should().Be(25.0, "one of four offered visits was answered within the threshold");
    }

    [Fact]
    public void Counts_ShouldBalance_OverASettledWindow()
    {
        Queued(T0, "s1");
        _manager.Events.OnNext(new CallConnectedEvent("s1", "server-1", T0.AddSeconds(5), "agent-1", Queue, TimeSpan.FromSeconds(5)));
        Queued(T0, "s2");
        _manager.Events.OnNext(new CallConnectedEvent("s2", "server-1", T0.AddSeconds(6), "agent-1", Queue, TimeSpan.FromSeconds(6)));
        Queued(T0, "s3");
        _manager.AbandonReported(Signal(T0, session: "s3"));
        _manager.Left(Signal(T0, session: "s3", abandonReported: true));
        Queued(T0, "s4");
        _manager.Left(Signal(T0, session: "s4", leftByKey: true));
        Queued(T0, "s5");

        var q = _sut.GetByQueueName(Queue)!;
        using var scope = new AssertionScope();
        (q.CallsOffered, q.CallsAnswered, q.CallsAbandoned, q.CallsLeftByKey, q.CallsWaiting).Should().Be((5, 2, 1, 1, 1));
        q.CallsOffered.Should().Be(q.CallsAnswered + q.CallsAbandoned + q.CallsLeftByKey + q.CallsWaiting);
    }

    [Fact]
    public void KeyExit_ShouldCountInTheNewWindow_WhenTheVisitStraddlesAWindowReset()
    {
        Queued(T0);
        var q = _sut.GetByQueueName(Queue)!;
        q.WindowStart = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(31);

        _manager.Left(Signal(T0, leftByKey: true));

        using var scope = new AssertionScope();
        (q.CallsOffered, q.CallsLeftByKey, q.CallsWaiting).Should().Be((0, 1, 0),
            "the new window counts the key exit and no offer; the waiting count is live state, not reset");
    }

    [Fact]
    public void Dispose_ShouldUnsubscribeFromTheVisitSignals()
    {
        _manager.Subscribers.Should().Be(3, "premise: the tracker listens to the three visit signals");

        _sut.Dispose();

        _manager.Subscribers.Should().Be(0);
    }

    // --- Helpers ---

    private void Queued(DateTimeOffset at, string session = Session) =>
        _manager.Events.OnNext(new CallQueuedEvent(session, "server-1", at, Queue, null));

    private void Ended() => _manager.Events.OnNext(new CallEndedEvent(Session, "server-1", T0.AddMinutes(1),
        HangupCause.NormalClearing, TimeSpan.FromMinutes(1), null));

    private void Released() => _manager.Events.OnNext(new CallReleasedEvent(Session, "server-1", T0.AddMinutes(1), Session, null));

    private static QueueVisitSignal Signal(DateTimeOffset visit, bool abandonReported = false, bool eventsMayHaveBeenLost = false,
        bool leftByKey = false, string session = Session) =>
        new(session, Queue, visit, abandonReported, eventsMayHaveBeenLost, LeftByKey: leftByKey);

    private int LeftByKey() => _sut.GetByQueueName(Queue)?.CallsLeftByKey ?? 0;

    private (int Offered, int Answered, int Abandoned, int TimedOut, int Waiting) Tally() =>
        _sut.GetByQueueName(Queue) is { } q
            ? (q.CallsOffered, q.CallsAnswered, q.CallsAbandoned, q.CallsTimedOut, q.CallsWaiting)
            : (0, 0, 0, 0, 0);

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Test code: reads the tracker's own private table by reflection.")]
    private int VisitCount()
    {
        var field = _sut.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(f => f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(Dictionary<,>));
        return (int)field.FieldType.GetProperty("Count")!.GetValue(field.GetValue(_sut))!;
    }

    /// <summary>A session manager that is also a visit source, driven by the test.</summary>
    private sealed class VisitSourceManager : ICallSessionManager, IQueueVisitSource, IDisposable
    {
        public Subject<SessionDomainEvent> Events { get; } = new();

        IObservable<SessionDomainEvent> ICallSessionManager.Events => Events;

        public event Action<QueueVisitSignal>? VisitLeft;

        public event Action<QueueVisitSignal>? VisitAbandonReported;

        public event Action<QueueVisitSignal>? VisitTimedOut;

        public int Subscribers =>
            (VisitLeft?.GetInvocationList().Length ?? 0)
            + (VisitAbandonReported?.GetInvocationList().Length ?? 0)
            + (VisitTimedOut?.GetInvocationList().Length ?? 0);

        public void Left(QueueVisitSignal signal) => VisitLeft?.Invoke(signal);

        public void AbandonReported(QueueVisitSignal signal) => VisitAbandonReported?.Invoke(signal);

        public void TimedOut(QueueVisitSignal signal) => VisitTimedOut?.Invoke(signal);

        public IEnumerable<CallSession> ActiveSessions => [];

        public CallSession? GetById(string sessionId) => null;

        public CallSession? GetByLinkedId(string linkedId) => null;

        public CallSession? GetByChannelId(string uniqueId) => null;

        public CallSession? GetByBridgeId(string bridgeId) => null;

        public IEnumerable<CallSession> GetRecentCompleted(int count = 100) => [];

        public void AttachToServer(Verbara.Sdk.Live.Server.VerbaraServer server, string serverId) =>
            throw new NotSupportedException();

        public void DetachFromServer(string serverId) => throw new NotSupportedException();

        public bool RegisterReconstructedSession(CallSession session) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void Dispose() => Events.Dispose();
    }
}
