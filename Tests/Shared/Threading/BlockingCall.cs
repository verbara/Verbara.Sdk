namespace Verbara.Sdk.Tests.Shared.Threading;

/// <summary>
/// What a call did while a thread was blocked on it (<c>.GetAwaiter().GetResult()</c>).
/// </summary>
/// <param name="Done">Whether the call completed within the bound.</param>
/// <param name="PostedWhileBlocked">
/// Whether anything was posted to the thread's context while it was blocked: a step of the call that needed that thread.
/// Always <see langword="false"/> for a thread with no context.
/// </param>
/// <param name="Outcome"><see cref="Returned"/>, <see cref="StillBlocked"/>, or the exception's type and message.</param>
internal sealed record BlockingCall(bool Done, bool PostedWhileBlocked, string Outcome)
{
    /// <summary>The call returned without throwing.</summary>
    public const string Returned = "returned";

    /// <summary>The call was still running when the bound ran out.</summary>
    public const string StillBlocked = "still blocked";

    /// <summary>
    /// Blocks the context's thread on <paramref name="call"/> and waits, for at most <paramref name="bound"/>, for it to
    /// complete. The valve stays shut, so what the call posts to the context cannot run and a call that needs it is still
    /// running at the bound; the context's disposal opens the valve and releases it.
    /// </summary>
    public static async Task<BlockingCall> OnAsync(ValvedSingleThreadContext context, Func<Task> call, TimeSpan bound)
    {
        var ended = NewEnding();
        context.Post(_ => BlockOn(call, ended), null);

        var done = await CompletesWithinAsync(ended.Task, bound);
        var posted = context.PostedWhileBusy.IsCompleted;
        return new BlockingCall(done, posted, done ? Describe(await ended.Task) : StillBlocked);
    }

    /// <summary>
    /// The control: blocks a thread that has no <see cref="SynchronizationContext"/> on <paramref name="call"/>. A hang there
    /// would belong to blocking as such, not to the context.
    /// </summary>
    public static async Task<BlockingCall> WithoutAContextAsync(Func<Task> call, TimeSpan bound)
    {
        var ended = NewEnding();
        TestThread.Start(() => BlockOn(call, ended), "Blocking caller without a context");

        var done = await CompletesWithinAsync(ended.Task, bound);
        return new BlockingCall(done, PostedWhileBlocked: false, done ? Describe(await ended.Task) : StillBlocked);
    }

    /// <summary>
    /// The other side: a caller on the context that awaits <paramref name="call"/>, with no <c>ConfigureAwait</c>, instead
    /// of blocking on it. Says whether the code after that await ran on the context.
    /// </summary>
    /// <exception cref="TimeoutException">The call did not complete within <paramref name="bound"/>.</exception>
    public static async Task<bool> AwaiterResumesOnAsync(ValvedSingleThreadContext context, Func<Task> call, TimeSpan bound)
    {
        var resumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ => _ = AwaitAsync(), null);
        return await resumed.Task.WaitAsync(bound);

        async Task AwaitAsync()
        {
            try
            {
                await call();
                resumed.TrySetResult(SynchronizationContext.Current == context);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                resumed.TrySetException(ex);
            }
        }
    }

    private static TaskCompletionSource<Exception?> NewEnding() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void BlockOn(Func<Task> call, TaskCompletionSource<Exception?> ended)
    {
        try
        {
            call().GetAwaiter().GetResult();
            ended.TrySetResult(null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ended.TrySetResult(ex);
        }
    }

    private static string Describe(Exception? thrown) =>
        thrown is null ? Returned : $"{thrown.GetType().Name}: {thrown.Message}";

    private static async Task<bool> CompletesWithinAsync(Task task, TimeSpan bound)
    {
        try
        {
            await task.WaitAsync(bound);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
