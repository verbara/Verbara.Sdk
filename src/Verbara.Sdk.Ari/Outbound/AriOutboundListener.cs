using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Subjects;
using System.Security.Cryptography;
using System.Text;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Diagnostics;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Ari.Internal;
using Verbara.Sdk.Shared.Logging;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ari.Outbound;

internal static partial class AriOutboundListenerLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "[AriOutbound] Listener started: endpoint={Endpoint} path={Path}")]
    public static partial void ListenerStarted(ILogger logger, string endpoint, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "[AriOutbound] Listener stopped")]
    public static partial void ListenerStopped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "[AriOutbound] Connection accepted: remote={RemoteEndpoint} app={Application}")]
    public static partial void ConnectionAccepted(ILogger logger, string remoteEndpoint, string application);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AriOutbound] Upgrade rejected: remote={RemoteEndpoint} reason={Reason}")]
    public static partial void UpgradeRejected(ILogger logger, string remoteEndpoint, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AriOutbound] Idle timeout — closing connection: remote={RemoteEndpoint} app={Application} idle={IdleTimeout}")]
    public static partial void IdleTimeout(ILogger logger, string remoteEndpoint, string application, TimeSpan idleTimeout);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[AriOutbound] Connection closed: remote={RemoteEndpoint} app={Application}")]
    public static partial void ConnectionClosed(ILogger logger, string remoteEndpoint, string application);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AriOutbound] Connection error: remote={RemoteEndpoint}")]
    public static partial void ConnectionError(ILogger logger, Exception exception, string remoteEndpoint);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AriOutbound] Accept failed — the listener stays bound and accepts again after a backoff")]
    public static partial void AcceptLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AriOutbound] OnConnectionAccepted observer threw on {Notification}: remote={RemoteEndpoint} app={Application}; the connection and the other observers are unaffected")]
    public static partial void AcceptedObserverFault(ILogger logger, Exception exception, string notification, string? remoteEndpoint, string? application);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AriOutbound] Events observer threw on {EventType}: remote={RemoteEndpoint} app={Application}; the connection and the other observers are unaffected")]
    public static partial void EventsObserverFault(ILogger logger, Exception exception, string eventType, string remoteEndpoint, string application);
}

/// <summary>
/// Default <see cref="IAriOutboundListener"/> implementation.
/// Opens a <see cref="TcpListener"/>, performs the RFC 6455 HTTP upgrade handshake,
/// and promotes validated connections to <see cref="AriOutboundConnection"/> instances.
/// </summary>
/// <remarks>
/// Event parsing reuses the existing <see cref="AriClient.ParseEvent"/> helper so that
/// this listener sees the same typed-event hierarchy (<c>AriJsonContext.Default</c>) as
/// the inbound <see cref="AriClient"/>. Both entry points MUST deserialize identically —
/// if the registry ever grows, <see cref="AriClient.ParseEvent"/> is still the single
/// source of truth.
/// </remarks>
public sealed class AriOutboundListener : IAriOutboundListener
{
    private static readonly TimeSpan StopCloseTimeout = TimeSpan.FromSeconds(1);

    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    /// <summary>The wait after the first of a run of failed accepts.</summary>
    internal static readonly TimeSpan InitialAcceptBackoff = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest wait between failed accepts, however long the run.</summary>
    internal static readonly TimeSpan MaxAcceptBackoff = TimeSpan.FromSeconds(5);

    private readonly AriOutboundListenerOptions _options;
    private readonly GuardedHostLogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<Guid, TrackedConnection> _connections = new();
    private readonly Subject<AriOutboundConnection> _connectionSubject = new();
    private readonly OutboundGuardedStream<AriOutboundConnection> _connectionAccepted;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private readonly Lock _stopGate = new();
    private Task? _stopTask;
    private TaskCompletionSource _stopTransportEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _running;
    private int _disposed;

    // The clock each connection's idle deadline runs on. Settable by tests (via InternalsVisibleTo) to hold
    // or expire an armed deadline on a manual clock; the listener's own clock (accept backoff, stop
    // deadline) is not used for it, so a test of one never sees the other's timers.
    internal TimeProvider IdleTimeProvider { get; set; } = TimeProvider.System;

