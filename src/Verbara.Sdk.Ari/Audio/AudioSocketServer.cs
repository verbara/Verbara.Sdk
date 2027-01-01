using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Ari.Diagnostics;
using Verbara.Sdk.Ari.Internal;
using Verbara.Sdk.Shared.Logging;

namespace Verbara.Sdk.Ari.Audio;

internal static partial class AudioSocketServerLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "[AudioSocket] Server started: port={Port}")]
    public static partial void ServerStarted(ILogger logger, int port);

    [LoggerMessage(Level = LogLevel.Information, Message = "[AudioSocket] Server stopped")]
    public static partial void ServerStopped(ILogger logger);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[AudioSocket] Connection accepted: remote={RemoteEndpoint} channel_id={ChannelId}")]
    public static partial void ConnectionAccepted(ILogger logger, string? remoteEndpoint, string channelId);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AudioSocket] Connection error")]
    public static partial void ConnectionError(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "[AudioSocket] Accept failed — the server stays bound and accepts again after a backoff")]
    public static partial void AcceptLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Stream limit reached ({Limit}), rejecting connection")]
    public static partial void StreamLimitReached(ILogger logger, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[AudioSocket] Stream for channel {ChannelId} was not read or written within UnservedStreamTimeout ({Timeout}); hanging up")]
    public static partial void StreamUnserved(ILogger logger, string channelId, TimeSpan timeout);
}

/// <summary>
/// Listens for incoming AudioSocket TCP connections from Asterisk ExternalMedia channels.
/// Each connection becomes an IAudioStream.
/// </summary>
public sealed class AudioSocketServer : IAudioServer, IAsyncDisposable
{
    /// <summary>The wait after the first of a run of failed accepts.</summary>
    internal static readonly TimeSpan InitialAcceptBackoff = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest wait between failed accepts, however long the run.</summary>
    internal static readonly TimeSpan MaxAcceptBackoff = TimeSpan.FromSeconds(5);

    private readonly AudioServerOptions _options;
    private readonly GuardedHostLogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, AudioSocketSession> _streams = new();
    // Every announced connection still open: the holder of each id and each connection waiting for an
    // id another one holds. ActiveStreams and ActiveStreamCount read it, so a waiting connection is
    // listed and counted like any other live stream.
    // A connection enters it pending, before the stop is read a second time, and is announced only once
    // admitted; the stop claims a pending entry for its registrant to withdraw.
    private readonly ConcurrentDictionary<AudioSocketSession, RegistryEntry> _live = new();
    // Each observer behind its own guard: what it throws is reported and loses nothing but its own call.
    private readonly StreamAnnouncements _announcements;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _running;
    private int _disposed;

