using System.Globalization;
using System.Threading.Tasks.Sources;
using FluentAssertions;
using FluentAssertions.Execution;
using Verbara.Sdk;
using Verbara.Sdk.Ami.Internal;

namespace Verbara.Sdk.Ami.Tests.Internal;

/// <summary>
/// What numbering the buffered events costs the pump in heap bytes. Bytes, not time: the allocation counter is exact
/// and per thread, so these bounds hold on any machine. Every measured window runs on one thread, whose id is checked
/// at both ends where the window is on the consumer, and holds no <c>await</c> and no signalling: completing a waiter
/// allocates on the thread that completes it, so every capture precedes the signal. A handler that runs inside a window
/// is not <c>async</c>: a Debug build lowers an async lambda's state machine to a class, one object per call, so such a
/// handler would put its own bytes in the window. The bounds therefore hold in a Debug build as well as a Release one.
/// <para>
/// A test that says the pump allocates nothing reads its window with <see cref="AllocationReadings"/>: warm-up rounds,
/// then rounds until two readings in a row agree. Every round starts from the same state and runs the same code, so an
/// allocation of the pump's own is in each reading, the two that agree carry it, and the test fails. The counter is per
/// thread, not per caller, so a window can also hold bytes the runtime allocates on that thread once (that is the
/// suspected cause of a 2,376-byte reading seen once in a local gate, which did not reproduce in more than a hundred
/// runs); such a reading disagrees with the next and is read again. A cost the pump pays once per state it starts from
/// (an overflow that opens, a buffer that has just grown) is in every round, because every round starts from that state.
/// </para>
/// </summary>
public sealed class AsyncEventPumpAllocationTests
{
    private const int Events = 10_000;

    // The buffer is a deque that grows by doubling from four slots and never shrinks: holding 10,000 events allocates
    // arrays of 4, 8, ..., 16,384 slots, 32,764 in all. That count is the runtime's growth policy, not the pump's.
    private const long SlotsAllocatedForTenThousandEvents = 32_764;

    // A slot is the event's reference and its 64-bit ordinal. The thirteen array headers (312 bytes) and any drift in
    // the runtime's bookkeeping fit in a kilobyte; a slot one word wider does not (it reads 786,648 bytes).
    private const long SlotBytes = 16;
    private const long FixedCostSlack = 1_024;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static readonly ManagerEvent[] Buffered = Enumerable.Range(0, Events)
        .Select(i => new ManagerEvent { EventType = "Test", UniqueId = i.ToString(CultureInfo.InvariantCulture) })
        .ToArray();

    [Fact]
    public async Task TryEnqueue_ShouldAllocateAtMostSixteenBytesPerBufferSlot_WhenTheBufferGrows()
    {
        await using (var warmUp = new AsyncEventPump(2 * Events))
            Fill(warmUp);

        var pump = new AsyncEventPump(2 * Events);
        await using var _ = pump;

        var before = GC.GetAllocatedBytesForCurrentThread();
        var accepted = Fill(pump);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        accepted.Should().Be(Events, "premise: a buffer twice that size accepts every event");
        allocated.Should().BeLessThanOrEqualTo(
            SlotBytes * SlotsAllocatedForTenThousandEvents + FixedCostSlack,
            "a buffered event occupies its reference and its ordinal, and accepting it allocates nothing else");
    }

    [Fact]
    public async Task TryEnqueue_ShouldAllocateNothing_WhenTheBufferHasAlreadyGrown()
    {
        var pump = new AsyncEventPump(2 * Events);
        await using var _ = pump;
        var dispatched = 0;
        var round = new Round();
        Fill(pump).Should().Be(Events, "premise: a buffer twice that size accepts every event");
        pump.Start(evt =>
        {
            if (evt.EventType == "held")
            {
                var current = Volatile.Read(ref round);
                current.Entered.TrySetResult();
                return new ValueTask(current.Gate.Task);
            }

            if (++dispatched % Events == 0)
                Volatile.Read(ref round).Drained.TrySetResult();

            return ValueTask.CompletedTask;
        });

        // Each round fills the grown buffer while the consumer is held in a handler, so no write wakes it: the writer's
        // bytes are its own. Between rounds, unmeasured, the consumer is let go, drains the round's events and is held
        // again, so every round starts from the same empty, grown buffer.
        var cancellation = TestContext.Current.CancellationToken;
        Round? held = null;
        var accepted = Events;
        long allocated;
        try
        {
            allocated = AllocationReadings.MeasureAfter(
                () =>
                {
                    accepted.Should().Be(Events, "premise: the grown buffer accepts every event");
                    if (held is not null)
                    {
                        // The next round is in place before the consumer is let go, so the drain of the held round's
                        // events completes it.
                        Volatile.Write(ref round, new Round());
                        held.Gate.TrySetResult();
                    }

                    held = Volatile.Read(ref round);
                    WaitFor(held.Drained.Task, "the consumer drains the buffered events", cancellation);
                    pump.TryEnqueue(new ManagerEvent { EventType = "held" }).Should().BeTrue("premise: the drained buffer accepts the hold");
                    WaitFor(held.Entered.Task, "the consumer enters the held handler", cancellation);
                },
                () => accepted = Fill(pump));
        }
        finally
        {
            held?.Gate.TrySetResult();
        }

        accepted.Should().Be(Events, "premise: the grown buffer accepts every event");
        allocated.Should().Be(0, "a buffer that has grown to its backlog accepts an event into a slot it already has");
    }