    // Test-only scheduling seam between the reader ending and the connection being untracked.
    internal Func<Task>? ReadEndedBeforeUntracking { get; set; }

    // Test-only scheduling seam before a stop takes ownership of its connection snapshot.
    internal Func<Task>? StopStarting { get; set; }

    public AriOutboundListener(
        IOptions<AriOutboundListenerOptions> options,
        ILogger<AriOutboundListener> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance whose accept backoff and shared stop deadline run on
    /// <paramref name="timeProvider"/>.
    /// </summary>
    internal AriOutboundListener(
        IOptions<AriOutboundListenerOptions> options,
        ILogger<AriOutboundListener> logger,
        TimeProvider timeProvider)
    {
        _options = options.Value;
        _logger = new GuardedHostLogger(logger);
        _timeProvider = timeProvider;
        _connectionAccepted = new OutboundGuardedStream<AriOutboundConnection>(_connectionSubject, ReportAcceptedObserverFault);
    }

    /// <summary>
    /// Replaces the listener's accept when set. Settable by tests (via InternalsVisibleTo), so a test
    /// can make accepts fail on demand instead of exhausting file descriptors to get a failure.
    /// </summary>
    internal Func<CancellationToken, ValueTask<TcpClient>>? AcceptOverride { get; set; }

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public int ActiveConnectionCount => _connections.Count;

    /// <summary>
    /// Observable that emits each accepted connection once the WebSocket handshake has completed and the <c>app</c>
    /// query parameter has been validated, and completes when the listener is disposed.
    /// </summary>
    /// <remarks>
    /// Each subscription is guarded on its own. An observer that throws loses only its own call: the connection it
    /// was told about stays open, tracked and served, the later observers are still told about it, the observer stays
    /// subscribed, and a throw on the completion does not keep <see cref="DisposeAsync"/> from finishing. Each failure
    /// is counted on <c>ari.outbound.subscriber_faults</c> (tag <c>surface=connection_accepted</c>) and then logged
    /// once at Warning with the exception; a metric listener that throws on that count, or a logger that throws on that
    /// line, is ignored. Only what throws on the delivering thread is caught, and <see cref="OutOfMemoryException"/> is
    /// not.
    /// </remarks>
    public IObservable<AriOutboundConnection> OnConnectionAccepted => _connectionAccepted;

    // The report of an announcement observer's failure: counted first, then logged, and whatever a metric listener or
    // the logger throws is dropped, so the handler goes on to serve the connection and the next observer is still told.
    private void ReportAcceptedObserverFault(Exception failure, string notification, AriOutboundConnection? connection)
    {
        try
        {
            AriMetrics.OutboundSubscriberFaults.Add(1, new KeyValuePair<string, object?>("surface", "connection_accepted"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A host's metric listener failed: the measurement is lost, and the line below is still written.
        }

        try
        {
            AriOutboundListenerLog.AcceptedObserverFault(
                _logger,
                failure,
                connection is null ? notification : "connection",
                connection?.RemoteEndpoint,
                connection?.ApplicationName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The line is lost; a failing log provider is the host's, and it stops nothing here.
        }
    }

    public IEnumerable<AriOutboundConnection> ActiveConnections =>
        _connections.Values.Select(static c => c.Connection);

    public IEnumerable<AriOutboundConnection> GetByApplication(string applicationName) =>
        _connections.Values
            .Where(c => string.Equals(c.Connection.ApplicationName, applicationName, StringComparison.OrdinalIgnoreCase))
            .Select(static c => c.Connection);

    /// <summary>
    /// Binds the listener and starts the accept loop. A start while the listener is running completes and
    /// binds nothing. The listener serves until <see cref="StopAsync"/> or <see cref="DisposeAsync"/>.
    /// </summary>
    /// <param name="ct">Unused: this start begins nothing that can be aborted.</param>
    public ValueTask StartAsync(CancellationToken ct = default)
    {
        // The parameter is deliberately unused: it means the start was aborted, and this start begins
        // nothing that can be aborted. The accept loop and every connection it serves get the token this
        // listener owns, which the listener's own stop cancels; a source linked to the start's token would
        // end them all when that token is cancelled after the start returned.
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return ValueTask.CompletedTask;
        lock (_stopGate)
        {
            _stopTask = null;
            _stopTransportEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // A start that throws after the exchange — an invalid ListenAddress, a port another listener
        // holds — gives the running flag back and leaves no listener, so the listener reports itself
        // stopped and a later start binds as a first one does. The source is built only once the
        // listener is bound, so a failed start has nothing else to release.
        var started = false;
        try
        {
            _listener = BoundListener.Start(_options.ListenAddress, _options.Port);
            started = true;
        }
        finally
        {
            if (!started)
                Volatile.Write(ref _running, 0);
        }

        _cts = new CancellationTokenSource();

        var endpoint = _listener.LocalEndpoint.ToString() ?? $"{_options.ListenAddress}:{_options.Port}";
        AriOutboundListenerLog.ListenerStarted(_logger, endpoint, _options.Path);

        // CancellationToken.None on the hand-off, and deliberately so. Task.Run's token skips a work
        // item that has not started yet, and the listener is already bound with this loop as the
        // only thing that serves it: a skipped hand-off leaves a listener that takes connections
        // into its backlog and never accepts one. The loop's token is read here rather than inside
        // the lambda. A DisposeAsync that gets there first releases _cts, whose Token getter would
        // then throw on the pool and fault a task nobody observes; a token read before the release
        // just reads as cancelled, and the loop ends at its first check.
        var token = _cts.Token;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(token), CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    /// <summary>Actual bound port — useful when tests pass Port=0 to get an ephemeral port.</summary>
    public int BoundPort =>
        _listener?.LocalEndpoint is IPEndPoint ep ? ep.Port : _options.Port;

    /// <summary>
    /// Stops accepting, sends all connection close frames concurrently, then waits for their answers
    /// under one shared one-second bound or until <paramref name="ct"/> is cancelled. The token never
    /// suppresses the close sends. Unanswered connections are aborted before they are released.
    /// </summary>
    public ValueTask StopAsync(CancellationToken ct = default)
    {
        lock (_stopGate)
        {
            if (_stopTask is null)
            {
                if (Interlocked.Exchange(ref _running, 0) == 0)
                    return ValueTask.CompletedTask;
                // Run independently of the caller's synchronization context. Any reentrant
                // callback takes this gate after the shared stop task has been cached.
                _stopTask = Task.Run(() => StopCoreAsync(ct), CancellationToken.None);
            }
            // Completion callbacks can stop each other's listeners concurrently. Join only
            // transport cleanup from those callbacks so publication cannot form a cycle.
            return new ValueTask(AriOutboundConnection.IsInCompletionCallback
                ? _stopTransportEnded.Task : _stopTask);
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        if (StopStarting is { } stopStarting)
            await stopStarting().ConfigureAwait(false);

        // Stopping a listener that is already down: the platform closed the socket under us, or a
        // concurrent DisposeAsync got there first. Either way the listener is not accepting, which is
        // the state this method exists to reach, so there is nothing to do and nothing to report.
        try { _listener?.Stop(); }
        catch (SocketException) { /* Best effort — the listener is already down */ }

        // Start every close before cancelling any reader. All connections share one deadline;
        // the caller's token can end the answer wait but cannot suppress any close frame.
        var snapshot = _connections.Values.ToArray();
        using var bound = new CancellationTokenSource(StopCloseTimeout, _timeProvider);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        await Task.WhenAll(snapshot.Select(tracked => tracked.Connection.CloseForStopAsync(wait.Token, bound.Token))).ConfigureAwait(false);

        if (_cts is not null)
            await _cts.CancelAsync().ConfigureAwait(false);
        if (_acceptLoop is not null)
            await _acceptLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        foreach (var tracked in snapshot)
            await tracked.Connection.ReleaseTransportAsync().ConfigureAwait(false);
        _connections.Clear();

        AriOutboundListenerLog.ListenerStopped(_logger);
        _stopTransportEnded.TrySetResult();
        foreach (var tracked in snapshot)
            await tracked.Connection.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // Every disposal after the first is a no-op, whether or not the listener was started.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await StopAsync().ConfigureAwait(false);
        _listener?.Dispose();
        AriOutboundConnection.PublishAcceptedCompletion(_connectionSubject);
        _connectionSubject.Dispose();
        _cts?.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var backoff = InitialAcceptBackoff;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await AcceptAsync(ct).ConfigureAwait(false);
                backoff = InitialAcceptBackoff;

                // Nothing runs between the accept and the hand-off, not even configuring the socket.
                // Anything that can fail for this one connection fails in the handler, which closes it
                // and reports it as that connection's error. Here it would reach the catches below,
                // which classify by type only: a SocketException would be logged as an accept failure
                // and backed off for, with the socket left open, and an ObjectDisposedException would
                // end the loop as if the listener had been stopped.
                //
                // CancellationToken.None on the hand-off, and deliberately so: this work item carries
                // the only reference to a connection already accepted, and a Task.Run token that
                // skipped it would leave that connection with no owner and nothing to close it. `ct`
                // travels with it as an argument instead. The sibling accept loop in this package
                // (AudioSocketServer.AcceptLoopAsync) needs no such token: it starts its handler inline,
                // without Task.Run.
                _ = Task.Run(() => HandleConnectionAsync(client, ct), CancellationToken.None);
                continue;
            }
            catch (OperationCanceledException)
            {
                // The stop path. `ct` is _cts.Token, cancelled by StopAsync (and so by DisposeAsync),
                // and the pending accept ended with it. Nothing is meant to be accepted after that, so
                // the loop ends rather than backing off.
                break;
            }
            catch (ObjectDisposedException)
            {
                // The Windows shape of that same stop: Stop() disposes the underlying socket under a
                // pending accept, and the accept surfaces the disposal. NOT reached on Linux, where
                // Stop() on a pending accept raises SocketException(OperationAborted) and the filtered
                // catch below takes it instead — this block is live on Windows, not dead code.
                break;
            }
            catch (SocketException) when (!IsRunning)
            {
                // The Linux shape of the stop: StopAsync clears _running BEFORE it calls Stop(), so an
                // accept aborted by that Stop() always arrives with IsRunning already false. IsRunning
                // is the discriminator and not `ct`, because StopAsync cancels _cts only after Stop()
                // returns — a filter on ct.IsCancellationRequested would race that ordering.
                break;
            }
            catch (SocketException ex)
            {
                // An accept that failed while the listener is still meant to be running: EMFILE/ENFILE,
                // a connection aborted in the backlog, ENOBUFS. Ending the loop here would leave
                // IsRunning reporting true over a socket still in LISTEN — the kernel would keep
                // completing handshakes nobody reads, so Asterisk's outbound connectors would hang
                // instead of being refused, and StartAsync could not restart it because _running is
                // already 1. So it is logged and the loop keeps accepting.
                AriOutboundListenerLog.AcceptLoopFailed(_logger, ex);
            }

            // A failure that persists fails every accept at once, and without a pause this loop would
            // spin and log without bound. The wait doubles with each consecutive failure up to the cap,
            // and a successful accept above starts it over.
            try
            {
                await Task.Delay(backoff, _timeProvider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Same stop path as above, caught while waiting out a backoff rather than while
                // accepting: _cts was cancelled by StopAsync. The loop ends.
                break;
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxAcceptBackoff.Ticks));
        }
    }

    private ValueTask<TcpClient> AcceptAsync(CancellationToken ct) =>
        AcceptOverride?.Invoke(ct) ?? _listener!.AcceptTcpClientAsync(ct);

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        // The unconditional close, and now the only one: every ending below — the two rejected
        // handshakes, a swallowed stop, a logged failure, or the read pump returning — leaves this
        // block, so the connection is released before the method returns, exactly where the
        // hand-written `finally` released it. By then ReadPumpAsync's own `finally` has already
        // disposed the connection wrapping this client's stream, so the order is unchanged too.
        // This is the one-owner rule for an accepted connection — "exactly one place disposes it, and
        // that place is the handler" —
        // now satisfied literally rather than approximately: one dispose site instead of three.
        using (client)
        {
            var remoteEndpoint = "unknown";
            NetworkStream? stream = null;
            try
            {
                // Reading the endpoint and configuring the socket are part of serving this connection,
                // so they run inside this try, where a failure is reported as this connection's error
                // and the `using` closes it. Both can throw: a socket that is already closed throws
                // ObjectDisposedException from the endpoint read, and one that rejects the option
                // throws SocketException. The endpoint is read first, so the error line names the peer
                // whenever the socket can still say who it is.
                remoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
                client.NoDelay = true;
                stream = client.GetStream();

                var upgradeRequest = await ReadUpgradeRequestAsync(stream, ct).ConfigureAwait(false);
                if (upgradeRequest is null)
                {
                    AriOutboundListenerLog.UpgradeRejected(_logger, remoteEndpoint, "malformed HTTP upgrade");
                    return;
                }

                var (rejectReason, appName) = Validate(upgradeRequest, _options);
                if (rejectReason is not null)
                {
                    AriOutboundListenerLog.UpgradeRejected(_logger, remoteEndpoint, rejectReason);
                    await SendErrorResponseAsync(stream, rejectReason, ct).ConfigureAwait(false);
                    return;
                }

                await SendUpgradeResponseAsync(stream, upgradeRequest.WebSocketKey!, ct).ConfigureAwait(false);

                var webSocket = WebSocket.CreateFromStream(
                    stream,
                    new WebSocketCreationOptions { IsServer = true });

                var subject = new Subject<AriEvent>();
                var connection = new AriOutboundConnection(appName!, remoteEndpoint, webSocket, subject, _logger);
                var tracked = new TrackedConnection(Guid.NewGuid(), connection, client, subject);
                _connections.TryAdd(tracked.Id, tracked);

                AriOutboundListenerLog.ConnectionAccepted(_logger, remoteEndpoint, appName!);

                // The connection is tracked before it is announced, so an observer can look up the
                // connection it is being told about. Every observer is guarded at its subscription, so what
                // one throws is reported by its guard and the announcement goes on to the next observer and
                // then to the read pump: an observer's failure costs no connection. Only what no guard
                // catches (OutOfMemoryException) can end the announcement here, and the read pump's
                // `finally`, the only other place that untracks, would then never run. So such an
                // announcement is released where it failed: untracked, aborted, then disposed, which
                // completes its event stream. The abort comes first because a graceful dispose sends a
                // close frame and waits, with no bound, for the far end to answer it.
                var announced = false;
                try
                {
                    _connectionSubject.OnNext(connection);
                    announced = true;
                }
                finally
                {
                    if (!announced)
                    {
                        _connections.TryRemove(tracked.Id, out _);
                        webSocket.Abort();
                        await connection.DisposeAsync().ConfigureAwait(false);
                    }
                }

                await ReadPumpAsync(tracked, webSocket, subject, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The stop token, `ct` — _cts.Token, cancelled by StopAsync and DisposeAsync. Every
                // await above is the handshake or the read pump under that token, so this is the
                // listener being stopped while this connection was being served. The `using (client)`
                // this method opens with still closes it.
                /* Best effort — the listener is stopping */
            }
            catch (WebSocketException ex)
            {
                AriOutboundListenerLog.ConnectionError(_logger, ex, remoteEndpoint);
            }
            catch (IOException ex)
            {
                AriOutboundListenerLog.ConnectionError(_logger, ex, remoteEndpoint);
            }
            catch (Exception ex)
            {
                AriOutboundListenerLog.ConnectionError(_logger, ex, remoteEndpoint);
            }
        }
    }

    private async Task ReadPumpAsync(
        TrackedConnection tracked,
        WebSocket webSocket,
        Subject<AriEvent> subject,
        CancellationToken ct)
    {
        var bufferWriter = new ArrayBufferWriter<byte>(8192);
        var idleTimeout = _options.ConnectionIdleTimeout;
        var appName = tracked.Connection.ApplicationName;

        try
        {
            while (!ct.IsCancellationRequested && webSocket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                bufferWriter.Clear();
                ValueWebSocketReceiveResult result;

                // The idle source owns the deadline's timer, on IdleTimeProvider, and the stop token
                // cancels it too: a linked source would arm its deadline on the system clock only.
                using var idleCts = idleTimeout > TimeSpan.Zero
                    ? new CancellationTokenSource(idleTimeout, IdleTimeProvider)
                    : new CancellationTokenSource();
                using var stopCancelsIdle = ct.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), idleCts);

                tracked.Connection.SetIdleDeadline(idleCts);
                try
                {
                    do
                    {
                        ct.ThrowIfCancellationRequested();
                        idleCts.Token.ThrowIfCancellationRequested();
                        var memory = bufferWriter.GetMemory(4096);
                        result = await webSocket.ReceiveAsync(memory, idleCts.Token).ConfigureAwait(false);
                        bufferWriter.Advance(result.Count);
                    }
                    while (!result.EndOfMessage);

                    // The idle bound fired inside the read that returned the final fragment: the read
                    // completed, so no catch runs, but the socket is aborted. The message is the
                    // consumer's, so it is delivered before the idle timeout ends the connection.
                    if (idleCts.IsCancellationRequested && !ct.IsCancellationRequested && !tracked.Connection.IsClosing)
                    {
                        Deliver(result, bufferWriter, subject);
                        AriOutboundListenerLog.IdleTimeout(_logger, tracked.Connection.RemoteEndpoint, appName, idleTimeout);
                        break;
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException
                    && idleCts.IsCancellationRequested && !ct.IsCancellationRequested && !tracked.Connection.IsClosing)
                {
                    // Classified by the reader's own signals — the idle source fired, no stop was
                    // requested, the connection is not closing. The type list is only the shape an
                    // aborted receive raises: a pending read sees the cancellation, a read that
                    // returned a fragment as the bound fired leaves the next one an aborted socket.
                    AriOutboundListenerLog.IdleTimeout(_logger, tracked.Connection.RemoteEndpoint, appName, idleTimeout);
                    break;
                }
                finally
                {
                    tracked.Connection.SetIdleDeadline(null);
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // Complete the close handshake so the client's CloseAsync returns cleanly.
                    try
                    {
                        if (webSocket.State == WebSocketState.CloseReceived)
                        {
                            await webSocket.CloseOutputAsync(
                                WebSocketCloseStatus.NormalClosure,
                                "client closed",
                                CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (WebSocketException) { /* Best effort */ }
                    catch (ObjectDisposedException) { /* Best effort */ }
                    break;
                }

                Deliver(result, bufferWriter, subject);
            }
        }
        catch (OperationCanceledException)
        {
            // The stop token, `ct` — _cts.Token, cancelled by StopAsync and DisposeAsync — and only
            // that. The idle timeout is the OTHER ending a cancellation can mean here, and it is
            // already taken by the filtered idle catch inside the loop above (idle fired, no stop,
            // not closing), which logs it and breaks; anything reaching here is the listener stopping.
            /* Best effort — the listener is stopping */
        }
        catch (WebSocketException) when (ct.IsCancellationRequested || tracked.Connection.IsClosing)
        {
            // A requested stop or the connection's close bound aborted this read.
        }
        catch (WebSocketException ex)
        {
            AriOutboundListenerLog.ConnectionError(_logger, ex, tracked.Connection.RemoteEndpoint);
        }
        finally
        {
            tracked.Connection.ReadEnded();
            if (ReadEndedBeforeUntracking is { } readEndedBeforeUntracking)
                await readEndedBeforeUntracking().ConfigureAwait(false);
            _connections.TryRemove(tracked.Id, out _);
            AriOutboundListenerLog.ConnectionClosed(_logger, tracked.Connection.RemoteEndpoint, appName);

            try { await tracked.Connection.DisposeAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { /* Best effort */ }
        }
    }

    private void Deliver(ValueWebSocketReceiveResult result, ArrayBufferWriter<byte> bufferWriter, Subject<AriEvent> subject)
    {
        if (result.MessageType == WebSocketMessageType.Text && bufferWriter.WrittenCount > 0)
        {
            var json = Encoding.UTF8.GetString(bufferWriter.WrittenSpan);
            var evt = AriClient.ParseEvent(json, _logger);
            if (evt is not null)
                subject.OnNext(evt);
        }
    }

    // ------------------------------------------------------------------ handshake

    internal sealed record UpgradeRequest(string Path, string? Query, string? WebSocketKey, string? Authorization);

    internal static async Task<UpgradeRequest?> ReadUpgradeRequestAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var totalRead = 0;

        while (totalRead < buffer.Length)
        {
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(totalRead), ct).ConfigureAwait(false);
            if (bytesRead == 0) return null;
            totalRead += bytesRead;

            if (Encoding.ASCII.GetString(buffer, 0, totalRead).Contains("\r\n\r\n", StringComparison.Ordinal))
                break;
        }

        var request = Encoding.ASCII.GetString(buffer, 0, totalRead);
        var lines = request.Split("\r\n");
        if (lines.Length == 0) return null;

        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;

        var fullPath = requestLine[1];
        var queryIdx = fullPath.IndexOf('?', StringComparison.Ordinal);
        var path = queryIdx >= 0 ? fullPath[..queryIdx] : fullPath;
        var query = queryIdx >= 0 ? fullPath[(queryIdx + 1)..] : null;

        string? wsKey = null;
        string? authorization = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                wsKey = line["Sec-WebSocket-Key:".Length..].Trim();
            else if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                authorization = line["Authorization:".Length..].Trim();
        }

        return new UpgradeRequest(path, query, wsKey, authorization);
    }

    internal static (string? rejectReason, string? application) Validate(
        UpgradeRequest request,
        AriOutboundListenerOptions options)
    {
        if (request.WebSocketKey is null)
            return ("missing Sec-WebSocket-Key", null);

        if (!string.Equals(request.Path, options.Path, StringComparison.Ordinal))
            return ($"path mismatch: expected={options.Path} actual={request.Path}", null);

        // The parentheses are load-bearing, not style: `&&` binds tighter than `||`, so dropping them
        // would parse this as `ExpectedUsername is not null || (ExpectedPassword is not null && !IsAuthorized(…))`
        // and invert the method. As written, `&&` short-circuits exactly where the outer `if` used to
        // guard — a listener with neither expectation configured still never consults the header.
        if ((options.ExpectedUsername is not null || options.ExpectedPassword is not null) &&
            !IsAuthorized(request.Authorization, options.ExpectedUsername, options.ExpectedPassword))
        {
            return ("basic auth mismatch", null);
        }

        var appName = ExtractApp(request.Query);
        if (appName is null)
            return ("missing app query parameter", null);

        if (options.AllowedApplications.Count > 0 &&
            !options.AllowedApplications.Contains(appName))
        {
            return ($"application '{appName}' not in allowed list", null);
        }

        return (null, appName);
    }

    private static bool IsAuthorized(string? authorizationHeader, string? expectedUser, string? expectedPass)
    {
        if (authorizationHeader is null) return false;
        const string prefix = "Basic ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var encoded = authorizationHeader[prefix.Length..].Trim();
        string decoded;
        try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
        catch (FormatException) { return false; }

        var sep = decoded.IndexOf(':', StringComparison.Ordinal);
        if (sep < 0) return false;

        var actualUser = decoded[..sep];
        var actualPass = decoded[(sep + 1)..];

        return string.Equals(actualUser, expectedUser ?? string.Empty, StringComparison.Ordinal) &&
               string.Equals(actualPass, expectedPass ?? string.Empty, StringComparison.Ordinal);
    }

    private static string? ExtractApp(string? query)
    {
        if (string.IsNullOrEmpty(query)) return null;
        foreach (var pair in query.Split('&'))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq < 0) continue;
            var key = pair[..eq];
            if (string.Equals(key, "app", StringComparison.OrdinalIgnoreCase))
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return null;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "SHA1 is required by RFC 6455 WebSocket protocol")]
    internal static async Task SendUpgradeResponseAsync(Stream stream, string wsKey, CancellationToken ct)
    {
        var acceptKey = Convert.ToBase64String(
            SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WebSocketGuid)));

        var response = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {acceptKey}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task SendErrorResponseAsync(Stream stream, string reason, CancellationToken ct)
    {
        // 400/401 without opening the WebSocket — mirrors how Asterisk itself rejects bad upgrades.
        var status = reason.Contains("auth", StringComparison.OrdinalIgnoreCase) ? "401 Unauthorized" : "400 Bad Request";
        var body = reason;
        var response = $"HTTP/1.1 {status}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed record TrackedConnection(
        Guid Id,
        AriOutboundConnection Connection,
        TcpClient Client,
        Subject<AriEvent> Subject);
}
