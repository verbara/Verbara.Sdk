namespace Verbara.Sdk.Ari.Tests.TestSupport;

/// <summary>
/// What a blocking call did: whether it completed within <see cref="BlockedCaller.Bound"/>, whether anything was posted to
/// the context while its thread was blocked, and how it ended.
/// </summary>
internal sealed record BlockedCall(bool Done, bool PostedWhileBlocked, string Outcome);

/// <summary>
/// Blocks a thread on an awaitable of the ARI package, as <c>.GetAwaiter().GetResult()</c> from a UI thread does, and says
/// whether the call finished without that thread.
/// </summary>
/// <remarks>
/// The context's valve stays shut for the whole call: what is posted to the context cannot run while its thread is
/// blocked, so a call that needed it is still running at <see cref="Bound"/>. The context's disposal opens the valve, which
/// releases a call that hung, so no thread is left blocked when a test ends.
/// </remarks>
internal static class BlockedCaller
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a far end takes to answer: the answer cannot arrive before the call awaits it, so every await on the call's
    /// path goes asynchronous and no test passes on the defect by luck.
    /// </summary>
    public static readonly TimeSpan AnswerLatency = TimeSpan.FromMilliseconds(100);

    public const string Returned = "returned";

    public const string StillBlocked = "still blocked";

    /// <summary>
    /// Blocks the context's thread on <paramref name="call"/> and waits, bounded by <see cref="Bound"/>, for it to
    /// complete. <paramref name="whileBlocked"/>, if given, runs on the test's own thread once the call has been posted, so
    /// that what the call waits for happens off that context.
    /// </summary>
    public static async Task<BlockedCall> OnAsync(ValvedSingleThreadContext context, Func<Task> call,
        Func<Task>? whileBlocked = null)
    {
        var blocked = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ => Block(call, blocked), null);

        if (whileBlocked is not null)
            await whileBlocked();

        var done = await CompletesWithinBoundAsync(blocked.Task);
        var posted = context.PostedWhileBusy.IsCompleted;
        return new BlockedCall(done, posted, done ? Describe(await blocked.Task) : StillBlocked);
    }

    /// <summary>The control: blocks a thread that has no <see cref="SynchronizationContext"/> on the same call.</summary>
    public static async Task<BlockedCall> WithoutAContextAsync(Func<Task> call)
    {
        var blocked = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TestThread.Start(() => Block(call, blocked), "Blocking caller without a context");

        var done = await CompletesWithinBoundAsync(blocked.Task);
        return new BlockedCall(done, PostedWhileBlocked: false, done ? Describe(await blocked.Task) : StillBlocked);
    }

    /// <summary>Whether <paramref name="task"/> ended, in any way, within <see cref="Bound"/>. Its own failure is the caller's to read.</summary>
    public static async Task<bool> CompletesWithinBoundAsync(Task task)
    {
        try
        {
            await task.WaitAsync(Bound);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary><see cref="Returned"/>, or the exception's type and message.</summary>
    public static string Describe(Exception? thrown) =>
        thrown is null ? Returned : $"{thrown.GetType().Name}: {thrown.Message}";

    private static void Block(Func<Task> call, TaskCompletionSource<Exception?> blocked)
    {
        try
        {
            call().GetAwaiter().GetResult();
            blocked.TrySetResult(null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            blocked.TrySetResult(ex);
        }
    }
}
