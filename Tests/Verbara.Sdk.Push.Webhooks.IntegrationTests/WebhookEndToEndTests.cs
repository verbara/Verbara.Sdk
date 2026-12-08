using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Channels;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Push.Bus;
using Verbara.Sdk.Push.Events;
using Verbara.Sdk.Push.Hosting;
using Verbara.Sdk.Push.Topics;
using Verbara.Sdk.Push.Webhooks;
using Xunit;

namespace Verbara.Sdk.Push.Webhooks.IntegrationTests;

/// <summary>
/// End-to-end integration tests for <see cref="WebhookDeliveryService"/> using an
/// in-process <see cref="TestServer"/> as the subscriber endpoint. Exercises the
/// full delivery loop: publish → topic match → HMAC sign → POST → response handling
/// → retry + circuit-breaker behavior.
///
/// The TestServer's HTTP pipeline records every received request into a thread-safe
/// list, so tests can assert wire-level details (signature header, body bytes,
/// traceparent header, retry count) instead of mocking the HttpClient.
/// </summary>
public sealed class WebhookEndToEndTests
{
    [Fact]
    public async Task PublishEvent_ShouldDeliverToSubscriber_WithCorrectHmacSignature()
    {
        // Arrange: subscriber that returns 200 immediately + records the request.
        await using var subscriber = TestSubscriberServer.Create(_ => Results.OkResult);
        await using var harness = await WebhookHarness.StartAsync(subscriber,
            new WebhookSubscription
            {
                Id = "sub-happy",
                TopicPattern = TopicPattern.Parse("calls.*"),
                TargetUrl = subscriber.BaseUri,
                Secret = "shared-secret-bytes",
            });

        // Act
        await harness.Bus.PublishAsync(new TestEvent
        {
            Metadata = new PushEventMetadata(
                TenantId: "tenant-1", UserId: "alice",
                OccurredAt: DateTimeOffset.UtcNow,
                CorrelationId: "corr-1",
                TopicPath: "calls.42"),
        }, TestContext.Current.CancellationToken);

        // Assert: subscriber received exactly one request with the right shape.
        var received = await subscriber.WaitForRequestAsync(TimeSpan.FromSeconds(5));
        received.Should().NotBeNull();
        received!.Method.Should().Be("POST");
        received.Headers.Should().ContainKey("X-Event-Type")
            .WhoseValue.Should().Be("conversation.assigned");
        received.Headers.Should().ContainKey("X-Signature");
        received.Headers["X-Signature"].Should().StartWith("sha256=");
        received.Body.Length.Should().BeGreaterThan(0);

        // The subscriber-side signature must match what the SDK's signer produces.
        var expectedSig = new HmacSha256Signer().Sign(received.Body, "shared-secret-bytes");
        received.Headers["X-Signature"].Should().Be(expectedSig);

        subscriber.ReceivedCount.Should().Be(1);
    }

    [Fact]
    public async Task PublishEvent_ShouldRetryAndSucceed_WhenSubscriberReturns500ThenOk()
    {
        // Arrange: subscriber returns 500 on the first two attempts, then 200.
        var attempt = 0;
        await using var subscriber = TestSubscriberServer.Create(_ =>
            Interlocked.Increment(ref attempt) <= 2
                ? Results.ServerError
                : Results.OkResult);

        await using var harness = await WebhookHarness.StartAsync(subscriber,
            new WebhookSubscription
            {
                Id = "sub-retry",
                TopicPattern = TopicPattern.Parse("**"),
                TargetUrl = subscriber.BaseUri,
                Secret = "s",
            },
            opts =>
            {
                opts.MaxRetries = 5;
                opts.InitialDelay = TimeSpan.FromMilliseconds(10);
                opts.MaxDelay = TimeSpan.FromMilliseconds(50);
                opts.CircuitBreakerFailureThreshold = 0; // disable circuit for this test
            });

        // Act
        await harness.Bus.PublishAsync(new TestEvent
        {
            Metadata = new PushEventMetadata("t", "u", DateTimeOffset.UtcNow, "c", "anything.here"),
        }, TestContext.Current.CancellationToken);

        // Assert: delivery service made 3 calls total (2 × 500 + 1 × 200).
        await subscriber.WaitForRequestsAsync(expectedCount: 3, TimeSpan.FromSeconds(5));
        subscriber.ReceivedCount.Should().Be(3);
    }

