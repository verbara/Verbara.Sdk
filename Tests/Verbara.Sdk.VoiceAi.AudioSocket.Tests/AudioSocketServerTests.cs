using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Disposed via IAsyncLifetime")]
public sealed class AudioSocketServerTests : IAsyncLifetime
{
    private readonly AudioSocketServer _server;

    public AudioSocketServerTests()
    {
        // Port = 0: OS assigns an available ephemeral port, eliminating collision risk
        var options = new AudioSocketOptions { Port = 0, ConnectionTimeout = TimeSpan.FromSeconds(5) };
        _server = new AudioSocketServer(options, NullLogger<AudioSocketServer>.Instance);
    }

    [Fact]
    public async Task Server_ShouldAcceptConnection_AndFireOnSessionStarted()
    {
        AudioSocketSession? receivedSession = null;
        _server.OnSessionStarted += session =>
        {
            receivedSession = session;
            return ValueTask.CompletedTask;
        };

        await _server.StartAsync(CancellationToken.None);

        var channelId = Guid.NewGuid();
        await using var client = new AudioSocketClient("127.0.0.1", _server.BoundPort, channelId);
        await client.ConnectAsync(TestContext.Current.CancellationToken);

        // Give server time to process the UUID frame
        await Task.Delay(200, TestContext.Current.CancellationToken);

        receivedSession.Should().NotBeNull();
        receivedSession!.ChannelId.Should().Be(channelId);
    }

    [Fact]
    public async Task Session_ReadAudioAsync_ShouldYieldAudioFrames()
    {
        AudioSocketSession? capturedSession = null;
        _server.OnSessionStarted += session =>
        {
            capturedSession = session;
            return ValueTask.CompletedTask;
        };

        await _server.StartAsync(CancellationToken.None);

        var channelId = Guid.NewGuid();
        await using var client = new AudioSocketClient("127.0.0.1", _server.BoundPort, channelId);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        capturedSession.Should().NotBeNull();

        byte[] audioData = new byte[320];
        Random.Shared.NextBytes(audioData);
        await client.SendAudioAsync(audioData, TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        ReadOnlyMemory<byte>? received = null;

        await foreach (var chunk in capturedSession!.ReadAudioAsync(cts.Token))
        {
            received = chunk;
            break;
        }

        received.Should().NotBeNull();
        received!.Value.Length.Should().Be(320);
        received!.Value.ToArray().Should().BeEquivalentTo(audioData);
    }

    [Fact]
    public async Task Session_ShouldDetectHangup_WhenClientSendsHangupFrame()
    {
        AudioSocketSession? capturedSession = null;
        _server.OnSessionStarted += session =>
        {
            capturedSession = session;
            return ValueTask.CompletedTask;
        };

        await _server.StartAsync(CancellationToken.None);

        var channelId = Guid.NewGuid();
        await using var client = new AudioSocketClient("127.0.0.1", _server.BoundPort, channelId);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        bool hangupFired = false;
        capturedSession!.OnHangup += () => hangupFired = true;

        await client.SendHangupAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        hangupFired.Should().BeTrue();
    }

    [Fact]
    public async Task Server_ActiveSessionCount_ShouldTrackConnections()
    {
        // A subscriber that keeps the session: since 2.12.0 a server with none ends every session at once.
        _server.OnSessionStarted += _ => ValueTask.CompletedTask;
        await _server.StartAsync(CancellationToken.None);

        await using var client1 = new AudioSocketClient("127.0.0.1", _server.BoundPort, Guid.NewGuid());
        await using var client2 = new AudioSocketClient("127.0.0.1", _server.BoundPort, Guid.NewGuid());

        await client1.ConnectAsync(TestContext.Current.CancellationToken);
        await client2.ConnectAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);

        _server.ActiveSessionCount.Should().Be(2);
    }