    /// <summary>The longest <see cref="AudioServerOptions.UnservedStreamTimeout"/> a timer can be armed for.</summary>
    internal static readonly TimeSpan MaxUnservedStreamTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1.0);

    /// <summary>
    /// How long the hangup frame of an unserved stream may take to be written before the connection is closed
    /// without it. Of the order of the Voice AI server's bound on its own endings.
    /// </summary>
    internal static readonly TimeSpan UnservedHangupBound = TimeSpan.FromSeconds(1);

    // The deadline the running server arms for each announced stream, read from the options and validated by StartAsync.
    private TimeSpan _unservedStreamTimeout = Timeout.InfiniteTimeSpan;

    /// <summary>Observable that emits each new audio stream when a connection is established.</summary>
    /// <remarks>
    /// Observers are called as <see cref="IAudioServer.OnStreamConnected"/> states. On this server a
    /// <see cref="StopAsync"/> does not wait for an observer that blocks: it ends that stream and removes its
    /// registration, so <see cref="GetStream(string)"/> no longer finds it, and returns while the observer still
    /// runs. The connection's place in <see cref="AudioServerOptions.MaxConcurrentStreams"/> comes back only when
    /// the observer returns.
    /// <para>
    /// A stream announced here that nobody reads or writes within <see cref="AudioServerOptions.UnservedStreamTimeout"/>
    /// is hung up by the server (see that option).
    /// </para>
    /// </remarks>
    public IObservable<IAudioStream> OnStreamConnected => _announcements;

    /// <summary>
    /// Get an active stream by the UUID Asterisk sent in its AudioSocket identification frame, in
    /// canonical lowercase hyphenated form. The table is an ordinal dictionary, so any other
    /// spelling of the same UUID returns <see langword="null"/>. Over ARI that UUID is the value
    /// the creator passed as <c>data</c>, and it is the created channel's id only if the creator
    /// passed it as <c>channelId</c> too. When several live connections present one UUID, this
    /// returns the earliest of them still connected; the others are announced on
    /// <see cref="OnStreamConnected"/>, listed and counted, but not found until they take the UUID
    /// over. See <see cref="IAudioServer.GetStream(string)"/>.
    /// </summary>
    public IAudioStream? GetStream(string channelId) =>
        _streams.TryGetValue(channelId, out var session) ? session : null;

    /// <summary>
    /// All currently active audio streams: every connection announced on
    /// <see cref="OnStreamConnected"/> that has not ended, including one that waits for a UUID another
    /// live connection holds. Several entries can therefore report the same
    /// <see cref="IAudioStream.ChannelId"/>.
    /// </summary>
    public IEnumerable<IAudioStream> ActiveStreams => _live.Keys;

    /// <summary>
    /// Number of currently active audio streams: one per live announced connection, whatever UUID it
    /// presented, so it counts calls and not distinct UUIDs.
    /// </summary>
    public int ActiveStreamCount => _live.Count;

    /// <summary>
    /// Whether the server is bound and accepting. Reads <c>false</c> from the moment a stop
    /// <em>begins</em>, not from the moment its teardown finishes, and is published through a
    /// barrier so the accept loop's thread cannot read a stale value.
    /// </summary>
    public bool IsRunning => Volatile.Read(ref _running) == 1;

    public AudioSocketServer(AudioServerOptions options, ILogger<AudioSocketServer> logger)
        : this(options, logger, TimeProvider.System)
    {
    }

    /// <summary>
    /// Initializes a new instance whose accept backoff waits on <paramref name="timeProvider"/>, so a
    /// test can drive that wait with a fake clock instead of sitting out a real one.
    /// </summary>
    internal AudioSocketServer(
        AudioServerOptions options,
        ILogger<AudioSocketServer> logger,
        TimeProvider timeProvider)
    {
        _options = options;
        _logger = new GuardedHostLogger(logger);
        _timeProvider = timeProvider;
        _announcements = new StreamAnnouncements(_logger, "[AudioSocket]", AudioStreamMetrics.AudioSocketTransport);
        _onUnserved = OnUnserved;
    }

    /// <summary><see cref="OnUnserved"/>, allocated once for every stream the server arms.</summary>
    private readonly Action<AudioSocketSession> _onUnserved;

    /// <summary>
    /// The unserved-stream deadline ran out and this stream's expiry won the claim: counted first, then logged at
    /// Warning, then hung up with one hangup frame under <see cref="UnservedHangupBound"/> and disposed, which publishes
    /// the stream's ending and gives back its registration and its place. Runs on the timer's thread; the hangup
    /// continues without it.
    /// </summary>
    private void OnUnserved(AudioSocketSession session)
    {
        try
        {
            AudioStreamMetrics.StreamsUnserved.Add(1, AudioStreamMetrics.AudioSocketTransport);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A host's metric listener failed: the measurement is lost, the Warning is still written, and the
            // stream is still hung up below. Nothing may leave this method: it runs on the timer's thread, where
            // an exception ends the process.
        }

        AudioSocketServerLog.StreamUnserved(_logger, session.ChannelId, _unservedStreamTimeout);
        _ = HangUpUnservedAsync(session);
    }

    private async Task HangUpUnservedAsync(AudioSocketSession session)
    {
        try
        {
            using var bound = new CancellationTokenSource(UnservedHangupBound, _timeProvider);
            await session.WriteHangupFrameAsync(bound.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The frame could not be written within the bound, or the connection is already gone (a stop or the far
            // end closed it): the disposal below still closes it, which also returns AudioSocket() to the dialplan.
        }

        await session.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the listener's accept when set. Settable by tests (via InternalsVisibleTo), so a test
    /// can make accepts fail on demand instead of exhausting file descriptors to get a failure.
    /// </summary>
    internal Func<CancellationToken, ValueTask<TcpClient>>? AcceptOverride { get; set; }

    /// <summary>
    /// Runs on a connection's handler just before the server registers it. Settable by tests (via
    /// InternalsVisibleTo), so a test can run a stop inside that window instead of hoping a race lands
    /// there.
    /// </summary>
    internal Action? BeforeRegistration { get; set; }

    /// <summary>
    /// Runs on a connection's handler right after its entry was added to the server's tables and before
    /// it is announced. Settable by tests (via InternalsVisibleTo), for the same reason.
    /// </summary>
    internal Action? AfterRegistryAdd { get; set; }

    /// <summary>
    /// Binds the listener and starts the accept loop. A start while the server is running completes and
    /// binds nothing. The server serves until <see cref="StopAsync"/> or <see cref="DisposeAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Unused: this start begins nothing that can be aborted.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="AudioServerOptions.UnservedStreamTimeout"/> is zero, negative other than
    /// <see cref="Timeout.InfiniteTimeSpan"/>, or longer than a timer can be armed for. Nothing is bound.
    /// </exception>
    public ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        // There is no validator for AudioServerOptions, so the bound is checked here, before anything binds, as the
        // WebSocket server checks MediaStartTimeout: a value no timer can honour would fail every stream instead of
        // the start.
        var unservedStreamTimeout = _options.UnservedStreamTimeout;
        if (unservedStreamTimeout != Timeout.InfiniteTimeSpan
            && (unservedStreamTimeout <= TimeSpan.Zero || unservedStreamTimeout > MaxUnservedStreamTimeout))
        {
#pragma warning disable CA2208, MA0015 // The value at fault is the option this start reads, named as the consumer sets it.
            throw new ArgumentOutOfRangeException(
                nameof(AudioServerOptions.UnservedStreamTimeout),
                unservedStreamTimeout,
                "UnservedStreamTimeout must be a positive duration a timer can be armed for (at most 4294967294 ms), " +
                "or Timeout.InfiniteTimeSpan for no deadline.");
#pragma warning restore CA2208, MA0015
        }

        // The parameter is deliberately unused: it means the start was aborted, and this start begins
        // nothing that can be aborted. The accept loop and every connection handler get the token this
        // server owns, which the server's own stop cancels; a source linked to the start's token would
        // end them all when that token is cancelled after the start returned.
        //
        // First, and before anything is built: a second start that got as far as replacing _cts
        // would leave the first accept loop running against a source nothing can cancel, and the
        // listener, the source and the loop task it overwrote all leaked.
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return ValueTask.CompletedTask;

        // A start that throws after the exchange — an invalid ListenAddress, a port another listener
        // holds — gives the running flag back and leaves no listener, so the server reports itself
        // stopped and a later start binds as a first one does. The source is built only once the
        // listener is bound, so a failed start has nothing else to release.
        var started = false;
        try
        {
            _listener = BoundListener.Start(_options.ListenAddress, _options.AudioSocketPort);
            started = true;
        }
        finally
        {
            if (!started)
                Volatile.Write(ref _running, 0);
        }

        _unservedStreamTimeout = unservedStreamTimeout;
        _cts = new CancellationTokenSource();
        AudioSocketServerLog.ServerStarted(_logger, _options.AudioSocketPort);

        _acceptLoop = AcceptLoopAsync(_cts.Token);
        return ValueTask.CompletedTask;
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

                // Nothing that can fail for this one connection runs between the accept and the
                // hand-off, not even configuring the socket; the capacity check only takes a place
                // from a count, and closes and reports what it refuses. Configuring fails in the handler, which closes the
                // connection and reports it as that connection's error. Here it would reach the catches
                // below, which classify by type only: a SocketException would be logged as an accept
                // failure and backed off for, with the socket left open, and an
                // ObjectDisposedException would end the loop as if the server had been stopped.
                //
                // The place is taken here, at the accept and before anything is read, from the count
                // every server built with these options shares, so a connection that has not identified
                // itself yet, or that will wait for a held UUID, is bounded like any other. The handler
                // gives it back when it ends.
                if (!_options.Admission.TryEnter(_options.MaxConcurrentStreams))
                {
                    client.Dispose();

                    // Reported after the close, and from nothing read off the connection. A host's metric
                    // listener that throws loses the count, and a logger that throws loses the line (its
                    // guard is in _logger): neither may end this loop. A refusal decided
                    // once the stop has begun is the stop, not a full server: the running flag tells
                    // them apart, as in the SocketException arm below, because StopAsync clears it
                    // before it cancels `ct`. The count goes first: a MeterListener runs inside Add, so
                    // whoever has seen the Warning has seen the count.
                    if (IsRunning)
                    {
                        try
                        {
                            AudioStreamMetrics.ConnectionsRefused.Add(1, AudioStreamMetrics.AudioSocketTransport);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            // A host's metric listener failed: the measurement is lost, the Warning is still written.
                        }

                        AudioSocketServerLog.StreamLimitReached(_logger, _options.MaxConcurrentStreams);
                    }

                    continue;
                }

                // Started inline on the loop's own continuation and not through `Task.Run`, which is
                // how this server has always handed a connection over and is left unchanged: `ct`
                // travels with it as an argument, so there is no scheduler hand-off for CA2016 to
                // forward a token to. The sibling loop in `AriOutboundListener` does use `Task.Run`,
                // and its comment there claiming this method does the same is stale.
                _ = HandleConnectionAsync(client, ct);
                continue;
            }
            catch (OperationCanceledException)
            {
                // The stop path. `ct` is `_cts.Token`, cancelled by `StopAsync` and so by
                // `DisposeAsync`, and the pending accept ended with it. Nothing is meant to be
                // accepted after that, so the loop ends rather than backing off.
                break;
            }
            catch (ObjectDisposedException)
            {
                // The Windows shape of that same stop: `Stop()` disposes the underlying socket under
                // a pending accept and the accept surfaces the disposal. NOT reached on Linux, where
                // `Stop()` on a pending accept raises `SocketException(OperationAborted)` and the
                // filtered catch below takes it instead — this block is live on Windows, not dead
                // code.
                break;
            }
            catch (SocketException) when (!IsRunning)
            {
                // The Linux shape of that same stop, and the arm `StopAsync` had to be reordered
                // before it could exist: `StopAsync` now clears `_running` BEFORE it calls `Stop()`,
                // so an accept aborted by that `Stop()` always arrives with `IsRunning` already
                // false. Measured on a real loopback listener, this is the shape 7 stops in 10 take,
                // against 3 in 10 for the `OperationCanceledException` above — so without this arm a
                // routine shutdown would be reported as an accept failure most of the time.
                // `IsRunning` is the discriminator and not `ct`, because `StopAsync` cancels `_cts`
                // only after `Stop()` returns — a filter on `ct.IsCancellationRequested` would race
                // that ordering.
                break;
            }
            catch (SocketException ex)
            {
                // An accept that failed while the server is still meant to be running: EMFILE/ENFILE,
                // a connection aborted in the backlog, ENOBUFS. Ending the loop here would leave
                // `IsRunning` reporting true over a socket still in LISTEN — the kernel would keep
                // completing handshakes nobody reads, so Asterisk's ExternalMedia channels would hang
                // instead of being refused, and `StartAsync` could not restart the loop because
                // `_running` is already 1. So it is logged and the loop keeps accepting.
                AudioSocketServerLog.AcceptLoopFailed(_logger, ex);
            }

            // A failure that persists fails every accept at once, and without a pause this loop would
            // spin and log without bound. The wait doubles with each consecutive failure up to the
            // cap, and a successful accept above starts it over.
            //
            // This await does a second job that is easy to miss, and removing the wait breaks it:
            // StartAsync starts this loop by calling it, not through Task.Run, so the loop runs on the
            // caller's thread until its first suspension point. In normal operation that is the accept
            // itself, which yields at once. On the failure path this delay is the only one — without it
            // a persistent failure spins INSIDE StartAsync instead of behind it, and StartAsync never
            // returns. Measured: the mutation that deletes this wait pins a test host at 98% CPU rather
            // than going red, which in CI reads as a job timeout instead of a failed test. If this wait
            // is ever moved or removed, start the loop with Task.Run first.
            try
            {
                await Task.Delay(backoff, _timeProvider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Same stop path as above, caught while waiting out a backoff rather than while
                // accepting: `_cts` was cancelled by `StopAsync`. The loop ends.
                break;
            }

            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxAcceptBackoff.Ticks));
        }
    }

    private ValueTask<TcpClient> AcceptAsync(CancellationToken ct) =>
        AcceptOverride?.Invoke(ct) ?? _listener!.AcceptTcpClientAsync(ct);

    // Asterisk does not keep the identification UUID unique, so several live connections can present
    // one id. The first to register holds it. Each later one is announced but waits here, unregistered,
    // in arrival order, and takes the id over when the connections ahead of it have ended. It is still
    // listed and counted: ActiveStreams and ActiveStreamCount read _live, which holds every announced
    // connection. The gate orders Register's retry against every Release. Lookups read _streams, and
    // neither they nor the counts take it.
    private readonly Lock _registryGate = new();
    private readonly Dictionary<string, List<AudioSocketSession>> _waiting = new(StringComparer.Ordinal);

    /// <summary>
    /// Registers <paramref name="session"/> under <paramref name="id"/>, or, while another live
    /// connection holds that id, appends it to the id's waiting list. The uncontended path takes no
    /// lock.
    /// </summary>
    private void Register(string id, AudioSocketSession session)
    {
        if (_streams.TryAdd(id, session))
            return;

        lock (_registryGate)
        {
            // The holder may have been released between the first attempt and the lock.
            if (_streams.TryAdd(id, session))
                return;

            if (!_waiting.TryGetValue(id, out var waiters))
                _waiting[id] = waiters = [];
            waiters.Add(session);
        }
    }

    /// <summary>
    /// Releases what <paramref name="session"/> holds under <paramref name="id"/>, the id it was
    /// registered with: its place in the waiting list, or the entry itself. A held entry passes to the
    /// earliest waiting connection still connected, or is removed when none is left. An entry that
    /// maps to another session is neither removed nor handed over.
    /// </summary>
    private void Release(string id, AudioSocketSession session)
    {
        lock (_registryGate)
        {
            if (_waiting.TryGetValue(id, out var waiters))
            {
                waiters.Remove(session);

                // A waiter that has already disconnected is never handed the id. Its own release,
                // still to come, then finds nothing to do.
                while (waiters.Count > 0 && !waiters[0].IsConnected)
                    waiters.RemoveAt(0);
            }

            if (waiters is { Count: > 0 })
            {
                // One atomic replace, so a lookup never finds the id empty while a connection that
                // presented it is open, and a newcomer's lock-free TryAdd cannot overtake the waiter.
                // It succeeds only while the entry still maps to this session: it fails when this
                // session was itself waiting, or when StopAsync has already cleared the table, so
                // nothing is handed over after a stop.
                if (_streams.TryUpdate(id, waiters[0], session))
                    waiters.RemoveAt(0);
            }
            else
            {
                // By value: the pair overload removes the entry only while it maps to this session.
                _streams.TryRemove(new KeyValuePair<string, AudioSocketSession>(id, session));
            }

            if (waiters is { Count: 0 })
                _waiting.Remove(id);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            await ServeConnectionAsync(client, ct).ConfigureAwait(false);
        }
        finally
        {
            // The place the accept loop took for this connection, given back once on every path.
            _options.Admission.Exit();
        }
    }

    private async Task ServeConnectionAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            // Configuring the socket and obtaining its stream are part of serving this connection, so
            // they run here, under the `using` that closes it, and a failure is reported once as this
            // connection's error. Each can throw for this one connection: a socket that rejects the
            // option throws SocketException, one already closed throws ObjectDisposedException, and
            // one that is not connected throws InvalidOperationException from GetStream(). Outside
            // this catch, that last failure would escape the task the accept loop discards, where
            // nothing observes it. The catch is filtered to what these two statements throw.
            NetworkStream stream;
            try
            {
                client.NoDelay = true;
                stream = client.GetStream();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                AudioSocketServerLog.ConnectionError(_logger, ex);
                return;
            }

            var session = new AudioSocketSession(stream, _options.DefaultFormat, _logger);
            await using var sessionRelease = session.ConfigureAwait(false);
            session.Start();

            // The id this connection registered under, which the release uses. The session keeps the id
            // of its first identification frame and ignores later ones, so this is also its ChannelId
            // for good; it is kept apart only because it is set once the registration is attempted.
            string? registeredId = null;

            try
            {
                // The wait for the identification frame is a signal, not a poll: it ends when the
                // frame arrives, at once when the read ends without one (the connection gives its
                // place back now instead of after IdleTimeout), or at IdleTimeout measured on the
                // injected clock. An IdleTimeout the wait cannot use throws ArgumentOutOfRangeException
                // into the catch below, as this connection's error.
                //
                // Forced to yield even when the frame has already arrived: the accept loop starts this
                // handler inline, and the poll this wait replaced always yielded here, so the rest of the
                // connection — its registration and the consumers' OnStreamConnected handlers — never
                // ran on the accept loop's stack. Without it a fast identification would announce the
                // stream from inside the accept loop: accepts would wait for the consumers' handlers, and
                // a handler that stopped the server synchronously would wait for the accept loop to end.
                bool identified;
                try
                {
                    identified = await session.Identified
                        .WaitAsync(_options.IdleTimeout, _timeProvider, ct)
                        .ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                }
                catch (TimeoutException)
                {
                    // The deadline: a connection that never identified itself is closed without a line.
                    return;
                }

                if (!identified)
                    return;

                var channelId = session.ChannelId;
                var endpoint = client.Client.RemoteEndPoint?.ToString();
                AudioSocketServerLog.ConnectionAccepted(_logger, endpoint, channelId);

                // The stop is read before the registration and again after the add, as the Voice AI
                // server does. A connection whose stop has begun is refused: closed with no frame, as
                // the limit refuses one, never announced or counted on audio.connections.refused, and nothing
                // is logged. Its session has opened, so its disposal counts audio.streams.closed.
                BeforeRegistration?.Invoke();
                if (ct.IsCancellationRequested)
                    return;

                // Captured whether or not the registration wins, so a connection that waits for its
                // id leaves that id's waiting list when it ends.
                registeredId = channelId;
                var entry = new RegistryEntry();
                Register(channelId, session);
                _live.TryAdd(session, entry);
                AfterRegistryAdd?.Invoke();

                // The add must be visible before the stop is read, or this read and the stop's walk of
                // _live could each miss the other's write. The stop cancels before it walks, so an
                // entry its walk does not see is one this read sees cancelled. A stop that reaches the
                // entry while it is pending leaves it to this method, which withdraws it here.
                Interlocked.MemoryBarrier();
                if (ct.IsCancellationRequested || !entry.TryAdmit())
                    return;

                // The unserved-stream clock starts now, before the observers run, so a read or write from inside
                // one is seen as the stream's first touch. Nothing arms when the option is Timeout.InfiniteTimeSpan.
                session.ArmUnservedClock(_unservedStreamTimeout, _timeProvider, _onUnserved);

                // Each observer stands behind its own guard, so what one throws is reported there and the
                // announcement goes on to the next: nothing an observer throws reaches this handler.
                _announcements.Announce(session);

                // The session completes this signal when its ending is published, before any consumer
                // observer is notified, so the release does not depend on what those observers do.
                await session.Ended.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The stop token: `ct` is `_cts.Token`, cancelled by `StopAsync` and `DisposeAsync`,
                // and it ends either wait above. That is this one connection being wound up, not
                // anything the server needs to report. The `finally` deregisters the session on every
                // path, and the enclosing `await using` and `using (client)` release it and then close
                // the connection.
                /* Best effort — the connection is being wound up */
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
                // An announcement that met the subject a racing DisposeAsync released: that is the
                // stop, not a connection error. What a consumer's own observer throws, an
                // ObjectDisposedException included, never reaches here: its guard reports it.
                /* Best effort — the server is being disposed */
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AudioSocketServerLog.ConnectionError(_logger, ex);
            }
            finally
            {
                // Each connection releases what its own session holds and nothing else, under the id
                // it registered with, so a same-id connection that ends leaves the live holder
                // registered. A holder that ends hands the id to the earliest connection still open
                // that presented it. A connection that never identified itself holds nothing.
                _live.TryRemove(session, out _);
                if (registeredId is not null)
                    Release(registeredId, session);
            }
        }
    }

    /// <summary>
    /// Stops accepting connections, cancels the connection handlers and disposes every live stream. A stop of a server
    /// that is not running does nothing.
    /// </summary>
    /// <remarks>
    /// None of the server's own awaits resumes on the caller's <see cref="SynchronizationContext"/>, whether or not the
    /// server was started from it: a thread that blocks on the stop from a single-threaded context is not needed for it to
    /// finish.
    /// </remarks>
    /// <param name="cancellationToken">Unused: nothing the stop waits for is cut short.</param>
    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        // The running flag goes down FIRST, before anything that can abort a pending accept. The
        // accept loop tells a stop from a failure by reading it, so an abort that reached the loop
        // while the flag was still up would have the loop reporting the server's own shutdown as a
        // failure. Clearing it here also makes a second stop — or a DisposeAsync racing this one —
        // a no-op rather than a second teardown.
        if (Interlocked.Exchange(ref _running, 0) == 0)
            return;

        _listener?.Stop();

        if (_cts is not null)
            await _cts.CancelAsync().ConfigureAwait(false);

        if (_acceptLoop is not null)
            await _acceptLoop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // Dispose all admitted sessions, the waiting ones included. A pending entry is claimed for its
        // registrant instead, which withdraws it and closes the connection, so exactly one party ends it.
        foreach (var (session, entry) in _live)
        {
            if (entry.ClaimForStop())
                await session.DisposeAsync().ConfigureAwait(false);
        }

        _live.Clear();
        _streams.Clear();

        AudioSocketServerLog.ServerStopped(_logger);
    }

    public async ValueTask DisposeAsync()
    {
        // Every disposal after the first is a no-op, whether or not the server was started.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (IsRunning) await StopAsync().ConfigureAwait(false);
        _announcements.Complete();
        _announcements.Dispose();
        _cts?.Dispose();
    }

    /// <summary>
    /// Where one connection's registration stands. It enters pending, and moves once: to admitted by
    /// its registrant, or to claimed by a stop.
    /// </summary>
    private sealed class RegistryEntry
    {
        private const int Pending = 0;
        private const int Admitted = 1;
        private const int ClaimedByStop = 2;

        private int _state = Pending;

        /// <summary>The registrant's move: true when the entry is now admitted, false when a stop claimed it first.</summary>
        public bool TryAdmit() =>
            Interlocked.CompareExchange(ref _state, Admitted, Pending) == Pending;

        /// <summary>
        /// The stop's move: claims a pending entry for its registrant to withdraw, and returns true only
        /// for an admitted entry, which the stop itself ends.
        /// </summary>
        public bool ClaimForStop() =>
            Interlocked.CompareExchange(ref _state, ClaimedByStop, Pending) == Admitted;
    }
}