    [Fact]
    public async Task PublishEvent_ShouldStopAtMaxRetries_WhenSubscriberAlwaysReturns500()
    {
        // Arrange: subscriber always errors.
        await using var subscriber = TestSubscriberServer.Create(_ => Results.ServerError);
        await using var harness = await WebhookHarness.StartAsync(subscriber,
            new WebhookSubscription
            {
                Id = "sub-deadletter",
                TopicPattern = TopicPattern.Parse("**"),
                TargetUrl = subscriber.BaseUri,
                Secret = "s",
                MaxRetries = 2,
            },
            opts =>
            {
                opts.InitialDelay = TimeSpan.FromMilliseconds(10);
                opts.MaxDelay = TimeSpan.FromMilliseconds(50);
                opts.CircuitBreakerFailureThreshold = 0;
            });

        // Act
        await harness.Bus.PublishAsync(new TestEvent
        {
            Metadata = new PushEventMetadata("t", "u", DateTimeOffset.UtcNow, "c", "any.topic"),
        }, TestContext.Current.CancellationToken);

        // Assert: exactly MaxRetries+1 attempts (the initial + N retries), then dead-letter.
        await subscriber.WaitForRequestsAsync(expectedCount: 3, TimeSpan.FromSeconds(5));
        // Give the delivery loop a beat to observe it doesn't go beyond the cap.
        await Task.Delay(200, TestContext.Current.CancellationToken);
        subscriber.ReceivedCount.Should().Be(3);
    }

    [Fact]
    public async Task PublishEvent_ShouldShortCircuit_AfterCircuitBreakerOpens()
    {
        // Arrange: failure threshold of 2 → after the 2nd consecutive failure the
        // circuit opens; subsequent events to the same URL are short-circuited.
        // Each publish starts its delivery without waiting for it, and a delivery checks the circuit once, before its
        // first attempt. So the test waits on the circuit's own signals, never on elapsed time: the opening before
        // the next events are published, and their short-circuits before the request count is read.
        var log = new LogEventCounter();
        var timeout = TimeSpan.FromSeconds(10);
        await using var subscriber = TestSubscriberServer.Create(_ => Results.ServerError);
        await using var harness = await WebhookHarness.StartAsync(subscriber,
            [
                new WebhookSubscription
                {
                    Id = "sub-circuit",
                    TopicPattern = TopicPattern.Parse("**"),
                    TargetUrl = subscriber.BaseUri,
                    Secret = "s",
                    MaxRetries = 0,    // one shot per event so the failure count is direct
                },
            ],
            opts =>
            {
                opts.InitialDelay = TimeSpan.FromMilliseconds(10);
                opts.MaxDelay = TimeSpan.FromMilliseconds(50);
                opts.CircuitBreakerFailureThreshold = 2;
                opts.CircuitBreakerOpenDuration = TimeSpan.FromSeconds(60);
            },
            log);

        // Act: 2 events fail against the subscriber and open the circuit.
        for (var i = 0; i < 2; i++)
            await PublishAsync(harness, i);

        (await log.WaitForCountAsync(LogEventCounter.CircuitOpened, 1, timeout))
            .Should().BeTrue("the second consecutive failure opens the circuit");

        // Then 3 more events to the same URL, published only once the circuit is open.
        for (var i = 2; i < 5; i++)
            await PublishAsync(harness, i);

        (await log.WaitForCountAsync(LogEventCounter.CircuitSkipped, 3, timeout))
            .Should().BeTrue("every event published after the opening is short-circuited");

        // Assert: subscriber received exactly 2 (the two failures that opened the breaker). The 3 later deliveries
        // ended at the circuit check, before sending anything, so the count is final here.
        subscriber.ReceivedCount.Should().Be(2);
        log.Count(LogEventCounter.CircuitOpened).Should().Be(1);

        static Task PublishAsync(WebhookHarness harness, int i)
            => harness.Bus.PublishAsync(new TestEvent
            {
                Metadata = new PushEventMetadata("t", $"u{i}", DateTimeOffset.UtcNow, $"c{i}", "any.topic"),
            }, TestContext.Current.CancellationToken).AsTask();
    }