    [Fact]
    public async Task TryEnqueue_ShouldAllocateNothingPerRefusal_WhenTheBufferStaysFull()
    {
        // A full pump of its own for every round, filled unmeasured: every round opens an overflow and lengthens it, so a
        // cost paid once per overflow is in every reading, as is a cost paid per refusal.
        AsyncEventPump? pump = null;
        var refused = -1;
        long allocated;
        try
        {
            allocated = AllocationReadings.MeasureAfter(
                () =>
                {
                    if (refused >= 0)
                        refused.Should().Be(Events - 8, "premise: the full buffer refuses every later event");

                    DisposeUnstarted(pump);
                    pump = new AsyncEventPump(8);
                    for (var i = 0; i < 8; i++)
                        pump.TryEnqueue(Buffered[i]).Should().BeTrue("premise: the buffer holds eight events");

                    refused = 0;
                },
                () =>
                {
                    for (var i = 8; i < Events; i++)
                    {
                        if (!pump!.TryEnqueue(Buffered[i], collected: (i & 1) == 0))
                            refused++;
                    }
                });
        }
        finally
        {
            if (pump is not null)
                await pump.DisposeAsync();
        }

        refused.Should().Be(Events - 8, "premise: the full buffer refuses every later event");
        allocated.Should().Be(0, "a refusal is counted, never kept, however long the overflow lasts");
    }

    [Fact]
    public async Task Dispatch_ShouldAllocateNothingPerEvent_WhenTheBufferIsDrained()
    {
        var allocated = await AllocationReadings.MeasureWindowsAsync(DrainMeasuringAsync);

        allocated.Should().Be(0, "dispatching a buffered event allocates nothing");
    }

    [Fact]
    public async Task Dispatch_ShouldAllocateNothing_WhenItPassesTheRefusalsLoggedBeforeAnAcceptedEvent()
    {
        var allocated = await AllocationReadings.MeasureWindowsAsync(PassRefusalsMeasuringAsync);

        allocated.Should().Be(0, "passing the refusals logged before an event allocates nothing");
    }

    // One hold of the consumer: the drain of the events before it, the consumer's entry into the held handler, and the
    // gate that lets it go.
    private sealed class Round
    {
        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static void WaitFor(Task task, string what, CancellationToken cancellationToken)
    {
        if (!task.Wait(Bound, cancellationToken))
            throw new TimeoutException(string.Create(CultureInfo.InvariantCulture, $"{what}: not within {Bound}"));
    }

