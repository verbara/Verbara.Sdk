namespace Verbara.Sdk.Activities.Internal;

/// <summary>
/// The one disposal of an activity that does the work. It announces the ending it requested itself, so a start whose
/// execution ends on another thread meanwhile waits for that announcement instead of racing the completion with its own.
/// </summary>
internal sealed class ActivityDisposal
{
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly TaskCompletionSource _announced = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Whether another thread is disposing. On the disposing thread the execution ended inside the cancellation, so its start
    /// announces the ending itself: nothing there can be waited for.
    /// </summary>
    internal bool IsElsewhere => _threadId != Environment.CurrentManagedThreadId;

    /// <summary>Completes once the disposal has announced the ending. A start that waits for it returns after that.</summary>
    internal Task Announcement => _announced.Task;

    /// <summary>The ending is announced: a start that waits can return.</summary>
    internal void Announced() => _announced.TrySetResult();
}
