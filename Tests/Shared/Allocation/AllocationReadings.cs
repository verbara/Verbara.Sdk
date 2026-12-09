using System.Globalization;
using Verbara.Sdk.Tests.Shared.Threading;

namespace Verbara.Sdk.Tests.Shared.Allocation;

/// <summary>
/// Heap bytes a round of work costs on the measuring thread, read with the per-thread allocation counter. A round
/// costs the same bytes every time it runs the same compiled code, so two readings in a row that agree are what it
/// cost; a reading taken while a background collection runs can be a few bytes to a few kilobytes off, either way, and
/// is read again. A cost paid in every round is caught; one paid in fewer than half of them is not what these readings
/// measure.
/// </summary>
internal static class AllocationReadings
{
    private const int WarmUpRounds = 3;
    private const int MaxReadings = 20;

    /// <summary>Warm-up rounds first, so tiering stubs and one-time initialisation fall before the measured rounds.</summary>
    public static long Measure(Action round) => MeasureAfter(static () => { }, round);

    /// <summary>As <see cref="Measure"/>, with the state each round consumes put back, unmeasured, before it.</summary>
    public static long MeasureAfter(Action setUp, Action round) => OnEmptyExecutionContext(() => MeasureAfterHere(setUp, round));

    private static long MeasureAfterHere(Action setUp, Action round)
    {
        for (var i = 0; i < WarmUpRounds; i++)
        {
            setUp();
            round();
        }

        long? previous = null;
        for (var reading = 0; reading < MaxReadings; reading++)
        {
            setUp();
            var before = GC.GetAllocatedBytesForCurrentThread();
            round();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated == previous)
                return allocated;
            previous = allocated;
        }

        throw new Xunit.Sdk.XunitException(string.Create(CultureInfo.InvariantCulture,
            $"no two of {MaxReadings} readings of the same round agreed; the last read {previous} bytes"));
    }

    /// <summary>
    /// As <see cref="Measure"/>, for a window that the code under test opens and closes on a thread of its own (a
    /// consumer's): each call of <paramref name="window"/> runs one round, checks its own premises, and returns the
    /// bytes the window read. Warm-up windows first, then windows until two in a row agree.
    /// </summary>
    /// <remarks>
    /// The window runs where the code under test runs it, so its execution context is not emptied: a window that must
    /// hold none of the runner's bytes keeps the context out of the path it measures.
    /// </remarks>
    public static async Task<long> MeasureWindowsAsync(Func<Task<long>> window)
    {
        ArgumentNullException.ThrowIfNull(window);
        for (var i = 0; i < WarmUpRounds; i++)
            await window().ConfigureAwait(false);

        long? previous = null;
        for (var reading = 0; reading < MaxReadings; reading++)
        {
            var allocated = await window().ConfigureAwait(false);
            if (allocated == previous)
                return allocated;
            previous = allocated;
        }

        throw new Xunit.Sdk.XunitException(string.Create(CultureInfo.InvariantCulture,
            $"no two of {MaxReadings} readings of the same window agreed; the last read {previous} bytes"));
    }

    /// <summary>
    /// Reads rounds that are compared with one another in one pass, each on its own counter reading, until two passes
    /// in a row agree on every round.
    /// </summary>
    /// <remarks>
    /// What a manager's own bookkeeping costs can depend on the compiled code running it: a tier-up or an on-stack
    /// replacement can stack-allocate an object that does not escape, and it lands whenever the runtime installs it.
    /// Read one after the other, a round measured before that and one measured after it disagree by that object's
    /// bytes per report; read together, a pass that straddles it disagrees with the next and is read again. Each round
    /// is its own method and changes its compiled version on its own, so a pass could in principle mix two compiled
    /// states and still agree with the next. Measured on a path the JIT does change (a queue lookup that allocated a
    /// capturing factory per report), 3 000 in-process repetitions under CPU load read the compared difference right
    /// every time, where the same rounds read one after the other got it wrong 9 times in 3 000.
    /// </remarks>
    public static long[] MeasureTogether(params Action[] rounds) => OnEmptyExecutionContext(() => MeasureTogetherHere(rounds));

    private static long[] MeasureTogetherHere(Action[] rounds)
    {
        for (var i = 0; i < WarmUpRounds; i++)
        {
            foreach (var round in rounds)
                round();
        }

        long[]? previous = null;
        for (var reading = 0; reading < MaxReadings; reading++)
        {
            var readings = new long[rounds.Length];
            for (var r = 0; r < rounds.Length; r++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                rounds[r]();
                readings[r] = GC.GetAllocatedBytesForCurrentThread() - before;
            }

            if (previous is not null && previous.AsSpan().SequenceEqual(readings))
                return readings;
            previous = readings;
        }

        throw new Xunit.Sdk.XunitException(string.Create(CultureInfo.InvariantCulture,
            $"no two of {MaxReadings} passes over the same rounds agreed; the last read {string.Join(", ", previous!)}"));
    }

    /// <summary>
    /// Runs <paramref name="measure"/> on a thread of its own that starts with an empty execution context, and returns
    /// what it read.
    /// </summary>
    /// <remarks>
    /// A drain's frame switch copies the execution context it runs in, and the copy grows with every async-local value
    /// the context already holds. The test runner puts its own values there (xunit v3 keeps the current test context in
    /// one), so a round read on the test's thread would count bytes that depend on the runner, not on the code under
    /// test. Measured on one observed channel state change: 176 bytes per report on xunit 2, 264 on xunit v3's test
    /// thread, and 176 under either on a thread started with the flow suppressed, whose context holds only what the
    /// round itself sets.
    /// </remarks>
    public static T OnEmptyExecutionContext<T>(Func<T> measure)
    {
        T result = default!;
        Exception? failure = null;
        var thread = TestThread.Create(() =>
        {
            try
            {
                result = measure();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failure = ex;
            }
        }, "allocation-reading");

        using (ExecutionContext.SuppressFlow())
            thread.Start();
        thread.Join();

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        return result;
    }
}