    // A pump that was never started has no consumer to wait for, so its release completes at once.
    private static void DisposeUnstarted(AsyncEventPump? pump)
    {
        if (pump is not null)
            pump.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static int Fill(AsyncEventPump pump)
    {
        var accepted = 0;
        for (var i = 0; i < Buffered.Length; i++)
            accepted += pump.TryEnqueue(Buffered[i]) ? 1 : 0;

        return accepted;
    }

    // Prefills the buffer, then starts the consumer, which drains it on one thread without yielding (every handler
    // completes synchronously). The window runs from the entry of the second event to the entry of the last.
    private static async Task<long> DrainMeasuringAsync()
    {
        var pump = new AsyncEventPump(2 * Events);
        await using var _ = pump;
        Fill(pump);

        var dispatched = 0;
        long start = 0, end = 0;
        int startThread = 0, endThread = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pump.Start(_ =>
        {
            var n = ++dispatched;
            if (n == 2)
            {
                start = GC.GetAllocatedBytesForCurrentThread();
                startThread = Environment.CurrentManagedThreadId;
            }
            else if (n == Events)
            {
                end = GC.GetAllocatedBytesForCurrentThread();
                endThread = Environment.CurrentManagedThreadId;
                done.TrySetResult();
            }

            return ValueTask.CompletedTask;
        });
        await done.Task.WaitAsync(Bound);

        endThread.Should().Be(startThread, "premise: the drain never left its thread, so the counter saw all of it");
        return end - start;
    }

    // Capacity 8, not started: ordinals 1..8 accepted, 9..108 refused. Started, the consumer is parked on the handler of 8;
    // 109..116 are accepted into the empty buffer. The window opens where the consumer resumes from 8's handler and
    // closes at the entry of 116: it holds the dispatch of 8 ending, the read of 109, the pass over the logged refusals,
    // and seven more reads. No handler is async, so the window holds the pump's bytes and none of the handler's.
    private static async Task<long> PassRefusalsMeasuringAsync()
    {
        var pump = new AsyncEventPump(8);
        await using var _ = pump;
        for (var i = 0; i < 8; i++)
            pump.TryEnqueue(Buffered[i]).Should().BeTrue();
        for (var i = 8; i < 108; i++)
            pump.TryEnqueue(Buffered[i]).Should().BeFalse();

        var dispatched = 0;
        long end = 0, stamp = -1;
        var endThread = 0;
        var held = new HeldHandler();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pump.Start(_ =>
        {
            var n = ++dispatched;
            if (n == 8)
                return held.Hold();

            if (n == 9)
            {
                stamp = pump.DroppedBeforeCurrentEvent;
            }
            else if (n == 16)
            {
                end = GC.GetAllocatedBytesForCurrentThread();
                endThread = Environment.CurrentManagedThreadId;
                done.TrySetResult();
            }

            return ValueTask.CompletedTask;
        });
        await held.Parked.Task.WaitAsync(Bound);
        for (var i = 108; i < 116; i++)
            pump.TryEnqueue(Buffered[i]).Should().BeTrue();

        held.Release();
        await done.Task.WaitAsync(Bound);

        using (new AssertionScope())
        {
            endThread.Should().Be(held.ResumedThread, "premise: the window never left the consumer's thread");
            stamp.Should().Be(100, "the first event accepted after the overflow carries the hundred refusals before it");
        }

        return end - held.ResumedAt;
    }

    /// <summary>
    /// The handler that parks the consumer: a value task whose completion the test owns. The consumer's await reports
    /// itself through <see cref="OnCompleted"/>, so <see cref="Parked"/> completes only once the consumer can resume
    /// through this source and no other way. Its first act on resuming is <see cref="GetResult"/>, on the thread it
    /// resumed on, which reads the counter there.
    /// </summary>
    /// <remarks>
    /// The window used to open inside an async handler after its own await, and close on whichever thread the consumer
    /// then ran on. Two things leaked into it that were not the pump's; in 20 processes of 400 windows each, each was
    /// seen a few times. The handler's task completing resumed the consumer inline on that thread: 5 windows read 32
    /// bytes. A window forced onto a thread started for it read 32 bytes every time, and none once the thread's current
    /// task had been read there before the window opened. The evidence points to the runtime paying those bytes on a
    /// thread's first such read; the object itself was not identified. And when the handler's task completed before
    /// the consumer had awaited it, the consumer went on on its own thread and the window closed on a thread it had not
    /// opened on: 3 windows did, and a pause between the handler's return and the consumer's await made every window
    /// do it. Here the window opens after the consumer has resumed and on its thread, so neither can reach it: with the
    /// same pause, and with the window forced onto a new thread, it reads 0 bytes on one thread.
    /// </remarks>
    private sealed class HeldHandler : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core = new() { RunContinuationsAsynchronously = true };

        public TaskCompletionSource Parked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long ResumedAt { get; private set; }

        public int ResumedThread { get; private set; }

        public ValueTask Hold() => new(this, _core.Version);

        public void Release() => _core.SetResult(true);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            Parked.TrySetResult();
        }

        public void GetResult(short token)
        {
            _core.GetResult(token);
            ResumedAt = GC.GetAllocatedBytesForCurrentThread();
            ResumedThread = Environment.CurrentManagedThreadId;
        }
    }
}
