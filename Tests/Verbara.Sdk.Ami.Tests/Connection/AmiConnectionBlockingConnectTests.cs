using System.Collections.Concurrent;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Enums;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ami.Tests.Connection;

/// <summary>
/// A pin of today's behaviour, not a contract: a thread that runs a single-threaded <see cref="SynchronizationContext"/>,
/// as a UI thread does, and blocks on <see cref="AmiConnection.ConnectAsync"/> with no loss in progress, hangs. The
/// connect resumes its awaits on the context it was called from, so its next step is posted to the very thread that is
/// blocked waiting for it. When the connect learns not to need the caller's context, the first test is expected to go
/// red and be rewritten to say the call completes.
/// </summary>
/// <remarks>
/// <para>
/// The hang is shown by construction, not by a window: the context records a callback posted to it while the thread is
/// still running the blocking call. That callback cannot run until the call returns, and the call cannot return until
/// the callback runs. The test then opens a valve that runs what is posted on the thread pool instead, and the same
/// call completes and logs in: the blocked thread was all it lacked. The second test is the control: the same blocking
/// call from a thread with no context completes.
/// </para>
/// <para>
/// Each peer is an in-memory <see cref="PipedSocket"/> that completes the login. Every wait is bounded by
/// <see cref="Bound"/> and ends on its signal; no thread is left blocked when a test ends.
/// </para>
/// </remarks>
public sealed class AmiConnectionBlockingConnectTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ConnectAsync_ShouldNeedTheBlockedThread_WhenAThreadWithASingleThreadedContextBlocksOnItWithNoLoss()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets);
        var loggedIn = LogInNextPeerAsync(sockets, peerCts.Token);
        using var context = new ValvedSingleThreadContext();
        var blocked = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

        context.Post(_ =>
        {
            try
            {
                connection.ConnectAsync().AsTask().GetAwaiter().GetResult();
                blocked.TrySetResult(null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                blocked.TrySetResult(ex);
            }
        }, null);

        var starved = await CompletesWithinBoundAsync(context.PostedWhileBusy);
        var doneWhileStarved = blocked.Task.IsCompleted;
        var stateWhileStarved = connection.State;

        context.OpenValve();
        var doneAfterValve = await CompletesWithinBoundAsync(blocked.Task);
        var outcome = doneAfterValve ? Describe(await blocked.Task) : StillBlocked;
        var peerLoggedIn = await CompletesWithinBoundAsync(loggedIn);
        context.Close();

        using (new AssertionScope())
        {
            starved.Should().BeTrue(
                "the blocking connect posts its next step to the context whose only thread is blocked on that connect");
            doneWhileStarved.Should().BeFalse("the call cannot return while the step it needs waits for the blocked thread");
            stateWhileStarved.Should().Be(AmiConnectionState.Connecting, "the attempt is in flight, stopped at its own await");
            doneAfterValve.Should().BeTrue("once what is posted runs elsewhere, the same call completes: the blocked thread was all it lacked");
            outcome.Should().Be(Returned, "the call logs in once it can resume");
            peerLoggedIn.Should().BeTrue("the peer completes the login");
            connection.State.Should().Be(AmiConnectionState.Connected);
        }
    }

    /// <summary>
    /// The control of the pin above: the same blocking call, from a thread that has no
    /// <see cref="SynchronizationContext"/>, completes. The hang belongs to the context, not to blocking as such.
    /// </summary>
    [Fact]
    public async Task ConnectAsync_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        using var peerCts = new CancellationTokenSource(Bound * 2);
        var sockets = new PipedSocketFactory();
        await using var connection = Create(sockets);
        var loggedIn = LogInNextPeerAsync(sockets, peerCts.Token);
        var blocked = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = TestThread.Create(() =>
        {
            try
            {
                connection.ConnectAsync().AsTask().GetAwaiter().GetResult();
                blocked.TrySetResult(null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                blocked.TrySetResult(ex);
            }
        }, "Blocking caller without a context");

        thread.Start();
        var done = await CompletesWithinBoundAsync(blocked.Task);
        var outcome = done ? Describe(await blocked.Task) : StillBlocked;
        var peerLoggedIn = await CompletesWithinBoundAsync(loggedIn);

        using (new AssertionScope())
        {
            done.Should().BeTrue("with no context to resume on, the blocking call completes");
            outcome.Should().Be(Returned, "the call logs in");
            peerLoggedIn.Should().BeTrue("the peer completes the login");
            thread.Join(Bound).Should().BeTrue("the calling thread returns");
            connection.State.Should().Be(AmiConnectionState.Connected);
        }
    }

    private static AmiConnection Create(PipedSocketFactory sockets) =>
        new(Options.Create(new AmiConnectionOptions
        {
            Hostname = "localhost",
            Username = "admin",
            Password = "secret",
            EnableHeartbeat = false,
            AutoReconnect = false,
            // A limit, never a wait: the hang is shown by a signal, and no attempt here runs until it.
            ConnectionTimeout = TimeSpan.FromMinutes(1),
        }), sockets, NullLogger<AmiConnection>.Instance);

    private static Task LogInNextPeerAsync(PipedSocketFactory sockets, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var peer = await sockets.NextAsync(ct);
            await peer.CompleteLoginAsync(ct);
        }, ct);

    private const string Returned = "returned";

    private const string StillBlocked = "still blocked";

    /// <summary>What the blocking call ended with: <see cref="Returned"/>, or the exception's type and message.</summary>
    private static string Describe(Exception? thrown) =>
        thrown is null ? Returned : $"{thrown.GetType().Name}: {thrown.Message}";

    private static async Task<bool> CompletesWithinBoundAsync(Task task)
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

    /// <summary>
    /// A <see cref="SynchronizationContext"/> with one thread of its own, as a UI thread has: everything posted to it runs
    /// on that thread, in order. It records a callback posted while the thread is still running an earlier one, and it
    /// has a valve: once opened, what is queued and what is posted afterwards runs on the thread pool instead, so a test
    /// can release a thread that is blocked on work that waits for it.
    /// </summary>
    private sealed class ValvedSingleThreadContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly TaskCompletionSource _postedWhileBusy = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TestThread _thread;
        // Post and OpenValve under one lock, so nothing is queued after the valve has drained the queue.
        private readonly Lock _gate = new();
        private int _busy;
        private int _stopped;
        private bool _valveOpen;

        public ValvedSingleThreadContext()
        {
            _thread = TestThread.Create(Run, "Single-threaded context");
            _thread.Start();
        }

        /// <summary>Completes when a callback is posted while the thread is running an earlier one.</summary>
        public Task PostedWhileBusy => _postedWhileBusy.Task;

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_gate)
            {
                if (_valveOpen)
                {
                    // thread-allow: RUNTIME-DISPATCH — a posted continuation, run as the default context runs it
                    ThreadPool.QueueUserWorkItem(_ => d(state));
                    return;
                }

                if (Volatile.Read(ref _busy) == 1)
                    _postedWhileBusy.TrySetResult();

                if (!_queue.IsAddingCompleted)
                    _queue.TryAdd((d, state));
            }
        }

        public override void Send(SendOrPostCallback d, object? state) =>
            throw new NotSupportedException("Nothing under test sends synchronously to this context.");

        /// <summary>Runs what is queued, and everything posted from now on, on the thread pool.</summary>
        public void OpenValve()
        {
            lock (_gate)
            {
                _valveOpen = true;
                while (_queue.TryTake(out var item))
                {
                    var (callback, state) = item;
                    // thread-allow: RUNTIME-DISPATCH — a posted continuation, run as the default context runs it
                    ThreadPool.QueueUserWorkItem(_ => callback(state));
                }
            }
        }

        /// <summary>
        /// Stops the thread as <see cref="Dispose"/> does, then rethrows what the thread's own body threw. The test calls it
        /// on its success path; <see cref="Dispose"/> never throws, so it cannot replace a failure already in flight.
        /// </summary>
        public void Close()
        {
            Stop();
            _thread.ThrowIfFaulted();
        }

        /// <summary>
        /// Stops the thread once what is queued has run, waiting at most <see cref="Bound"/>. The queue is disposed once the
        /// thread has left it, whether or not its body threw; a thread still blocked is a background thread and is left to
        /// the process. Never throws: the thread's fault is <see cref="Close"/>'s to rethrow.
        /// </summary>
        public void Dispose() => Stop();

        private void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
                return;

            OpenValve();
            _queue.CompleteAdding();
            if (_thread.Wait(Bound))
                _queue.Dispose();
        }

        private void Run()
        {
            SetSynchronizationContext(this);
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
            {
                Volatile.Write(ref _busy, 1);
                try
                {
                    callback(state);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A callback's failure is its own; an unhandled exception here would end the test process.
                }
                finally
                {
                    Volatile.Write(ref _busy, 0);
                }
            }
        }
    }
}
