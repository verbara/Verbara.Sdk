using System.Collections.Concurrent;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Sessions.Tests;

/// <summary>
/// No save the package waits for needs its caller's thread: a thread that runs a single-threaded
/// <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on <see cref="SessionStoreBase.SaveBatchAsync"/>
/// does not hang, and what the session manager does after a save runs while the thread that raised the change is busy. A
/// caller that awaits instead of blocking still resumes on its own context.
/// </summary>
/// <remarks>
/// The store is a custom one whose save finishes <see cref="Latency"/> after it was asked for, off every context, so the
/// await of it goes asynchronous and no test passes on the defect by luck. Every wait is bounded by <see cref="Bound"/> and
/// ends on its signal.
/// </remarks>
public sealed class BlockedCallerTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>How long one save takes.</summary>
    private static readonly TimeSpan Latency = TimeSpan.FromMilliseconds(100);

    [Fact]
    public async Task SaveBatchAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        using var context = new ValvedSingleThreadContext();
        var store = new CustomStore(context, Latency);

        var blocking = await BlockingCall.OnAsync(context, () => store.SaveBatchAsync(Sessions(), CancellationToken.None).AsTask(), Bound);

        using (new AssertionScope())
        {
            blocking.Should().Be(CompletedOffTheContext);
            store.Saved.Should().Equal(["s1", "s2", "s3"], "the batch saves every session, in order");
            store.MostAtOnce.Should().Be(1, "the batch saves one session at a time");
        }
    }

    /// <summary>
    /// Where the store's own code starts. The first save starts on the caller's context, and so does each one after a save
    /// that completed at once; after a save that waited, the batch has left the context and the rest start off it.
    /// </summary>
    [Theory]
    [InlineData(100, "on, off, off")]
    [InlineData(0, "on, on, on")]
    public async Task SaveBatchAsync_ShouldLeaveTheCallersContext_OnceASaveHasWaited(int saveMilliseconds, string expected)
    {
        using var context = new ValvedSingleThreadContext();
        var store = new CustomStore(context, TimeSpan.FromMilliseconds(saveMilliseconds));

        await BlockingCall.AwaiterResumesOnAsync(context, () => store.SaveBatchAsync(Sessions(), CancellationToken.None).AsTask(), Bound);
        context.Close();

        string.Join(", ", store.StartedOnTheCallersSide.Select(on => on ? "on" : "off")).Should().Be(expected);
    }

    /// <summary>
    /// The same for a caller that has no context and runs on a <see cref="TaskScheduler"/> of its own, which an await
    /// returns to in the same way: the batch leaves the scheduler once a save has waited.
    /// </summary>
    [Theory]
    [InlineData(100, "on, off, off")]
    [InlineData(0, "on, on, on")]
    public async Task SaveBatchAsync_ShouldLeaveTheCallersTaskScheduler_OnceASaveHasWaited(int saveMilliseconds, string expected)
    {
        var scheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        var store = new CustomStore(context: null, TimeSpan.FromMilliseconds(saveMilliseconds), scheduler);

        var batch = Task.Factory.StartNew(
            () => store.SaveBatchAsync(Sessions(), CancellationToken.None).AsTask(),
            TestContext.Current.CancellationToken, TaskCreationOptions.None, scheduler).Unwrap();
        await batch.WaitAsync(Bound, TestContext.Current.CancellationToken);

        string.Join(", ", store.StartedOnTheCallersSide.Select(on => on ? "on" : "off")).Should().Be(expected);
    }

    /// <summary>
    /// A change raised on a busy single-threaded context whose save then fails: the manager reports the failure while that
    /// thread is still busy, not once it is free.
    /// </summary>
    [Fact]
    public async Task PersistAsync_ShouldLogTheFailure_WhenTheThreadThatRaisedTheChangeIsBusy()
    {
        var store = new PendingStore();
        var log = new ErrorSignal();
        await using var server = new VerbaraServer(Substitute.For<IAmiConnection>(), NullLogger<VerbaraServer>.Instance);
        await using var sut = new CallSessionManager(Options.Create(new SessionOptions()), log, store);
        sut.AttachToServer(server, "srv-1");
        using var context = new ValvedSingleThreadContext();
        var busy = new ThreadHold();
        context.Post(_ =>
        {
            server.Channels.OnNewChannel("a-1", "PJSIP/100-a-1", ChannelState.Ring, linkedId: "L-1");
            // Longer than the wait for the report, so it is the report that is judged and never the hold.
            busy.Hold(Bound * 3);
        }, null);
        await busy.Held.WaitAsync(Bound, TestContext.Current.CancellationToken);
        store.Asked.Should().Be(1, "premise: the change was handed to the store, and its save is pending");

        store.Fail(new InvalidOperationException("the database is gone"));
        var reportedWhileBusy = await log.ReportedWithinAsync(Bound);
        busy.Release();
        context.Close();

        reportedWhileBusy.Should().BeTrue("the report of a failed save does not wait for the thread that raised the change");
    }

    // ── The other side, and the control ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The guard of the other side: a caller on a single-threaded context that awaits the batch, rather than blocking on
    /// it, resumes on its own context, as any await does.
    /// </summary>
    [Fact]
    public async Task SaveBatchAsync_ShouldResumeTheCallersAwaitOnItsContext_WhenAnAsyncCallerAwaitsIt()
    {
        using var context = new ValvedSingleThreadContext();
        var store = new CustomStore(context, Latency);

        var onContext = await BlockingCall.AwaiterResumesOnAsync(context, () => store.SaveBatchAsync(Sessions(), CancellationToken.None).AsTask(), Bound);
        context.Close();

        onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
    }

    /// <summary>
    /// The control of the blocking test: the same blocking batch, from a thread that has no
    /// <see cref="SynchronizationContext"/>, completes. A hang would belong to the context, not to blocking as such.
    /// </summary>
    [Fact]
    public async Task SaveBatchAsync_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        var store = new CustomStore(context: null, Latency);

        var blocking = await BlockingCall.WithoutAContextAsync(() => store.SaveBatchAsync(Sessions(), CancellationToken.None).AsTask(), Bound);

        blocking.Should().Be(CompletedOffTheContext, "there is no context to resume on");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The call returned within the bound, and no step of it was posted to the context of the blocked thread.</summary>
    private static readonly BlockingCall CompletedOffTheContext =
        new(Done: true, PostedWhileBlocked: false, BlockingCall.Returned);

    private static CallSession[] Sessions() =>
        [.. Enumerable.Range(1, 3).Select(n => new CallSession($"s{n}", $"l{n}", "srv-1", CallDirection.Inbound))];

    /// <summary>
    /// A custom store that awaits its own work off every context and records whether each save started on the caller's
    /// context or scheduler.
    /// </summary>
    private sealed class CustomStore(SynchronizationContext? context, TimeSpan latency, TaskScheduler? scheduler = null) : SessionStoreBase
    {
        private readonly ConcurrentQueue<string> _saved = new();
        private readonly ConcurrentQueue<bool> _startedOnTheCallersSide = new();
        private readonly ConcurrentQueue<int> _runningAtEachStart = new();
        private int _running;

        public IReadOnlyList<string> Saved => [.. _saved];

        public IReadOnlyList<bool> StartedOnTheCallersSide => [.. _startedOnTheCallersSide];

        public int MostAtOnce => _runningAtEachStart.Max();

        public override async ValueTask SaveAsync(CallSession session, CancellationToken ct)
        {
            _startedOnTheCallersSide.Enqueue(
                (context is not null && SynchronizationContext.Current == context)
                || (scheduler is not null && TaskScheduler.Current == scheduler));
            _runningAtEachStart.Enqueue(Interlocked.Increment(ref _running));
            if (latency > TimeSpan.Zero)
            {
                // fence-allow: SIMULATED-WORK — the time a save takes, so the batch's await of it is pending when it ends
                await Task.Delay(latency, ct).ConfigureAwait(false);
            }

            _saved.Enqueue(session.SessionId);
            Interlocked.Decrement(ref _running);
        }

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }

    /// <summary>A store whose saves stay pending until the test fails them.</summary>
    private sealed class PendingStore : SessionStoreBase
    {
        private readonly TaskCompletionSource _save = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public void Fail(Exception failure) => _save.TrySetException(failure);

        public override ValueTask SaveAsync(CallSession session, CancellationToken ct)
        {
            Interlocked.Increment(ref _asked);
            return new ValueTask(_save.Task);
        }

        public override ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct) =>
            ValueTask.FromResult<CallSession?>(null);
    }

    /// <summary>A logger that signals the manager's first Error line.</summary>
    private sealed class ErrorSignal : ILogger<CallSessionManager>
    {
        private readonly TaskCompletionSource _reported = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> ReportedWithinAsync(TimeSpan bound)
        {
            try
            {
                await _reported.Task.WaitAsync(bound);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                _reported.TrySetResult();
        }
    }
}
