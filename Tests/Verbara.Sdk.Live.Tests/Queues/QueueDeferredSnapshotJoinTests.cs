using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Live.Queues;
using Verbara.Sdk.Live.Server;

namespace Verbara.Sdk.Live.Tests.Queues;

/// <summary>
/// The join a snapshot entry admitted without announcing it, because the listing's barrier ran out, is announced later
/// with <see cref="QueueManager.NotifySnapshotEntry"/>. By then the caller may be gone: Asterisk reported its leave or its
/// hangup, or the host took its queue out of the table. A <see cref="QueueManager.CallerJoined"/> raised then would open
/// a visit for a caller no later event closes.
/// </summary>
public sealed class QueueDeferredSnapshotJoinTests
{
    private const string Queue = "q-sales";
    private const string Caller = "PJSIP/caller-1";
    private const string UniqueId = "u1";
    private static readonly EventLossEpoch Epoch = new(0, 1, 0);

    private readonly QueueManager _queues = new(NullLogger.Instance);
    private readonly List<string> _seen = [];

    public QueueDeferredSnapshotJoinTests()
    {
        _queues.CallerJoined += (queue, entry) => _seen.Add("joined:" + queue + ":" + entry.UniqueId);
        _queues.CallerLeft += (queue, entry) => _seen.Add("left:" + queue + ":" + entry.UniqueId);
    }

    [Fact]
    public void NotifySnapshotEntry_ShouldRaiseTheJoin_WhenTheCallerIsStillWaiting()
    {
        using var window = _queues.OpenSnapshotWindow();
        var reported = AdmitUnannounced(window);

        _queues.NotifySnapshotEntry(window, Queue, reported);

        _seen.Should().Equal(["joined:" + Queue + ":" + UniqueId],
            "the caller the deferred report names is still in the table");
    }

    [Fact]
    public void NotifySnapshotEntry_ShouldRaiseNoJoin_WhenAsteriskReportedTheCallerLeavingAfterTheAdmission()
    {
        using var window = _queues.OpenSnapshotWindow();
        var reported = AdmitUnannounced(window);
        _queues.OnCallerLeaveReported(UniqueId, Queue, Caller, Epoch);
        _queues.OnCallerLeft(Queue, Caller);

        _queues.NotifySnapshotEntry(window, Queue, reported);

        _seen.Should().Equal(["left:" + Queue + ":" + UniqueId],
            "a join announced after the caller's leave would leave a subscriber holding a caller that has gone");
    }

    [Fact]
    public void NotifySnapshotEntry_ShouldRaiseNoJoin_WhenAsteriskReportedTheCallersHangupAfterTheAdmission()
    {
        using var window = _queues.OpenSnapshotWindow();
        var reported = AdmitUnannounced(window);
        _queues.OnChannelHungUp(UniqueId);

        _queues.NotifySnapshotEntry(window, Queue, reported);

        using var scope = new AssertionScope();
        _seen.Should().Equal(["left:" + Queue + ":" + UniqueId],
            "the hangup took the caller out of the table, so a later join would never be closed");
        _queues.GetByName(Queue)!.Entries.Should().BeEmpty();
    }

    [Fact]
    public void NotifySnapshotEntry_ShouldRaiseNoJoin_WhenTheHostRemovedTheQueueAfterTheAdmission()
    {
        using var window = _queues.OpenSnapshotWindow();
        var reported = AdmitUnannounced(window);
        _queues.RemoveQueue(Queue).Should().BeTrue();

        _queues.NotifySnapshotEntry(window, Queue, reported);

        using var scope = new AssertionScope();
        _seen.Should().BeEmpty(
            "RemoveQueue raises no leave for the callers it takes out, so a join raised now is never closed");
        _queues.GetByName(Queue).Should().BeNull();
    }

    [Fact]
    public void NotifySnapshotEntry_ShouldRaiseNoJoin_WhenTheHostClearedTheTableAfterTheAdmission()
    {
        using var window = _queues.OpenSnapshotWindow();
        var reported = AdmitUnannounced(window);
        _queues.Clear();

        _queues.NotifySnapshotEntry(window, Queue, reported);

        using var scope = new AssertionScope();
        _seen.Should().BeEmpty("Clear raises no leave for the callers it takes out, so a join raised now is never closed");
        _queues.QueueCount.Should().Be(0);
    }

    [Fact]
    public void NotifySnapshotEntry_ShouldRaiseTheJoinOfAnotherQueue_WhenTheHostRemovedOnlyOneQueue()
    {
        using var window = _queues.OpenSnapshotWindow();
        var reported = AdmitUnannounced(window);
        var other = _queues.AdmitSnapshotEntry(window, "q-support", "PJSIP/caller-2", "u2", "200", 1, 5, Epoch,
            DateTimeOffset.UtcNow, announce: false)!;
        _queues.RemoveQueue(Queue).Should().BeTrue();

        _queues.NotifySnapshotEntry(window, Queue, reported);
        _queues.NotifySnapshotEntry(window, "q-support", other);

        _seen.Should().Equal(["joined:q-support:u2"], "only the removed queue's callers lost their deferred join");
    }

    private AsteriskQueueEntry AdmitUnannounced(QueueSnapshotWindow window)
    {
        var reported = _queues.AdmitSnapshotEntry(window, Queue, Caller, UniqueId, "100", 1, 5, Epoch,
            DateTimeOffset.UtcNow, announce: false);
        reported.Should().NotBeNull("the window recorded nothing against the caller, so the row is admitted");
        _seen.Should().BeEmpty("an admission behind a barrier that ran out announces nothing yet");
        return reported!;
    }
}
