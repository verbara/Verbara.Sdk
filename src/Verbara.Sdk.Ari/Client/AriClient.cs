using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reactive.Subjects;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Verbara.Sdk;
using Verbara.Sdk.Ari.Diagnostics;
using Verbara.Sdk.Ari.Events;
using Verbara.Sdk.Ari.Internal;
using Verbara.Sdk.Ari.Resources;
using Verbara.Sdk.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Verbara.Sdk.Ari.Client;

internal static partial class AriClientLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "[ARI] Connected: base_url={BaseUrl} app={Application}")]
    public static partial void Connected(ILogger logger, string baseUrl, string application);

    [LoggerMessage(Level = LogLevel.Information, Message = "[ARI] Disconnected")]
    public static partial void Disconnected(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[ARI] Event received: event_type={EventType}")]
    public static partial void EventReceived(ILogger logger, string? eventType);

    [LoggerMessage(Level = LogLevel.Error, Message = "[ARI] WebSocket error")]
    public static partial void WebSocketError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[ARI] Reconnecting: delay_ms={DelayMs} attempt={Attempt}")]
    public static partial void Reconnecting(ILogger logger, long delayMs, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "[ARI] Reconnected: attempts={Attempt}")]
    public static partial void ReconnectedSuccess(ILogger logger, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[ARI] Event parse failed: event_type={EventType} json_length={JsonLength}")]
    public static partial void EventParseFailed(ILogger logger, Exception exception, string? eventType, int jsonLength);

    [LoggerMessage(Level = LogLevel.Error, Message = "[ARI] Reconnect gave up: max_attempts={MaxAttempts}")]
    public static partial void ReconnectGaveUp(ILogger logger, int maxAttempts);

    [LoggerMessage(Level = LogLevel.Error, Message = "[ARI] Reconnect rejected: status_code={StatusCode}, not retrying")]
    public static partial void ReconnectRejected(ILogger logger, Exception exception, int statusCode);

    // The loop's backoff could not be computed or waited: the reconnect ends here, Faulted, instead of dying where
    // nobody sees it. Tests match it by its event name.
    [LoggerMessage(Level = LogLevel.Error, Message = "[ARI] Reconnect backoff failed: the reconnect loop ends")]
    public static partial void ReconnectBackoffFailed(ILogger logger, Exception exception);

    // An out-of-memory reached the events loop's task: the client stops, Faulted, instead of dying where nobody sees it.
    // Tests match it by its event name.
    [LoggerMessage(Level = LogLevel.Error, Message = "[ARI] Out of memory in the events loop: the client stops receiving and does not reconnect")]
    public static partial void EventLoopOutOfMemory(ILogger logger, Exception exception);

    // The caller's DisconnectAsync or DisposeAsync left buffered events undelivered. Not "[ARI] Event dropped": a full
    // buffer, whose action (a larger buffer or a faster observer) is the wrong one for a caller's close.
    [LoggerMessage(Level = LogLevel.Warning, Message = "[ARI] Discarded on caller ending: count={Count}")]
    public static partial void EventsDiscardedOnCallerEnding(ILogger logger, long count);

    // An observer's failure is the observer's: event_type is the event it threw on, or "completion" or "error" at the
    // end of the stream. EventId fixed so that an alert can match it across releases.
    [LoggerMessage(EventId = 1101, Level = LogLevel.Warning,
        Message = "[ARI] Observer threw on {EventType}; the other observers and later events are unaffected")]
    public static partial void ObserverFault(ILogger logger, Exception exception, string? eventType);

    // Instead of "[ARI] Connected", which a client that connected nothing must not write.
    [LoggerMessage(EventId = 1102, Level = LogLevel.Information,
        Message = "[ARI] REST only: EventsEnabled is off, no events connection: base_url={BaseUrl} app={Application}")]
    public static partial void RestOnly(ILogger logger, string baseUrl, string application);
}

/// <summary>
/// ARI client implementation using HttpClient for REST and ClientWebSocket for events.
/// </summary>
public sealed class AriClient : IAriClient
{
    private readonly AriClientOptions _options;
    private readonly ILogger<AriClient> _logger;
    private readonly HttpClient _httpClient;

    // Read once, in the constructor. The options object is held by reference and can change afterwards, and a client
    // that changed shape after construction has no meaning.
    private readonly bool _eventsEnabled;
    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _cts;
    private Task? _eventLoop;

    // What _eventLoop runs on. While a connect dials it is the previous connection, and _cts and _webSocket are the connect's.
    private Connection? _connection;
    private readonly Subject<AriEvent> _eventSubject = new();
    // The buffer of the current connection, between the events socket and the observers. Created by each
    // ConnectAsync that connects, kept by the reconnect loop across a loss, and released by the caller's
    // DisconnectAsync or DisposeAsync, which deliver none of what it still holds. Null between connections.
    private AriEventPump? _pump;

    // The delivery of the latest buffer an ending took, from its request on. A dispatch of it can still be running when the
    // caller connects again or ends the client again: without waiting for the first ending, or after one called from inside
    // that dispatch, which does not wait for it. The next connection delivers nothing until it is over, a later ending waits
    // for it, and the stream is not completed before it.
    private Task? _lastDelivery;

    // The closes under way: each the close frame, the wait for its answer and the end of the events loop, all within
    // CloseTimeout and none of it waiting for an observer. A later ending leaves a close to whoever began it.
    private Task _closing = Task.CompletedTask;

    // Completed once the first DisposeAsync has finished: a second one waits for it.
    private readonly TaskCompletionSource _disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Held, never across an await, while a connect starts, while it publishes its connection, and while an ending publishes
    // its request. An ending therefore comes before a connection, which then withdraws, or finds the whole of it.
    private readonly Lock _connectionGate = new();

    // Under _connectionGate: the number of the latest connect, and of the latest one withdrawn, by a DisconnectAsync or by a
    // later connect that took its place. A connect is withdrawn by number, so the request outlives the next connect.
    private long _attempt;
    private long _withdrawnAttempt;

