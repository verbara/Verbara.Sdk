using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Verbara.Sdk.Ami.Connection;
using Verbara.Sdk.Ami.Tests.Connection;
using Verbara.Sdk.Live.Server;
using Verbara.Sdk.Live.Tests.Harness;

namespace Verbara.Sdk.Live.Tests.Server;

/// <summary>
/// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on an
/// awaitable of a <see cref="VerbaraServer"/> or a <see cref="VerbaraServerPool"/> does not hang: no await inside the Live
/// package resumes on the caller's context, so nothing the call needs is posted to the thread that is blocked waiting for
/// it. That holds for starting a server, loading or reconciling its state, originating through it and disposing it, and
/// for adding, removing and disposing a pool's servers. A caller that awaits instead of blocking still resumes on its own
/// context.
/// </summary>
/// <remarks>
/// <para>
/// Each blocking test ends on the call's completion, bounded by <see cref="Bound"/>, with the context's valve shut: what
/// is posted to the context cannot run while its thread is blocked, so a call that needed it would still be running at
/// the bound. The test also reads whether anything was posted to the context while its thread was blocked; the valve is
/// opened only by the context's disposal, which releases a call that hung. The control: the same blocking start from a
/// thread with no context completes.
/// </para>
/// <para>
/// The peer is a <see cref="BootingAsterisk"/> over the in-memory <see cref="PipedSocket"/>, already booted, that answers
/// every action after the login only after <see cref="AnswerLatency"/>: the answer cannot arrive before the call awaits
/// it, so every await on the call's path goes asynchronous and no test passes on the defect by luck. Every wait is bounded
/// by <see cref="Bound"/> and ends on its signal; no thread is left blocked when a test ends.
/// </para>
/// </remarks>
public sealed class BlockedCallerTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>How long the peer takes to answer each action after the login.</summary>
    private static readonly TimeSpan AnswerLatency = TimeSpan.FromMilliseconds(100);

    private const string ServerId = "s1";

    // ── A server ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task StartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var run = await Run.ConnectAsync(Peer());
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => run.Server.StartAsync());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking start completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the start needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the start loads the state");
            run.Server.Queues.GetByName(BootingAsterisk.QueueName).Should().NotBeNull("the load took the peer's queue");
        }
    }

    /// <summary>
    /// The blocking queue reconciliation of a server over a connection that is not an <see cref="AmiConnection"/>, as a
    /// host's adapter or decorator is: the reconciliation asks <c>QueueStatus</c> once, through the interface alone, and
    /// that path completes too.
    /// </summary>
    [Fact]
    public async Task ReconcileQueuesAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItOverAForeignConnection()
    {
        await using var run = await Run.ConnectAsync(Peer());
        await using var server = new VerbaraServer(new PlainAmiConnectionWrapper(run.Connection), NullLogger<VerbaraServer>.Instance)
        {
            TimeProvider = run.Clock,
        };
        await server.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        var askedBefore = run.FirstPeer.Asked("QueueStatus");
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => server.ReconcileQueuesAsync().AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking Queues reconciliation completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the Queues reconciliation needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the peer answers QueueStatus through the wrapper");
            run.FirstPeer.Asked("QueueStatus").Should().Be(askedBefore + 1, "the reconciliation listed QueueStatus once");
        }
    }

    [Fact]
    public async Task RequestInitialStateAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var run = await Run.ConnectAsync(Peer());
        await run.Server.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => run.Server.RequestInitialStateAsync().AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking load completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the load needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the load reads every listing");
            run.FirstPeer.Asked("Status").Should().Be(2, "the start and the load each listed the channels");
        }
    }

    [Theory]
    [InlineData("Channels", "Status")]
    [InlineData("Queues", "QueueStatus")]
    public async Task Reconcile_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(string table, string listing)
    {
        await using var run = await Run.ConnectAsync(Peer());
        await run.Server.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        var askedBefore = run.FirstPeer.Asked(listing);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, table == "Channels"
            ? () => run.Server.ReconcileChannelsAsync().AsTask()
            : () => run.Server.ReconcileQueuesAsync().AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue($"the blocking {table} reconciliation completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse($"nothing the {table} reconciliation needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, $"the peer answers {listing}");
            run.FirstPeer.Asked(listing).Should().Be(askedBefore + 1, $"the reconciliation listed {listing} once");
        }
    }

    [Fact]
    public async Task OriginateAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var run = await Run.ConnectAsync(Peer());
        await run.Server.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();
        OriginateResult? result = null;

        // The lambda's own await leaves the context too: it is the test's code, not the server's, and a resume posted by
        // it would read as the server's.
        var blocking = await BlockOnAsync(context,
            async () => result = await run.Server.OriginateAsync("Local/s@hold", "hold", "s").ConfigureAwait(false));

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking originate completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the originate needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the peer reports the outcome");
            result?.Success.Should().BeTrue("the peer reports Success");
            result?.ChannelId.Should().Be(BootingAsterisk.OriginatedChannel);
        }
    }

    [Fact]
    public async Task DisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var run = await Run.ConnectAsync(Peer());
        await run.Server.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => run.Server.DisposeAsync().AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking disposal completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the disposal needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the disposal releases what the server holds");
        }
    }

    /// <summary>
    /// The blocking disposal of a server whose ARI client closes only after the disposal has asked it to: the wait for it
    /// goes asynchronous, and the disposal still completes.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWhileItsAriClientCloses()
    {
        await using var run = await Run.ConnectAsync(Peer());
        await run.Server.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        var ari = LateClosingAri.SetOn(run.Server);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => run.Server.DisposeAsync().AsTask(), ari.CloseWhenAskedAsync);

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking disposal completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the disposal needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the disposal waits for the ARI client to close");
            ari.Asked.Should().BeTrue("premise: the disposal asked the ARI client to close");
        }
    }

    /// <summary>
    /// The blocking disposal of a server whose ARI client, like a real one, awaits its own close on whatever context it
    /// is called on: the server calls it off the caller's context, so its continuation is not posted to the blocked
    /// thread, and the disposal completes.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWhileAContextCapturingAriClientCloses()
    {
        await using var run = await Run.ConnectAsync(Peer());
        await run.Server.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        var ari = LateClosingAri.SetOn(run.Server, capturesContext: true);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => run.Server.DisposeAsync().AsTask(), ari.CloseWhenAskedAsync);

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking disposal completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("the ARI client's own await did not run on the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the disposal waits for the ARI client to close");
            ari.Asked.Should().BeTrue("premise: the disposal asked the ARI client to close");
        }
    }

    // ── A pool ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AddServerAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var rig = PoolRig.Create(Peer());
        var added = 0;
        rig.Pool.ServerAdded += (_, _) => Interlocked.Increment(ref added);
        using var context = new ValvedSingleThreadContext();
        VerbaraServer? server = null;

        // The lambda's own await leaves the context too: it is the test's code, not the pool's.
        var blocking = await BlockOnAsync(context,
            async () => server = await rig.Pool.AddServerAsync(ServerId, Options()).ConfigureAwait(false));

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking add completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the add needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the add connects and starts the server");
            server.Should().NotBeNull();
            rig.Pool.GetServer(ServerId).Should().BeSameAs(server, "the pool holds the server under its id");
            Volatile.Read(ref added).Should().Be(1, "the add is announced once");
        }
    }

    [Fact]
    public async Task RemoveServerAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var rig = PoolRig.Create(Peer());
        await rig.Pool.AddServerAsync(ServerId, Options(), TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        var removed = 0;
        rig.Pool.ServerRemoved += (_, _) => Interlocked.Increment(ref removed);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => rig.Pool.RemoveServerAsync(ServerId).AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking removal completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the removal needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the removal releases the server and its connection");
            rig.Pool.GetServer(ServerId).Should().BeNull("the pool no longer holds the server");
            Volatile.Read(ref removed).Should().Be(1, "the removal is announced once");
        }
    }

    /// <summary>
    /// The blocking removal of a server whose ARI client closes only after the server's disposal has asked it to: the
    /// pool's wait for that disposal goes asynchronous, and the removal still completes.
    /// </summary>
    [Fact]
    public async Task RemoveServerAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWhileItsServerClosesItsAriClient()
    {
        await using var rig = PoolRig.Create(Peer());
        var server = await rig.Pool.AddServerAsync(ServerId, Options(), TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        var ari = LateClosingAri.SetOn(server);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => rig.Pool.RemoveServerAsync(ServerId).AsTask(), ari.CloseWhenAskedAsync);

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking removal completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the removal needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the removal waits for the server's ARI client to close");
            ari.Asked.Should().BeTrue("premise: the server's disposal asked the ARI client to close");
            rig.Pool.GetServer(ServerId).Should().BeNull("the pool no longer holds the server");
        }
    }

    /// <summary>
    /// The blocking removal of a server whose ARI client, like a real one, awaits its own close on whatever context it is
    /// called on: the removal completes.
    /// </summary>
    [Fact]
    public async Task RemoveServerAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWhileAContextCapturingAriClientCloses()
    {
        await using var rig = PoolRig.Create(Peer());
        var server = await rig.Pool.AddServerAsync(ServerId, Options(), TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        var ari = LateClosingAri.SetOn(server, capturesContext: true);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => rig.Pool.RemoveServerAsync(ServerId).AsTask(), ari.CloseWhenAskedAsync);

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking removal completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("the ARI client's own await did not run on the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the removal waits for the server's ARI client to close");
            ari.Asked.Should().BeTrue("premise: the server's disposal asked the ARI client to close");
            rig.Pool.GetServer(ServerId).Should().BeNull("the pool no longer holds the server");
        }
    }

    [Fact]
    public async Task PoolDisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        await using var rig = PoolRig.Create(Peer());
        await rig.Pool.AddServerAsync(ServerId, Options(), TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockOnAsync(context, () => rig.Pool.DisposeAsync().AsTask());

        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the blocking disposal completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the disposal needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(Returned, "the disposal releases every server");
            rig.Pool.GetServer(ServerId).Should().BeNull("the pool is empty");
        }
    }

    // ── The other side, and the control ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The guard of the other side: a caller on a single-threaded context that awaits the start, rather than blocking on
    /// it, resumes on its own context, as any await does. The server's own awaits leave the context; the caller's do not.
    /// </summary>
    [Fact]
    public async Task StartAsync_ShouldResumeTheCallersAwaitOnItsContext_WhenAnAsyncCallerAwaitsIt()
    {
        await using var run = await Run.ConnectAsync(Peer());
        using var context = new ValvedSingleThreadContext();
        var resumed = new TaskCompletionSource<(bool OnContext, Exception? Thrown)>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The caller's body runs on the context's thread; its own task is observed through resumed.
        context.Post(_ => _ = AwaitOnTheContextAsync(), null);

        var done = await CompletesWithinBoundAsync(resumed.Task);
        var (onContext, thrown) = done ? await resumed.Task : (false, null);

        async Task AwaitOnTheContextAsync()
        {
            try
            {
                await run.Server.StartAsync();
                resumed.TrySetResult((SynchronizationContext.Current == context, null));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                resumed.TrySetResult((SynchronizationContext.Current == context, ex));
            }
        }
        context.Close();

        using (new AssertionScope())
        {
            done.Should().BeTrue("an awaiting caller holds no thread, so its start completes");
            Describe(thrown).Should().Be(Returned, "the start loads the state");
            onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
        }
    }

    /// <summary>
    /// The control of the blocking tests: the same blocking start, from a thread that has no
    /// <see cref="SynchronizationContext"/>, completes. A hang would belong to the context, not to blocking as such.
    /// </summary>
    [Fact]
    public async Task StartAsync_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        await using var run = await Run.ConnectAsync(Peer());
        var blocked = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = TestThread.Create(() =>
        {
            try
            {
                run.Server.StartAsync().GetAwaiter().GetResult();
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

        using (new AssertionScope())
        {
            done.Should().BeTrue("with no context to resume on, the blocking start completes");
            outcome.Should().Be(Returned, "the start loads the state");
            thread.Join(Bound).Should().BeTrue("the calling thread returns");
            run.Server.Queues.GetByName(BootingAsterisk.QueueName).Should().NotBeNull("the load took the peer's queue");
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>What a blocking call did: whether it completed within <see cref="Bound"/>, whether anything was posted to the context while its thread was blocked, and how it ended.</summary>
    private sealed record Blocking(bool Done, bool PostedWhileBlocked, string Outcome);

    /// <summary>
    /// Blocks the context's thread on <paramref name="call"/> and waits, bounded by <see cref="Bound"/>, for it to
    /// complete. The valve stays shut: the context's disposal opens it. <paramref name="whileBlocked"/>, if given, runs on
    /// the test's own thread once the call has been posted, so that what the call waits for completes off that context.
    /// </summary>
    private static async Task<Blocking> BlockOnAsync(ValvedSingleThreadContext context, Func<Task> call,
        Func<Task>? whileBlocked = null)
    {
        var blocked = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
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
        }, null);

        if (whileBlocked is not null)
            await whileBlocked();

        var done = await CompletesWithinBoundAsync(blocked.Task);
        var posted = context.PostedWhileBusy.IsCompleted;
        var outcome = done ? Describe(await blocked.Task) : StillBlocked;
        return new Blocking(done, posted, outcome);
    }

    /// <summary>An Asterisk that has already booted, accepts an originate, and answers each action after the login late.</summary>
    private static BootingAsterisk Peer() => new()
    {
        BootedAtLogin = true,
        OriginateOutcome = "Success",
        AnswerLatency = AnswerLatency,
    };

    private static AmiConnectionOptions Options() => new()
    {
        Hostname = "localhost",
        Username = "admin",
        Password = "secret",
        EnableHeartbeat = false,
        AutoReconnect = false,
        // A limit, never a wait: the hang is shown by the bound, and no attempt here runs until it.
        ConnectionTimeout = TimeSpan.FromMinutes(1),
        DefaultResponseTimeout = TimeSpan.FromMinutes(1),
        DefaultEventTimeout = TimeSpan.FromMinutes(1),
    };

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
    /// An ARI client that closes only once the test has seen the server ask it to: its disposal's task is still running
    /// when the server awaits it, so that await goes asynchronous.
    /// </summary>
    private sealed class LateClosingAri
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Asked => _asked.Task.IsCompleted;

        /// <summary>Attaches a substitute ARI client to the server and returns the handle that closes it.</summary>
        /// <param name="server">The server the client is attached to.</param>
        /// <param name="capturesContext">
        /// Whether the client's disposal awaits its close on the context it is called on, as a real client's bare
        /// <c>await</c> does, instead of handing back the close's task.
        /// </param>
        public static LateClosingAri SetOn(VerbaraServer server, bool capturesContext = false)
        {
            var late = new LateClosingAri();
            var ari = Substitute.For<IAriClient>();
#pragma warning disable CA2012 // NSubstitute setup requires evaluating the ValueTask
            ari.DisposeAsync().Returns(_ =>
            {
                late._asked.TrySetResult();
                return capturesContext ? late.CloseOnCallersContextAsync() : new ValueTask(late._closed.Task);
            });
#pragma warning restore CA2012
            server.SetAriClient(ari);
            return late;
        }

        /// <summary>Awaits the close on the caller's context, which a context-free call does not have.</summary>
        private async ValueTask CloseOnCallersContextAsync()
        {
#pragma warning disable CA2007 // The point: the await resumes on the context the disposal was called on.
            await _closed.Task;
#pragma warning restore CA2007
        }

        /// <summary>Waits, bounded, for the server to ask the client to close, then closes it.</summary>
        public async Task CloseWhenAskedAsync()
        {
            await CompletesWithinBoundAsync(_asked.Task);
            _closed.TrySetResult();
        }
    }

    /// <summary>
    /// A pool whose connection factory hands out one in-memory socket, served by one peer. Disposing it disposes the pool,
    /// then ends the peer.
    /// </summary>
    private sealed class PoolRig : IAsyncDisposable
    {
        private readonly CancellationTokenSource _peerCts = new();
        private Task _served = Task.CompletedTask;

        private PoolRig(PipedSocketFactory sockets) =>
            Pool = new VerbaraServerPool(new AmiConnectionFactory(sockets, NullLoggerFactory.Instance), NullLoggerFactory.Instance);

        public VerbaraServerPool Pool { get; }

        public static PoolRig Create(BootingAsterisk peer)
        {
            var sockets = new PipedSocketFactory();
            var rig = new PoolRig(sockets);
            var ct = rig._peerCts.Token;
            rig._served = Task.Run(async () =>
            {
                try
                {
                    await peer.ServeAsync(await sockets.NextAsync(ct), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // The test is over.
                }
            }, CancellationToken.None);
            return rig;
        }

        public async ValueTask DisposeAsync()
        {
            await Pool.DisposeAsync().AsTask().WaitAsync(Bound);
            await _peerCts.CancelAsync();
            await _served.WaitAsync(Bound);
            _peerCts.Dispose();
        }
    }
}
