using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Diagnostics;
using Verbara.Sdk.Tests.Shared.Sockets;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>
/// One real ARI AudioSocket server on a loopback port and a fake clock that moves only when a test advances it, with
/// what the unserved-stream tests read: the server's log, the <c>audio.streams.unserved</c> total for the AudioSocket
/// transport, and each announced stream by channel id.
/// </summary>
/// <remarks>
/// The server arms a stream's unserved clock just before it announces the stream, so once a test has the announcement
/// the clock is running. The counter is process-wide, so the classes that use this rig run in the audio-stream metrics
/// collection, which is not parallelised.
/// </remarks>
internal sealed class UnservedStreamRig : IAsyncDisposable
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    public static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    public static readonly byte[] HangupFrame = [0x00, 0x00, 0x00];

    private readonly ConcurrentDictionary<string, TaskCompletionSource<IAudioStream>> _announced = new(StringComparer.Ordinal);
    private readonly IDisposable _subscription;
    private int _disposed;

    private UnservedStreamRig(AudioSocketServer server, int port, AudioServerOptions options, CountingLogger<AudioSocketServer> logger, FakeTimeProvider clock, Action<IAudioStream>? observer)
    {
        Server = server;
        Port = port;
        Options = options;
        Logger = logger;
        Clock = clock;
        Unserved = new UnservedStreamCounter();
        _subscription = observer is null
            ? new Unsubscribed()
            : server.OnStreamConnected.Subscribe(stream =>
            {
                try
                {
                    observer(stream);
                }
                finally
                {
                    Slot(stream.ChannelId).TrySetResult(stream);
                }
            });
    }

    public AudioSocketServer Server { get; }

    public int Port { get; }

    public AudioServerOptions Options { get; }

    public CountingLogger<AudioSocketServer> Logger { get; }

    public FakeTimeProvider Clock { get; }

    public UnservedStreamCounter Unserved { get; }

    /// <summary>The Warnings the server wrote for an unserved stream.</summary>
    public IReadOnlyList<CountedLogEntry> UnservedWarnings =>
        Logger.Entries.Where(e => e.Level == LogLevel.Warning && e.EventName == "StreamUnserved").ToList();

    /// <summary>
    /// Starts a server whose <see cref="AudioServerOptions.UnservedStreamTimeout"/> is <paramref name="timeout"/>.
    /// <paramref name="observer"/>, when given, is the server's one observer and runs inside each announcement; with
    /// none, the server has no observer at all.
    /// </summary>
    public static async Task<UnservedStreamRig> StartAsync(TimeSpan timeout, Action<IAudioStream>? observer, TimeSpan? idleTimeout = null)
    {
        var logger = new CountingLogger<AudioSocketServer>();
        var clock = new FakeTimeProvider();
        AudioServerOptions? options = null;
        var (server, port) = await LoopbackServerBind.StartAsync(
            p =>
            {
                options = new AudioServerOptions
                {
                    AudioSocketPort = p,
                    ListenAddress = "127.0.0.1",
                    DefaultFormat = "slin16",
                    IdleTimeout = idleTimeout ?? TimeSpan.FromSeconds(5),
                    UnservedStreamTimeout = timeout,
                };
                return new AudioSocketServer(options, logger, clock);
            },
            s => s.StartAsync());
        return new UnservedStreamRig(server, port, options!, logger, clock, observer);
    }

    /// <summary>Completes with the stream announced under <paramref name="id"/> (only when the rig has an observer).</summary>
    public Task<IAudioStream> AnnouncedAsync(Guid id) => Slot(id.ToString()).Task.WaitAsync(SignalTimeout);

    /// <summary>Connects and sends one identification frame.</summary>
    public Task<UnservedStreamPeer> ConnectAsync(Guid id) => UnservedStreamPeer.ConnectAsync(Port, id);

    /// <summary>Polls <paramref name="condition"/> until it holds; false when the signal bound runs out first.</summary>
    public static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start) > SignalTimeout)
                return false;
            // fence-allow: LOOP-DRIVER — the poll interval of a bounded wait on a condition that raises no signal
            await Task.Delay(5);
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _subscription.Dispose();
        await Server.DisposeAsync();
        Unserved.Dispose();
    }

    private TaskCompletionSource<IAudioStream> Slot(string id) =>
        _announced.GetOrAdd(id, _ => new TaskCompletionSource<IAudioStream>(TaskCreationOptions.RunContinuationsAsynchronously));

    private sealed class Unsubscribed : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>Totals <c>audio.streams.unserved</c> measurements tagged with the AudioSocket transport, found by name.</summary>
internal sealed class UnservedStreamCounter : IDisposable
{
    private readonly MeterListener _listener = new();
    private long _total;
    private long _untagged;

    public UnservedStreamCounter()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, AudioStreamMetrics.Meter) && instrument.Name == "audio.streams.unserved")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var audiosocket = false;
            foreach (var tag in tags)
            {
                if (tag.Key == "audio.transport" && tag.Value as string == "audiosocket")
                    audiosocket = true;
            }

            if (audiosocket)
                Interlocked.Add(ref _total, value);
            else
                Interlocked.Add(ref _untagged, value);
        });
        _listener.Start();
    }

    /// <summary>The measurements tagged <c>audio.transport=audiosocket</c>.</summary>
    public long Total => Interlocked.Read(ref _total);

    /// <summary>The measurements without that tag: none is expected.</summary>
    public long Untagged => Interlocked.Read(ref _untagged);

    public void Dispose() => _listener.Dispose();
}

/// <summary>What a peer read before its connection ended.</summary>
internal sealed record UnservedStreamRead(byte[] Bytes, bool ClosedByServer);

/// <summary>The far end of one AudioSocket connection: identifies itself, then reads everything until the close.</summary>
internal sealed class UnservedStreamPeer : IDisposable
{
    private readonly TcpClient _client;

    private UnservedStreamPeer(TcpClient client)
    {
        _client = client;
        Read = ReadUntilClosedAsync(client);
    }

    /// <summary>Everything the server wrote, once the connection ended.</summary>
    public Task<UnservedStreamRead> Read { get; }

    public static async Task<UnservedStreamPeer> ConnectAsync(int port, Guid id)
    {
        var client = new TcpClient();
        try
        {
            // 127.0.0.1, never "localhost": the name resolves ::1 first on this host.
            await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(UnservedStreamRig.SignalTimeout);
            var peer = new UnservedStreamPeer(client);
            await peer.SendAsync(AudioSocketFrames.Uuid(id));
            return peer;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            client.Dispose();
            throw;
        }
    }

    public async Task SendAsync(byte[] frame)
    {
        var stream = _client.GetStream();
        await stream.WriteAsync(frame);
        await stream.FlushAsync();
    }

    public void Dispose() => _client.Dispose();

    private static async Task<UnservedStreamRead> ReadUntilClosedAsync(TcpClient peer)
    {
        using var all = new MemoryStream();
        var buffer = new byte[1024];
        try
        {
            int read;
            while ((read = await peer.GetStream().ReadAsync(buffer)) > 0)
                all.Write(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or SocketException)
        {
            return new UnservedStreamRead(all.ToArray(), ClosedByServer: false);
        }

        return new UnservedStreamRead(all.ToArray(), ClosedByServer: true);
    }
}
