using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Outbound;
using Verbara.Sdk.Ari.Tests.TestSupport;
using Verbara.Sdk.TestInfrastructure.Wire;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// A thread that runs a single-threaded <see cref="SynchronizationContext"/>, as a UI thread does, and blocks on an
/// awaitable of an ARI audio stream or server does not hang: nothing the call needs is posted to the thread that is blocked
/// waiting for it. That holds for reading a frame that arrives later, writing while the peer is not reading, disposing a
/// stream, and stopping or disposing a server, whether or not that same thread started it.
/// </summary>
/// <remarks>
/// The peers are real connections on loopback. A read or a write tells the test once it has really suspended, and only then
/// does the peer send or read, so the await under test always goes asynchronous. Every wait is bounded by
/// <see cref="BlockedCaller.Bound"/> and ends on its signal.
/// </remarks>
public sealed class AudioStreamBlockedCallerTests
{
    public enum Transport
    {
        AudioSocket,
        WebSocket,
    }

    private static readonly byte[] SentFrame = [1, 2, 3, 4];

    // ── A stream ────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(Transport.AudioSocket)]
    [InlineData(Transport.WebSocket)]
    public async Task ReadFrameAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(Transport transport)
    {
        await using var live = await LiveStream.OpenAsync(transport);
        using var context = new ValvedSingleThreadContext();
        var suspended = NewSignal();
        ReadOnlyMemory<byte> frame = default;

        var blocking = await BlockedCaller.OnAsync(
            context,
            async () =>
            {
                var read = live.Stream.ReadFrameAsync();
                if (!read.IsCompleted)
                    suspended.TrySetResult();

                // The test's own await, so it leaves the context.
                frame = await read.ConfigureAwait(false);
            },
            async () =>
            {
                await BlockedCaller.CompletesWithinBoundAsync(suspended.Task);
                await live.SendFrameAsync(SentFrame);
            });

        using (new AssertionScope())
        {
            suspended.Task.IsCompleted.Should().BeTrue("premise: the read waits for a frame");
            ShouldHaveReturned(blocking, "read");
            frame.ToArray().Should().Equal(SentFrame);
        }
    }

    [Theory]
    [InlineData(Transport.AudioSocket)]
    [InlineData(Transport.WebSocket)]
    public async Task WriteFrameAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWhileThePeerIsNotReading(Transport transport)
    {
        // More than loopback buffers for one connection, so a write suspends long before the last frame.
        const int MaxFrames = 4096;
        await using var live = await LiveStream.OpenAsync(transport, readPaused: true);
        using var context = new ValvedSingleThreadContext();
        var suspended = NewSignal();
        var frame = new byte[60_000];

        var blocking = await BlockedCaller.OnAsync(
            context,
            () =>
            {
                for (var i = 0; i < MaxFrames; i++)
                {
                    var write = live.Stream.WriteFrameAsync(frame);
                    if (write.IsCompleted)
                    {
                        write.GetAwaiter().GetResult();
                        continue;
                    }

                    suspended.TrySetResult();
                    return write.AsTask();
                }

                return Task.CompletedTask;
            },
            async () =>
            {
                await BlockedCaller.CompletesWithinBoundAsync(suspended.Task);
                live.ResumeReading();
            });

        using (new AssertionScope())
        {
            suspended.Task.IsCompleted.Should().BeTrue("premise: a write waits for the peer to read");
            ShouldHaveReturned(blocking, "write");
        }
    }

    /// <summary>A control command of a WebSocket stream waits behind an audio frame that the peer is not reading.</summary>
    [Fact]
    public async Task SendMarkAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWhileThePeerIsNotReading()
    {
        const int MaxFrames = 4096;
        using var limit = new CancellationTokenSource(BlockedCaller.Bound);
        await using var harness = await WebSocketEndingHarness.StartAsync(recording => recording.Subscribe());
        var (connected, recording) = await harness.ConnectRawAsync("live", limit.Token, readPaused: true);
        using var peer = connected;
        peer.AnswerCloseWhenReceived();
        var stream = (IChanWebSocketSession)recording.Stream;
        var mediaStart = ChanWebSocketWireCapture.MediaStart.First(f => f.Format == ChanWebSocketCaptureFormat.PlainText);
        await peer.SendTextAsync(Encoding.UTF8.GetString(mediaStart.Payload()));
        await peer.SendBinaryAsync(SentFrame);
        // Frames are read in order, so the MEDIA_START ahead of this one has been read and commands have their format.
        await stream.ReadFrameAsync(limit.Token);
        var frame = new byte[60_000];
        var held = Task.CompletedTask;
        for (var i = 0; i < MaxFrames && held.IsCompleted; i++)
            held = stream.WriteFrameAsync(frame, CancellationToken.None).AsTask();
        using var context = new ValvedSingleThreadContext();
        var suspended = NewSignal();

        var blocking = await BlockedCaller.OnAsync(
            context,
            () =>
            {
                var command = stream.SendMarkAsync("m1", CancellationToken.None);
                if (!command.IsCompleted)
                    suspended.TrySetResult();

                return command.AsTask();
            },
            async () =>
            {
                await BlockedCaller.CompletesWithinBoundAsync(suspended.Task);
                peer.ResumeReading();
            });

        using (new AssertionScope())
        {
            suspended.Task.IsCompleted.Should().BeTrue("premise: the command waits behind the frame the peer is not reading");
            ShouldHaveReturned(blocking, "command");
        }
    }

