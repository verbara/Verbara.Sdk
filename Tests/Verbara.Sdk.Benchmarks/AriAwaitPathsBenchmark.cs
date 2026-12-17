using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks.Sources;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Ari.Client;

namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// The awaits of the ARI package's hot paths: a frame read and a frame write on both audio streams, the stream read pumps,
/// the event receive loop and one REST call. A <c>_Waiting</c> row really suspends, which is where an await costs an
/// allocation, and fails if it did not; a <c>_Ready</c> row completes at once.
/// </summary>
/// <remarks>
/// The audio rows run over an in-memory transport that completes a read or a write when the row says so, on the row's own
/// thread, and allocates nothing. The event loop and the REST call run over loopback against a peer that blocks one thread
/// of its own and allocates nothing per request. The file uses only members the package has had since 2.11.0, so the same
/// bytes build on an older tag.
/// </remarks>
#pragma warning disable CA1001 // GlobalCleanup releases what the setup opened: BenchmarkDotNet owns this type's lifetime.
[MemoryDiagnoser]
[ShortRunJob]
public class AriAwaitPathsBenchmark
{
    private const int Frames = 100;
    private const int Events = 1000;

    private static readonly byte[] Payload = new byte[320];

    private ParkedStream _stream = null!;
    private AudioSocketSession _audioSocket = null!;
    private byte[] _audioSocketFrame = null!;

    private ParkedWebSocket _webSocket = null!;
    private WebSocketAudioSession _webSocketSession = null!;

    private AriPeer _peer = null!;
    private AriClient _client = null!;
    private EventCounter _counter = null!;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _audioSocketFrame = new byte[3 + Payload.Length];
        _audioSocketFrame[0] = (byte)AudioFrameType.Audio;
        BinaryPrimitives.WriteUInt16BigEndian(_audioSocketFrame.AsSpan(1), (ushort)Payload.Length);

        _stream = new ParkedStream();
        _audioSocket = new AudioSocketSession(_stream, "slin16", NullLogger.Instance);
        _audioSocket.Start();
        _stream.Receive.Deliver(_audioSocketFrame);
        await _audioSocket.ReadFrameAsync();

        _webSocket = new ParkedWebSocket();
        _webSocketSession = new WebSocketAudioSession(_webSocket, "bench", "slin16", NullLogger.Instance);
        _webSocketSession.Start();
        _webSocket.Receive.Deliver(Payload);
        await _webSocketSession.ReadFrameAsync();

