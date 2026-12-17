using System.Reactive.Subjects;
using Verbara.Sdk;
using Verbara.Sdk.Activities.Internal;

namespace Verbara.Sdk.Activities.Activities;

/// <summary>
/// Base implementation for ARI-based activities with status tracking and cancellation support.
/// Mirrors <see cref="ActivityBase"/> but accepts <see cref="IAriClient"/> instead of <see cref="IAgiChannel"/>.
/// </summary>
public abstract class AriActivityBase : IActivity
{
    private readonly BehaviorSubject<ActivityStatus> _statusSubject = new(ActivityStatus.Pending);
    private readonly Lock _lock = new();
    private CancellationTokenSource? _executionCts;
    private volatile bool _cancelRequested;
    private readonly ActivityEnding _ending = new();
    private volatile ActivityDisposal? _disposal;
    private readonly GuardedStatusStream _statusChanges;

    public ActivityStatus Status => _statusSubject.Value;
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
        _statusChanges = new GuardedStatusStream(_statusSubject, GetType().Name);
        AriClient = ariClient;
    }

    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (Status != ActivityStatus.Pending)
                throw new InvalidOperationException(
                    $"Activity cannot be started from {Status} state. Only Pending activities can be started.");
            SetStatus(ActivityStatus.Starting);
            _executionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        try
        {
            lock (_lock)
            {
                // A stop requested while starting ends the activity before it executes.
                if (_cancelRequested)
                    return;
                SetStatus(ActivityStatus.InProgress);
            }

            await ExecuteAsync(_executionCts.Token).ConfigureAwait(false);

            if (_disposal is { IsElsewhere: true } disposal)
            {
                await disposal.Announcement.ConfigureAwait(false);
                return;
            }

            lock (_lock)
            {
                // A request that came first decides the ending, also when the execution took it as its normal end.
                if (Status == ActivityStatus.InProgress)
                    End(_cancelRequested ? ActivityStatus.Cancelled : ActivityStatus.Completed);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested || _cancelRequested)
        {
            // The ending was requested (the caller's token, CancelAsync or disposal), so it is a
            // cancellation whatever the unwind threw. A non-cancellation exception raised while
            // unwinding is dropped on purpose: the requested stop is the ending, and this base
            // holds no logger to record it.
            if (_disposal is { IsElsewhere: true } disposal)
            {
                await disposal.Announcement.ConfigureAwait(false);
                return;
            }

            lock (_lock)
            {
                End(ActivityStatus.Cancelled);
            }
        }
        catch
        {
            // Nobody asked this activity to stop, so whatever ended it — including a cancellation
            // from a deadline the caller did not set — is a failure, and the caller sees it.
            lock (_lock)
            {
                End(ActivityStatus.Failed);
            }
            throw;
        }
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
                _executionCts?.Cancel();
                End(ActivityStatus.Cancelled);
            }
        }

        await OnCancellingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Override to perform ARI-specific cleanup during cancellation (e.g., hanging up channels).
    /// Called after the CTS is cancelled and status is set to Cancelled.
    /// </summary>
    protected virtual ValueTask OnCancellingAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    protected abstract ValueTask ExecuteAsync(CancellationToken cancellationToken);

    protected void SetStatus(ActivityStatus status) => _statusSubject.OnNext(status);

    /// <summary>Announces the ending, unless one is announced already, and releases the activity if a disposal left that here.</summary>
    private void End(ActivityStatus ending)
    {
        if (!_ending.TryClaim())
            return;

        try
        {
            if (Status != ending)
                SetStatus(ending);
        }
        catch (ObjectDisposedException)
        {
            // Only the subject throws here, a subscriber's failure stays with it: the activity was disposed, and its
            // statuses have completed.
        }
        finally
        {
            if (_ending.EndAnnouncement())
                Release();
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        // The first disposal does the work. A later one, or one that overlaps it, finds nothing to do: the source and the
        // subject both throw once disposed.
        if (Interlocked.CompareExchange(ref _disposal, new ActivityDisposal(), null) is not null)
            return;

        // Disposing a running activity is a request to stop it; flag before Cancel(), as in CancelAsync.
        _cancelRequested = true;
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

    private void EndAndRelease()
    {
        // The ending is announced here, not left to the start: the execution can end after the statuses have completed.
        // The lock is not taken: an observer that waits for this thread, inside an announcement of its own, would then
        // keep it waiting.
        if (Status is ActivityStatus.Starting or ActivityStatus.InProgress)
            End(ActivityStatus.Cancelled);

        if (!_ending.TryLeaveRelease())
            Release();
    }

    private void Release()
    {
        _disposal?.Announced();
        _executionCts?.Dispose();
        _statusSubject.OnCompleted();
        _statusSubject.Dispose();
    }
}
