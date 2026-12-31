namespace Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;

/// <summary>
/// Waits that answer whether something happened in time instead of throwing, so the test's own assertion says what
/// was expected.
/// </summary>
public static class Eventually
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    /// <summary>Whether <paramref name="task"/> finishes within <paramref name="bound"/>; a failure of the task is thrown.</summary>
    public static async Task<bool> CompletesAsync(Task task, TimeSpan bound)
    {
        try
        {
            await task.WaitAsync(bound, TestContext.Current.CancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Whether <paramref name="condition"/> becomes true within <paramref name="bound"/>; it is asked at least once.</summary>
    public static async Task<bool> HoldsAsync(Func<Task<bool>> condition, TimeSpan bound)
    {
        var end = DateTime.UtcNow + bound;
        while (!await condition())
        {
            if (DateTime.UtcNow >= end)
                return false;
            await Task.Delay(Poll, TestContext.Current.CancellationToken); // fence-allow: LOOP-DRIVER — paces the poll of a condition; the bound ends the loop
        }

        return true;
    }
}