        _peer = new AriPeer(Events);
        _client = new AriClient(
            Options.Create(new AriClientOptions
            {
                BaseUrl = _peer.BaseUrl,
                Username = "user",
                Password = "password",
                Application = "bench",
                AutoReconnect = false,
            }),
            NullLogger<AriClient>.Instance);
        _counter = new EventCounter();
        _client.Subscribe(_counter);
        await _client.ConnectAsync();
    }

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        _peer.Dispose();
        await _client.DisposeAsync();
        _webSocket.End();
        await _webSocketSession.DisposeAsync();
        _stream.Receive.Deliver([]);
        await _audioSocket.DisposeAsync();
    }

    [Benchmark(OperationsPerInvoke = Frames)]
    public async Task AudioSocketRead_Waiting()
    {
        for (var i = 0; i < Frames; i++)
        {
            var read = _audioSocket.ReadFrameAsync();
            ThrowIfCompleted(read.IsCompleted);
            _stream.Receive.Deliver(_audioSocketFrame);
            await read;
        }
    }

    [Benchmark(OperationsPerInvoke = Frames)]
    public async Task AudioSocketWrite_Ready()
    {
        _stream.Send.Hold = false;
        for (var i = 0; i < Frames; i++)
            await _audioSocket.WriteFrameAsync(Payload);
    }

    [Benchmark(OperationsPerInvoke = Frames)]
    public async Task AudioSocketWrite_Waiting()
    {
        _stream.Send.Hold = true;
        for (var i = 0; i < Frames; i++)
        {
            var write = _audioSocket.WriteFrameAsync(Payload);
            ThrowIfCompleted(write.IsCompleted);
            _stream.Send.Release();
            await write;
        }
    }

    /// <summary>Both loops of the session wait for each of the frames, one after the other; the reads then find them buffered.</summary>
    [Benchmark]
    public async Task AudioSocketPump_100Frames()
    {
        for (var i = 0; i < Frames; i++)
            _stream.Receive.Deliver(_audioSocketFrame);
        for (var i = 0; i < Frames; i++)
            await _audioSocket.ReadFrameAsync();
    }

    [Benchmark(OperationsPerInvoke = Frames)]
    public async Task WebSocketRead_Waiting()
    {
        for (var i = 0; i < Frames; i++)
        {
            var read = _webSocketSession.ReadFrameAsync();
            ThrowIfCompleted(read.IsCompleted);
            _webSocket.Receive.Deliver(Payload);
            await read;
        }
    }

    [Benchmark(OperationsPerInvoke = Frames)]
    public async Task WebSocketWrite_Ready()
    {
        _webSocket.Send.Hold = false;
        for (var i = 0; i < Frames; i++)
            await _webSocketSession.WriteFrameAsync(Payload);
    }

    [Benchmark(OperationsPerInvoke = Frames)]
    public async Task WebSocketWrite_Waiting()
    {
        _webSocket.Send.Hold = true;
        for (var i = 0; i < Frames; i++)
        {
            var write = _webSocketSession.WriteFrameAsync(Payload);
            ThrowIfCompleted(write.IsCompleted);
            _webSocket.Send.Release();
            await write;
        }
    }

    /// <summary>The client's receive loop takes the events off a loopback connection, up to the last one's observer call.</summary>
    [Benchmark]
    public async Task EventLoop_1000Events()
    {
        var all = _counter.ExpectAsync(Events);
        _peer.SendEvents();
        await all;
    }

    [Benchmark]
    public async Task<string?> RestGet()
    {
        var channel = await _client.Channels.GetAsync("1700000000.1");
        return channel.Id;
    }

    private static void ThrowIfCompleted(bool completed)
    {
        if (completed)
            throw new InvalidOperationException("The call completed at once: the row would not measure a suspended await.");
    }

    /// <summary>One pending receive at a time, completed inline by <see cref="Deliver"/>, with no allocation.</summary>
    private sealed class ParkedReceive : IValueTaskSource<int>
    {
        private ManualResetValueTaskSourceCore<int> _core;
        private Memory<byte> _buffer;
        private int _waiting;

        public ValueTask<int> WaitAsync(Memory<byte> buffer)
        {
            _core.Reset();
            _buffer = buffer;
            var receive = new ValueTask<int>(this, _core.Version);
            Volatile.Write(ref _waiting, 1);
            return receive;
        }

        public void Deliver(ReadOnlySpan<byte> bytes)
        {
            while (Interlocked.Exchange(ref _waiting, 0) == 0)
                Thread.Yield();

            bytes.CopyTo(_buffer.Span);
            _core.SetResult(bytes.Length);
        }

        public int GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    /// <summary>A send that completes at once, or with <see cref="Hold"/> when <see cref="Release"/> says so.</summary>
    private sealed class ParkedSend : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        public bool Hold { get; set; }

        public ValueTask SendAsync()
        {
            if (!Hold)
                return ValueTask.CompletedTask;

            _core.Reset();
            return new ValueTask(this, _core.Version);
        }

        public void Release() => _core.SetResult(true);

        public void GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class ParkedStream : Stream
    {
        public ParkedReceive Receive { get; } = new();

        public ParkedSend Send { get; } = new();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Receive.WaitAsync(buffer);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Send.SendAsync();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class ParkedWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;

        public ParkedReceive Receive { get; } = new();

        public ParkedSend Send { get; } = new();

        public override WebSocketCloseStatus? CloseStatus => WebSocketCloseStatus.NormalClosure;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _state;

        public override string? SubProtocol => null;

        /// <summary>Delivers the peer's close, which ends the read pump.</summary>
        public void End()
        {
            _state = WebSocketState.CloseReceived;
            Receive.Deliver([]);
        }

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            return ReceiveOneAsync(Receive.WaitAsync(buffer));

            // Its box is pooled, so a suspended receive allocates nothing here either.
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<ValueWebSocketReceiveResult> ReceiveOneAsync(ValueTask<int> receive)
            {
                var count = await receive;
                return new ValueWebSocketReceiveResult(
                    count,
                    _state == WebSocketState.Open ? WebSocketMessageType.Binary : WebSocketMessageType.Close,
                    endOfMessage: true);
            }
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Send.SendAsync();

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override void Abort() => _state = WebSocketState.Aborted;

#pragma warning disable IDISP010 // WebSocket.Dispose is abstract: there is no base call to make.
        public override void Dispose() => _state = WebSocketState.Closed;
#pragma warning restore IDISP010
    }

    private sealed class EventCounter : IObserver<AriEvent>
    {
        private TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _left;

        public Task ExpectAsync(int events)
        {
            _all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _left, events);
            return _all.Task;
        }

        public void OnNext(AriEvent value)
        {
            if (Interlocked.Decrement(ref _left) == 0)
                _all.TrySetResult();
        }

        public void OnError(Exception error)
        {
        }

        public void OnCompleted()
        {
        }
    }

    /// <summary>
    /// The Asterisk side: upgrades the events connection and answers every request on a kept-alive one with the same channel,
    /// each connection on a blocking thread of its own.
    /// </summary>
    private sealed class AriPeer : IDisposable
    {
        private static readonly byte[] Answer = BuildAnswer();

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly TaskCompletionSource<Socket> _events = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Socket> _connections = [];
        private readonly byte[] _batch;

        public AriPeer(int events)
        {
            var json = Encoding.UTF8.GetBytes("""{"type":"PlaybackStarted","application":"bench"}""");
            _batch = new byte[events * (2 + json.Length)];
            for (var i = 0; i < events; i++)
            {
                var frame = _batch.AsSpan(i * (2 + json.Length));
                frame[0] = 0x81; // the whole message in one text frame
                frame[1] = (byte)json.Length; // unmasked, as a server sends, and below the extended lengths
                json.CopyTo(frame[2..]);
            }

            _listener.Start();
            StartThread(Accept);
        }

        public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public void SendEvents() => _events.Task.GetAwaiter().GetResult().Send(_batch);

        public void Dispose()
        {
            _listener.Dispose();
            lock (_connections)
            {
                foreach (var connection in _connections)
                    connection.Dispose();
            }
        }

        // A thread of its own for the whole connection, so a blocked receive never holds a pool thread.
        private static void StartThread(Action body) =>
            _ = Task.Factory.StartNew(body, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static byte[] BuildAnswer()
        {
            const string Channel = """{"id":"1700000000.1","name":"PJSIP/100-00000001","state":"Up"}""";
            return Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Channel.Length}\r\n\r\n{Channel}");
        }

        private void Accept()
        {
            try
            {
                while (true)
                {
                    var connection = _listener.AcceptSocket();
                    connection.NoDelay = true;
                    lock (_connections)
                        _connections.Add(connection);
                    StartThread(() => Serve(connection));
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                // The peer was disposed.
            }
        }

        private void Serve(Socket connection)
        {
            var buffer = new byte[8192];
            var length = 0;
            try
            {
                while (true)
                {
                    var read = connection.Receive(buffer, length, buffer.Length - length, SocketFlags.None);
                    if (read == 0)
                        return;
                    length += read;
                    if (!buffer.AsSpan(0, length).EndsWith("\r\n\r\n"u8))
                        continue;

                    if (buffer.AsSpan(0, length).IndexOf("Sec-WebSocket-Key: "u8) >= 0)
                    {
                        Upgrade(connection, Encoding.ASCII.GetString(buffer, 0, length));
                        return;
                    }

                    length = 0;
                    connection.Send(Answer);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // The client or the peer closed the connection.
            }
        }

        private void Upgrade(Socket connection, string request)
        {
            const string Header = "Sec-WebSocket-Key: ";
            var start = request.IndexOf(Header, StringComparison.Ordinal) + Header.Length;
            var key = request[start..request.IndexOf("\r\n", start, StringComparison.Ordinal)];
#pragma warning disable CA5350 // RFC 6455 derives the handshake's answer with SHA-1; it protects nothing.
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
#pragma warning restore CA5350
            connection.Send(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            _events.TrySetResult(connection);
        }
    }
}
#pragma warning restore CA1001
