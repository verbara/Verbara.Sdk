using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.VoiceAi.AudioSocket.Diagnostics;
using Verbara.Sdk.VoiceAi.AudioSocket.Internal;

namespace Verbara.Sdk.VoiceAi.AudioSocket.Tests;

/// <summary>
/// One real Voice AI AudioSocket server on the IPv4 loopback literal, on a fake clock that moves only when a test
/// advances it, with what the unserved-session tests read: the server's log, the process-wide
/// <c>audiosocket.sessions.unserved</c>, <c>audiosocket.subscriber_faults</c> and <c>audiosocket.connections.closed</c>
/// totals, and a per-connection "decided" signal.
/// </summary>
/// <remarks>
/// "Decided" is the end of the connection's <c>audiosocket.session</c> activity, which the server stops only when its
/// connection handler returns: after every <see cref="AudioSocketServer.OnSessionStarted"/> subscriber returned and
/// the server armed the unserved clock, ended the session, or left it alone. The counters are process-wide and carry
/// no tag, so every class that uses this rig runs in the connection-metrics collection, which is not parallelised, and
/// each total keeps only what the running test caused (see <see cref="CounterTotal"/>).
/// </remarks>
internal sealed class UnservedSessionRig : IAsyncDisposable
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    public static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    public static readonly byte[] HangupFrame = [0x00, 0x00, 0x00];

    private readonly ActivityListener _activities;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _decided = new();
    private int _disposed;

    private UnservedSessionRig(AudioSocketServer server, UnservedLogger logger, FakeTimeProvider clock, TimeSpan timeout)
    {
        Server = server;
        Logger = logger;
        Clock = clock;
        Timeout = timeout;
        Unserved = new CounterTotal("audiosocket.sessions.unserved");
        Faults = new CounterTotal("audiosocket.subscriber_faults");
        Closed = new CounterTotal("audiosocket.connections.closed");
        _activities = new ActivityListener
        {
            // By name: a source compared by reference is not yet assigned while its own constructor announces it,
            // so the first test in the process would never listen to it.
            ShouldListenTo = source => source.Name == "Verbara.Sdk.VoiceAi.AudioSocket",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("asterisk.channel.id") is string id)
                    DecidedSignal(id).TrySetResult();
            },
        };
        ActivitySource.AddActivityListener(_activities);
    }

    public AudioSocketServer Server { get; }

    public UnservedLogger Logger { get; }

    /// <summary>The server's clock: it moves only when a test advances it.</summary>
    public FakeTimeProvider Clock { get; }

    /// <summary>The <see cref="AudioSocketOptions.UnservedSessionTimeout"/> the server was built with.</summary>
    public TimeSpan Timeout { get; }

    public CounterTotal Unserved { get; }

    public CounterTotal Faults { get; }

    public CounterTotal Closed { get; }

    public static async Task<UnservedSessionRig> StartAsync(TimeSpan unservedSessionTimeout)
    {
        var logger = new UnservedLogger();
        var clock = new FakeTimeProvider();
        var server = new AudioSocketServer(
            new AudioSocketOptions
            {
                ListenAddress = "127.0.0.1",
                Port = 0,
                ConnectionTimeout = TimeSpan.FromSeconds(30),
                UnservedSessionTimeout = unservedSessionTimeout,
            },
            logger,
            clock);
        var rig = new UnservedSessionRig(server, logger, clock, unservedSessionTimeout);
        await server.StartAsync(CancellationToken.None);
        return rig;
    }

    public Task<UnservedPeer> ConnectAsync() => UnservedPeer.ConnectAsync(Server.BoundPort);

    /// <summary>Completes once the server's handler of <paramref name="peer"/>'s connection has returned.</summary>
    public Task DecidedAsync(UnservedPeer peer) =>
        DecidedSignal(peer.ChannelId.ToString()).Task.WaitAsync(SignalTimeout);

    /// <summary>
    /// Completes once a timer due <paramref name="due"/> after its creation is created on the server's clock. Timers
    /// with another due time (the identification timeout, the stop's ending bound) are skipped. One reader per test.
    /// </summary>
    public async Task NextTimerDueAsync(TimeSpan due)
    {
        while (true)
        {
            var timer = await Clock.TimersCreated.ReadAsync();
            if (timer.DueTime == due)
                return;
        }
    }

    /// <summary>The Warnings the server wrote for an unserved session.</summary>
    public IReadOnlyList<UnservedLogEntry> UnservedWarnings =>
        Logger.Entries.Where(e => e.Level == LogLevel.Warning && e.EventName == "SessionUnserved").ToList();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await Server.DisposeAsync();
        _activities.Dispose();
        Unserved.Dispose();
        Faults.Dispose();
        Closed.Dispose();
    }

    /// <summary>Polls <paramref name="condition"/> until it holds; false when the signal bound runs out first.</summary>
    public static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > SignalTimeout)
                return false;
            // fence-allow: LOOP-DRIVER — the poll interval of a bounded wait on a condition that raises no signal
            await Task.Delay(5);
        }

        return true;
    }

    private TaskCompletionSource DecidedSignal(string channelId) =>
        _decided.GetOrAdd(channelId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

/// <summary>
/// Totals one instrument of the AudioSocket meter, found by name so the test builds before it exists, counting only the
/// measurements the test that created it caused.
/// </summary>
/// <remarks>
/// A session of an earlier test could end after that test returned: before the server's stop waited for the hangup of
/// a session that ended on its own (its peer closed, or its subscriber disposed it), its read loop raised that hangup
/// after the stop, and its close landed while the next test was listening. The stop now waits for it, within a bound,
/// so the filter below is what still keeps a hangup that outlives that bound, or a server a test never stopped, out of
/// the next test's total. Everything the
/// server does for a test runs in that test's execution context (its accept loop, connection handlers and read loops
/// are started from it, and the fake clock's callbacks run on the test's own thread), so a measurement taken in
/// another test's context is not this test's and is left out.
/// </remarks>
internal sealed class CounterTotal : IDisposable
{
    private readonly MeterListener _listener = new();
    private long _total;

    public CounterTotal(string name)
    {
        var owner = TestContext.Current.Test?.UniqueID;
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, AudioSocketMetrics.Meter) && instrument.Name == name)
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, value, _, _) =>
        {
            if (string.Equals(TestContext.Current.Test?.UniqueID, owner, StringComparison.Ordinal))
                Interlocked.Add(ref _total, value);
        });
        _listener.Start();
    }

    public long Total => Interlocked.Read(ref _total);

    public void Dispose() => _listener.Dispose();
}

