using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Verbara.Sdk.Agi.Hosting;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Agi.Server;
using Verbara.Sdk.Agi.Tests.TestSupport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Tests.Shared.Threading;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// What a FastAGI server owes a thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread
/// does. A stop blocked on from that thread completes, whether or not the server was started there. A server started there
/// asks its mapping strategy and runs its scripts elsewhere, so it needs nothing from that thread to serve, and one
/// connection, whatever it blocks on, keeps no other waiting.
/// </summary>
public sealed class FastAgiServerBlockedCallerTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static readonly byte[] Request =
        "agi_network: yes\nagi_network_script: probe\nagi_request: agi://host/probe\nagi_channel: PJSIP/1\n\n"u8.ToArray();

    // ── Stopping ────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("StopAsync")]
    [InlineData("DisposeAsync")]
    [InlineData("AgiHostedService.StopAsync")]
    public async Task Stop_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWhileAScriptRuns(string stop)
    {
        var script = new Probe(_ => { }, parksUntilCancelled: true);
        await using var server = NewServer(script);
        await server.StartAsync(TestContext.Current.CancellationToken);
        using var peer = await ConnectAsync(server.BoundPort);
        await script.Entered(1).WaitAsync(Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => stop switch
        {
            "StopAsync" => server.StopAsync().AsTask(),
            "DisposeAsync" => server.DisposeAsync().AsTask(),
            _ => new AgiHostedService(server).StopAsync(CancellationToken.None),
        }, Bound);

        ShouldHaveCompleted(blocking);
        server.State.Should().Be(AgiServerState.Stopped);
    }

    [Fact]
    public async Task StopAsync_ShouldComplete_WhenTheThreadThatStartedTheServerBlocksOnIt()
    {
        await using var server = NewServer(new Probe(_ => { }));
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () =>
        {
            Start(server);
            return server.StopAsync().AsTask();
        }, Bound);

        ShouldHaveCompleted(blocking);
        server.State.Should().Be(AgiServerState.Stopped);
    }

    // ── Serving ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Script_ShouldRunOffTheContext_WhenTheServerWasStartedOnIt()
    {
        using var context = new ValvedSingleThreadContext();
        var script = new Probe(_ => { });
        await using var server = NewServer(script);
        await StartOnAsync(context, server);

        using var peer = await ConnectAsync(server.BoundPort);
        await script.Entered(1).WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            script.ResolvedOn.Should().Equal([null], "the strategy is asked once, off the context the server was started on");
            script.RanOn.Should().Equal([null], "the script runs once, off that context");
        }
    }

    /// <summary>
    /// A connection that was already waiting when the server started, its request complete: nothing on its way to the
    /// script has to wait, so only the server's own hand-off keeps it off the starting thread.
    /// </summary>
    [Fact]
    public async Task Connection_ShouldBeServedOffTheContext_WhenItWaitedBeforeTheServerStartedOnIt()
    {
        using var context = new ValvedSingleThreadContext();
        var script = new Probe(_ => { });
        var log = new HandlerLogger(_ => { });
        await using var server = NewServer(script, log);
        using var waiting = await WaitingConnection.CreateAsync();
        var acceptedOn = new ConcurrentQueue<SynchronizationContext?>();
        server.AcceptOverride = waiting.ThenPark(() => acceptedOn.Enqueue(SynchronizationContext.Current));

        await StartOnAsync(context, server);
        await script.Entered(1).WaitAsync(Bound, TestContext.Current.CancellationToken);

        using (new AssertionScope())
        {
            acceptedOn.First().Should().BeNull("the accept loop does not run on the thread that starts the server");
            log.HandledOn.Should().Equal([null], "the connection is handled off the context");
            script.RanOn.Should().Equal([null], "and so is its script");
        }
    }

    [Fact]
    public async Task Script_ShouldRun_WhenTheThreadThatStartedTheServerIsBlocked()
    {
        using var context = new ValvedSingleThreadContext();
        var script = new Probe(_ => { });
        await using var server = NewServer(script);
        await StartOnAsync(context, server);
        var busy = new ThreadHold();
        context.Post(_ => busy.Hold(Bound + Bound), null);
        await busy.Held.WaitAsync(Bound, TestContext.Current.CancellationToken);

        try
        {
            using var peer = await ConnectAsync(server.BoundPort);
            (await CompletesAsync(script.Entered(1))).Should().BeTrue("serving a connection needs nothing from the thread that started the server");
        }
        finally
        {
            busy.Free();
        }
    }

    [Fact]
    public async Task Scripts_ShouldOverlap_WhenTheServerWasStartedOnASingleThreadedContext()
    {
        using var context = new ValvedSingleThreadContext();
        var held = new ThreadHold();
        var script = new Probe(_ => held.Hold(Bound + Bound));
        await using var server = NewServer(script);
        await StartOnAsync(context, server);

        try
        {
            using var first = await ConnectAsync(server.BoundPort);
            using var second = await ConnectAsync(server.BoundPort);
            (await CompletesAsync(script.Entered(2))).Should().BeTrue("both scripts are running before either is released");
        }
        finally
        {
            held.Free();
        }
    }

    /// <summary>
    /// A connection whose handling blocks its thread before its first asynchronous step, as a script that runs
    /// synchronously does when its request is already there. The logger stands for it, because the server calls it at that
    /// same point on every connection.
    /// </summary>
    [Fact]
    public async Task Accept_ShouldGoOn_WhenAConnectionBlocksTheThreadThatHandlesIt()
    {
        var held = new ThreadHold();
        await using var server = NewServer(new Probe(_ => { }), new HandlerLogger(_ => held.Hold(Bound + Bound)));
        using var waiting = await WaitingConnection.CreateAsync();
        var acceptedAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepts = 0;
        server.AcceptOverride = waiting.ThenPark(() =>
        {
            if (Interlocked.Increment(ref accepts) == 2)
                ThreadHold.Signal(acceptedAgain);
        });

        // Off the test's own thread: a server that handled the connection inline would hold it inside the start.
        var started = Task.Run(async () => await server.StartAsync(), TestContext.Current.CancellationToken);
        try
        {
            (await CompletesAsync(acceptedAgain.Task)).Should().BeTrue("the server asks for the next connection while this one is blocked");
            (await CompletesAsync(held.Held)).Should().BeTrue("premise: the first connection's handling is blocked, and nothing releases it yet");
        }
        finally
        {
            held.Free();
            await started.WaitAsync(Bound, TestContext.Current.CancellationToken);
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    private static FastAgiServer NewServer(Probe script, ILogger<FastAgiServer>? logger = null) =>
        new(0, script, logger ?? NullLogger<FastAgiServer>.Instance);

    /// <summary>Starts the server on the thread that calls this; the start has no asynchronous step of its own.</summary>
    private static void Start(FastAgiServer server)
    {
        var start = server.StartAsync();
        if (!start.IsCompletedSuccessfully)
            throw new InvalidOperationException("premise: the start completes on the thread that calls it");
        start.GetAwaiter().GetResult();
    }

    private static Task StartOnAsync(ValvedSingleThreadContext context, FastAgiServer server)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            try
            {
                Start(server);
                started.TrySetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                started.TrySetException(ex);
            }
        }, null);
        return started.Task.WaitAsync(Bound);
    }

    /// <summary>Connects, and sends the request only once the server is waiting for it.</summary>
    private static async Task<TcpClient> ConnectAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Bound);
        _ = LateAgiPeer.LateAsync(async () => await client.GetStream().WriteAsync(Request));
        return client;
    }

    private static async Task<bool> CompletesAsync(Task signal)
    {
        try
        {
            await signal.WaitAsync(Bound);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static void ShouldHaveCompleted(BlockingCall blocking)
    {
        using (new AssertionScope())
        {
            blocking.Done.Should().BeTrue("the stop completes without the thread that is blocked on it");
            blocking.PostedWhileBlocked.Should().BeFalse("nothing the stop needed was posted to the blocked thread's context");
            blocking.Outcome.Should().Be(BlockingCall.Returned);
        }
    }

    /// <summary>A mapping strategy that answers every request with itself, a script; both record the context they are called on.</summary>
    private sealed class Probe(Action<IAgiRequest> body, bool parksUntilCancelled = false) : IMappingStrategy, IAgiScript
    {
        private readonly TaskCompletionSource[] _entered =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
        ];
        private int _runs;

        public ConcurrentQueue<SynchronizationContext?> ResolvedOn { get; } = new();

        public ConcurrentQueue<SynchronizationContext?> RanOn { get; } = new();

        /// <summary>Completes once <paramref name="runs"/> runs of the script have begun.</summary>
        public Task Entered(int runs) => _entered[runs - 1].Task;

        public IAgiScript? Resolve(IAgiRequest request)
        {
            ResolvedOn.Enqueue(SynchronizationContext.Current);
            return this;
        }

        public async ValueTask ExecuteAsync(IAgiChannel channel, IAgiRequest request, CancellationToken cancellationToken = default)
        {
            RanOn.Enqueue(SynchronizationContext.Current);

            // A callback that is still running when the stop awaits the cancellation it asked for.
            // fence-allow: SIMULATED-WORK — what the script does when it is cancelled
            using var registration = cancellationToken.Register(static () => Thread.Sleep(LateAgiPeer.Latency));
            ThreadHold.Signal(_entered[Interlocked.Increment(ref _runs) - 1]);
            body(request);
            if (parksUntilCancelled)
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false); // fence-allow: GUARD-TIMEOUT — ends with the server's token
        }
    }

    /// <summary>A server logger that records the context each accepted connection is handled on, then runs <paramref name="onAccepted"/> there.</summary>
    private sealed class HandlerLogger(Action<string?> onAccepted) : ILogger<FastAgiServer>
    {
        public ConcurrentQueue<SynchronizationContext?> HandledOn { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name != "ConnectionAccepted")
                return;

            HandledOn.Enqueue(SynchronizationContext.Current);
            onAccepted(eventId.Name);
        }
    }

    /// <summary>An accepted connection whose complete request has already arrived.</summary>
    private sealed class WaitingConnection(TcpClient peer, TcpClient accepted) : IDisposable
    {
        private int _accepts;

        public static async Task<WaitingConnection> CreateAsync()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peer = new TcpClient();
            await peer.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port).WaitAsync(Bound);
            await peer.GetStream().WriteAsync(Request);
            var accepted = await listener.AcceptTcpClientAsync().WaitAsync(Bound);

            // Returns once there is something to read, and the request was written in one piece.
            await accepted.Client.ReceiveAsync(Memory<byte>.Empty).AsTask().WaitAsync(Bound);
            return new WaitingConnection(peer, accepted);
        }

        /// <summary>An accept that hands this connection over at once, then none; <paramref name="onAccept"/> runs on every call.</summary>
        public Func<CancellationToken, ValueTask<TcpClient>> ThenPark(Action onAccept) => token =>
        {
            onAccept();
            return Interlocked.Increment(ref _accepts) == 1
                ? ValueTask.FromResult(accepted)
                : AcceptedClients.ParkUntilCancelledAsync(token);
        };

        public void Dispose()
        {
            peer.Dispose();
            accepted.Dispose();
        }
    }
}
