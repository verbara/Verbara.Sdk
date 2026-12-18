namespace Verbara.Sdk.Activities.Activities;

/// <summary>
/// Base interface for all PBX activities (Dial, Hold, Transfer, etc.).
/// Activities are async state machines representing high-level telephony operations.
/// </summary>
public interface IActivity : IAsyncDisposable
{
    /// <summary>Current activity status.</summary>
    ActivityStatus Status { get; }

    /// <summary>Observable status changes.</summary>
    /// <remarks>
    /// <para>
    /// An ending that <see cref="StartAsync"/> reaches after its first asynchronous step is announced off the
    /// <see cref="SynchronizationContext"/> of its caller, and so is the completion of this sequence when the disposal has
    /// something to wait for, as that of an <see cref="ExternalMediaActivity"/> with a connected audio stream does. The
    /// <see cref="ActivityStatus.Cancelled"/> that <see cref="CancelAsync"/>, or a disposal with nothing to wait for,
    /// announces itself arrives on the thread that called it, unless an observer is handling another status then.
    /// </para>
    /// <para>
    /// The activity announces its statuses inside its lock, except the <see cref="ActivityStatus.Cancelled"/> of a disposal, a
    /// status that a derived activity writes itself and a <see cref="ActivityStatus.Cancelled"/> that follows one of those. It
    /// announces an ending before the start returns. So post from the observer to the thread that needs it, and do not block on
    /// that thread: if it is cancelling the same activity, or blocked on its start, each waits for the other. Do not block on
    /// the start from inside an observer either: the ending it waits for can be the status that observer is handling, or the
    /// <see cref="ActivityStatus.Cancelled"/> of a stop, which follows that status. <c>await</c> the start there instead.
    /// </para>
    /// <para>
    /// A disposal does not wait for an observer that is handling a status: it returns, and what the disposal still owes, the
    /// <see cref="ActivityStatus.Cancelled"/> of a running activity and the completion, follows that status on the thread that
    /// is announcing it. One exception: while an observer is handling the current status that it receives as it subscribes, a
    /// disposal, <see cref="CancelAsync"/> and <see cref="Status"/> wait for it.
    /// </para>
    /// <para>
    /// The sequence completes once. An activity can be disposed again, also while another disposal is under way: that call
    /// does nothing, and can return before the other one has ended.
    /// </para>
    /// </remarks>
    IObservable<ActivityStatus> StatusChanges { get; }

    /// <summary>Start the activity.</summary>
    /// <remarks>
    /// <para>
    /// How the activity ends depends on who asked it to stop, not on the exception that unwinds it.
    /// When the stop was requested — <paramref name="cancellationToken"/> is cancelled,
    /// <see cref="CancelAsync"/> was called, or the activity was disposed — the activity ends
    /// <see cref="ActivityStatus.Cancelled"/> and this method returns without throwing, whatever
    /// exception the unwind raised. A cancellation reaches the caller as a status, not as an exception.
    /// One exception: work that returns normally although <paramref name="cancellationToken"/> was cancelled,
    /// with neither of the other two requests, ends <see cref="ActivityStatus.Completed"/>.
    /// </para>
    /// <para>
    /// Anything else ends <see cref="ActivityStatus.Failed"/> and the exception is rethrown, including an
    /// <see cref="OperationCanceledException"/> nobody asked for, such as a deadline inside the SDK or a
    /// token of the underlying transport.
    /// </para>
    /// <para>
    /// Boundary: a deadline the caller folds into the token it passes here (for example a token linked
    /// to a timeout, or a connection token that a server cancels after its own timeout) counts as the
    /// caller's request, so it ends <see cref="ActivityStatus.Cancelled"/>. To observe such a deadline
    /// as a failure, keep it out of this token.
    /// </para>
    /// </remarks>
    ValueTask StartAsync(CancellationToken cancellationToken = default);

    /// <summary>Cancel the activity.</summary>
    /// <remarks>
    /// A request to stop: an activity that is starting or running ends
    /// <see cref="ActivityStatus.Cancelled"/>, written once and never followed by another status, and the
    /// pending <see cref="StartAsync"/> returns without throwing — even when the unwind raises a
    /// non-cancellation exception, which is dropped. Disposing the activity mid-run is the same request.
    /// The <see cref="Status"/> of such an activity reads <see cref="ActivityStatus.Cancelled"/> when this method returns.
    /// <see cref="StatusChanges"/> can announce it later: while an observer on another thread is handling a status, it follows
    /// that status.
    /// Called by an observer of <see cref="StatusChanges"/> from inside a status, it can announce the ending at once, and then
    /// an observer subscribed later receives <see cref="ActivityStatus.Cancelled"/> before the status being handled.
    /// </remarks>
    ValueTask CancelAsync(CancellationToken cancellationToken = default);
}

/// <summary>Activity lifecycle states.</summary>
public enum ActivityStatus
{
    Pending,
    Starting,
    InProgress,
    Completed,

    /// <summary>
    /// The activity stopped without being asked to: an exception other than a requested stop, including an
    /// <see cref="OperationCanceledException"/> from a deadline or token the caller did not pass. The
    /// exception is rethrown from <see cref="IActivity.StartAsync"/>.
    /// </summary>
    Failed,

    /// <summary>
    /// The activity stopped because someone asked it to: the token passed to
    /// <see cref="IActivity.StartAsync"/> was cancelled and the work gave up, <see cref="IActivity.CancelAsync"/> was called,
    /// or the activity was disposed. Nothing is thrown, and no other status follows it.
    /// </summary>
    Cancelled
}
