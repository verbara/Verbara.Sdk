using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Verbara.Sdk;
using Verbara.Sdk.Agi.Diagnostics;
using Verbara.Sdk.Agi.Mapping;
using Verbara.Sdk.Ami.Transport;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Shared.Logging;
using Microsoft.Extensions.Logging;

namespace Verbara.Sdk.Agi.Server;

internal static partial class FastAgiServerLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "[AGI] Server started: port={Port}")]
    public static partial void ServerStarted(ILogger logger, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "[AGI] Server stopped")]
    public static partial void ServerStopped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[AGI] Connection accepted: remote={RemoteEndpoint}")]
    public static partial void ConnectionAccepted(ILogger logger, string? remoteEndpoint);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[AGI] Script executing: script={Script} channel={Channel}")]
    public static partial void ScriptExecuting(ILogger logger, string? script, string? channel);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AGI] No script mapped: script={Script}")]
    public static partial void NoScriptMapped(ILogger logger, string? script);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[AGI] Connection closed before a request was read")]
    public static partial void ClosedBeforeRequest(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AGI] Request refused, no script run: {Reason}")]
    public static partial void EnvironmentRefused(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AGI] Connection error")]
    public static partial void ConnectionError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AGI] Accept failed — the server stays bound and accepts again after a backoff")]
    public static partial void AcceptLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AGI] A script's cancellation callback failed while the server was stopping")]
    public static partial void CancellationCallbackFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AGI] A script's cancellation callback failed when its connection's time limit ran out")]
    public static partial void TimeLimitCallbackFailed(ILogger logger, Exception exception);
}

/// <summary>
/// Async FastAGI TCP server. Accepts connections from Asterisk,
/// parses AGI requests, maps them to scripts and executes them.
/// </summary>
public sealed class FastAgiServer : IAgiServer
{
    /// <summary>The wait after the first of a run of failed accepts.</summary>
    internal static readonly TimeSpan InitialAcceptBackoff = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest wait between failed accepts, however long the run.</summary>
    internal static readonly TimeSpan MaxAcceptBackoff = TimeSpan.FromSeconds(5);

    private readonly IMappingStrategy _mappingStrategy;
    private readonly GuardedHostLogger _logger;
    private readonly TimeProvider _timeProvider;

    // Taken by a start, by the first step of a stop and by its last. Nothing of the host's runs under it.
    private readonly Lock _lifecycleGate = new();

    /// <summary>What the last start that bound owns; null when nothing is bound.</summary>
    private Run? _run;
    private int _state = (int)AgiServerState.Stopped;
    private int _disposals;

    public int Port { get; }

    /// <summary>
    /// The port the listener is bound to. With <see cref="Port"/> 0 the OS picks it when the server
    /// starts; before the start this reads <see cref="Port"/>.
    /// </summary>
    internal int BoundPort => (_run?.Listener.LocalEndpoint as IPEndPoint)?.Port ?? Port;
    public AgiServerState State => (AgiServerState)Volatile.Read(ref _state);
    public bool IsRunning => State == AgiServerState.Listening;

    private void SetState(AgiServerState newState) =>
        Interlocked.Exchange(ref _state, (int)newState);

    /// <summary>
    /// Maximum time allowed for a single AGI connection/script execution. Default: 5 minutes. Zero or a negative value sets no
    /// limit. When it runs out, the token the script was given is cancelled, and what the callbacks registered on it throw is
    /// logged at Error. That does not cover an <c>async</c> callback that throws after its first <c>await</c>, which ends the
    /// process.
    /// </summary>
    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Replaces the server's accept when set. Settable by tests (via InternalsVisibleTo), so a test
    /// can make accepts fail on demand instead of exhausting file descriptors to get a failure.
    /// </summary>
    internal Func<CancellationToken, ValueTask<TcpClient>>? AcceptOverride { get; set; }

