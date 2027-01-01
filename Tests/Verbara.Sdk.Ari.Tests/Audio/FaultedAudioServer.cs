using System.Net;
using System.Net.Sockets;
using Verbara.Sdk.Ari.Audio;
using Verbara.Sdk.Tests.Shared.Sockets;

namespace Verbara.Sdk.Ari.Tests.Audio;

/// <summary>The ARI audio server a test of a failing host runs against.</summary>
public enum AudioServerKind
{
    /// <summary><see cref="AudioSocketServer"/>.</summary>
    AudioSocket,

    /// <summary><see cref="WebSocketAudioServer"/>.</summary>
    WebSocket,
}

/// <summary>
/// One ARI audio server of either kind, admitting one stream at a time, whose host log fails as the test says, with the
/// streams it announced.
/// </summary>
internal sealed class FaultedAudioServer : IAsyncDisposable
{
    /// <summary>Upper bound on any single wait. Reaching it is a failure, never a pace.</summary>
    public static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    private readonly AudioSocketServer? _audioSocket;
    private readonly WebSocketAudioServer? _webSocket;
    private readonly TaskCompletionSource<StateRecording>[] _announced =
        [.. Enumerable.Range(0, 2).Select(_ => new TaskCompletionSource<StateRecording>(TaskCreationOptions.RunContinuationsAsynchronously))];

    private readonly TaskCompletionSource _announcementsCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _announcements;

    public FaultedAudioServer(AudioServerKind kind, HostLoggerFailure failure, int port = 0)
    {
        Kind = kind;
        Port = port;
        Log = new FailingHostLog(failure);
        Options = new AudioServerOptions
        {
            ListenAddress = "127.0.0.1",
            AudioSocketPort = port,
            WebSocketPort = port,
            MaxConcurrentStreams = 1,
            IdleTimeout = TimeSpan.FromSeconds(30),

            // The clients send no MEDIA_START: each connection is announced at once under its path segment.
            MediaStartTimeout = TimeSpan.Zero,
        };
        if (kind == AudioServerKind.AudioSocket)
            _audioSocket = new AudioSocketServer(Options, Log.For<AudioSocketServer>());
        else
            _webSocket = new WebSocketAudioServer(Options, Log.For<WebSocketAudioServer>());

        // Never disposed: the server's disposal completes it, which is what AnnouncementsCompleted reports.
        _ = Server.OnStreamConnected.Subscribe(
            stream =>
            {
                var recording = new StateRecording(stream);
                _ = recording.Subscribe();
                _announced[Interlocked.Increment(ref _announcements) - 1].TrySetResult(recording);
            },
            () => _announcementsCompleted.TrySetResult());
    }

    public AudioServerKind Kind { get; }

    public int Port { get; }

    public FailingHostLog Log { get; }

    public AudioServerOptions Options { get; }

    public IAudioServer Server => (IAudioServer?)_audioSocket ?? _webSocket!;

    public bool IsRunning => _audioSocket?.IsRunning ?? _webSocket!.IsRunning;

    /// <summary>Completes with the first stream the server announces.</summary>
    public Task<StateRecording> FirstAnnounced => _announced[0].Task;

    /// <summary>Completes with the second stream the server announces.</summary>
    public Task<StateRecording> SecondAnnounced => _announced[1].Task;

    /// <summary>Completes when the server completes its <c>OnStreamConnected</c> observers.</summary>
    public Task AnnouncementsCompleted => _announcementsCompleted.Task;

    /// <summary>Starts a server a test can dial, on a loopback port that was free.</summary>
    public static async Task<FaultedAudioServer> StartOnFreePortAsync(AudioServerKind kind, HostLoggerFailure failure)
    {
        var (dialable, _) = await LoopbackServerBind.StartAsync(
            port => new Owned(new FaultedAudioServer(kind, failure, port)),
            owned => owned.Rig.StartAsync());
        return dialable.Rig;
    }

    public void AcceptFrom(AcceptScript accepts)
    {
        if (_audioSocket is not null)
            _audioSocket.AcceptOverride = accepts.AcceptAsync;
        else
            _webSocket!.AcceptOverride = accepts.AcceptAsync;
    }

    public ValueTask StartAsync() => _audioSocket is not null ? _audioSocket.StartAsync() : _webSocket!.StartAsync();

    public async ValueTask DisposeAsync()
    {
        if (_audioSocket is not null)
            await _audioSocket.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
        else
            await _webSocket!.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
    }

    /// <summary>Ends the server whatever its disposal does: the disposal has its own test, and must not hide another's verdict.</summary>
    public async Task EndAsync() => await Record.ExceptionAsync(async () => await DisposeAsync());

    /// <summary>Connects the far end of one stream and identifies it.</summary>
    public async Task<AudioFarEnd> ConnectAsync(CancellationToken cancellationToken)
    {
        if (Kind == AudioServerKind.WebSocket)
        {
            var peer = await RawWebSocketPeer.ConnectAsync(Port, cancellationToken);
            await peer.UpgradeAsync("call", cancellationToken);
            return new AudioFarEnd(null, peer);
        }

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Port), cancellationToken);
        await socket.SendAsync(AudioSocketFrames.Uuid(Guid.NewGuid()), SocketFlags.None, cancellationToken);
        return new AudioFarEnd(socket, null);
    }

    /// <summary>Lets <see cref="LoopbackServerBind"/> release a server whose port was taken before its start.</summary>
    private sealed class Owned(FaultedAudioServer rig) : IAsyncDisposable
    {
        public FaultedAudioServer Rig { get; } = rig;

        public ValueTask DisposeAsync() => new(Rig.EndAsync());
    }
}

/// <summary>Asterisk's end of one stream, on either transport.</summary>
internal sealed class AudioFarEnd(Socket? audioSocket, RawWebSocketPeer? webSocket) : IDisposable
{
    /// <summary>Ends the stream in order: a close frame on WebSocket, the end of the connection on AudioSocket.</summary>
    public async Task CloseAsync()
    {
        if (webSocket is not null)
            await webSocket.SendCloseAsync();
        else
            audioSocket!.Shutdown(SocketShutdown.Both);
    }

    /// <summary>Sends an AudioSocket error frame, and leaves the connection open.</summary>
    public async Task SendErrorAsync() => await audioSocket!.SendAsync(AudioSocketFrames.Error(), SocketFlags.None);

    /// <summary>Resets the connection under the stream.</summary>
    public void Reset()
    {
        if (webSocket is not null)
        {
            webSocket.Reset();
            return;
        }

        audioSocket!.LingerState = new LingerOption(enable: true, seconds: 0);
        audioSocket.Dispose();
    }

    public void Dispose()
    {
        audioSocket?.Dispose();
        webSocket?.Dispose();
    }
}