    [Fact]
    public async Task Session_WriteAudioAsync_ShouldSendFramedData_ToClient()
    {
        AudioSocketSession? capturedSession = null;
        _server.OnSessionStarted += session =>
        {
            capturedSession = session;
            return ValueTask.CompletedTask;
        };

        await _server.StartAsync(CancellationToken.None);

        var channelId = Guid.NewGuid();
        await using var client = new AudioSocketClient("127.0.0.1", _server.BoundPort, channelId);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        byte[] responseAudio = new byte[160];
        for (int i = 0; i < responseAudio.Length; i++) responseAudio[i] = (byte)(i % 256);

        await capturedSession!.WriteAudioAsync(responseAudio, TestContext.Current.CancellationToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        ReadOnlyMemory<byte>? received = null;
        await foreach (var chunk in client.ReadAudioAsync(cts.Token))
        {
            received = chunk;
            break;
        }

        received.Should().NotBeNull();
        received!.Value.ToArray().Should().BeEquivalentTo(responseAudio);
    }

    // ── The server's own stop ends live sessions with a hangup frame ─────────

    /// <summary>Upper bound on any single wait in the stop tests. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How the stop tests end the server.</summary>
    public enum ServerEnding
    {
        /// <summary><see cref="AudioSocketServer.StopAsync"/>.</summary>
        Stop,

        /// <summary><see cref="AudioSocketServer.DisposeAsync"/>, with no stop before it.</summary>
        Disposal,
    }

    /// <summary>
    /// The server's stop, and its disposal, end a session that is still live the way the broker and a
    /// refusal end one: one hangup frame, then the close. The session's hangup is raised once.
    /// </summary>
    [Theory]
    [InlineData(ServerEnding.Stop)]
    [InlineData(ServerEnding.Disposal)]
    public async Task StopAsync_ShouldWriteOneHangupFrameThenClose_WhenASessionIsLive(ServerEnding ending)
    {
        var probe = SessionStartedProbe.SubscribeTo(_server);
        await _server.StartAsync(CancellationToken.None);
        var channelId = Guid.NewGuid();
        using var peer = await FrameCountingPeer.ConnectAsync(_server.BoundPort, channelId);
        var session = await probe.Started(channelId).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        var hangups = 0;
        session.OnHangup += () => Interlocked.Increment(ref hangups);

        if (ending == ServerEnding.Stop)
            await _server.StopAsync(CancellationToken.None).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        else
            await _server.DisposeAsync().AsTask().WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        var read = await peer.ReadToEndAsync(SignalTimeout);
        // The stop returns once the session is closed; its hangup is raised afterwards, by the read loop's
        // ending. HungUp completes after every OnHangup handler has returned, so the count below is final.
        await session.HungUp.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        using (new AssertionScope())
        {
            read.ReachedEnd.Should().BeTrue($"the {ending} closes the connection (read: {read.Describe()})");
            read.Frames.Count(f => f == AudioSocketFrameType.Hangup).Should().Be(
                1, $"the {ending} writes exactly one hangup frame to a live session (read: {read.Describe()})");
            if (read.Frames.Count > 0)
                read.Frames[^1].Should().Be(AudioSocketFrameType.Hangup, "the hangup frame is the last thing the far end reads");
            session.IsConnected.Should().BeFalse($"no session the server served is connected once its {ending} returns");
            Volatile.Read(ref hangups).Should().Be(1, "the session's hangup is raised once");
        }
    }

    /// <summary>
    /// A session that already ended gets nothing more from the server's stop: no frame is written to a
    /// connection the far end already hung up.
    /// </summary>
    [Fact]
    public async Task StopAsync_ShouldWriteNothing_WhenTheSessionAlreadyEnded()
    {
        var probe = SessionStartedProbe.SubscribeTo(_server);
        await _server.StartAsync(CancellationToken.None);
        var channelId = Guid.NewGuid();
        using var peer = await FrameCountingPeer.ConnectAsync(_server.BoundPort, channelId);
        var session = await probe.Started(channelId).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHangup += () => ended.TrySetResult();

        await peer.SendHangupAsync();
        await ended.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        await _server.StopAsync(CancellationToken.None).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);

        var read = await peer.ReadToEndAsync(SignalTimeout);
        using (new AssertionScope())
        {
            read.ReachedEnd.Should().BeTrue("the session closed when the far end hung up");
            read.ByteCount.Should().Be(0, $"nothing is written to a session that already ended (read: {read.Describe()})");
        }
    }

