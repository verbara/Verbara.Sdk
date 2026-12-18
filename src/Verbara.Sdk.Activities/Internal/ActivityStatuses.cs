using System.Reactive.Subjects;
using Verbara.Sdk.Activities.Activities;

namespace Verbara.Sdk.Activities.Internal;

/// <summary>
/// The statuses of one activity, in order: what is announced, which call announces the ending, and when the statuses complete.
/// The start, <c>CancelAsync</c>, the disposal and a derived activity's own statuses all go through it, because the disposal
/// and the derived activity announce without the activity's lock.
/// </summary>
/// <remarks>
/// <para>Nothing follows <see cref="ActivityStatus.Cancelled"/>. A stop that finds another status on its way to the observers
/// does not wait, because an observer in there may be waiting for it: it leaves the <c>Cancelled</c>, and a disposal also the
/// release of the activity, to the call that is announcing. <c>CancelAsync</c> from inside an observer is the exception: it
/// announces at once, unless another thread has announced meanwhile. Either way the activity reads <c>Cancelled</c> when it
/// returns.</para>
/// <para>The gate covers the decisions only. No observer, callback or release runs under it.</para>
/// </remarks>
internal sealed class ActivityStatuses(Action releaseActivity) : IDisposable
{
    private const int NotDisposed = 0;
    private const int DisposalReturned = -1;
    private const int SeveralThreads = -1;

    private readonly BehaviorSubject<ActivityStatus> _subject = new(ActivityStatus.Pending);
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The thread that is disposing, or one of the two constants.</summary>
    private volatile int _disposal;

    private ActivityStatus _last = ActivityStatus.Pending;
    private int _announcements;
    private int _announcer;
    private bool _cancelled;
    private bool _stopRequestedWhileRunning;
    private bool _cancelledIsLeft;
    private bool _releaseIsLeft;

    /// <summary>The current status: the last one announced, or a <c>Cancelled</c> already decided whose turn has not come.</summary>
    /// <exception cref="ObjectDisposedException">The activity is disposed.</exception>
    internal ActivityStatus Current
    {
        get
        {
            var announced = _subject.Value;
            lock (_gate)
                return _cancelled ? ActivityStatus.Cancelled : announced;
        }
    }

    /// <summary>The statuses, unguarded: what an observer throws reaches the call that announced.</summary>
    internal IObservable<ActivityStatus> Changes => _subject;

    /// <summary>Whether a disposal has begun.</summary>
    internal bool IsDisposing => _disposal != NotDisposed;

    /// <summary>
    /// Whether a disposal has begun and this code does not run inside it. On the disposing thread the execution ended inside
    /// the cancellation, and its start announces the ending itself.
    /// </summary>
    internal bool IsDisposingElsewhere => _disposal is var disposal && disposal != NotDisposed && disposal != Environment.CurrentManagedThreadId;

    /// <summary>
    /// Completes once the <c>Cancelled</c> of a stop is announced, or the activity released; only a disposal guarantees that it
    /// does. A <c>Completed</c> or <c>Failed</c> does not complete it: the activity can run again after one.
    /// </summary>
    internal Task Settled => _settled.Task;

    /// <summary>Completes once the <c>Cancelled</c> that some call has taken is announced; completed when there is none.</summary>
    internal Task CancelledOnItsWay
    {
        get
        {
            lock (_gate)
                return _cancelled ? _settled.Task : Task.CompletedTask;
        }
    }

    private bool IsRunning => _last is ActivityStatus.Starting or ActivityStatus.InProgress;

    /// <summary>Whether the activity was running when it was asked to stop, or is running now.</summary>
    private bool NeedsEnding => _stopRequestedWhileRunning || IsRunning;

    /// <summary>Announces a status that ends nothing. <see langword="false"/> when the activity is cancelled or disposed: nothing is announced.</summary>
    internal bool TryAnnounce(ActivityStatus status)
    {
        lock (_gate)
        {
            if (_cancelled || _releaseIsLeft)
                return false;

            Begin(status);
        }

        Announce(status);
        return true;
    }