    [Theory]
    [InlineData(Transport.AudioSocket)]
    [InlineData(Transport.WebSocket)]
    public async Task StreamDisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnIt(Transport transport)
    {
        await using var live = await LiveStream.OpenAsync(transport);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => ((IAsyncDisposable)live.Stream).DisposeAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "stream disposal");
            live.Stream.IsConnected.Should().BeFalse("the stream reads as ended");
            live.ShouldHaveEnded();
        }
    }

    // ── A server ────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(Transport.AudioSocket)]
    [InlineData(Transport.WebSocket)]
    public async Task ServerStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithALiveStream(Transport transport)
    {
        await using var live = await LiveStream.OpenAsync(transport);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => live.StopServerAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "stop");
            await live.ShouldEndAsync();
            live.Server.ActiveStreamCount.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(Transport.AudioSocket)]
    [InlineData(Transport.WebSocket)]
    public async Task ServerDisposeAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithALiveStream(Transport transport)
    {
        await using var live = await LiveStream.OpenAsync(transport);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => ((IAsyncDisposable)live.Server).DisposeAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "server disposal");
            await live.ShouldEndAsync();
            live.Server.ActiveStreamCount.Should().Be(0);
        }
    }

    /// <summary>
    /// The server runs its accept loop on the thread that starts it up to the loop's first wait, so a loop that resumed on
    /// that thread's context could not end while the thread is blocked on the stop. With <paramref name="acceptFails"/> the
    /// loop is in its backoff after a failed accept instead of in the accept.
    /// </summary>
    [Theory]
    [InlineData(Transport.AudioSocket, false)]
    [InlineData(Transport.AudioSocket, true)]
    [InlineData(Transport.WebSocket, false)]
    [InlineData(Transport.WebSocket, true)]
    public async Task ServerStopAsync_ShouldComplete_WhenTheSameSingleThreadedContextStartedTheServerAndBlocksOnIt(
        Transport transport,
        bool acceptFails)
    {
        // A loop left in its backoff waits on a clock that never moves: only the stop ends it.
        var clock = new FakeTimeProvider();
        var options = new AudioServerOptions { AudioSocketPort = 0, WebSocketPort = 0, ListenAddress = "127.0.0.1" };
        var accepts = 0;
        ValueTask<TcpClient> FailToAccept(CancellationToken _)
        {
            Interlocked.Increment(ref accepts);
            return ValueTask.FromException<TcpClient>(new SocketException((int)SocketError.TooManyOpenSockets));
        }

        Func<CancellationToken, ValueTask<TcpClient>>? accept = acceptFails ? FailToAccept : null;
        await using var audioSocket = new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance, clock) { AcceptOverride = accept };
        await using var webSocket = new WebSocketAudioServer(options, NullLogger<WebSocketAudioServer>.Instance, clock) { AcceptOverride = accept };
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () =>
        {
            if (transport == Transport.AudioSocket)
            {
                audioSocket.StartAsync().AsTask().GetAwaiter().GetResult();
                return audioSocket.StopAsync().AsTask();
            }

            webSocket.StartAsync().AsTask().GetAwaiter().GetResult();
            return webSocket.StopAsync().AsTask();
        });

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "stop");
            (audioSocket.IsRunning || webSocket.IsRunning).Should().BeFalse();
            accepts.Should().Be(acceptFails ? 1 : 0, "premise: the loop stays in the backoff of its first failed accept");
        }
    }

    /// <summary>The outbound listener's stop has always run off its caller's context; it stays that way.</summary>
    [Fact]
    public async Task OutboundListenerStopAsync_ShouldComplete_WhenAThreadWithASingleThreadedContextBlocksOnItWithALiveConnection()
    {
        await using var listener = new AriOutboundListener(
            Options.Create(new AriOutboundListenerOptions { ListenAddress = "127.0.0.1", Port = 0, Path = "/ws/events" }),
            NullLogger<AriOutboundListener>.Instance);
        var accepted = NewSignal();
        using var subscription = listener.OnConnectionAccepted.Subscribe(
            System.Reactive.Observer.Create<AriOutboundConnection>(_ => accepted.TrySetResult()));
        await listener.StartAsync(TestContext.Current.CancellationToken);
        using var peer = await RawWebSocketPeer.ConnectAsync(listener.BoundPort, TestContext.Current.CancellationToken);
        peer.AnswerCloseWhenReceived();
        await peer.UpgradeAsync("events?app=test-app", TestContext.Current.CancellationToken);
        await accepted.Task.WaitAsync(BlockedCaller.Bound, TestContext.Current.CancellationToken);
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => listener.StopAsync().AsTask());

        using (new AssertionScope())
        {
            ShouldHaveReturned(blocking, "listener stop");
            listener.ActiveConnectionCount.Should().Be(0);
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────────

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void ShouldHaveReturned(BlockedCall blocking, string call)
    {
        blocking.Done.Should().BeTrue($"the blocking {call} completes without the thread that is blocked on it");
        blocking.PostedWhileBlocked.Should().BeFalse($"nothing the {call} needed was posted to the blocked thread's context");
        blocking.Outcome.Should().Be(BlockedCaller.Returned, $"the {call} has what it waits for");
    }

    /// <summary>One announced stream of either transport, its server and its peer, behind one shape.</summary>
    private sealed class LiveStream : IAsyncDisposable
    {
        private readonly IDisposable _peer;
        private readonly IAsyncDisposable _harness;
        private readonly StateRecording _recording;

        private LiveStream(IAudioServer server, StateRecording recording, IDisposable peer, IAsyncDisposable harness)
        {
            Server = server;
            _recording = recording;
            _peer = peer;
            _harness = harness;
        }

        public IAudioServer Server { get; }

        public IAudioStream Stream => _recording.Stream;

        public required Func<byte[], Task> SendFrameAsync { get; init; }

        public required Action ResumeReading { get; init; }

        public required Func<ValueTask> StopServerAsync { get; init; }

        /// <summary>Starts a server, connects a peer and waits for its stream. With <paramref name="readPaused"/> the peer reads nothing until <see cref="ResumeReading"/>.</summary>
        public static async Task<LiveStream> OpenAsync(Transport transport, bool readPaused = false)
        {
            using var limit = new CancellationTokenSource(BlockedCaller.Bound);
            if (transport == Transport.AudioSocket)
            {
                var harness = await AudioSocketEndingHarness.StartAsync(recording => recording.Subscribe());
                var (peer, recording) = await harness.IdentifyAsync(Guid.NewGuid(), limit.Token, readPaused);
                return new LiveStream(harness.Server, recording, peer, harness)
                {
                    SendFrameAsync = payload => peer.SendAsync(AudioSocketFrames.Build(AudioFrameType.Audio, payload)),
                    ResumeReading = peer.ResumeReading,
                    StopServerAsync = () => harness.Server.StopAsync(),
                };
            }
            else
            {
                var harness = await WebSocketEndingHarness.StartAsync(recording => recording.Subscribe());
                var (peer, recording) = await harness.ConnectRawAsync("live", limit.Token, readPaused);
                peer.AnswerCloseWhenReceived();
                return new LiveStream(harness.Server, recording, peer, harness)
                {
                    SendFrameAsync = peer.SendBinaryAsync,
                    ResumeReading = peer.ResumeReading,
                    StopServerAsync = () => harness.Server.StopAsync(),
                };
            }
        }

        public void ShouldHaveEnded()
        {
            _recording.States.Should().EndWith(AudioStreamState.Disconnected);
            _recording.Completed.IsCompleted.Should().BeTrue("the stream's states complete before the call returns");
        }

        /// <summary>
        /// The stop's cancellation also has the connection's own handler release the stream, so the server's call may return
        /// while that handler is still publishing the ending: this waits for it, bounded.
        /// </summary>
        public async Task ShouldEndAsync()
        {
            (await BlockedCaller.CompletesWithinBoundAsync(_recording.Completed)).Should().BeTrue("the stopped server's stream ends");
            ShouldHaveEnded();
        }

        public async ValueTask DisposeAsync()
        {
            ResumeReading();
            _peer.Dispose();
            await _harness.DisposeAsync();
        }
    }
}