    /// <summary>
    /// A session whose far end stopped reading holds an audio write in flight that cannot complete, so the
    /// stop's hangup frame waits behind it. The stop waits no longer than its bound, then closes the session
    /// without a frame. The bound runs on the server's clock, a <see cref="FakeTimeProvider"/> here: the test
    /// moves it past the bound once the stop has armed it, and waits on no wall clock for it.
    /// </summary>
    [Fact]
    public async Task StopAsync_ShouldReturnWithinTheBound_WhenAWriteNeverCompletes()
    {
        var clock = new FakeTimeProvider();
        await using var server = new AudioSocketServer(
            new AudioSocketOptions { Port = 0, ConnectionTimeout = TimeSpan.FromSeconds(5) },
            NullLogger<AudioSocketServer>.Instance,
            clock);
        var probe = SessionStartedProbe.SubscribeTo(server);
        await server.StartAsync(CancellationToken.None);
        var channelId = Guid.NewGuid();
        using var peer = await FrameCountingPeer.ConnectAsync(server.BoundPort, channelId, startReading: false);
        var session = await probe.Started(channelId).WaitAsync(SignalTimeout, TestContext.Current.CancellationToken);
        var hungUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnHangup += () => hungUp.TrySetResult();

        // The far end reads nothing, so the socket's buffers fill and one write stays in flight. The loop
        // bound is a failure bound: loopback buffers hold far less than this many frames.
        var frame = new byte[32_000];
        Task? inFlight = null;
        for (var i = 0; i < 2_000 && inFlight is null; i++)
        {
            var write = session.WriteAudioAsync(frame, AudioSocketFrameType.Audio, TestContext.Current.CancellationToken);
            if (write.IsCompleted)
                await write;
            else
                inFlight = write.AsTask();
        }

        var pending = inFlight
            ?? throw new Xunit.Sdk.XunitException("the far end reads nothing, so a write eventually waits for the transport");

        var stop = server.StopAsync(CancellationToken.None);
        var armed = await NextTimerAsync(clock, AudioSocketServer.StopEndingBound);
        var heldBeforeTheBound = !stop.IsCompleted;
        clock.Advance(AudioSocketServer.StopEndingBound);
        var stopFault = await Record.ExceptionAsync(() => stop.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));
        var writeFault = await Record.ExceptionAsync(() => pending.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));
        var hangupRaised = await Record.ExceptionAsync(() => hungUp.Task.WaitAsync(SignalTimeout, TestContext.Current.CancellationToken));
        var read = await peer.ReadToEndAsync(SignalTimeout);

        using (new AssertionScope())
        {
            armed.Should().BeTrue("the stop arms its bound on the server's clock");
            heldBeforeTheBound.Should().BeTrue("the stop's ending waits for the write in flight until the bound runs out");
            stopFault.Should().BeNull("the stop returns once its bound has run out, without throwing");
            session.IsConnected.Should().BeFalse("the session the bound ran out on is closed without a frame");
            writeFault.Should().NotBeNull("the write in flight fails when the session is closed under it");
            hangupRaised.Should().BeNull("the session's hangup is raised when it is closed");
            read.ReachedEnd.Should().BeTrue($"the stop closes the connection (read: {read.Describe()})");
            read.Frames.Should().NotContain(
                AudioSocketFrameType.Hangup, $"no hangup frame is written once the bound ran out (read: {read.Describe()})");
        }
    }

    /// <summary>
    /// Waits until <paramref name="clock"/> has a timer due after <paramref name="dueTime"/>: the moment the
    /// code under test is parked on it. False when no such timer is created within the signal bound.
    /// </summary>
    private static async Task<bool> NextTimerAsync(FakeTimeProvider clock, TimeSpan dueTime)
    {
        using var bound = new CancellationTokenSource(SignalTimeout);
        try
        {
            while (true)
            {
                var timer = await clock.TimersCreated.ReadAsync(bound.Token);
                if (timer.DueTime == dueTime)
                    return true;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Bound on the class cleanup, so a hang there fails the test instead of stalling the lane.</summary>
    private static readonly TimeSpan CleanupBound = TimeSpan.FromSeconds(30);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => new(ReleaseAsync().WaitAsync(CleanupBound));

    private async Task ReleaseAsync()
    {
        await _server.StopAsync(CancellationToken.None);
        await _server.DisposeAsync();
    }
}

/// <summary>
/// A far end that speaks the AudioSocket wire directly, as Asterisk does, and keeps every byte the server
/// writes, so a test can count the frames. It reads from the start, or, built with
/// <c>startReading: false</c>, only from its first <see cref="ReadToEndAsync"/>, with a small receive buffer
/// so that the server's writes stall.
/// </summary>
file sealed class FrameCountingPeer : IDisposable
{
    private readonly System.Net.Sockets.TcpClient _client;
    private readonly System.Net.Sockets.NetworkStream _stream;
    private readonly List<byte> _received = [];
    private readonly Lock _gate = new();
    private Task? _reading;

    private FrameCountingPeer(System.Net.Sockets.TcpClient client, bool startReading)
    {
        _client = client;
        _stream = client.GetStream();
        if (startReading)
            _reading = ReadAllAsync();
    }

    public static async Task<FrameCountingPeer> ConnectAsync(int port, Guid channelId, bool startReading = true)
    {
        var client = startReading
            ? new System.Net.Sockets.TcpClient()
            : new System.Net.Sockets.TcpClient { ReceiveBufferSize = 4096 };
        try
        {
            // 127.0.0.1, never "localhost": the name resolves ::1 first on this host.
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port);
            var uuid = new byte[19];
            uuid[0] = (byte)AudioSocketFrameType.Uuid;
            uuid[2] = 16;
            channelId.TryWriteBytes(uuid.AsSpan(3), bigEndian: true, out _);
            await client.GetStream().WriteAsync(uuid);
            return new FrameCountingPeer(client, startReading);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            client.Dispose();
            throw;
        }
    }

    public async Task SendHangupAsync() =>
        await _stream.WriteAsync(new byte[] { (byte)AudioSocketFrameType.Hangup, 0, 0 });

    /// <summary>
    /// Waits until the server ends the stream or <paramref name="bound"/> runs out; what was read is
    /// returned either way, so a line left open fails on its assertion rather than on a timeout.
    /// </summary>
    public async Task<FrameRead> ReadToEndAsync(TimeSpan bound)
    {
        lock (_gate)
            _reading ??= ReadAllAsync();

        var reachedEnd = false;
        try
        {
            await _reading.WaitAsync(bound);
            reachedEnd = true;
        }
        catch (TimeoutException)
        {
            // The line is still open: reported by the caller's assertion, with what was read.
        }

        byte[] bytes;
        lock (_gate)
            bytes = [.. _received];

        var frames = new List<AudioSocketFrameType>();
        var offset = 0;
        while (bytes.Length - offset >= 3)
        {
            var length = (bytes[offset + 1] << 8) | bytes[offset + 2];
            if (bytes.Length - offset - 3 < length)
                break;
            frames.Add((AudioSocketFrameType)bytes[offset]);
            offset += 3 + length;
        }

        return new FrameRead(reachedEnd, frames, bytes.Length);
    }

    private async Task ReadAllAsync()
    {
        var buffer = new byte[4096];
        try
        {
            int n;
            while ((n = await _stream.ReadAsync(buffer)) > 0)
            {
                lock (_gate)
                    _received.AddRange(buffer.AsSpan(0, n).ToArray());
            }
        }
        catch (IOException)
        {
            // A reset is also an end of the connection; the bytes before it are kept.
        }
        catch (ObjectDisposedException)
        {
            // The peer was disposed while a read was still pending on a line left open.
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
        _client.Dispose();
    }
}

/// <summary>What a <see cref="FrameCountingPeer"/> read: whether the stream ended, the frames' types, the bytes.</summary>
file sealed record FrameRead(bool ReachedEnd, IReadOnlyList<AudioSocketFrameType> Frames, int ByteCount)
{
    public string Describe() =>
        ByteCount == 0 ? "no bytes" : $"{ByteCount} bytes: {string.Join(", ", Frames)}";
}
