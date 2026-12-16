using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Outbound;

namespace Verbara.Sdk.Hosting.Tests;

/// <summary>
/// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on the start
/// or the stop of an SDK hosted service does not hang: no await of a hosted service resumes on the caller's context, so
/// nothing the call needs is posted to the thread that is blocked waiting for it. A caller that awaits instead of blocking
/// still resumes on its own context.
/// </summary>
/// <remarks>
/// What each service starts and stops is a substitute that finishes <see cref="Latency"/> after it was asked to, off every
/// context, so the service's await goes asynchronous and no test passes on the defect by luck. Every wait is bounded by
/// <see cref="Bound"/> and ends on its signal.
/// </remarks>
public sealed class BlockedCallerTests
{
    /// <summary>A hang bound. Every wait ends on its signal long before it; only a defect reaches it.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>How long a connection, a listener or a server takes to start or stop.</summary>
    private static readonly TimeSpan Latency = TimeSpan.FromMilliseconds(100);

    [Fact]
    public async Task AmiConnectionHostedServiceStartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var connection = LateConnection();
        var sut = new AmiConnectionHostedService(connection);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StartAsync(CancellationToken.None), Bound);

        blocking.Should().Be(CompletedOffTheContext);
        await connection.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AmiConnectionHostedServiceStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var connection = LateConnection();
        var sut = new AmiConnectionHostedService(connection);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StopAsync(CancellationToken.None), Bound);

        blocking.Should().Be(CompletedOffTheContext);
        await connection.Received(1).DisconnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AriConnectionHostedServiceStartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var client = LateClient();
        var sut = new AriConnectionHostedService(client);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StartAsync(CancellationToken.None), Bound);

        blocking.Should().Be(CompletedOffTheContext);
        await client.Received(1).ConnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AriConnectionHostedServiceStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var client = LateClient();
        var sut = new AriConnectionHostedService(client);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StopAsync(CancellationToken.None), Bound);

        blocking.Should().Be(CompletedOffTheContext);
        await client.Received(1).DisconnectAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AriOutboundListenerHostedServiceStartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var listener = LateListener();
        var sut = new AriOutboundListenerHostedService(listener);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StartAsync(CancellationToken.None), Bound);

        blocking.Should().Be(CompletedOffTheContext);
        await listener.Received(1).StartAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AriOutboundListenerHostedServiceStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var listener = LateListener();
        var sut = new AriOutboundListenerHostedService(listener);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StopAsync(CancellationToken.None), Bound);

        blocking.Should().Be(CompletedOffTheContext);
        await listener.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerbaraServerHostedServiceStartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var server = LateServer();
        var sut = new VerbaraServerHostedService(server);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StartAsync(CancellationToken.None), Bound);

        blocking.Should().Be(CompletedOffTheContext);
        await server.Received(1).StartAsync(Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The start of the audio service, over both audio servers: each binds its listener at once, so the start has nothing
    /// to wait for.
    /// </summary>
    [Fact]
    public async Task AriAudioHostedServiceStartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt()
    {
        var options = AudioOptions();
        await using var audioSocket = new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);
        await using var webSocket = new WebSocketAudioServer(options, NullLogger<WebSocketAudioServer>.Instance);
        var sut = new AriAudioHostedService(audioSocket, webSocket);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StartAsync(CancellationToken.None), Bound);

        using (new AssertionScope())
        {
            blocking.Should().Be(CompletedOffTheContext);
            audioSocket.IsRunning.Should().BeTrue("the service started the AudioSocket server");
            webSocket.IsRunning.Should().BeTrue("the service started the WebSocket server");
        }
    }

    // ── The other side, and the control ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The guard of the other side: a caller on a single-threaded context that awaits a service's start, rather than
    /// blocking on it, resumes on its own context, as any await does. The service's own awaits leave the context; the
    /// caller's do not.
    /// </summary>
    [Fact]
    public async Task StartAsync_ShouldResumeTheCallersAwaitOnItsContext_WhenAnAsyncCallerAwaitsIt()
    {
        var sut = new AmiConnectionHostedService(LateConnection());
        using var context = new ValvedSingleThreadContext();

        var onContext = await BlockingCall.AwaiterResumesOnAsync(context, () => sut.StartAsync(CancellationToken.None), Bound);
        context.Close();

        onContext.Should().BeTrue("the caller's own await resumes on the context it awaited from");
    }

    /// <summary>
    /// The control of the blocking tests: the same blocking start, from a thread that has no
    /// <see cref="SynchronizationContext"/>, completes. A hang would belong to the context, not to blocking as such.
    /// </summary>
    [Fact]
    public async Task StartAsync_ShouldComplete_WhenAThreadWithoutAContextBlocksOnIt()
    {
        var sut = new AmiConnectionHostedService(LateConnection());

        var blocking = await BlockingCall.WithoutAContextAsync(() => sut.StartAsync(CancellationToken.None), Bound);

        blocking.Should().Be(CompletedOffTheContext, "there is no context to resume on");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The call returned within the bound, and no step of it was posted to the context of the blocked thread.</summary>
    private static readonly BlockingCall CompletedOffTheContext =
        new(Done: true, PostedWhileBlocked: false, BlockingCall.Returned);

    /// <summary>Finishes <see cref="Latency"/> after it is asked for, on a pool thread.</summary>
    private static async Task LateAsync()
    {
        // fence-allow: SIMULATED-WORK — the time a start or a stop takes, so the service's await of it is pending when it ends
        await Task.Delay(Latency).ConfigureAwait(false);
    }

    private static IAmiConnection LateConnection()
    {
        var connection = Substitute.For<IAmiConnection>();
#pragma warning disable CA2012 // NSubstitute setup requires evaluating the ValueTask
        connection.ConnectAsync(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask(LateAsync()));
        connection.DisconnectAsync(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask(LateAsync()));
#pragma warning restore CA2012
        return connection;
    }

    private static IAriClient LateClient()
    {
        var client = Substitute.For<IAriClient>();
#pragma warning disable CA2012 // NSubstitute setup requires evaluating the ValueTask
        client.ConnectAsync(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask(LateAsync()));
        client.DisconnectAsync(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask(LateAsync()));
#pragma warning restore CA2012
        return client;
    }

    private static IAriOutboundListener LateListener()
    {
        var listener = Substitute.For<IAriOutboundListener>();
#pragma warning disable CA2012 // NSubstitute setup requires evaluating the ValueTask
        listener.StartAsync(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask(LateAsync()));
        listener.StopAsync(Arg.Any<CancellationToken>()).Returns(_ => new ValueTask(LateAsync()));
#pragma warning restore CA2012
        return listener;
    }

    private static IVerbaraServer LateServer()
    {
        var server = Substitute.For<IVerbaraServer>();
        server.StartAsync(Arg.Any<CancellationToken>()).Returns(_ => LateAsync());
        return server;
    }

    private static AudioServerOptions AudioOptions() => new()
    {
        ListenAddress = "127.0.0.1",
        AudioSocketPort = 0,
        WebSocketPort = 0,
    };
}