    // Under _connectionGate: the latest connect has not ended, and _cts and _webSocket are its own to release. Nobody else
    // disposes a socket that is dialling: a ClientWebSocket disposed between the upgrade's answer and the end of its
    // ConnectAsync drops the open connection without closing it, and only the garbage collector then does.
    private bool _dialing;

    // What an events loop runs on: the connection of one connect, its redials included. A loop uses this and not the
    // client's fields, which hold another connection's once the caller has connected again without waiting for its
    // DisconnectAsync.
    private sealed class Connection(long number, AriEventPump pump, CancellationTokenSource source, ClientWebSocket socket)
    {
        /// <summary>The number of the connect that made it.</summary>
        public long Number => number;

        public AriEventPump Pump => pump;

        public CancellationTokenSource Source => source;

        /// <summary>Its current socket. Only its own loop replaces it, on a redial.</summary>
        public ClientWebSocket Socket { get; set; } = socket;

        /// <summary>Whether its loop is over. Under <c>_connectionGate</c>.</summary>
        public bool Ended { get; set; }

        /// <summary>Whether a later connect took its place and closes it. Under <c>_connectionGate</c>.</summary>
        public bool Replaced { get; set; }
    }

    // The dispatch the current execution context runs in, if any: set for every event the pump hands the observers,
    // and marked finished once they have returned. A caller's ending started from inside an observer's OnNext reads
    // it, and does not wait for the dispatch that is waiting for it.
    private readonly AsyncLocal<DispatchFrame?> _dispatchFrame = new();

    private sealed class DispatchFrame
    {
        // Written once, by the dispatch's own finally; read by an ending on any thread.
        public volatile bool Finished;
    }

    private bool InDispatch => _dispatchFrame.Value is { Finished: false };

    private static readonly KeyValuePair<string, object?> BufferFullReason = new("reason", "buffer_full");
    private static readonly KeyValuePair<string, object?> CallerEndingReason = new("reason", "caller_ending");
    private int _state = (int)AriConnectionState.Initial;
    private int _disposed;

    public AriConnectionState State => (AriConnectionState)Volatile.Read(ref _state);
    public bool IsConnected => State == AriConnectionState.Connected;

    /// <summary>
    /// The events loop started by <see cref="ConnectAsync"/>, reconnects included. It completes only when
    /// the client will neither receive nor dial again: cancelled, auto-reconnect off, given up, refused, or out of
    /// memory.
    /// Tests wait on it instead of a clock.
    /// </summary>
    internal Task? EventLoop => _eventLoop;

    // The clock this client's bounds on Asterisk run on: both dials of the events socket (the caller's own
    // in ConnectAsync and the reconnect loop's), and the wait for Asterisk to answer a disconnect's close.
    // Settable by tests (via InternalsVisibleTo) to drive them on a manual clock.
    internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    // The clock the reconnect loop's backoff waits on. Settable by tests (via InternalsVisibleTo) to hold or end a
    // backoff on a manual clock; the bounds above stay on TimeProvider, so a test of one never sees the other's timers.
    internal TimeProvider ReconnectDelayTimeProvider { get; set; } = TimeProvider.System;

    // Null in production. Runs on the disposing thread once the first disposal has published its request and before it acts
    // on it. Set by tests (via InternalsVisibleTo) to hold it there.
    internal Action? DisposalRequested { get; set; }

    // How long a dial of the events socket may take before it counts as failed: the caller's own dial in
    // ConnectAsync, which then faults, and each dial of the reconnect loop, which then counts as a failed
    // attempt. Not an option: one fixed bound governs both dials. Settable by tests (via InternalsVisibleTo);
    // see AriConnectBound for the value.
    internal TimeSpan ConnectTimeout { get; set; } = AriConnectBound.Default;

    // How long DisconnectAsync waits for Asterisk to answer its close frame before it lets the socket go.
    // Five seconds, the same as the reconnect dial's bound; it runs on TimeProvider.
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    private void SetState(AriConnectionState newState) =>
        Interlocked.Exchange(ref _state, (int)newState);

    public IAriChannelsResource Channels { get; }
    public IAriBridgesResource Bridges { get; }
    public IAriPlaybacksResource Playbacks { get; }
    public IAriRecordingsResource Recordings { get; }
    public IAriEndpointsResource Endpoints { get; }
    public IAriApplicationsResource Applications { get; }
    public IAriSoundsResource Sounds { get; }
    public IAriDeviceStatesResource DeviceStates { get; }
    public IAriAsteriskResource Asterisk { get; }
    public IAriMailboxesResource Mailboxes { get; }
    public IAudioServer? AudioServer { get; }

    public async ValueTask GenerateUserEventAsync(string eventName, string application, string? source = null, CancellationToken cancellationToken = default)
    {
        var url = $"events/user/{Uri.EscapeDataString(eventName)}?application={Uri.EscapeDataString(application)}";
        if (source is not null) url += $"&source={Uri.EscapeDataString(source)}";
        var response = await _httpClient.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
        await response.EnsureAriSuccessAsync().ConfigureAwait(false);
    }