    [Fact]
    public async Task PublishEvent_ShouldOmitSignatureHeader_WhenSubscriptionHasNoSecret()
    {
        await using var subscriber = TestSubscriberServer.Create(_ => Results.OkResult);
        await using var harness = await WebhookHarness.StartAsync(subscriber,
            new WebhookSubscription
            {
                Id = "sub-nosecret",
                TopicPattern = TopicPattern.Parse("**"),
                TargetUrl = subscriber.BaseUri,
                Secret = null,
            });

        await harness.Bus.PublishAsync(new TestEvent
        {
            Metadata = new PushEventMetadata("t", "u", DateTimeOffset.UtcNow, "c", "x.y"),
        }, TestContext.Current.CancellationToken);

        var received = await subscriber.WaitForRequestAsync(TimeSpan.FromSeconds(5));
        received.Should().NotBeNull();
        received!.Headers.Should().NotContainKey("X-Signature");
    }

    [Fact]
    public async Task PublishEvent_ShouldPropagateTraceparent_WhenEventCarriesTraceContext()
    {
        await using var subscriber = TestSubscriberServer.Create(_ => Results.OkResult);
        await using var harness = await WebhookHarness.StartAsync(subscriber,
            new WebhookSubscription
            {
                Id = "sub-trace",
                TopicPattern = TopicPattern.Parse("**"),
                TargetUrl = subscriber.BaseUri,
                Secret = "s",
            });

        const string traceparent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        await harness.Bus.PublishAsync(new TestEvent
        {
            Metadata = new PushEventMetadata(
                "t", "u", DateTimeOffset.UtcNow, "c", "any.topic",
                TraceContext: traceparent),
        }, TestContext.Current.CancellationToken);

        var received = await subscriber.WaitForRequestAsync(TimeSpan.FromSeconds(5));
        received.Should().NotBeNull();
        received!.Headers.Should().ContainKey("traceparent")
            .WhoseValue.Should().Be(traceparent);
    }

    [Fact]
    public async Task PublishEvent_ShouldDeliverToCatchAll_WhenTheEventHasNoTopicPath()
    {
        // Every negative is closed by a sentinel published last: the bus dispatches one event at a time, and the
        // in-memory store answers synchronously, so an event's routing — up to the outgoing request it starts —
        // completes inside its dispatch. Once the sentinel has reached the wire, a zero for the earlier event is final.
        var occurredAt = new DateTimeOffset(2026, 10, 12, 8, 30, 0, TimeSpan.Zero);
        await using var subscriber = TestSubscriberServer.Create(_ => Results.OkResult);
        await using var harness = await WebhookHarness.StartAsync(subscriber,
        [
            Route(subscriber, "all", "**"),
            Route(subscriber, "typed", "conversation.**"),
            Route(subscriber, "other", "calls.**"),
            Route(subscriber, "sentinel", "sentinel.**"),
        ]);

        await harness.Bus.PublishAsync(new TestEvent
        {
            Metadata = new PushEventMetadata("tenant-1", "alice", occurredAt, "corr-topicless", TopicPath: null),
        }, TestContext.Current.CancellationToken);
        await harness.Bus.PublishAsync(new SentinelEvent
        {
            Metadata = new PushEventMetadata("tenant-1", null, occurredAt, "corr-sentinel", SentinelEvent.Type),
        }, TestContext.Current.CancellationToken);

        var all = await subscriber.WaitForRequestAsync(r => r.Is("/webhook/all", "conversation.assigned"), TimeSpan.FromSeconds(5));
        var typed = await subscriber.WaitForRequestAsync(r => r.Is("/webhook/typed", "conversation.assigned"), TimeSpan.FromSeconds(5));
        var sentinel = await subscriber.WaitForRequestAsync(r => r.Is("/webhook/sentinel", SentinelEvent.Type), TimeSpan.FromSeconds(5));

        var expectedBody =
            "{\"eventType\":\"conversation.assigned\",\"metadata\":{\"tenantId\":\"tenant-1\",\"userId\":\"alice\","
            + "\"occurredAt\":\"" + occurredAt.ToString("O", CultureInfo.InvariantCulture) + "\",\"correlationId\":\"corr-topicless\"}}";
        all.Should().NotBeNull("an event without a topic path reaches the ** subscription");
        Encoding.UTF8.GetString(all!.Body).Should().Be(expectedBody, "the posted body is the event, with no topic path");
        all.Headers.Should().ContainKey("X-Event-Type").WhoseValue.Should().Be("conversation.assigned");
        typed.Should().NotBeNull("its event type conversation.assigned matches conversation.**");
        sentinel.Should().NotBeNull("the sentinel published last is delivered");
        harness.Outgoing.CountTo("/webhook/other").Should().Be(0, "the event type conversation.assigned does not match calls.**");
        harness.Outgoing.CountTo("/webhook/typed").Should().Be(1, "conversation.** receives the topic-less event once and not the sentinel");
    }