/// <summary>A server log entry, reduced to what these tests assert on.</summary>
internal sealed record UnservedLogEntry(LogLevel Level, string? EventName, string Message);

internal sealed class UnservedLogger : ILogger<AudioSocketServer>
{
    private readonly ConcurrentQueue<UnservedLogEntry> _entries = new();

    public IReadOnlyCollection<UnservedLogEntry> Entries => _entries.ToArray();

    public IReadOnlyCollection<UnservedLogEntry> Errors => _entries.Where(e => e.Level >= LogLevel.Error).ToArray();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        _entries.Enqueue(new UnservedLogEntry(logLevel, eventId.Name, formatter(state, exception)));
    }
}

/// <summary>What a peer read before its connection ended.</summary>
internal sealed record UnservedPeerRead(byte[] Bytes, bool ClosedByServer);

/// <summary>A raw peer playing Asterisk's part: sends the UUID frame and reads everything until the close.</summary>
internal sealed class UnservedPeer : IAsyncDisposable
{
    private readonly TcpClient _client;

    private UnservedPeer(TcpClient client, Guid channelId)
    {
        _client = client;
        ChannelId = channelId;
        Read = ReadUntilClosedAsync(client);
    }

    public Guid ChannelId { get; }

    /// <summary>Everything the server wrote, once the connection ended.</summary>
    public Task<UnservedPeerRead> Read { get; }

    public static Task<UnservedPeer> ConnectAsync(int port) => ConnectAsync(port, Guid.NewGuid());

    /// <summary>Connects to <paramref name="port"/> and identifies itself as <paramref name="channelId"/>.</summary>
    public static async Task<UnservedPeer> ConnectAsync(int port, Guid channelId)
    {
        var client = new TcpClient();
        try
        {
            // 127.0.0.1, never "localhost": the name resolves ::1 first on this host.
            await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(UnservedSessionRig.SignalTimeout);
            await SendFrameAsync(client, AudioSocketFrameType.Uuid, channelId.ToByteArray(bigEndian: true));
            return new UnservedPeer(client, channelId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            client.Dispose();
            throw;
        }
    }

    public Task SendAudioAsync(byte[] payload) => SendFrameAsync(_client, AudioSocketFrameType.Audio, payload);

    public Task SendHangupAsync() => SendFrameAsync(_client, AudioSocketFrameType.Hangup, []);

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The wire bytes of one audio frame carrying <paramref name="payload"/>.</summary>
    public static byte[] AudioFrame(byte[] payload)
    {
        var frame = new ArrayBufferWriter<byte>();
        AudioSocketFrameCodec.WriteFrame(frame, AudioSocketFrameType.Audio, payload);
        return frame.WrittenSpan.ToArray();
    }

    public static byte[] Payload(int seed)
    {
        var payload = new byte[320];
        payload.AsSpan().Fill((byte)(seed + 1));
        return payload;
    }

    private static async Task SendFrameAsync(TcpClient peer, AudioSocketFrameType type, byte[] payload)
    {
        var frame = new ArrayBufferWriter<byte>();
        AudioSocketFrameCodec.WriteFrame(frame, type, payload);
        await peer.GetStream().WriteAsync(frame.WrittenMemory);
    }

    private static async Task<UnservedPeerRead> ReadUntilClosedAsync(TcpClient peer)
    {
        using var all = new MemoryStream();
        var buffer = new byte[1024];
        try
        {
            int read;
            while ((read = await peer.GetStream().ReadAsync(buffer)) > 0)
                all.Write(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return new UnservedPeerRead(all.ToArray(), ClosedByServer: false);
        }

        return new UnservedPeerRead(all.ToArray(), ClosedByServer: true);
    }
}

/// <summary>A subscriber that records its session and how many times the session's hangup was raised.</summary>
internal sealed class RecordingSubscriber(Func<AudioSocketSession, Task>? body = null)
{
    private readonly TaskCompletionSource<AudioSocketSession> _session = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _hungUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _hangups;

    public Task<AudioSocketSession> Session => _session.Task;

    /// <summary>Completes on the session's first hangup.</summary>
    public Task HungUp => _hungUp.Task;

    public int Hangups => Volatile.Read(ref _hangups);

    public async ValueTask Handle(AudioSocketSession session)
    {
        session.OnHangup += () =>
        {
            Interlocked.Increment(ref _hangups);
            _hungUp.TrySetResult();
        };
        _session.TrySetResult(session);
        if (body is not null)
            await body(session);
    }
}
