using Verbara.Sdk;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>
/// Base implementation for ARI-based activities with status tracking and cancellation support.
/// Mirrors <see cref="ActivityBase"/> but accepts <see cref="IAriClient"/> instead of <see cref="IAgiChannel"/>.
/// </summary>
public abstract class AriActivityBase : IActivity
{
    private readonly Lock _lock = new();
    private CancellationTokenSource? _executionCts;
    private volatile bool _cancelRequested;
    private readonly ActivityStatuses _statuses;
    private readonly GuardedStatusStream _statusChanges;

    public ActivityStatus Status => _statuses.Current;
    /// <summary>The activity's statuses: the current one on subscription, then every change, then the completion at disposal.</summary>
    /// <remarks>
    /// A subscriber that throws (<see cref="OutOfMemoryException"/> excepted) stops nothing else: every other subscriber
    /// still receives the status, the activity goes on with its work, and nothing is thrown from the call that raised it
    /// (<c>StartAsync</c>, <c>CancelAsync</c>, <c>DisposeAsync</c>) nor from <c>Subscribe</c> when the subscriber throws on
    /// the replay of the current status. The failure is counted on <c>activities.status.subscriber_faults</c> (meter
    /// <c>Verbara.Sdk.Activities</c>, tag <c>activity.type</c>) and not logged: this base holds no logger. A subscriber
    /// subscribed directly stays subscribed; one composed through an operator (<c>Where</c>, <c>Select</c>, …) is ended by
    /// that operator on its first failure.
    /// </remarks>
    public IObservable<ActivityStatus> StatusChanges => _statusChanges;

    protected IAriClient AriClient { get; }

    protected AriActivityBase(IAriClient ariClient)
    {
        _statuses = new ActivityStatuses(ReleaseExecution);
        _statusChanges = new GuardedStatusStream(_statuses.Changes, GetType().Name);
        AriClient = ariClient;
    }

    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (Status != ActivityStatus.Pending)
                throw new InvalidOperationException(
                    $"Activity cannot be started from {Status} state. Only Pending activities can be started.");
            _executionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (!_statuses.TryAnnounce(ActivityStatus.Starting))
            {
                // Disposed since the check above, so nobody else releases the source.
                ReleaseExecution();
                throw new ObjectDisposedException(GetType().FullName);
            }
        }

        try
        {
            bool execute;
            lock (_lock)
            {
                // A stop requested while starting ends the activity before it executes, and so does a disposal while
                // InProgress is announced.
                execute = !StopRequested && _statuses.TryAnnounce(ActivityStatus.InProgress) && !_statuses.IsDisposing;
            }

            if (execute)
                await ExecuteAsync(_executionCts.Token).ConfigureAwait(false);

            // CancelAsync or a disposal that came first decides the ending, also when the execution took it as its normal
            // end. The caller's token does not: an execution that returns although it was cancelled has done its work.
            await EndAsync(StopRequested ? ActivityStatus.Cancelled : ActivityStatus.Completed).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested || StopRequested)
        {
            // The ending was requested (the caller's token, CancelAsync or disposal), so it is a
            // cancellation whatever the unwind threw. A non-cancellation exception raised while
            // unwinding is dropped on purpose: the requested stop is the ending, and this base
            // holds no logger to record it.
            await EndAsync(ActivityStatus.Cancelled).ConfigureAwait(false);
        }
        catch
        {
            // Nobody asked this activity to stop, so whatever ended it — including a cancellation
            // from a deadline the caller did not set — is a failure, and the caller sees it, unless
            // a stop takes the ending in this instant.
            if (await EndAsync(ActivityStatus.Failed).ConfigureAwait(false))
                throw;
        }
    }

    private void ReleaseExecution() => _executionCts?.Dispose();

    private bool StopRequested => _cancelRequested || _statuses.IsDisposing;

    /// <summary>
    /// Ends the activity for its start, and returns once the ending is announced, whichever call announces it.
    /// <see langword="false"/> when a stop, or the derived activity itself, decided another ending first.
    /// </summary>
    private async ValueTask<bool> EndAsync(ActivityStatus ending)
    {
        if (_statuses.IsDisposingElsewhere)
        {
            // The disposal announces the ending it asked for, on its own thread.
            await _statuses.Settled.ConfigureAwait(false);
            return false;
        }

        bool ended;
        if (_statuses.IsDisposing)
        {
            // Inside the disposal, which must not wait for the lock: an observer may hold it through CancelAsync.
            ended = _statuses.End(ending);
        }
        else
        {
            lock (_lock)
                ended = _statuses.End(ending);
        }

        await _statuses.CancelledOnItsWay.ConfigureAwait(false);
        return ended;
    }

    public async ValueTask CancelAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (Status is ActivityStatus.InProgress or ActivityStatus.Starting)
            {
                // The flag goes first: Cancel() can run the execution's unwind inline, and its catch
                // filter must already see the request.
                _cancelRequested = true;
                _statuses.RequestStop();
                _executionCts?.Cancel();
                _statuses.End(ActivityStatus.Cancelled);
            }
        }

        await OnCancellingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Override to perform ARI-specific cleanup during cancellation (e.g., hanging up channels).
    /// Called after the CTS is cancelled and status is set to Cancelled, which <see cref="StatusChanges"/> can still be about
    /// to announce.
    /// </summary>
    protected virtual ValueTask OnCancellingAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    protected abstract ValueTask ExecuteAsync(CancellationToken cancellationToken);

    /// <summary>Announces a status of the derived activity's own.</summary>
    /// <remarks>
    /// Nothing follows the <see cref="ActivityStatus.Cancelled"/> of a requested stop: after it, and on a disposed activity,
    /// this does nothing.
    /// </remarks>
    protected void SetStatus(ActivityStatus status) => _statuses.TryAnnounce(status);

    public virtual async ValueTask DisposeAsync()
    {
        // The first disposal does the work. A later one, or one that overlaps it, finds nothing to do. Once it has begun a
        // stop is requested, so the flag precedes Cancel(), as in CancelAsync.
        if (!_statuses.TryBeginDisposal())
            return;

        try
        {
            _executionCts?.Cancel();
        }
        finally
        {
            // Whatever a cancellation callback threw: no later disposal comes back for the rest.
            EndAndRelease();
        }

        await ValueTask.CompletedTask.ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <remarks>
    /// The ending is announced here, not left to the start, whose execution can end much later. The lock is not taken: an
    /// observer that waits for this thread, inside an announcement of its own, would then keep it waiting.
    /// </remarks>
    private void EndAndRelease() => _statuses.Dispose();
}