    private static WebhookSubscription Route(TestSubscriberServer subscriber, string name, string pattern) => new()
    {
        Id = "sub-" + name,
        TopicPattern = TopicPattern.Parse(pattern),
        TargetUrl = subscriber.UriFor(name),
        Secret = null,
    };

    private sealed record TestEvent : PushEvent
    {
        public override string EventType => "conversation.assigned";
    }

    private sealed record SentinelEvent : PushEvent
    {
        public const string Type = "sentinel.end";

        public override string EventType => Type;
    }
}

/// <summary>
/// In-process HTTP server that records every incoming request and lets the test
/// decide the response per request. Built on <see cref="TestServer"/> so no real
/// port is bound — the SDK's HttpClient calls into the test pipeline directly
/// via <see cref="TestServer.CreateHandler"/>.
/// </summary>
internal sealed class TestSubscriberServer : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly TestServer _server;
    private readonly Channel<RecordedRequest> _channel;
    private readonly Func<HttpContext, ResponseSpec> _responder;
    private readonly Lock _gate = new();
    private readonly List<RecordedRequest> _recorded = [];
    private readonly List<(Func<RecordedRequest, bool> Match, TaskCompletionSource<RecordedRequest> Signal)> _waiters = [];
    private int _receivedCount;

    /// <summary>Base URI used by tests. TestServer doesn't bind a real port; the
    /// handler intercepts requests for this host regardless. Reads from the underlying
    /// TestServer so the same value the handler uses internally drives the assertions.</summary>
    public Uri BaseUri => new(_server.BaseAddress, "webhook");

    /// <summary>A target URL of its own on this server, <c>/webhook/{name}</c>, so requests can be told apart by path.</summary>
    public Uri UriFor(string name) => new(_server.BaseAddress, "webhook/" + name);

    public int ReceivedCount => Volatile.Read(ref _receivedCount);

    private readonly HttpMessageHandler _handler;
    /// <summary>The <see cref="HttpMessageHandler"/> that routes outgoing requests
    /// from a real HttpClient into this server's in-process pipeline.</summary>
    public HttpMessageHandler Handler => _handler;

    public static TestSubscriberServer Create(Func<HttpContext, ResponseSpec> responder)
        => new(responder);

    private TestSubscriberServer(Func<HttpContext, ResponseSpec> responder)
    {
        _responder = responder;
        _channel = Channel.CreateUnbounded<RecordedRequest>();

        _host = new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.Configure(app => app.Run(HandleRequestAsync));
            })
            .Start();

        _server = _host.GetTestServer();
        _handler = _server.CreateHandler();
    }

    private async Task HandleRequestAsync(HttpContext ctx)
    {
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms);
        var body = ms.ToArray();

        var headers = ctx.Request.Headers
            .ToDictionary(h => h.Key, h => string.Join(',', h.Value!), StringComparer.OrdinalIgnoreCase);

        var recorded = new RecordedRequest(ctx.Request.Method, body, headers, ctx.Request.Path.Value ?? string.Empty);
        Interlocked.Increment(ref _receivedCount);
        lock (_gate)
        {
            _recorded.Add(recorded);
            _waiters.RemoveAll(w => w.Match(recorded) && w.Signal.TrySetResult(recorded));
        }
        await _channel.Writer.WriteAsync(recorded);

        var spec = _responder(ctx);
        ctx.Response.StatusCode = (int)spec.StatusCode;
        if (spec.Body is { } responseBody)
        {
            await ctx.Response.WriteAsync(responseBody);
        }
    }

    public async Task<RecordedRequest?> WaitForRequestAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            return await _channel.Reader.ReadAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Waits for the first request, received before or after the call, that <paramref name="match"/> accepts;
    /// <c>null</c> if none arrives within <paramref name="timeout"/>. It does not consume the requests the other
    /// wait methods read.
    /// </summary>
    public async Task<RecordedRequest?> WaitForRequestAsync(Func<RecordedRequest, bool> match, TimeSpan timeout)
    {
        Task<RecordedRequest> signal;
        lock (_gate)
        {
            var seen = _recorded.Find(r => match(r));
            if (seen is not null) return seen;
            var tcs = new TaskCompletionSource<RecordedRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, tcs));
            signal = tcs.Task;
        }

        try
        {
            return await signal.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    public async Task WaitForRequestsAsync(int expectedCount, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        for (var i = 0; i < expectedCount; i++)
        {
            await _channel.Reader.ReadAsync(cts.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        _server.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }
}

internal sealed record RecordedRequest(string Method, byte[] Body, Dictionary<string, string> Headers, string Path)
{
    public bool Is(string path, string eventType)
        => Path == path && Headers.TryGetValue("X-Event-Type", out var type) && type == eventType;
}

/// <summary>
/// Counts each outgoing request by target path when the delivery service hands it to the HTTP pipeline, before it
/// reaches the wire. The count is taken inside the send call the delivery makes from its dispatch, so it is already
/// final for an event once a later event has been sent.
/// </summary>
internal sealed class OutgoingRequestCounter : DelegatingHandler
{
    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

    public OutgoingRequestCounter(HttpMessageHandler inner) : base(inner)
    {
    }

    public int CountTo(string path) => _counts.TryGetValue(path, out var count) ? count : 0;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _counts.AddOrUpdate(request.RequestUri?.AbsolutePath ?? string.Empty, 1, static (_, count) => count + 1);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// Counts the log entries of one harness's delivery service by event id, and lets a test wait until a count is
/// reached. Handed to <see cref="WebhookHarness"/> as its logger factory, so it sees only that harness's entries,
/// whatever other tests run alongside it.
/// </summary>
internal sealed class LogEventCounter : ILoggerFactory, ILogger
{
    /// <summary>The delivery service's event id for a delivery short-circuited by an open circuit.</summary>
    public const int CircuitSkipped = 6;

    /// <summary>The delivery service's event id for a circuit that opened.</summary>
    public const int CircuitOpened = 7;

    private readonly Lock _gate = new();
    private readonly Dictionary<int, int> _counts = [];
    private readonly List<(int EventId, int Count, TaskCompletionSource Signal)> _waiters = [];

    public int Count(int eventId)
    {
        lock (_gate)
            return _counts.GetValueOrDefault(eventId);
    }

    /// <summary>
    /// <c>true</c> once <paramref name="eventId"/> has been logged at least <paramref name="count"/> times, before or
    /// after the call; <c>false</c> if that has not happened within <paramref name="timeout"/>.
    /// </summary>
    public async Task<bool> WaitForCountAsync(int eventId, int count, TimeSpan timeout)
    {
        Task signal;
        lock (_gate)
        {
            if (_counts.GetValueOrDefault(eventId) >= count) return true;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((eventId, count, tcs));
            signal = tcs.Task;
        }

        try
        {
            await signal.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_gate)
        {
            var reached = _counts.GetValueOrDefault(eventId.Id) + 1;
            _counts[eventId.Id] = reached;
            _waiters.RemoveAll(w => w.EventId == eventId.Id && reached >= w.Count && w.Signal.TrySetResult());
        }
    }

    public bool IsEnabled(LogLevel logLevel) => true;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public ILogger CreateLogger(string categoryName) => this;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }
}

internal readonly record struct ResponseSpec(HttpStatusCode StatusCode, string? Body);

internal static class Results
{
    public static readonly ResponseSpec OkResult = new(HttpStatusCode.OK, null);
    public static readonly ResponseSpec ServerError = new(HttpStatusCode.InternalServerError, null);
}

/// <summary>
/// Wires the SDK's webhook delivery pipeline against a test subscriber: builds an
/// IPushEventBus, registers the subscription, starts the delivery background service,
/// and routes outgoing HTTP through the subscriber's in-process TestServer handler.
/// </summary>
internal sealed class WebhookHarness : IAsyncDisposable
{
    private readonly ServiceProvider _provider;
    private readonly WebhookDeliveryService _delivery;
    private readonly CancellationTokenSource _cts;

    public IPushEventBus Bus { get; }

    /// <summary>The requests the delivery service sent, counted per target path before they reach the wire.</summary>
    public OutgoingRequestCounter Outgoing { get; }

    private WebhookHarness(
        ServiceProvider provider,
        WebhookDeliveryService delivery,
        IPushEventBus bus,
        CancellationTokenSource cts,
        OutgoingRequestCounter outgoing)
    {
        _provider = provider;
        _delivery = delivery;
        Bus = bus;
        _cts = cts;
        Outgoing = outgoing;
    }

    public static Task<WebhookHarness> StartAsync(
        TestSubscriberServer subscriber,
        WebhookSubscription subscription,
        Action<WebhookDeliveryOptions>? configureOptions = null)
        => StartAsync(subscriber, [subscription], configureOptions);

    public static async Task<WebhookHarness> StartAsync(
        TestSubscriberServer subscriber,
        IReadOnlyList<WebhookSubscription> subscriptions,
        Action<WebhookDeliveryOptions>? configureOptions = null,
        ILoggerFactory? loggerFactory = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(loggerFactory ?? NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        // Push bus + store + signer
        services.AddVerbaraPush(o =>
        {
            o.BufferCapacity = 64;
            o.BackpressureStrategy = BackpressureStrategy.Block;
        });

        services.AddVerbaraPushWebhooks();

        // Route outgoing HTTP through the TestServer's handler, counting each request on its way.
        var outgoing = new OutgoingRequestCounter(subscriber.Handler);
        services.AddHttpClient(nameof(WebhookDeliveryService))
            .ConfigurePrimaryHttpMessageHandler(() => outgoing);

        // Reasonable defaults; tests override via `configureOptions`.
        services.Configure<WebhookDeliveryOptions>(opts =>
        {
            opts.MaxRetries = 3;
            opts.InitialDelay = TimeSpan.FromMilliseconds(10);
            opts.MaxDelay = TimeSpan.FromMilliseconds(50);
            opts.TimeoutPerAttempt = TimeSpan.FromSeconds(5);
            opts.UserAgent = "Verbara.Sdk.Push.Webhooks/integration-test";
            opts.CircuitBreakerFailureThreshold = 0;
        });

        if (configureOptions is not null)
        {
            services.PostConfigure(configureOptions);
        }

        var provider = services.BuildServiceProvider();

        // Register the subscriptions before starting delivery so the first event lands cleanly.
        var store = provider.GetRequiredService<IWebhookSubscriptionStore>();
        foreach (var subscription in subscriptions)
        {
            await store.AddAsync(subscription, CancellationToken.None);
        }

        // WebhookDeliveryService is registered as IHostedService (via AddHostedService),
        // not as the concrete type. Pull the single instance from the hosted-services
        // collection to drive its lifecycle directly in tests.
        var delivery = provider.GetServices<IHostedService>()
            .OfType<WebhookDeliveryService>()
            .Single();
        var cts = new CancellationTokenSource();
        // Delivery is subscribed to the bus once its start completes, so events can be published right away.
        await delivery.StartAsync(cts.Token);

        return new WebhookHarness(provider, delivery, provider.GetRequiredService<IPushEventBus>(), cts, outgoing);
    }

    public async ValueTask DisposeAsync()
    {
        // Nothing here is expected to throw: BackgroundService.StopAsync does not rethrow what
        // ExecuteAsync ended with. If something does, the test should fail on it rather than pass
        // over it, and the using statements still dispose both, in the order they always had.
        await using (_provider)
        using (_cts)
        {
            await _cts.CancelAsync();
            await _delivery.StopAsync(CancellationToken.None);
        }
    }
}
