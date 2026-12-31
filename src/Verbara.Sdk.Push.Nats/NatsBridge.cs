using Verbara.Sdk.Push.Bus;
using Verbara.Sdk.Push.Events;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using NATS.Client.Core;

namespace Verbara.Sdk.Push.Nats;

/// <summary>
/// Background service that bridges the in-process Push bus and a NATS subject hierarchy.
/// Publishes every local event to NATS, and — when <see cref="NatsBridgeOptions.Subscribe"/>
/// is configured — consumes the configured NATS subject filters and reinjects every
/// decoded message into the local bus as a <see cref="RemotePushEvent"/>. Connection is
/// established when the hosted service starts. A stop or a disposal, whichever comes first, releases
/// everything the bridge opened — the NATS connection and the bridge's Push bus subscription — once,
/// including a connection that finishes opening after the stop returned. While the client is connected, a stop
/// first sends the events the bridge holds and waits, for at most two seconds, for the broker to confirm them. Every
/// event it could not send is counted as failed, and one warning gives their number. A disposal without a stop does
/// not wait: it only counts and reports. A stopped bridge can be started again: it opens a new connection and counts
/// from zero what it holds. A disposed one cannot.
/// </summary>
public sealed partial class NatsBridge : BackgroundService
{
    private readonly IPushEventBus _bus;
    private readonly NatsBridgeOptions _options;
    private readonly INatsPayloadSerializer _serializer;
    private readonly INatsPayloadDeserializer _deserializer;
    private readonly NatsMetrics _metrics;
    private readonly ILogger<NatsBridge> _logger;
    private readonly Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsPublisher>> _publisherFactory;
    private readonly Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsSubscriber>>? _subscriberFactory;

    // Guards which run is the current one and whether a start may replace it. Nothing waits while holding it.
    private readonly Lock _runLock = new();
    private Run _run = new();
    private Task _stopping = Task.CompletedTask; // completes when every stop begun so far has returned
    private bool _disposed;

    // The release in flight; every release waits for it before taking what is stored now.
    private readonly Lock _releaseLock = new();
    private Task _releasing = Task.CompletedTask;

    /// <summary>
    /// How long a stop waits, while the client is connected, for the publishes in flight to end and for the
    /// broker to confirm them. The host's shutdown token ends the wait sooner. Internal so a test can move it.
    /// </summary>
    internal TimeSpan SendLimit { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the release waits, after the stopping token is cancelled, for the publishes it cancelled to end.
    /// The SDK's own publisher ends them at once. Internal so a test can move it.
    /// </summary>
    internal TimeSpan CancelledPublishLimit { get; init; } = TimeSpan.FromSeconds(1);

    internal NatsBridge(
        IPushEventBus bus,
        IOptions<NatsBridgeOptions> options,
        INatsPayloadSerializer serializer,
        INatsPayloadDeserializer deserializer,
        NatsMetrics metrics,
        ILogger<NatsBridge> logger,
        Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsPublisher>> publisherFactory,
        Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsSubscriber>>? subscriberFactory = null)
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(deserializer);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(publisherFactory);

        _bus = bus;
        _options = options.Value;
        _serializer = serializer;
        _deserializer = deserializer;
        _metrics = metrics;
        _logger = logger;
        _publisherFactory = publisherFactory;
        _subscriberFactory = subscriberFactory;
    }

    /// <summary>
    /// DI constructor preserved for backwards compatibility with v1.12 consumers that
    /// resolve <c>NatsBridge</c> directly. Uses the default deserializer.
    /// </summary>
    public NatsBridge(
        IPushEventBus bus,
        IOptions<NatsBridgeOptions> options,
        INatsPayloadSerializer serializer,
        ILoggerFactory loggerFactory)
        : this(bus, options, serializer, new DefaultNatsPayloadDeserializer(), loggerFactory)
    {
    }

