using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Outbound;
using Verbara.Sdk.Enums;

namespace Verbara.Sdk.Hosting.Tests;

/// <summary>
/// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on the start
/// or the stop of an SDK hosted service does not hang: no await of a hosted service resumes on the caller's context, so
/// nothing the call needs is posted to the thread that is blocked waiting for it. A caller that awaits instead of blocking
/// still resumes on its own context.
/// </summary>
/// <remarks>
/// Unless a row says otherwise, what each service starts and stops is a substitute that finishes <see cref="Latency"/> after it was asked to, off every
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

    /// <summary>
    /// The start of the ARI service over the SDK's own client, whose peer answers the upgrade late: neither the service nor
    /// the client needs the blocked thread.
    /// </summary>
    [Fact]
    public async Task AriConnectionHostedServiceStartAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithTheSdksClient()
    {
        using var asterisk = LateAsterisk(out var baseUrl);
        var events = ServeEventsAsync(asterisk);
        await using var client = Client(baseUrl);
        var sut = new AriConnectionHostedService(client);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StartAsync(CancellationToken.None), Bound);

        using (new AssertionScope())
        {
            blocking.Should().Be(CompletedOffTheContext);
            client.State.Should().Be(AriConnectionState.Connected);
        }

        await client.DisconnectAsync(TestContext.Current.CancellationToken);
        await events.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    /// <summary>The stop of the ARI service over the SDK's own connected client, whose peer answers the close late.</summary>
    [Fact]
    public async Task AriConnectionHostedServiceStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithTheSdksClient()
    {
        using var asterisk = LateAsterisk(out var baseUrl);
        var events = ServeEventsAsync(asterisk);
        await using var client = Client(baseUrl);
        var sut = new AriConnectionHostedService(client);
        await sut.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        client.State.Should().Be(AriConnectionState.Connected, "premise: there is a connection to stop");
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StopAsync(CancellationToken.None), Bound);

        using (new AssertionScope())
        {
            blocking.Should().Be(CompletedOffTheContext);
            client.State.Should().Be(AriConnectionState.Disconnected);
        }

        await events.WaitAsync(Bound, TestContext.Current.CancellationToken);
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

    /// <summary>
    /// The stop of the audio service when nobody ever connected: each server still waits for its accept loop to end, so the
    /// stop is not over at once.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AriAudioHostedServiceStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithNoStream(bool withWebSocket)
    {
        var options = AudioOptions();
        await using var audioSocket = new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);
        await using var webSocket = new WebSocketAudioServer(options, NullLogger<WebSocketAudioServer>.Instance);
        var sut = new AriAudioHostedService(audioSocket, withWebSocket ? webSocket : null);
        await sut.StartAsync(TestContext.Current.CancellationToken);
        audioSocket.IsRunning.Should().BeTrue("premise: there is a server to stop");
        webSocket.IsRunning.Should().Be(withWebSocket, "premise: the service runs the servers it was given");
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StopAsync(CancellationToken.None), Bound);

        using (new AssertionScope())
        {
            blocking.Should().Be(CompletedOffTheContext);
            audioSocket.IsRunning.Should().BeFalse("the service stopped the AudioSocket server");
            webSocket.IsRunning.Should().BeFalse("the service stopped the WebSocket server, if it ran one");
        }
    }

    /// <summary>The stop of the audio service while a call streams to it: the stop waits for the stream to end.</summary>
    [Fact]
    public async Task AriAudioHostedServiceStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithALiveStream()
    {
        var options = AudioOptions();
        options.AudioSocketPort = FreeLoopbackPort();
        await using var audioSocket = new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);
        var sut = new AriAudioHostedService(audioSocket);
        var announced = new TaskCompletionSource<IAudioStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = audioSocket.OnStreamConnected.Subscribe(stream => announced.TrySetResult(stream));
        await sut.StartAsync(TestContext.Current.CancellationToken);
        using var call = await IdentifiedCallAsync(options.AudioSocketPort);
        await announced.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        audioSocket.ActiveStreamCount.Should().Be(1, "premise: the call streams to the server");
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StopAsync(CancellationToken.None), Bound);

        using (new AssertionScope())
        {
            blocking.Should().Be(CompletedOffTheContext);
            audioSocket.ActiveStreamCount.Should().Be(0, "the stop ended the stream");
        }
    }

    /// <summary>
    /// The same stop over a WebSocket stream, whose far end answers the server's close late: the service's wait for the
    /// WebSocket server goes asynchronous too.
    /// </summary>
    [Fact]
    public async Task AriAudioHostedServiceStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithALiveWebSocketStream()
    {
        var options = AudioOptions();
        options.WebSocketPort = FreeLoopbackPort();
        options.MediaStartTimeout = TimeSpan.Zero;
        await using var audioSocket = new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);
        await using var webSocket = new WebSocketAudioServer(options, NullLogger<WebSocketAudioServer>.Instance);
        var sut = new AriAudioHostedService(audioSocket, webSocket);
        var announced = new TaskCompletionSource<IAudioStream>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = webSocket.OnStreamConnected.Subscribe(stream => announced.TrySetResult(stream));
        await sut.StartAsync(TestContext.Current.CancellationToken);
        using var call = new ClientWebSocket();
        await call.ConnectAsync(new Uri($"ws://127.0.0.1:{options.WebSocketPort}/channel-1"), TestContext.Current.CancellationToken);
        await announced.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        webSocket.ActiveStreamCount.Should().Be(1, "premise: the call streams to the server");
        var farEnd = AnswerTheCloseLateAsync(call);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockingCall.OnAsync(context, () => sut.StopAsync(CancellationToken.None), Bound);

        using (new AssertionScope())
        {
            blocking.Should().Be(CompletedOffTheContext);
            webSocket.ActiveStreamCount.Should().Be(0, "the stop ended the stream");
        }

        // A stop that hung is released by the context's disposal, and the far end's read ends with it.
        context.Dispose();
        await farEnd.WaitAsync(Bound, TestContext.Current.CancellationToken);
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

    /// <summary>A loopback port nobody listens on at this moment, for a server that does not report the one it bound.</summary>
    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>The Asterisk side of an ARI client, on loopback.</summary>
    private static HttpListener LateAsterisk(out string baseUrl)
    {
        baseUrl = $"http://127.0.0.1:{FreeLoopbackPort()}";
        var asterisk = new HttpListener();
        asterisk.Prefixes.Add(baseUrl + "/");
        asterisk.Start();
        return asterisk;
    }

    /// <summary>Answers one events upgrade, and then the close of that connection, each after <see cref="Latency"/>.</summary>
    private static async Task ServeEventsAsync(HttpListener asterisk)
    {
        var request = await asterisk.GetContextAsync().ConfigureAwait(false);
        await LateAsync().ConfigureAwait(false);
        var events = await request.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
        using var socket = events.WebSocket;
        await AnswerTheCloseLateAsync(socket).ConfigureAwait(false);
    }

    private static AriClient Client(string baseUrl) =>
        new(Options.Create(new AriClientOptions
        {
            BaseUrl = baseUrl,
            Username = "u",
            Password = "p",
            Application = "test-app",
            AutoReconnect = false,
        }), NullLogger<AriClient>.Instance);

    /// <summary>Reads until the server closes or drops the connection, and answers a close after <see cref="Latency"/>.</summary>
    private static async Task AnswerTheCloseLateAsync(WebSocket call)
    {
        var buffer = new byte[1024];
        try
        {
            WebSocketReceiveResult received;
            do
                received = await call.ReceiveAsync(buffer, CancellationToken.None).ConfigureAwait(false);
            while (received.MessageType != WebSocketMessageType.Close);

            await LateAsync().ConfigureAwait(false);
            await call.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // The server dropped the connection without a close handshake: the call is over all the same.
        }
    }

    /// <summary>A call's far end: connects as Asterisk does and sends the identification frame.</summary>
    private static async Task<TcpClient> IdentifiedCallAsync(int port)
    {
        var call = new TcpClient();
        await call.ConnectAsync(IPAddress.Loopback, port, TestContext.Current.CancellationToken);
        byte[] identification = [(byte)AudioFrameType.Uuid, 0, 16, .. Guid.NewGuid().ToByteArray(bigEndian: true)];
        await call.GetStream().WriteAsync(identification, TestContext.Current.CancellationToken);
        return call;
    }
}
