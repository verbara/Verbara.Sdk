using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Verbara.Sdk.Push.Bus;
using Verbara.Sdk.Push.Events;
using Verbara.Sdk.Push.Hosting;

namespace Verbara.Sdk.Push.Nats.IntegrationTests;

/// <summary>
/// A bridge as an application registers it, and an observer that is a NATS client of its own. Every event is numbered and
/// has a topic of its own, so one that is lost cannot hide behind another that failed: it is received, or the bridge's
/// failure warning names its subject. Times are <see cref="Stopwatch"/> timestamps.
/// </summary>
internal sealed class BridgeUnderOutage : IAsyncDisposable
{
    /// <summary>The name the bridge gives its connection.</summary>
    public const string BridgeName = "Verbara.Sdk.Push.Nats";

    private const string ObserverName = "outage-observer";
    private const string Prefix = "outage";
    private const string FailedCounter = "asterisk.push.nats.events.failed";
    private const string LeftOpen = "Connection state is changing from Open to Reconnecting";

    private readonly RestartableNats _nats;
    private readonly NatsConnection _observer;
    private readonly CancellationTokenSource _ending = new();
    private readonly ConcurrentQueue<(int Number, long At)> _received = new();
    private readonly ConcurrentQueue<(int Number, long At)> _published = new();
    private readonly ConcurrentQueue<int> _named = new();
    private readonly MeterListener _meters = new();
    private readonly IHost _host;
    private Task _observing = Task.CompletedTask;
    private long _failed;
    private long _sawTheCutAt;

    private BridgeUnderOutage(RestartableNats nats)
    {
        _nats = nats;
        _observer = new NatsConnection(new NatsOpts
        {
            Url = nats.ObserverUrl,
            Name = ObserverName,
            ReconnectWaitMin = TimeSpan.FromMilliseconds(100),
            ReconnectWaitMax = TimeSpan.FromMilliseconds(200),
        });

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(new Watch(this));
        builder.Services.AddVerbaraPush();
        builder.Services.AddPushNats(opt =>
        {
            opt.Url = nats.BridgeUrl;
            opt.SubjectPrefix = Prefix;
        });
        _host = builder.Build();

        // A counter is announced on the thread that creates it, and the bridge creates its own when it is resolved. So only
        // this bridge's counts, not those of a test that runs at the same time.
        var building = 0;
        _meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == FailedCounter && Volatile.Read(ref building) == Environment.CurrentManagedThreadId)
                listener.EnableMeasurementEvents(instrument);
        };
        _meters.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _failed, value));
        _meters.Start();
        Volatile.Write(ref building, Environment.CurrentManagedThreadId);
        _ = _host.Services.GetServices<IHostedService>().ToArray();
        Volatile.Write(ref building, 0);
    }

    /// <summary>The bridge's own count of events it could not publish.</summary>
    public long Failed => Interlocked.Read(ref _failed);

    /// <summary>The numbers its failure warnings name.</summary>
    public IReadOnlyCollection<int> Named => _named;

    /// <summary>When the bridge's client said it had lost its connection; 0 while it has not.</summary>
    public long SawTheCutAt => Interlocked.Read(ref _sawTheCutAt);

    public IReadOnlyCollection<(int Number, long At)> Received => _received;

    public IReadOnlyCollection<(int Number, long At)> Published => _published;

    public static async Task<BridgeUnderOutage> StartAsync(RestartableNats nats, CancellationToken cancellationToken)
    {
        var run = new BridgeUnderOutage(nats);
        try
        {
            await run._observer.ConnectAsync();
            run._observing = run.ObserveAsync();
            await run._host.StartAsync(cancellationToken);
            return run;
        }
        catch
        {
            await run.DisposeAsync();
            throw;
        }
    }

    /// <summary>Whether the broker lists the observer's subscription: from then on, what it takes in reaches the observer.</summary>
    public async Task<bool> IsObserverListedAsync() =>
        (await _nats.ConnectionsAsync()).Any(static c => c.Name == ObserverName && c.Subscriptions.Contains(Prefix + ".>"));

    /// <summary>Publishes the next event through the application's bus.</summary>
    public async Task PublishAsync()
    {
        var number = _published.Count;
        _published.Enqueue((number, Stopwatch.GetTimestamp()));
        await _host.Services.GetRequiredService<IPushEventBus>().PublishAsync(new Numbered
        {
            Metadata = new PushEventMetadata("outage", null, DateTimeOffset.UtcNow, null, string.Create(CultureInfo.InvariantCulture, $"e{number}")),
        });
    }

    /// <summary>Publishes one event every 100 ms until <paramref name="stop"/> is cancelled.</summary>
    public async Task PublishUntilAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (!stop.IsCancellationRequested)
        {
            await PublishAsync();
            try { await timer.WaitForNextTickAsync(stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _meters.Dispose();
        await _ending.CancelAsync();
        await _observer.DisposeAsync();
        await _observing;
        _ending.Dispose();
    }

    private async Task ObserveAsync()
    {
        try
        {
            await foreach (var msg in _observer.SubscribeAsync<byte[]>(Prefix + ".>", cancellationToken: _ending.Token))
                _received.Enqueue((NumberOf(msg.Subject), Stopwatch.GetTimestamp()));
        }
        catch (OperationCanceledException) when (_ending.IsCancellationRequested)
        {
            // the test is over
        }
    }

    private static int NumberOf(string subject) => int.Parse(subject.AsSpan(Prefix.Length + 2), CultureInfo.InvariantCulture);

    private sealed record Numbered : PushEvent
    {
        public override string EventType => "outage.numbered";
    }

    /// <summary>Takes two lines from the log: the client's report of the cut, and the bridge's warnings with their subject.</summary>
    private sealed class Watch(BridgeUnderOutage owner) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Sink(owner, categoryName);

        public void Dispose() { }

        private sealed class Sink(BridgeUnderOutage owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category == typeof(NatsConnection).FullName && formatter(state, exception).StartsWith(LeftOpen, StringComparison.Ordinal))
                    Interlocked.CompareExchange(ref owner._sawTheCutAt, Stopwatch.GetTimestamp(), 0);
                else if (category == typeof(NatsBridge).FullName && eventId.Name == "LogPublishFailed"
                    && state is IReadOnlyList<KeyValuePair<string, object?>> fields)
                    owner._named.Enqueue(NumberOf((string)fields.Single(static f => f.Key == "Subject").Value!));
            }
        }
    }
}