    /// <summary>
    /// Creates the listener a start binds. Settable by tests (via InternalsVisibleTo), so a test can hold the socket of every
    /// listener the server creates and read whether it was released, without dialling a port that something else may take.
    /// </summary>
    internal Func<int, TcpListener> CreateListener { get; set; } = static port => new TcpListener(IPAddress.Any, port);

    public FastAgiServer(int port, IMappingStrategy mappingStrategy, ILogger<FastAgiServer> logger)
        : this(port, mappingStrategy, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance whose accept backoff and connection time limits run on <paramref name="timeProvider"/>, so a
    /// test can drive them with a fake clock instead of sitting out a real one.
    /// </summary>
    internal FastAgiServer(
        int port,
        IMappingStrategy mappingStrategy,
        ILogger<FastAgiServer> logger,
        TimeProvider timeProvider)
    {
        Port = port;
        _mappingStrategy = mappingStrategy;
        _logger = new GuardedHostLogger(logger);
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Binds the listener and starts the accept loop. A start while the server is running completes and binds nothing.
    /// The server serves until <see cref="StopAsync"/> or <see cref="DisposeAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Unused: this start begins nothing that can be aborted.</param>
    /// <exception cref="InvalidOperationException">The server is <see cref="AgiServerState.Faulted"/>.</exception>
    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        // The parameter is deliberately unused: it means the start was aborted, and this start begins
        // nothing that can be aborted. The accept loop and every connection handler get the token this
        // server owns, which the server's own stop cancels; a source linked to the start's token would
        // end them all when that token is cancelled after the start returned.
        int disposals;
        lock (_lifecycleGate)
        {
            if (State == AgiServerState.Faulted)
                throw new InvalidOperationException("Cannot start from Faulted state. Call StopAsync first.");

            // Before anything is built: a second start that replaced the listener, the source and the loop would leave
            // the first ones out of the stop's reach. Starts that overlap wait here for the one that binds.
            if (State == AgiServerState.Listening)
                return;

            // A stop under way has released its port before it gave this lock back, and it ends the run it took and no
            // other, so a start need not wait for it.
            //
            // The listener is created first: a port number that is not one throws here, with the state as it was.
            var listener = CreateListener(Port);
            SetState(AgiServerState.Starting);
            try
            {
                listener.Start();
            }
            catch
            {
                // The state is this start's now: a stop still ending the run before it must not write over it.
                listener.Dispose();
                _run = null;
                SetState(AgiServerState.Faulted);
                throw;
            }

            var run = new Run(listener);
            _run = run;

            // Read while the state is Starting: a disposal counted after this finds a state it stops.
            disposals = _disposals;
            SetState(AgiServerState.Listening);

            // Not on the caller's thread: an accept that completes at once, as it does for a connection already waiting,
            // would go on there and run on the caller's SynchronizationContext.
            run.AcceptLoop = Task.Run(() => AcceptLoopAsync(run), CancellationToken.None);
        }

        // Outside the lock: the logger is the host's code.
        FastAgiServerLog.ServerStarted(_logger, Port);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposals) != disposals, this);
    }

    private async Task AcceptLoopAsync(Run run)
    {
        var ct = run.Token;
        var backoff = InitialAcceptBackoff;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await AcceptAsync(run.Listener, ct).ConfigureAwait(false);
                backoff = InitialAcceptBackoff;

                // Hand the connection off at once. Nothing that can fail for this one connection runs
                // between the accept and the hand-off, not even configuring the socket: the handler
                // does that, closes the connection and reports it as that connection's error. Here it
                // would reach the catches below, which classify by type only: a SocketException would
                // be logged as an accept failure and backed off for, with the socket left open, and an
                // ObjectDisposedException would end the loop as if the server had been stopped.
                //
                // It runs as its own work item, because up to its first suspension it would run on this loop: a
                // request that has already arrived suspends nothing, so a script that blocks its thread would keep
                // the server from accepting anyone else. The token is the handler's, not the work item's: a stop
                // in between would drop the item and leave the socket open.
                _ = Task.Run(() => HandleConnectionAsync(client, ct), CancellationToken.None);
                continue;
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown. `ct` is this run's token, cancelled by StopAsync (and so by
                // DisposeAsync), and the pending accept ended with it. This run is meant to accept
                // nothing after that, so the loop ends rather than backing off.
                break;
            }
            catch (ObjectDisposedException)
            {
                // Listener stopped — the Windows shape of that same stop: Stop() disposes the
                // underlying socket under a pending accept and the accept surfaces the disposal.
                // NOT reached on Linux, where Stop() on a pending accept raises
                // SocketException(OperationAborted) and the filtered catch below takes it instead;
                // this block is live on Windows, not dead code.
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                // The Linux shape of the stop: StopAsync cancels this run's token before it stops the listener, so an
                // accept aborted by that Stop() always arrives with the token already cancelled. The token is the
                // discriminator and not IsRunning, because a start that follows the stop at once makes the server
                // running again while this loop still has its own ending to classify.
                break;
            }
            catch (SocketException ex)
            {
                // An accept that failed while the server is still meant to be running: EMFILE/ENFILE
                // under a Native AOT process that never raised its descriptor limit, ENOBUFS, or a
                // connection aborted in the backlog. Ending the loop here would leave IsRunning
                // reporting true over a socket still in LISTEN, and AgiHealthCheck goes on reporting
                // Healthy off that state — Asterisk would keep completing handshakes nobody ever
                // reads. So it is reported at Error and the loop keeps accepting.
                FastAgiServerLog.AcceptLoopFailed(_logger, ex);
            }

            // A failure that persists fails every accept at once, and without a pause this loop would
            // spin and log without bound. The wait doubles with each consecutive failure up to the
            // cap, and a successful accept above starts it over.
            //
            // Without it a persistent failure never suspends, and the loop holds a pool thread at full use.
            try
            {
                await Task.Delay(backoff, _timeProvider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Same stop path as above, caught while waiting out a backoff rather than while
                // accepting: StopAsync cancelled this run's token. The loop ends.
                break;
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxAcceptBackoff.Ticks));
        }
    }

    private ValueTask<TcpClient> AcceptAsync(TcpListener listener, CancellationToken ct) =>
        AcceptOverride?.Invoke(ct) ?? listener.AcceptTcpClientAsync(ct);

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        // Configuring the socket, reading its remote endpoint and obtaining its stream are part of
        // serving this connection, so they run here, and a failure closes the connection and is
        // reported once as this connection's error. Each can throw for this one connection: a socket
        // that rejects the option throws SocketException, one already closed throws
        // ObjectDisposedException, and one that is not connected throws InvalidOperationException
        // from GetStream(). So can a host's metric listener, on the accepted count. The catch covers
        // every failure but out-of-memory, because one that got past it would escape the task the
        // accept loop discards, where nothing observes it. No script ran, so it is not counted in
        // agi.scripts.failed, and a connection that never got a stream is not counted in
        // agi.connections.accepted.
        //
        // The handler owns the socket from here on: whatever ends it, the connection is closed.
        using var owned = client;
        using var limit = new ConnectionLimit(_logger, ct);
        NetworkStream stream;
        try
        {
            client.NoDelay = true;
            var endpoint = client.Client.RemoteEndPoint?.ToString();
            FastAgiServerLog.ConnectionAccepted(_logger, endpoint);
            stream = client.GetStream();
            AgiMetrics.ConnectionsAccepted.Add(1);

            // A ConnectionTimeout no timer can be armed for fails here, as this connection's error.
            var timeLimit = ConnectionTimeout;
            if (timeLimit > TimeSpan.Zero)
                limit.Start(timeLimit, _timeProvider);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FastAgiServerLog.ConnectionError(_logger, ex);
            return;
        }

        var connectionCt = limit.Token;

        var conn = PipelineSocketConnection.FromStream(stream);
        await using var _ = conn.ConfigureAwait(false);

        var sw = Stopwatch.GetTimestamp();
        System.Diagnostics.Activity? activity = null;
        try
        {
            var reader = new FastAgiReader(conn.Input);
            var writer = new FastAgiWriter(conn.Output);

            // Read AGI request headers
            var request = await reader.TryReadRequestAsync(connectionCt).ConfigureAwait(false);
            if (request is null)
            {
                if (reader.RequestRefusal is { } refusal)
                {
                    // A complete block Asterisk does not write for values with no line feed: a value in it (a caller's
                    // number or name) may hold one, and the variables cannot be told from the value. No script runs.
                    FastAgiServerLog.EnvironmentRefused(_logger, refusal);
                    return;
                }

                // The stream ended before the blank line that ends the request: a reset or a close
                // with no request (a liveness probe, a scanner) is not served.
                FastAgiServerLog.ClosedBeforeRequest(_logger);
                return;
            }

            activity = AgiActivitySource.StartScript(request.Script, request.Channel);
            FastAgiServerLog.ScriptExecuting(_logger, request.Script, request.Channel);

            // Map request to script
            var script = _mappingStrategy.Resolve(request);
            if (script is null)
            {
                CountScript(AgiMetrics.ScriptsNotFound);
                FastAgiServerLog.NoScriptMapped(_logger, request.Script);
                AgiActivitySource.SetResult(activity, AgiScriptResult.NotFound);
                return;
            }

            // Create channel and execute script
            var channel = new AgiChannel(writer, reader, _logger);
            await script.ExecuteAsync(channel, request, connectionCt).ConfigureAwait(false);

            CountScript(AgiMetrics.ScriptsExecuted);
            AgiActivitySource.SetResult(activity, AgiScriptResult.Completed);
        }
        catch (AgiHangupException)
        {
            CountScript(AgiMetrics.Hangups);
            AgiActivitySource.SetResult(activity, AgiScriptResult.Hangup);
        }
        catch (OperationCanceledException)
        {
            AgiActivitySource.SetResult(activity, AgiScriptResult.Timeout);
        }
        catch (Exception ex)
        {
            CountScript(AgiMetrics.ScriptsFailed);
            FastAgiServerLog.ConnectionError(_logger, ex);
            AgiActivitySource.SetResult(activity, AgiScriptResult.Failed, ex.Message);
        }
        finally
        {
            RecordScriptDuration(sw);
            activity?.Dispose();
        }
    }

    /// <summary>
    /// Counts what became of one request's script. A host's metric listener that throws loses the measurement and nothing
    /// else: a script's own failure is still logged, and a script that ran is not reported as a connection error.
    /// </summary>
    private static void CountScript(Counter<long> outcome)
    {
        try
        {
            outcome.Add(1);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The listener's own failure.
        }
    }

    /// <summary>
    /// Records how long a request was served, since <paramref name="started"/>. A host's metric listener that throws loses
    /// the measurement: the script's span still ends.
    /// </summary>
    private static void RecordScriptDuration(long started)
    {
        try
        {
            AgiMetrics.ScriptDurationMs.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The listener's own failure.
        }
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        Run? run;
        var cancelled = Task.CompletedTask;
        lock (_lifecycleGate)
        {
            run = _run;
            if (run is null)
            {
                SetState(AgiServerState.Stopped);
            }
            else
            {
                // In this order: whoever reads the state sees the stop first, and the loop's token is cancelled before the
                // listener's release can break an accept. CancelAsync marks the token at once and runs the callbacks, which
                // are the scripts', on the thread pool, not under this lock.
                SetState(AgiServerState.Stopping);
                cancelled = run.Source.CancelAsync();
                run.Listener.Stop();
            }
        }

        if (run is not null)
        {
            // What a callback throws is a script's failure, not the stop's: it is looked at once the stop has settled.
            await cancelled.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await run.AcceptLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            lock (_lifecycleGate)
            {
                // A start that came since owns the state, whether it bound or failed.
                if (ReferenceEquals(_run, run))
                {
                    _run = null;
                    SetState(AgiServerState.Stopped);
                }
            }
        }

        // The failures come nested: each connection's token is linked to the run's.
        var callbackFailures = cancelled.Exception?.Flatten();
        var outOfMemory = callbackFailures?.InnerExceptions.Any(static ex => ex is OutOfMemoryException) ?? false;
        if (callbackFailures is not null && !outOfMemory)
            FastAgiServerLog.CancellationCallbackFailed(_logger, callbackFailures);

        FastAgiServerLog.ServerStopped(_logger);

        // Not hidden in a log line. The server is stopped by now, and this rethrows.
        if (outOfMemory)
            await cancelled.ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the server if it runs. It can be called again, also while another stop or disposal is under way, and
    /// <see cref="StopAsync"/> can follow it.
    /// </summary>
    /// <remarks>
    /// It ends the run it finds. A start whose server was already listening when the disposal began throws
    /// <see cref="ObjectDisposedException"/> if it has not returned yet. One that comes later, while the disposal is ending or
    /// after it, is not refused: when the disposal does not find it, its port stays open until another stop or disposal.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposals);
        if (State is AgiServerState.Starting or AgiServerState.Listening or AgiServerState.Stopping)
            await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// What one start owns: the listener it bound, the token its loop and its connections run under, and the loop. A stop
    /// ends the run it took, so a start that follows it at once is out of its reach.
    /// </summary>
    private sealed class Run(TcpListener listener)
    {
        public TcpListener Listener { get; } = listener;

        // Never disposed: it has no timer, and nothing reads its wait handle.
        public CancellationTokenSource Source { get; } = new();

        public CancellationToken Token => Source.Token;

        public Task AcceptLoop { get; set; } = Task.CompletedTask;
    }

    /// <summary>
    /// The token one connection runs under. The server's stop cancels it and, once <see cref="Start"/> was called, so does the
    /// connection's time limit.
    /// </summary>
    /// <remarks>
    /// The limit is a timer of its own, not the source's <c>CancelAfter</c>: that one runs the scripts' callbacks where nothing
    /// catches what they throw, and an exception that leaves a timer's callback ends the process.
    /// </remarks>
    private sealed class ConnectionLimit(GuardedHostLogger logger, CancellationToken stopping) : IDisposable
    {
        private readonly CancellationTokenSource _source = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        private ITimer? _timer;

        public CancellationToken Token => _source.Token;

        public void Start(TimeSpan limit, TimeProvider timeProvider) =>
            _timer = timeProvider.CreateTimer(
                static state => _ = ((ConnectionLimit)state!).ExpireAsync(), this, limit, Timeout.InfiniteTimeSpan);

        /// <summary>
        /// Releases the timer, and then the source. A tick already under way is not waited for: it may be running a script's
        /// callback that blocks.
        /// </summary>
        public void Dispose()
        {
            _timer?.Dispose();
            _source.Dispose();
        }

        /// <summary>
        /// Cancels the token and logs what the callbacks throw. Nobody awaits it, as nobody awaits the connection's handler, so
        /// whatever fails in it ends with it and never reaches the timer's thread.
        /// </summary>
        private async Task ExpireAsync()
        {
            // It marks the token at once, and runs the callbacks on the thread pool.
            var cancelled = _source.CancelAsync();
            await cancelled.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            // An out-of-memory error is told here too: a timer has no caller to throw it to, as the server's stop has. The source's
            // own ObjectDisposedException is no failure: the connection ended first. What a callback throws, of that type too,
            // comes inside an AggregateException of its own.
            if (cancelled.Exception is { } failures && failures.InnerException is not ObjectDisposedException)
                FastAgiServerLog.TimeLimitCallbackFailed(logger, failures.Flatten());
        }
    }
}