    /// <summary>DI constructor — builds a real <see cref="NatsConnection"/> on start.</summary>
    public NatsBridge(
        IPushEventBus bus,
        IOptions<NatsBridgeOptions> options,
        INatsPayloadSerializer serializer,
        INatsPayloadDeserializer deserializer,
        ILoggerFactory loggerFactory)
        : this(
            bus,
            options,
            serializer,
            deserializer,
            loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory)),
            DefaultFactories(loggerFactory))
    {
    }

    /// <summary>
    /// The default factories over <paramref name="socketFactory"/> in place of the NATS client's own TCP connect, so a
    /// test can hold a connect where the TCP connect has completed and the client has not yet taken the socket.
    /// </summary>
    internal NatsBridge(
        IPushEventBus bus,
        IOptions<NatsBridgeOptions> options,
        INatsPayloadSerializer serializer,
        INatsPayloadDeserializer deserializer,
        ILoggerFactory loggerFactory,
        INatsSocketConnectionFactory socketFactory)
        : this(bus, options, serializer, deserializer, loggerFactory, DefaultFactories(loggerFactory, socketFactory))
    {
    }

    // Takes both factories from one DefaultFactories call. Each call has its own shared
    // connection, so a publisher and subscriber taken from two calls open two connections,
    // and the subscriber's one (ownsConnection: false) is never closed.
    private NatsBridge(
        IPushEventBus bus,
        IOptions<NatsBridgeOptions> options,
        INatsPayloadSerializer serializer,
        INatsPayloadDeserializer deserializer,
        ILoggerFactory loggerFactory,
        (Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsPublisher>> publisher,
            Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsSubscriber>> subscriber) factories)
        : this(
            bus,
            options,
            serializer,
            deserializer,
            new NatsMetrics(),
            loggerFactory.CreateLogger<NatsBridge>(),
            factories.publisher,
            factories.subscriber)
    {
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var run = _run; // stays the current one until this method has ended
        run.StoppingToken = stoppingToken;
        try
        {
            INatsPublisher publisher;
            try
            {
                publisher = await _publisherFactory(_options, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogConnectFailed(_logger, ex, _options.Url);
                throw;
            }

            // Stored before the check, so a stop that already ran leaves it to the finally below.
            run.Publisher = publisher;
            if (stoppingToken.IsCancellationRequested) return;

            LogConnected(_logger, _options.Url, _options.SubjectPrefix);

            run.Subscription = _bus.AsObservable()
                .Subscribe(
                    evt => _ = DispatchAsync(evt, run),
                    ex => LogObserverError(_logger, ex));

            if (_options.Subscribe is { } subOpts && _subscriberFactory is not null
                && !stoppingToken.IsCancellationRequested)
            {
                await StartSubscribeLoopsAsync(run, subOpts, stoppingToken).ConfigureAwait(false);
            }

            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                // graceful shutdown
            }
        }
        finally
        {
            // A stop whose token ran out, or a disposal, can return before this method does; whatever a
            // factory handed over after that is released here, by the method that stored it.
            if (stoppingToken.IsCancellationRequested) await ReleaseAsync(run).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts the bridge: it connects in the background and then sends what the bus delivers. Does nothing when the
    /// bridge already runs. After a stop it begins afresh, with a new connection; it waits first for that stop to end,
    /// and for a connect that the stop gave up on. A run that ended by itself, because it could not connect, is stopped first.
    /// </summary>
    /// <param name="cancellationToken">Ends the wait for the earlier run; the bridge is then not started.</param>
    /// <exception cref="ObjectDisposedException">The bridge was disposed.</exception>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task earlier;
            bool stopped;
            lock (_runLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var executing = ExecuteTask;
                stopped = _run.Stopped || executing is null;
                if (!stopped && !executing!.IsCompleted) return;

                earlier = Task.WhenAll(_stopping, executing ?? Task.CompletedTask);
                if (stopped && earlier.IsCompleted)
                {
                    _run = new Run();
                    _ = base.StartAsync(cancellationToken); // only queues ExecuteAsync: it is complete when it returns
                    return;
                }
            }

            if (stopped) await earlier.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            else await StopAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Run run;
        lock (_runLock)
        {
            run = _run;
            run.Stopped = true;
            _stopping = Task.WhenAll(_stopping, done.Task);
        }

        try
        {
            // First, so no event is dispatched while the stop waits.
            var emptied = run.Held.Close();
            Interlocked.Exchange(ref run.Subscription, null)?.Dispose();

            try
            {
                await SendHeldAsync(run, emptied, cancellationToken).ConfigureAwait(false);
                await base.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await ReleaseAsync(run).ConfigureAwait(false);
            }
        }
        finally
        {
            done.TrySetResult();
        }
    }

    /// <summary>
    /// Ends the bridge's work and releases everything it opened — the NATS connection and its Push bus
    /// subscription — whether or not it was stopped first. Does not return while a release a stop
    /// began is still in progress. A second call releases nothing again.
    /// </summary>
    public override void Dispose()
    {
        Run run;
        lock (_runLock)
        {
            _disposed = true;
            run = _run;
        }

        _ = run.Held.Close();
        base.Dispose(); // cancels the stopping token
#pragma warning disable VSTHRD002 // Dispose is synchronous; the release only disposes what this bridge opened, and the NATS client bounds its own dispose.
        ReleaseAsync(run).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    /// <summary>
    /// While the client is connected, lets the publishes in flight end and asks the broker to confirm what it was handed,
    /// because the client closes its socket before it has written everything it holds. One limit covers both, and the
    /// host's token ends it. Without a connection it does not wait: the client retries seconds apart, so a short wait
    /// would rarely see the broker return. Whatever goes wrong here only means "not confirmed", which the release reports.
    /// </summary>
    private async Task SendHeldAsync(Run run, Task emptied, CancellationToken cancellationToken)
    {
        if (run.Publisher is not INatsConfirmingPublisher publisher) return;

        // Read before the state, so a reconnect between the two shows as another connection.
        var connection = publisher.ConnectionId;
        if (!publisher.IsConnected || !run.Held.HasAny || cancellationToken.IsCancellationRequested) return;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SendLimit);
        try
        {
            await emptied.WaitAsync(limit.Token).ConfigureAwait(false);
            if (!run.Held.HasAny) return; // every one was refused: nothing to confirm
            await publisher.ConfirmAsync(limit.Token).ConfigureAwait(false);

            // An answer on another connection says nothing about the events handed over on the first one.
            if (publisher.IsConnected && publisher.ConnectionId == connection) run.Held.Confirm();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Not confirmed. The release counts what was not sent and writes the line.
        }
    }

    /// <summary>
    /// Waits for the release already in flight, then takes each resource the run stored exactly once and
    /// disposes it: the bus subscription, the subscriber (which does not own the shared connection),
    /// then the publisher (which does), after counting and reporting the events it will not send.
    /// Safe to call from any path, any number of times.
    /// </summary>
    private async Task ReleaseAsync(Run run)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_releaseLock)
        {
            previous = _releasing;
            _releasing = done.Task;
        }

        try
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            var emptied = run.Held.Close();
            Interlocked.Exchange(ref run.Subscription, null)?.Dispose();

            if (Interlocked.Exchange(ref run.Subscriber, null) is { } s)
            {
                try { await s.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { ReportDisposeFailed(_logger, ex); }
            }

            if (Interlocked.Exchange(ref run.Publisher, null) is { } p)
            {
                await GiveUpHeldAsync(run.Held, emptied).ConfigureAwait(false);
                try { await p.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { ReportDisposeFailed(_logger, ex); }
            }
        }
        finally
        {
            done.TrySetResult();
        }
    }

    /// <summary>
    /// Counts the events the bridge took and will not send, all in one call and before the line, then writes one line
    /// with that number. The stopping token is cancelled by now, so the publishes in flight are ending; one that has not
    /// ended at the limit is counted too, and its late ending changes nothing. The host's listeners and logger run here,
    /// and one that throws costs its own report, never the release.
    /// </summary>
    private async Task GiveUpHeldAsync(HeldEvents held, Task emptied)
    {
        try { await emptied.WaitAsync(CancelledPublishLimit).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // a publish that ignores its cancellation: counted below, without its outcome
        }

        var (notSent, nothingToReport) = held.GiveUp();
        if (notSent > 0) CountFailedGuarded(notSent);

        if (nothingToReport) return;
        try { LogStoppedWithEventsHeld(_logger, notSent); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // the host's logger threw; the count above already says it
        }
    }

    /// <summary>
    /// Counts an event lost to an out-of-memory, which the dispatch does not handle. Nobody awaits the dispatch and the
    /// bridge can go on, so without this the loss would stay unseen until the stop, which would describe it as waiting.
    /// </summary>
    private void CountLostToOutOfMemory(HeldEvents held)
    {
        if (held.TryEnd(handedOver: false)) CountFailedGuarded(1);
    }

    /// <summary>Counts failed events where a host's metric listener that throws must not replace what comes next.</summary>
    private void CountFailedGuarded(int events)
    {
        try { _metrics.EventsFailed.Add(events); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // the host's listener threw; the number was already offered to it
        }
    }

    /// <summary>Logs a failed dispose; a host logger that throws costs the line, never the rest of the release.</summary>
    private static void ReportDisposeFailed(ILogger logger, Exception failure)
    {
        try { LogDisposeFailed(logger, failure); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // nothing else can report it
        }
    }

    private async Task DispatchAsync(PushEvent evt, Run run)
    {
        var publisher = run.Publisher;
        if (publisher is null) return;

        // Don't re-publish events that this bridge just reinjected from a remote peer —
        // they would bounce back to the same subscribers and, with non-matching source
        // ids, evade the skip-self guard on other nodes.
        if (evt is RemotePushEvent) return;

        // Closed by a stop or a disposal: a delivery the bus had already begun is not the bridge's any more.
        if (!run.Held.TryTake()) return;
        try
        {
            string subject;
            byte[] payload;
            try
            {
                var topicPath = evt.Metadata?.TopicPath ?? evt.EventType;
                subject = NatsSubjectTranslator.ToNatsSubject(topicPath, _options.SubjectPrefix);
                payload = _serializer.Serialize(evt);
            }
            catch (OutOfMemoryException)
            {
                CountLostToOutOfMemory(run.Held);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!run.Held.TryEnd(handedOver: false)) return;
                _metrics.EventsFailed.Add(1);
                LogSerializeFailed(_logger, ex, evt.EventType);
                return;
            }

            try
            {
                await publisher.PublishAsync(subject, payload, run.StoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (run.StoppingToken.IsCancellationRequested)
            {
                return; // given up by the stop: it stays without an ending, and the release counts it
            }
            catch (OutOfMemoryException)
            {
                CountLostToOutOfMemory(run.Held);
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!run.Held.TryEnd(handedOver: false)) return; // too late: the release has already counted it
                _metrics.EventsFailed.Add(1);
                LogPublishFailed(_logger, ex, subject, evt.EventType);
                return;
            }

            // Counted outside the try: a metric listener that throws must not turn a published event into a failed one.
            if (!run.Held.TryEnd(handedOver: true)) return; // too late: the release has already counted it
            _metrics.EventsPublished.Add(1);
        }
        finally
        {
            run.Held.Leave();
        }
    }

    private async Task StartSubscribeLoopsAsync(Run run, NatsSubscribeOptions subOpts, CancellationToken stoppingToken)
    {
        INatsSubscriber subscriber;
        try
        {
            subscriber = await _subscriberFactory!(_options, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSubscriberConnectFailed(_logger, ex, _options.Url);
            throw;
        }

        // Stored before the check, so the release in ExecuteAsync's finally takes it.
        run.Subscriber = subscriber;
        if (stoppingToken.IsCancellationRequested) return;

        var filters = ResolveFilters(subOpts.SubjectFilters, _options.SubjectPrefix);
        foreach (var filter in filters)
        {
            // The foreach variable is fresh per iteration, so the closure captures each filter.
            // CancellationToken.None on the hand-off, and deliberately so: Task.Run's token skips a work
            // item that has not started yet, so a live token would decide whether the loop runs at all.
            // The stopping token reaches the loop as its argument instead, and a loop handed a stop that
            // already landed ends at its own first check.
            _ = Task.Run(() => ConsumeFromNatsAsync(subscriber, filter, subOpts, stoppingToken), CancellationToken.None);
        }
    }

    /// <summary>
    /// Consumes one subject filter until <paramref name="ct"/> is cancelled, reinjecting each decoded
    /// message into the local bus. A loop whose token is already cancelled returns before it subscribes
    /// or logs, exactly where a hand-off skipped by that token used to leave it. Internal so a test can
    /// run it directly with a cancelled token.
    /// </summary>
    internal async Task ConsumeFromNatsAsync(INatsSubscriber subscriber, string filter, NatsSubscribeOptions subOpts, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;

        LogSubscribing(_logger, filter, subOpts.QueueGroup);

        try
        {
            await foreach (var msg in subscriber
                .SubscribeAsync(filter, subOpts.QueueGroup, ct)
                .ConfigureAwait(false))
            {
                HandleIncomingMessage(msg, subOpts, ct);
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or ObjectDisposedException)
        {
            // graceful shutdown: cancelled, or still subscribing when the stop closed the connection
        }
        catch (Exception ex)
        {
            LogConsumeFailed(_logger, ex, filter);
        }
    }

    private void HandleIncomingMessage(NatsSubscriberMessage msg, NatsSubscribeOptions subOpts, CancellationToken ct)
    {
        RemotePushEvent? remote;
        try
        {
            remote = _deserializer.Deserialize(msg.Subject, msg.Payload);
        }
        catch (Exception ex)
        {
            _metrics.EventsDecodeFailed.Add(1);
            LogDecodeThrew(_logger, ex, msg.Subject);
            return;
        }

        if (remote is null)
        {
            _metrics.EventsDecodeFailed.Add(1);
            LogDecodeFailed(_logger, msg.Subject);
            return;
        }

        if (subOpts.SkipSelfOriginated
            && remote.SourceNodeId is { } sourceNodeId
            && !string.IsNullOrEmpty(_options.NodeId)
            && string.Equals(sourceNodeId, _options.NodeId, StringComparison.Ordinal))
        {
            _metrics.EventsSkipped.Add(1);
            return;
        }

        _ = PublishToLocalBusAsync(remote, msg.Subject, ct);
    }

    private async Task PublishToLocalBusAsync(RemotePushEvent remote, string subject, CancellationToken ct)
    {
        try
        {
            await _bus.PublishAsync(remote, ct).ConfigureAwait(false);
            _metrics.EventsReceived.Add(1);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutdown in progress
        }
        catch (Exception ex)
        {
            LogLocalPublishFailed(_logger, ex, subject);
        }
    }

    private static string[] ResolveFilters(string[] configured, string subjectPrefix)
    {
        if (configured is null || configured.Length == 0)
        {
            return [$"{subjectPrefix}.>"];
        }
        return configured;
    }

    /// <summary>
    /// What one start opened and holds. Each start has its own, so whatever an earlier run still has to finish, such as a
    /// publish that ends after its stop gave it up, changes nothing of the next one. Fields, so a release can take each once.
    /// </summary>
    private sealed class Run
    {
        public readonly HeldEvents Held = new();
        public INatsPublisher? Publisher;
        public INatsSubscriber? Subscriber;
        public IDisposable? Subscription;

        /// <summary>Set before the bridge subscribes to the bus, so every dispatch of the run sees it.</summary>
        public CancellationToken StoppingToken;

        /// <summary>Whether a stop began; read and written under the bridge's run lock.</summary>
        public bool Stopped;
    }

    /// <summary>
    /// The events the bridge took from the bus: how many are still inside, and how many have no ending yet. Each event is
    /// counted once: by its own dispatch when it was handed over or refused, or by the release when it has no ending,
    /// because the stop cancelled its publish or stopped waiting for it.
    /// </summary>
    /// <remarks>
    /// Every event crosses this three times, so it holds no object per event and takes no lock: the two numbers and the
    /// flags share one word, and each step is one atomic change of it.
    /// </remarks>
    private sealed class HeldEvents
    {
        private const ulong OneWithoutEnding = 1;
        private const int InsideShift = 30;
        private const ulong OneInside = 1UL << InsideShift;
        private const ulong NumberMask = OneInside - 1;
        private const ulong HandedOver = 1UL << 60;
        private const ulong Confirmed = 1UL << 61;
        private const ulong Released = 1UL << 62;
        private const ulong Closed = 1UL << 63;

        private readonly TaskCompletionSource _emptied = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ulong _state;

        /// <summary>Whether an event is still inside or was handed to the client, so there is something to confirm.</summary>
        public bool HasAny
        {
            get
            {
                var state = Volatile.Read(ref _state);
                return InsideOf(state) > 0 || (state & HandedOver) != 0;
            }
        }

        /// <summary>Takes one event in; false once the bridge has begun to stop.</summary>
        public bool TryTake()
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                if ((state & Closed) != 0) return false;
                if (Interlocked.CompareExchange(ref _state, state + OneInside + OneWithoutEnding, state) == state) return true;
            }
        }

        /// <summary>Records that a publish ended; false when the release already counted the event, so nobody else does.</summary>
        public bool TryEnd(bool handedOver)
        {
            while (true)
            {
                var state = Volatile.Read(ref _state);
                if ((state & Released) != 0) return false;
                var next = (state - OneWithoutEnding) | (handedOver ? HandedOver : 0);
                if (Interlocked.CompareExchange(ref _state, next, state) == state) return true;
            }
        }

        /// <summary>The event's own dispatch is over, its count included.</summary>
        public void Leave()
        {
            var state = Interlocked.Add(ref _state, unchecked(0 - OneInside));
            if ((state & Closed) != 0 && InsideOf(state) == 0) _emptied.TrySetResult();
        }

        /// <summary>Takes no more events. The task completes when the last one inside has left.</summary>
        public Task Close()
        {
            var before = Interlocked.Or(ref _state, Closed);
            return InsideOf(before) == 0 ? Task.CompletedTask : _emptied.Task;
        }

        /// <summary>The broker confirmed every event handed over.</summary>
        public void Confirm() => Interlocked.Or(ref _state, Confirmed);

        /// <summary>
        /// How many events the release has to count, and whether there is nothing to report: none of those, and every
        /// event handed over, if any, was confirmed.
        /// </summary>
        public (int NotSent, bool NothingToReport) GiveUp()
        {
            var before = Interlocked.Or(ref _state, Released);
            var notSent = (int)(before & NumberMask);
            return (notSent, notSent == 0 && (before & (Confirmed | HandedOver)) != HandedOver);
        }

        private static ulong InsideOf(ulong state) => (state >> InsideShift) & NumberMask;
    }

    private static (Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsPublisher>> publisher,
        Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsSubscriber>> subscriber) DefaultFactories(
        ILoggerFactory loggerFactory, INatsSocketConnectionFactory? socketFactory = null)
    {
        // Share one NatsConnection across publisher + subscriber to halve the
        // connection count per bridge. Sharing holds only within one call, so a bridge
        // must take both factories from the same call. The publisher owns the lifetime;
        // the subscriber is created with ownsConnection: false, so its Dispose leaves
        // the connection for the publisher to close.
        var sharing = new ConnectionSharing();
        var logger = loggerFactory.CreateLogger<NatsBridge>();

        async ValueTask<NatsConnection> GetOrConnectAsync(NatsBridgeOptions opts, CancellationToken ct)
        {
            if (sharing.Shared is { } existing) return existing;
            await sharing.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (sharing.Shared is { } raced) return raced;

                var natsOpts = NatsOpts.Default with
                {
                    Url = opts.Url,
                    Name = "Verbara.Sdk.Push.Nats",
                    AuthOpts = NatsAuthOpts.Default with
                    {
                        Username = opts.Username ?? string.Empty,
                        Password = opts.Password ?? string.Empty,
                        Token = opts.Token ?? string.Empty,
                    },
                    LoggerFactory = loggerFactory,
                    SocketConnectionFactory = socketFactory,
                };

                var connection = new NatsConnection(natsOpts);
                var attempt = new ConnectAttempt();
                connection.OnSocketAvailableAsync = attempt.OnSocketAvailableAsync;
                var connected = false;
                try
                {
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(opts.ConnectTimeoutSeconds));
                    await connection.ConnectAsync().AsTask().WaitAsync(connectCts.Token).ConfigureAwait(false);
                    connected = true;
                }
                finally
                {
                    // A connect given up on (the stop, the timeout, a failure) is closed, not left to
                    // finish on its own; the connect's exception is the one that reaches the bridge.
                    if (!connected) await CloseAbandonedAsync(connection, attempt, logger).ConfigureAwait(false);
                }

                sharing.Shared = connection;
                return connection;
            }
            finally
            {
                sharing.Gate.Release();
            }
        }

        Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsPublisher>> publisherFactory =
            async (opts, ct) =>
            {
                // Each start asks for its publisher first, once the run before it has ended and closed its connection.
                sharing.Shared = null;
                return new NatsConnectionPublisher(await GetOrConnectAsync(opts, ct).ConfigureAwait(false));
            };

        Func<NatsBridgeOptions, CancellationToken, ValueTask<INatsSubscriber>> subscriberFactory =
            async (opts, ct) => new NatsConnectionSubscriber(
                await GetOrConnectAsync(opts, ct).ConfigureAwait(false),
                ownsConnection: false);

        return (publisherFactory, subscriberFactory);
    }

    /// <summary>
    /// The one connection a pair of default factories shares during a start, and the gate that lets one connect run at a
    /// time. It lives as long as the two factories. The gate is never waited on through its wait handle, so it holds nothing
    /// that needs releasing.
    /// </summary>
    private sealed class ConnectionSharing
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public NatsConnection? Shared { get; set; }
    }

    /// <summary>
    /// The socket of one connect in flight. The NATS client records a socket only after its TCP connect returns, so a
    /// disposal that lands between the two cannot reach that socket, and the client would go on to greet the server
    /// on a connection already given up on. Every socket passes through here first: one that arrives after the connect
    /// was abandoned is closed at once, and one that arrived before is closed by the abandon itself.
    /// </summary>
    private sealed class ConnectAttempt
    {
        private readonly Lock _gate = new();
        private INatsSocketConnection? _socket;
        private bool _abandoned;

        public async ValueTask<INatsSocketConnection> OnSocketAvailableAsync(INatsSocketConnection socket)
        {
            lock (_gate)
            {
                if (!_abandoned)
                {
                    _socket = socket;
                    return socket;
                }
            }

            // Closed before the client reads from it: the server's greeting can no longer be answered.
            await socket.DisposeAsync().ConfigureAwait(false);
            return socket;
        }

        /// <summary>Marks the connect abandoned; returns the socket it already had, if any, for the caller to close.</summary>
        public INatsSocketConnection? Abandon()
        {
            lock (_gate)
            {
                _abandoned = true;
                var socket = _socket;
                _socket = null;
                return socket;
            }
        }
    }

    /// <summary>
    /// Disposes a connection whose connect was abandoned, and closes the socket that connect had opened even when the
    /// client had not recorded it yet; logs a failed dispose, never throws.
    /// </summary>
    private static async Task CloseAbandonedAsync(NatsConnection connection, ConnectAttempt attempt, ILogger logger)
    {
        var socket = attempt.Abandon();
        var dispose = connection.DisposeAsync().AsTask();
        await dispose.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (dispose.Exception is { } failure) ReportDisposeFailed(logger, failure.GetBaseException());
        if (socket is null) return;

        var close = socket.DisposeAsync().AsTask();
        await close.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (close.Exception is { } closeFailure) ReportDisposeFailed(logger, closeFailure.GetBaseException());
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "NATS bridge connected to {Url} (prefix={SubjectPrefix})")]
    private static partial void LogConnected(ILogger logger, string url, string subjectPrefix);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "NATS bridge failed to connect to {Url}")]
    private static partial void LogConnectFailed(ILogger logger, Exception ex, string url);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "NATS bridge observer received an error")]
    private static partial void LogObserverError(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "NATS bridge failed to serialize event {EventType}")]
    private static partial void LogSerializeFailed(ILogger logger, Exception ex, string eventType);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "NATS bridge failed to publish {Subject} (eventType={EventType})")]
    private static partial void LogPublishFailed(ILogger logger, Exception ex, string subject, string eventType);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "NATS bridge failed to dispose publisher cleanly")]
    private static partial void LogDisposeFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 7, Level = LogLevel.Error, Message = "NATS bridge subscribe loop failed to connect to {Url}")]
    private static partial void LogSubscriberConnectFailed(ILogger logger, Exception ex, string url);

    [LoggerMessage(EventId = 8, Level = LogLevel.Information, Message = "NATS bridge subscribing to {Filter} (queueGroup={QueueGroup})")]
    private static partial void LogSubscribing(ILogger logger, string filter, string? queueGroup);

    [LoggerMessage(EventId = 9, Level = LogLevel.Warning, Message = "NATS bridge consume loop failed for filter {Filter}")]
    private static partial void LogConsumeFailed(ILogger logger, Exception ex, string filter);

    [LoggerMessage(EventId = 10, Level = LogLevel.Warning, Message = "NATS bridge failed to decode payload on subject {Subject}")]
    private static partial void LogDecodeFailed(ILogger logger, string subject);

    [LoggerMessage(EventId = 11, Level = LogLevel.Warning, Message = "NATS bridge deserializer threw on subject {Subject}")]
    private static partial void LogDecodeThrew(ILogger logger, Exception ex, string subject);

    [LoggerMessage(EventId = 12, Level = LogLevel.Warning, Message = "NATS bridge failed to republish remote event to local bus (subject={Subject})")]
    private static partial void LogLocalPublishFailed(ILogger logger, Exception ex, string subject);

    [LoggerMessage(EventId = 13, Level = LogLevel.Warning, Message = "NATS bridge stopped with {NotSent} event(s) still waiting, given up and counted as failed; any events handed over before the stop were not confirmed by the broker")]
    private static partial void LogStoppedWithEventsHeld(ILogger logger, int notSent);
}