    public AriClient(IOptions<AriClientOptions> options, ILogger<AriClient> logger, IAudioServer? audioServer = null)
    {
        _options = options.Value;
        // No validator runs on this path (factories, Options.Create, a registration built by hand): with
        // AutoReconnect on, a value the reconnect backoff cannot use is rejected here, naming the option, instead of
        // in a loop after a loss. Checked before the HttpClient exists, so a rejected client leaves nothing to dispose.
        ReconnectRule.ThrowIfUnusable(_options);
        _logger = logger;
        _eventsEnabled = _options.EventsEnabled;
        if (!_eventsEnabled)
            _state = (int)AriConnectionState.RestOnly;

        // The HttpClient disposes the logging handler, and the logging handler its inner handler.
        var handler = new AriLoggingHandler(logger);
        handler.InnerHandler = new HttpClientHandler();
        _httpClient = new HttpClient(handler) { BaseAddress = new Uri(_options.BaseUrl.TrimEnd('/') + "/ari/") };
        var authBytes = Encoding.UTF8.GetBytes($"{_options.Username}:{_options.Password}");
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));

        AudioServer = audioServer;
        Channels = new AriChannelsResource(_httpClient, _options);
        Bridges = new AriBridgesResource(_httpClient, _options);
        Playbacks = new AriPlaybacksResource(_httpClient);
        Recordings = new AriRecordingsResource(_httpClient);
        Endpoints = new AriEndpointsResource(_httpClient);
        Applications = new AriApplicationsResource(_httpClient);
        Sounds = new AriSoundsResource(_httpClient);
        DeviceStates = new AriDeviceStatesResource(_httpClient);
        Asterisk = new AriAsteriskResource(_httpClient);
        Mailboxes = new AriMailboxesResource(_httpClient);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <inheritdoc cref="IAriClient.ConnectAsync" path="/remarks/node()" />
    /// <para>
    /// None of the client's own awaits, on this call or any other, its REST resources included, resumes on the caller's
    /// <see cref="SynchronizationContext"/>: a thread that blocks on the call from a single-threaded context is not needed
    /// for it to finish.
    /// </para>
    /// <para>
    /// A connection made after a loss does not wait for the events the lost one left buffered: they are delivered first, in
    /// order and one at a time, while the new connection's wait in a buffer of their own. If that buffer fills meanwhile, it
    /// discards its oldest event for each new one, counted on <c>ari.events.dropped</c> with <c>reason=buffer_full</c>.
    /// </para>
    /// <para>
    /// The client has one connection at a time. A call made while the client reads <see cref="AriConnectionState.Connected"/>
    /// or <see cref="AriConnectionState.Reconnecting"/> takes that connection's place: it closes it as
    /// <see cref="DisconnectAsync"/> does, waiting at most 5 s for Asterisk's answer, or stops its redial, and then dials.
    /// What the closed connection left buffered is delivered first, as after a loss.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">
    /// The client, one with <see cref="AriClientOptions.EventsEnabled"/> on, has been disposed. Nothing is dialled.
    /// </exception>
    public async ValueTask ConnectAsync(CancellationToken cancellationToken = default)
    {
        // No socket, no token source, no pump, no loop and no network: the token has no dial to bound, so it is not
        // read. A probe here would make a host's start depend on Asterisk, with no loop to recover it; reachability is
        // the health check's.
        if (!_eventsEnabled)
        {
            AriClientLog.RestOnly(_logger, _options.BaseUrl, _options.Application);
            return;
        }

        // This attempt's own source and socket, in the fields before anything is awaited, in one step with the checks that
        // the client is not disposed and not already connecting: an ending that comes later finds them, and a refused call
        // dials nothing. A connection still live is withdrawn in that step, so it neither dials again nor writes the state,
        // and is closed before this one dials. What a previous connection that is over left in the fields is released here;
        // what a loop still runs on is released as that loop ends, and what another dial runs on as that dial ends.
        //
        // The source is the connection's, owned by this client and linked to nothing: the events loop and the
        // reconnect run on it, and only DisconnectAsync and DisposeAsync cancel it. The caller's token reaches the
        // dial and nothing after it — a host that connects on its start or stopping token, or a request handler on
        // its request token, cancels that token once the connect has returned, and the connection goes on. Linked
        // to the caller's token, the source let that cancellation end the events loop in silence, abort the socket
        // and leave the state reading Connected.
        //
        // Nothing is caught here: the exception, its type and its stack reach the caller as they are. The flag is the
        // only thing the dial reports back, and the dial is the last thing awaited, so the finally can tell an attempt
        // that ended without a connection from one that did connect. An attempt that ended without a connection is
        // over — a first dial starts no reconnect loop — so it leaves a terminal state instead of reading as one still
        // dialling.
        //
        // The dial is bounded by ConnectTimeout, as the reconnect loop's is: an Asterisk that takes the
        // connection and never answers the upgrade faults the attempt (a WebSocketException carrying a
        // TimeoutException) instead of holding it for as long as the caller's token allows. It runs on a source
        // of its own, linked to the caller's token and to the connection's, and released as the dial returns: the
        // caller can still withdraw the dial, and a DisconnectAsync or DisposeAsync during it ends it at once
        // instead of leaving it to the bound.
        var attempt = 0L;
        var connected = false;
        CancellationTokenSource? cts = null;
        ClientWebSocket? socket = null;
        TaskCompletionSource? closing = null;
        try
        {
            cts = new CancellationTokenSource();
            var loopToken = cts.Token;
            socket = new ClientWebSocket();
            CancellationTokenSource? previousSource;
            ClientWebSocket? previousSocket;
            bool releasePrevious;
            Connection? replaced;
            Task? replacedLoop;
            lock (_connectionGate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
                if (State == AriConnectionState.Connecting)
                    throw new InvalidOperationException(AlreadyConnectingMessage);

                attempt = ++_attempt;
                replaced = _connection is { Ended: false } live && live.Number > _withdrawnAttempt ? live : null;
                replacedLoop = _eventLoop;
                _withdrawnAttempt = attempt - 1;
                if (replaced is not null)
                {
                    replaced.Replaced = true;
                    closing = BeginClosing();
                }

                SetState(AriConnectionState.Connecting);
                releasePrevious = !_dialing && _connection is null or { Ended: true };
                _dialing = true;
                previousSource = Interlocked.Exchange(ref _cts, cts);
                previousSocket = Interlocked.Exchange(ref _webSocket, socket);
            }

            if (releasePrevious)
                Release(previousSource, previousSocket);

            if (replaced is not null)
            {
                using var withdrawn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, loopToken);
                await CloseAsync(replaced.Source, replaced.Socket, replacedLoop, CancellationToken.None, withdrawn.Token).ConfigureAwait(false);
                closing!.TrySetResult();
            }

            var authBytes = Encoding.UTF8.GetBytes($"{_options.Username}:{_options.Password}");
            socket.Options.SetRequestHeader("Authorization",
                "Basic " + Convert.ToBase64String(authBytes));

            var wsUrl = _options.BaseUrl.TrimEnd('/')
                .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
                .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase);
            var uri = new Uri($"{wsUrl}/ari/events?api_key={Uri.EscapeDataString(_options.Username)}:{Uri.EscapeDataString(_options.Password)}&app={Uri.EscapeDataString(_options.Application)}");

            using (var dial = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cts.Token))
                await AriConnectBound.ConnectAsync(socket, uri, ConnectTimeout, TimeProvider, dial.Token).ConfigureAwait(false);

            // The loop reads only once started: on a pool thread, outside the lock, and after the state reads Connected.
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_connectionGate)
            {
                // A caller's ending that came first may have looked for a connection to end and found none, so none is
                // made. One that comes after this block finds all of it, and waits for the loop.
                if (IsWithdrawn(attempt))
                    throw new OperationCanceledException(WithdrawnMessage, loopToken);

                // This connection's own buffer, with one consumer. One a previous connection left (lost, with nothing
                // reconnecting it, and never ended by its caller) is delivered first, by the new buffer's consumer. This
                // call does not wait for it: an observer still handling one of those events may be waiting for this
                // connection.
                var pump = new AriEventPump();
                pump.OnEventDropped = _ => AriMetrics.EventsDropped.Add(1, BufferFullReason);
                pump.Start(DispatchAsync, earlier: _pump, _lastDelivery);
                _lastDelivery = null;
                Interlocked.Exchange(ref _pump, pump);
                _connection = new Connection(attempt, pump, cts, socket);
                _dialing = false;
                _eventLoop = RunEventLoopAsync(start.Task, _connection, loopToken);

                // Last, so a caller that acts on IsConnected from another thread finds the whole connection to end. And
                // inside the try, not after it: a finally runs BEFORE the statement that follows its block, so a
                // terminal write left unguarded there would land on the success path and be overwritten a statement
                // later — undetectable by any test, since no observer exists between the two writes. Keeping the success
                // write inside the try puts the finally last on every path, which is what makes that mutation observable.
                connected = true;
                SetState(AriConnectionState.Connected);
            }

            start.SetResult();
        }
        finally
        {
            closing?.TrySetResult();
            if (!connected)
            {
                // Which terminal state is decided by who ended the attempt, read from what can withdraw it — the
                // caller's token, and the client's own endings — never from the exception. A cancellation raised inside
                // the transport carries a token nobody here held, so neither the exception's type nor its own
                // CancellationToken can say whether the attempt was withdrawn. A withdrawal is not a failure, and rests
                // where DisconnectAsync leaves the client; anything else, the bound's expiry included, faulted. Once the
                // caller has connected again, the state is that connect's; a refused connect has no number and writes none.
                lock (_connectionGate)
                {
                    if (attempt != 0 && _attempt == attempt)
                    {
                        _dialing = false;
                        SetState(cancellationToken.IsCancellationRequested || IsWithdrawn(attempt)
                            ? AriConnectionState.Disconnected
                            : AriConnectionState.Faulted);
                    }
                }

                ReleaseAttempt(cts, socket);
            }
        }

        AriClientLog.Connected(_logger, _options.BaseUrl, _options.Application);
    }

    private const string WithdrawnMessage = "The client was disconnected or disposed before its connection was ready.";

    private const string AlreadyConnectingMessage =
        "The ARI client is Connecting: an earlier ConnectAsync has not returned yet. Await that call, or end it with DisconnectAsync, before connecting again.";

    // Whether a DisconnectAsync or a DisposeAsync has ended this connect, or the connection it made, or a later connect has
    // taken its place. Read under _connectionGate, where each publishes its request. They cancel the attempt's source only
    // later, so its token would not tell.
    private bool IsWithdrawn(long attempt) => _withdrawnAttempt >= attempt || Volatile.Read(ref _disposed) != 0;

    // Writes a state a connection's loop has reached, unless its caller has ended it: from that request on the state is the
    // ending's, or a newer connect's.
    private bool TrySetState(Connection connection, AriConnectionState newState)
    {
        lock (_connectionGate)
        {
            if (IsWithdrawn(connection.Number))
                return false;

            SetState(newState);
            return true;
        }
    }

    // The socket of a connection's next redial, already where an ending looks for it. Null once the caller has ended the
    // connection: the field can be a newer connect's by then.
    private ClientWebSocket? NewSocketUnlessWithdrawn(Connection connection)
    {
        lock (_connectionGate)
        {
            if (IsWithdrawn(connection.Number))
                return null;

            var socket = new ClientWebSocket();
            connection.Socket = socket;
            Volatile.Write(ref _webSocket, socket);
            return socket;
        }
    }

    // The end of a connection's loop. If nobody ended or replaced the connection, it was lost with nothing reconnecting it,
    // however it went: the client does not go on reading Connected. A connect made while the loop was still running left it
    // what it runs on, which is released here; otherwise the fields still hold it, for the next connect or the disposal.
    private void EndLoop(Connection connection)
    {
        lock (_connectionGate)
        {
            connection.Ended = true;
            if (!IsWithdrawn(connection.Number) && State == AriConnectionState.Connected)
                SetState(AriConnectionState.Disconnected);

            if (ReferenceEquals(_webSocket, connection.Socket))
                return;
        }

        Release(connection.Source, connection.Socket);
    }

    private static void Release(CancellationTokenSource? source, ClientWebSocket? socket)
    {
        socket?.Dispose();
        source?.Dispose();
    }

    // An attempt that ended without a connection is over, so its source and its socket are released now, not left
    // for the next attempt or for disposal. Each field is cleared only while it
    // still holds this attempt's, since a concurrent ConnectAsync may have replaced it.
    private void ReleaseAttempt(CancellationTokenSource? cts, ClientWebSocket? socket)
    {
        if (cts is not null)
        {
            Interlocked.CompareExchange(ref _cts, null, cts);
            cts.Dispose();
        }

        if (socket is not null)
        {
            Interlocked.CompareExchange(ref _webSocket, null, socket);
            socket.Dispose();
        }
    }

    private ValueTask DispatchAsync(AriEvent evt)
    {
        var frame = new DispatchFrame();
        _dispatchFrame.Value = frame;
        try
        {
            var sw = Stopwatch.StartNew();
            _eventSubject.OnNext(evt);
            AriMetrics.EventsDispatched.Add(1);
            AriMetrics.EventDispatchMs.Record(sw.Elapsed.TotalMilliseconds);
            return ValueTask.CompletedTask;
        }
        finally
        {
            frame.Finished = true;
        }
    }

    // The task ConnectAsync starts. Nothing awaits it for its outcome, so nothing above this frame can be told of an
    // out-of-memory: the catches below it let one through (it is not a failed frame, a socket error or a failed
    // attempt, and is not retried), and it ends here as a give-up does, once and loudly, with the socket released.
    // Not rethrown: a faulted task nobody reads would only hide it again.
    private async Task RunEventLoopAsync(Task started, Connection connection, CancellationToken ct)
    {
        try
        {
            await started.ConfigureAwait(false);
            await EventLoopAsync(connection, ct).ConfigureAwait(false);
        }
        catch (OutOfMemoryException ex)
        {
            connection.Socket.Dispose();
            AriClientLog.EventLoopOutOfMemory(_logger, ex);
            TrySetState(connection, AriConnectionState.Faulted);
        }
        finally
        {
            EndLoop(connection);
        }
    }

    private async Task EventLoopAsync(Connection connection, CancellationToken ct)
    {
        var socket = connection.Socket;
        var pump = connection.Pump;
        var bufferWriter = new ArrayBufferWriter<byte>(8192);

        try
        {
            while (!ct.IsCancellationRequested && socket.State is WebSocketState.Open or WebSocketState.CloseSent)
            {
                bufferWriter.Clear();
                ValueWebSocketReceiveResult result;

                // Read potentially fragmented message segments into the buffer writer
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var memory = bufferWriter.GetMemory(4096);
                    result = await socket.ReceiveAsync(memory, ct).ConfigureAwait(false);
                    bufferWriter.Advance(result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.State == WebSocketState.CloseReceived)
                    {
                        // Finish a peer-first handshake before reconnect can release this socket or dial again.
                        // The connection's cancellation does not cancel the answer; the existing close bound does.
                        using var closeBound = new CancellationTokenSource(CloseTimeout, TimeProvider);
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", closeBound.Token).ConfigureAwait(false);
                    }

                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text && bufferWriter.WrittenCount > 0)
                {
                    var json = Encoding.UTF8.GetString(bufferWriter.WrittenSpan);
                    var evt = ParseEvent(json, _logger);
                    if (evt is not null)
                    {
                        AriMetrics.EventsReceived.Add(1);
                        AriClientLog.EventReceived(_logger, evt.Type);
                        pump.TryEnqueue(evt);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client's own teardown. `ct` is `_cts.Token`, the connection's source, which only
            // `DisconnectAsync` and `DisposeAsync` cancel — the token the caller handed `ConnectAsync` does not
            // reach it — so a cancellation reaching here is the receive loop being told to stop, never a
            // socket that failed. Swallowing it is what lets control fall through to the auto-reconnect check
            // below, which re-reads the same `ct`: a cancelled loop leaves the method without dialling.
            /* Best effort — the client is disconnecting */
        }
        catch (WebSocketException) when (ct.IsCancellationRequested)
        {
            // A requested stop can abort a pending receive before it reports the cancellation.
        }
        catch (WebSocketException ex)
        {
            AriClientLog.WebSocketError(_logger, ex);
        }

        // Auto-reconnect with exponential backoff, unless the caller has ended this connection.
        if (_options.AutoReconnect && !ct.IsCancellationRequested && TrySetState(connection, AriConnectionState.Reconnecting))
        {
            await ReconnectLoopAsync(connection, ct).ConfigureAwait(false);
        }
    }

    private async Task ReconnectLoopAsync(Connection connection, CancellationToken ct)
    {
        // The connection that ended is released before the first backoff, which can end the loop. From here on an
        // attempt that fails releases its own socket in its catch; a cancelled one leaves it to DisposeAsync.
        connection.Socket.Dispose();

        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            attempt++;

            if (_options.MaxReconnectAttempts > 0 && attempt > _options.MaxReconnectAttempts)
            {
                AriClientLog.ReconnectGaveUp(_logger, _options.MaxReconnectAttempts);
                TrySetState(connection, AriConnectionState.Faulted);
                return;
            }

            try
            {
                // The options are held by reference and can change after construction, so the rule the constructor
                // checked is checked again here; Compute and the delay throw on what it rejects.
                ReconnectRule.ThrowIfUnusable(_options);
                var delay = global::Verbara.Sdk.Resilience.BackoffSchedule.Compute(
                    attempt,
                    _options.ReconnectInitialDelay,
                    _options.ReconnectMultiplier,
                    _options.ReconnectMaxDelay);

                AriMetrics.Reconnections.Add(1);
                AriClientLog.Reconnecting(_logger, (long)delay.TotalMilliseconds, attempt);
                await Task.Delay(delay, ReconnectDelayTimeProvider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The backoff cannot be computed or waited. It would fail the same way on every iteration, with no
                // delay, so it is not a failed attempt to retry: the loop ends as a give-up does, once, loudly.
                AriClientLog.ReconnectBackoffFailed(_logger, ex);
                TrySetState(connection, AriConnectionState.Faulted);
                return;
            }

            // The socket dialled in this iteration. The 401 filter reads its status from here, not from
            // _webSocket, which a concurrent ConnectAsync may already have replaced.
            ClientWebSocket? socket = null;
            try
            {
                socket = NewSocketUnlessWithdrawn(connection);
                if (socket is null)
                    return;

                // A refused upgrade surfaces only as WebSocketException; keep its HTTP status.
                socket.Options.CollectHttpResponseDetails = true;

                var authBytes = Encoding.UTF8.GetBytes($"{_options.Username}:{_options.Password}");
                socket.Options.SetRequestHeader("Authorization",
                    "Basic " + Convert.ToBase64String(authBytes));

                var wsUrl = _options.BaseUrl.TrimEnd('/')
                    .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
                    .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase);
                var uri = new Uri($"{wsUrl}/ari/events?api_key={Uri.EscapeDataString(_options.Username)}:{Uri.EscapeDataString(_options.Password)}&app={Uri.EscapeDataString(_options.Application)}");

                await AriConnectBound.ConnectAsync(socket, uri, ConnectTimeout, TimeProvider, ct).ConfigureAwait(false);
                TrySetState(connection, AriConnectionState.Connected);
                AriClientLog.ReconnectedSuccess(_logger, attempt);

                // Restart event loop (recursive but tail-position — runs the receive loop again)
                await EventLoopAsync(connection, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (WebSocketException ex) when (socket?.HttpStatusCode == HttpStatusCode.Unauthorized)
            {
                // 401 Unauthorized — credentials are wrong, do not retry. Final for this client instance.
                socket.Dispose();
                AriClientLog.ReconnectRejected(_logger, ex, (int)HttpStatusCode.Unauthorized);
                TrySetState(connection, AriConnectionState.Faulted);
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The next attempt dials a new socket, so this one is released here.
                socket?.Dispose();
                AriClientLog.WebSocketError(_logger, ex);
            }

            // Next-iteration delay is computed from `attempt` via BackoffSchedule at top of loop.
        }
    }

    // Registry mapping ARI event type names to their AOT-safe JsonTypeInfo.
    // Uses a helper to cast JsonTypeInfo<T> → JsonTypeInfo<AriEvent> via the untyped base.
    private static readonly Dictionary<string, JsonTypeInfo> s_eventParsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["StasisStart"] = AriJsonContext.Default.StasisStartEvent,
        ["StasisEnd"] = AriJsonContext.Default.StasisEndEvent,
        ["ChannelStateChange"] = AriJsonContext.Default.ChannelStateChangeEvent,
        ["ChannelDtmfReceived"] = AriJsonContext.Default.ChannelDtmfReceivedEvent,
        ["ChannelHangupRequest"] = AriJsonContext.Default.ChannelHangupRequestEvent,
        ["BridgeCreated"] = AriJsonContext.Default.BridgeCreatedEvent,
        ["BridgeDestroyed"] = AriJsonContext.Default.BridgeDestroyedEvent,
        ["ChannelEnteredBridge"] = AriJsonContext.Default.ChannelEnteredBridgeEvent,
        ["ChannelLeftBridge"] = AriJsonContext.Default.ChannelLeftBridgeEvent,
        ["PlaybackStarted"] = AriJsonContext.Default.PlaybackStartedEvent,
        ["PlaybackFinished"] = AriJsonContext.Default.PlaybackFinishedEvent,
        ["Dial"] = AriJsonContext.Default.DialEvent,
        ["ChannelToneDetected"] = AriJsonContext.Default.ChannelToneDetectedEvent,
        ["ChannelCreated"] = AriJsonContext.Default.ChannelCreatedEvent,
        ["ChannelDestroyed"] = AriJsonContext.Default.ChannelDestroyedEvent,
        ["ChannelVarset"] = AriJsonContext.Default.ChannelVarsetEvent,
        ["ChannelHold"] = AriJsonContext.Default.ChannelHoldEvent,
        ["ChannelUnhold"] = AriJsonContext.Default.ChannelUnholdEvent,
        ["ChannelTalkingStarted"] = AriJsonContext.Default.ChannelTalkingStartedEvent,
        ["ChannelTalkingFinished"] = AriJsonContext.Default.ChannelTalkingFinishedEvent,
        ["ChannelConnectedLine"] = AriJsonContext.Default.ChannelConnectedLineEvent,
        ["RecordingStarted"] = AriJsonContext.Default.RecordingStartedEvent,
        ["RecordingFinished"] = AriJsonContext.Default.RecordingFinishedEvent,
        ["EndpointStateChange"] = AriJsonContext.Default.EndpointStateChangeEvent,
        // Sprint 1 — Transfer and recording events
        ["BridgeAttendedTransfer"] = AriJsonContext.Default.BridgeAttendedTransferEvent,
        ["BridgeBlindTransfer"] = AriJsonContext.Default.BridgeBlindTransferEvent,
        ["ChannelTransfer"] = AriJsonContext.Default.ChannelTransferEvent,
        ["BridgeMerged"] = AriJsonContext.Default.BridgeMergedEvent,
        ["BridgeVideoSourceChanged"] = AriJsonContext.Default.BridgeVideoSourceChangedEvent,
        ["RecordingFailed"] = AriJsonContext.Default.RecordingFailedEvent,
        // Sprint 3 — Complementary ARI events
        ["ChannelCallerId"] = AriJsonContext.Default.ChannelCallerIdEvent,
        ["ChannelDialplan"] = AriJsonContext.Default.ChannelDialplanEvent,
        ["ChannelUserevent"] = AriJsonContext.Default.ChannelUsereventEvent,
        ["DeviceStateChanged"] = AriJsonContext.Default.DeviceStateChangedEvent,
        ["PlaybackContinuing"] = AriJsonContext.Default.PlaybackContinuingEvent,
        ["ContactStatusChange"] = AriJsonContext.Default.ContactStatusChangeEvent,
        ["PeerStatusChange"] = AriJsonContext.Default.PeerStatusChangeEvent,
        ["TextMessageReceived"] = AriJsonContext.Default.TextMessageReceivedEvent,
        // Sprint 5 — ARI events for Asterisk 12-22+
        ["ApplicationReplaced"] = AriJsonContext.Default.ApplicationReplacedEvent,
        ["ApplicationMoveFailed"] = AriJsonContext.Default.ApplicationMoveFailedEvent,
        ["ApplicationRegistered"] = AriJsonContext.Default.ApplicationRegisteredEvent,
        ["ApplicationUnregistered"] = AriJsonContext.Default.ApplicationUnregisteredEvent,
        ["MissingParams"] = AriJsonContext.Default.MissingParamsEvent,
        ["ReferTo"] = AriJsonContext.Default.ReferToEvent,
        ["ReferredBy"] = AriJsonContext.Default.ReferredByEvent,
        ["RequiredDestination"] = AriJsonContext.Default.RequiredDestinationEvent,
    };

    internal static AriEvent? ParseEvent(string json, ILogger? logger = null)
    {
        // Read before the typed parse so a frame that fails it is still named in the warning.
        string? type = null;
        try
        {
            // Quick-parse to extract "type" field
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

            AriEvent? evt = null;

            // Typed deserialization if we have a registered parser
            if (type is not null && s_eventParsers.TryGetValue(type, out var typeInfo))
            {
                evt = (AriEvent?)JsonSerializer.Deserialize(json, typeInfo);
            }

            // Fallback to base AriEvent for unknown types
            evt ??= new AriEvent
            {
                Type = type,
                Application = root.TryGetProperty("application", out var a) ? a.GetString() : null,
                Timestamp = root.TryGetProperty("timestamp", out var ts) ? ts.GetString() : null,
            };

            evt.RawJson = json;
            return evt;
        }
        // One frame that cannot be read is skipped, whatever it failed with. Known today: JSON that does not parse or
        // does not fit the event's type (JsonException), a root or a "type" of the wrong JSON kind
        // (InvalidOperationException), text that cannot be transcoded to UTF-8 (ArgumentException) and a member the
        // serializer cannot read (NotSupportedException). The list is not the filter: a type it misses would end the
        // events loop over one frame. An out-of-memory is not the frame's, and ends the loop through its task's entry.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (logger is not null)
                AriClientLog.EventParseFailed(logger, ex, type, json.Length);
            return null;
        }
    }

    /// <inheritdoc />
    public IDisposable Subscribe(IObserver<AriEvent> observer)
    {
        // A subscription that never delivers would leave whoever waits for an event waiting forever.
        if (!_eventsEnabled)
        {
            throw new InvalidOperationException(
                "This ARI client was built with EventsEnabled = false: it opens no events connection and delivers no events.");
        }

        return _eventSubject.Subscribe(new AriObserverGuard(observer, _logger));
    }

    public async ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
    {
        // There is no close to send or wait for, and the REST resources stay usable.
        if (!_eventsEnabled)
            return;

        // Suppress reconnect before the sole reader can observe the answering close. Its token stays live
        // until the frame has gone out and the answer, bound or caller ends the wait. Everything this call ends is taken in
        // the same step as its request: a connect can follow at any moment, and what the fields hold then is that connect's.
        CancellationTokenSource? source;
        ClientWebSocket? socket;
        Task? loop;
        AriEventPump? pump;
        Task? delivery;
        Task? earlier;
        TaskCompletionSource closing;
        CancellationToken loopWait;
        long attempt;
        lock (_connectionGate)
        {
            // Another ending already took the latest connection, and its close is under way: this one joins it.
            earlier = _withdrawnAttempt == _attempt && !_closing.IsCompleted ? _closing : null;
            _withdrawnAttempt = attempt = _attempt;
            SetState(AriConnectionState.Disconnecting);
            source = Volatile.Read(ref _cts);
            socket = Volatile.Read(ref _webSocket);
            loop = _eventLoop;
            // While a connect dials, the loop can be that of a connection an earlier disconnect is closing. This call neither
            // cuts that close nor, once its token is cancelled, waits for it. A loop this call ends is always waited for, as
            // is one whose close belongs to the connect that this call ends.
            loopWait = _connection is { Replaced: false } other && other.Number != attempt ? cancellationToken : CancellationToken.None;
            pump = Interlocked.Exchange(ref _pump, null);
            delivery = _lastDelivery = pump?.Delivering ?? _lastDelivery;
            closing = BeginClosing();
        }

        try
        {
            // Stop delivering buffered events immediately, while keeping the socket reader available for the answer.
            if (pump is not null)
                await pump.StopAsync().ConfigureAwait(false);

            if (earlier is not null)
                await JoinAsync(earlier, cancellationToken).ConfigureAwait(false);

            await CloseAsync(source, socket, loop, loopWait, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            closing.TrySetResult();
        }

        if (pump is not null)
            await ReleaseOnCallerEndingAsync(pump).ConfigureAwait(false);
        else if (!InDispatch)
            await DeliveredAsync(delivery).ConfigureAwait(false);

        // Once the caller has connected again, without waiting for this call, the state is that connect's.
        lock (_connectionGate)
        {
            if (_attempt == attempt)
                SetState(AriConnectionState.Disconnected);
        }

        AriClientLog.Disconnected(_logger);
    }

    // Under _connectionGate. The caller completes what this returns, when its close is over.
    private TaskCompletionSource BeginClosing()
    {
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closing = _closing.IsCompleted ? closing.Task : Task.WhenAll(_closing, closing.Task);
        return closing;
    }

    // Closes one connection: sends the close frame if its socket is open, waits for Asterisk's answer up to CloseTimeout or
    // until the token is cancelled, and ends its events loop. The token never suppresses the frame. Waits for no observer.
    // `loopWait` ends the last wait, for the loop, and is only for a loop this close does not end.
    private async Task CloseAsync(
        CancellationTokenSource? source, ClientWebSocket? socket, Task? loop, CancellationToken loopWait, CancellationToken cancellationToken)
    {
        if (socket?.State == WebSocketState.Open)
        {
            using var closeBound = new CancellationTokenSource(CloseTimeout, TimeProvider);
            // The send does not run on the caller's token. Aborting at the existing bound also releases a
            // blocked send; await that send itself so no close operation remains after this call returns.
            using var abortAtBound = closeBound.Token.UnsafeRegister(_ =>
            {
                // Publish the requested stop before aborting, so the reader classifies its resulting
                // socket-state error as teardown rather than an unsolicited transport failure.
                try { source?.Cancel(); }
                catch (ObjectDisposedException) { /* The connection attempt already released its source. */ }
                socket.Abort();
            }, null);
            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closeBound.Token);
                wait.Token.ThrowIfCancellationRequested();
                if (loop is not null)
                    await loop.WaitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A caller cancellation or the bound ends the answer wait only after the send. Failed
                // transports are best effort too, and must release their reader before returning.
                await CancelQuietlyAsync(source).ConfigureAwait(false);
                socket.Abort();
            }
        }

        await CancelQuietlyAsync(source).ConfigureAwait(false);
        if (loop is not null)
            await loop.WaitAsync(loopWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    // Waits for a close another ending began, which is bounded, or until the caller's token ends the wait: the caller then
    // cuts that close, as it would its own.
    private static async Task JoinAsync(Task closing, CancellationToken cancellationToken)
    {
        try
        {
            await closing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller does not wait for the answer.
        }
    }

    // Waits for the dispatch in progress of a buffer an earlier ending took. Never called from inside that dispatch.
    private static async Task DeliveredAsync(Task? delivery)
    {
        if (delivery is not null)
            await delivery.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync()
    {
        // Idempotent: a second disposal (a factory that released a client whose connect failed, then its caller's own
        // cleanup) finds everything released already, or waits for the first to finish. Not from inside an event or the
        // stream's completion, which the first may be waiting for.
        CancellationTokenSource? source;
        Task closing;
        bool first;
        bool connected;
        lock (_connectionGate)
        {
            first = Interlocked.Exchange(ref _disposed, 1) == 0;
            // What another ending is already closing is left to it. A connected client is ended by this disposal's own
            // disconnect, which joins one that lands after this step: a source cancelled here would cut that one's close
            // before its frame had gone out.
            connected = IsConnected;
            source = !connected && _attempt > _withdrawnAttempt ? Volatile.Read(ref _cts) : null;
            closing = _closing;
        }

        if (!first)
        {
            if (!InDispatch)
                await _disposal.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            DisposalRequested?.Invoke();
            await DisposeOnceAsync(connected, source, closing).ConfigureAwait(false);
        }
        finally
        {
            _disposal.TrySetResult();
        }
    }

    private async Task DisposeOnceAsync(bool connected, CancellationTokenSource? source, Task closing)
    {
        if (connected) await DisconnectAsync().ConfigureAwait(false);

        // DisconnectAsync only runs for a client that was connected when the disposal was asked for. Between
        // connections the reconnect loop is still waiting on _cts: stop it here, or it dials again after disposal
        // and the ClientWebSocket it opens is never disposed.
        await CancelQuietlyAsync(source).ConfigureAwait(false);
        await closing.ConfigureAwait(false);
        if (_eventLoop is not null)
            await _eventLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        SetState(AriConnectionState.Disconnected);

        // A buffer DisconnectAsync did not release: the client was reconnecting, or lost with nothing reconnecting it.
        AriEventPump? pump;
        Task? delivery;
        ClientWebSocket? socket = null;
        lock (_connectionGate)
        {
            pump = Interlocked.Exchange(ref _pump, null);
            delivery = _lastDelivery = pump?.Delivering ?? _lastDelivery;
            // A connect still dialling releases its own, on its way out.
            if (!_dialing)
            {
                socket = Interlocked.Exchange(ref _webSocket, null);
                source = Interlocked.Exchange(ref _cts, null);
            }
            else
            {
                source = null;
            }
        }

        if (pump is not null)
        {
            await pump.StopAsync().ConfigureAwait(false);
            await ReleaseOnCallerEndingAsync(pump).ConfigureAwait(false);
        }

        // The end of the stream comes after the last event: an ending called from inside an event cannot wait for it, so the
        // stream is completed once that event has returned.
        if (!InDispatch)
        {
            await DeliveredAsync(delivery).ConfigureAwait(false);
            CompleteStream();
        }
        else
        {
            _ = CompleteAfterAsync(delivery);
        }

        Release(source, socket);
        _httpClient.Dispose();
    }

    private async Task CompleteAfterAsync(Task? delivery)
    {
        await DeliveredAsync(delivery).ConfigureAwait(false);
        CompleteStream();
    }

    // Marked as a dispatch: a disposal called from inside an observer's OnCompleted does not wait for the one that raised it.
    private void CompleteStream()
    {
        var frame = new DispatchFrame();
        _dispatchFrame.Value = frame;
        try
        {
            _eventSubject.OnCompleted();
            _eventSubject.Dispose();
        }
        finally
        {
            frame.Finished = true;
        }
    }

    /// <summary>
    /// Releases a connection's buffer at the caller's ending, after it was told to stop: waits for the dispatch in
    /// progress, if any, and counts what it left undelivered once, on <c>ari.events.dropped</c> with
    /// <c>reason=caller_ending</c>, with one Warning carrying the count. Called from inside an observer's dispatch, it
    /// does not wait for that dispatch, which is waiting for this call: the release finishes, and is reported, once
    /// the dispatch has returned, and a connection made meanwhile delivers nothing until then.
    /// </summary>
    private async ValueTask ReleaseOnCallerEndingAsync(AriEventPump pump)
    {
        var release = ReleaseAndReportAsync(pump);
        if (!InDispatch)
            await release.ConfigureAwait(false);
    }

    private async Task ReleaseAndReportAsync(AriEventPump pump)
    {
        await pump.DisposeAsync().ConfigureAwait(false);

        var discarded = pump.DroppedOnDispose;
        if (discarded > 0)
        {
            AriMetrics.EventsDropped.Add(discarded, CallerEndingReason);
            AriClientLog.EventsDiscardedOnCallerEnding(_logger, discarded);
        }
    }

    // Cancels an attempt's source. A dial that ended without a connection disposes its own source, and can do so
    // between the read of the field and this cancel: that attempt is over already, so there is nothing to cancel.
    private static async ValueTask CancelQuietlyAsync(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Released by its own attempt: already ended.
        }
    }
}