    /// <summary>
    /// Ends the activity. <see langword="false"/> when it was cancelled or disposed first. A <c>Completed</c>, and the
    /// <c>Cancelled</c> of a disposal, are also refused when the derived activity had already written an ending of its own.
    /// </summary>
    internal bool End(ActivityStatus ending)
    {
        lock (_gate)
        {
            if (_cancelled || _releaseIsLeft || (IsDisposing && !NeedsEnding))
                return false;
            if (ending == ActivityStatus.Completed && _last != ActivityStatus.InProgress)
                return false;

            if (!TakeEnding(ending, leaveWhen: ending == ActivityStatus.Cancelled && _announcer != Environment.CurrentManagedThreadId))
                return true;
        }

        Announce(ending, isEnding: true);
        return true;
    }

    /// <summary>
    /// Remembers that <c>CancelAsync</c> found the activity running. It comes before the cancellation, because a disposal can
    /// arrive after the execution answered with a status of its own and before <c>CancelAsync</c> ends the activity.
    /// </summary>
    internal void RequestStop()
    {
        lock (_gate)
            _stopRequestedWhileRunning = true;
    }

    /// <summary>The first disposal gets <see langword="true"/>, and has to call <see cref="Dispose"/>.</summary>
    internal bool TryBeginDisposal()
    {
        if (Interlocked.CompareExchange(ref _disposal, Environment.CurrentManagedThreadId, NotDisposed) != NotDisposed)
            return false;

        // Remembered, because the execution can answer its cancellation with a status of its own.
        lock (_gate)
            _stopRequestedWhileRunning |= IsRunning;
        return true;
    }

    /// <summary>Announces the ending the disposal asked for, if the activity still needs one, then completes the statuses and releases the
    /// activity, or leaves both to the announcement under way.</summary>
    public void Dispose()
    {
        bool announce;
        bool release;
        lock (_gate)
        {
            announce = !_cancelled && NeedsEnding && TakeEnding(ActivityStatus.Cancelled, leaveWhen: true);
            release = _announcements == 0;
            _releaseIsLeft = true;
        }

        if (announce)
            Announce(ActivityStatus.Cancelled, isEnding: true);
        else if (release)
            Release();

        _disposal = DisposalReturned;
    }

    /// <summary>Takes the ending. <see langword="false"/> when its announcement is left to the one under way.</summary>
    private bool TakeEnding(ActivityStatus ending, bool leaveWhen)
    {
        _cancelled = ending == ActivityStatus.Cancelled;
        _stopRequestedWhileRunning = false;
        if (leaveWhen && _announcements > 0)
        {
            _cancelledIsLeft = true;
            return false;
        }

        Begin(ending);
        return true;
    }

    private void Begin(ActivityStatus status)
    {
        var current = Environment.CurrentManagedThreadId;
        _announcer = _announcements++ == 0 || _announcer == current ? current : SeveralThreads;
        _last = status;
    }

    /// <summary>Announces what <see cref="Begin"/> recorded, and then what other calls left here meanwhile.</summary>
    private void Announce(ActivityStatus status, bool isEnding = false)
    {
        try
        {
            // The derived activity may have written the ending itself; it is not repeated.
            if (!isEnding || _subject.Value != status)
                _subject.OnNext(status);
        }
        finally
        {
            GoOn(cancelledAnnounced: isEnding && status == ActivityStatus.Cancelled);
        }
    }

    private void GoOn(bool cancelledAnnounced)
    {
        bool announceCancelled;
        bool release;
        lock (_gate)
        {
            _announcements--;
            announceCancelled = _announcements == 0 && _cancelledIsLeft;
            if (announceCancelled)
            {
                _cancelledIsLeft = false;
                Begin(ActivityStatus.Cancelled);
            }

            release = _announcements == 0 && _releaseIsLeft;
        }

        if (cancelledAnnounced)
            _settled.TrySetResult();

        if (announceCancelled)
            Announce(ActivityStatus.Cancelled, isEnding: true);
        else if (release)
            Release();
    }

    private void Release()
    {
        _settled.TrySetResult();
        releaseActivity();
        _subject.OnCompleted();
        _subject.Dispose();
    }
}
