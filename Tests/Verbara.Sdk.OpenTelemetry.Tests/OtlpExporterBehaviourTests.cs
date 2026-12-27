using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Verbara.Sdk.OpenTelemetry.Tests;

/// <summary>
/// Pins what an application gets from <c>WithOtlpExporter</c>: the defaults the package documents, the standard
/// <c>OTEL_EXPORTER_OTLP_*</c> settings, cookie handling, and when a span is exported with
/// <see cref="ExportProcessorType.Simple"/>. All of it is the upstream exporter's behaviour, so an OpenTelemetry
/// update that changes any of it fails here and has to be written down for the consumer.
/// </summary>
public sealed class OtlpExporterBehaviourTests
{
    private sealed record Received(string Path, string? Cookie, string? ProbeHeader, string Body);

    [Fact]
    public async Task WithOtlpExporter_ShouldUseTheDocumentedDefaults_WhenNothingIsConfigured()
    {
        var seen = new List<OtlpExporterOptions>();
        await using var provider = BuildProvider([], b => b.WithAllSources().WithOtlpExporter(seen.Add));

        _ = provider.GetRequiredService<TracerProvider>();
        _ = provider.GetRequiredService<MeterProvider>();

        using (new AssertionScope())
        {
            seen.Should().HaveCount(2, "the callback runs once for traces and once for metrics");
            foreach (var options in seen)
            {
                options.Endpoint.Should().Be(new Uri("http://localhost:4317"));
                options.Protocol.Should().Be(OtlpExportProtocol.Grpc);
                options.Headers.Should().BeNullOrEmpty();
                options.TimeoutMilliseconds.Should().Be(10_000);
                options.ExportProcessorType.Should().Be(ExportProcessorType.Batch);
            }
        }
    }

    [Fact]
    public async Task WithOtlpExporter_ShouldFollowTheStandardSettings_WhenOnlyTheEnvironmentConfiguresIt()
    {
        var name = "verbara.test.otlp." + Guid.NewGuid().ToString("N");
        var received = new ConcurrentQueue<Received>();
        await using var receiver = await StartReceiverAsync(context => RecordAsync(context, received));
        await using var provider = BuildProvider(
            new()
            {
                ["OTEL_EXPORTER_OTLP_ENDPOINT"] = receiver.Urls.First(),
                ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
                ["OTEL_EXPORTER_OTLP_HEADERS"] = "x-probe=from-settings",
            },
            b => b.AddActivitySource(name).AddMeter(name).WithOtlpExporter());
        var tracerProvider = provider.GetRequiredService<TracerProvider>();
        var meterProvider = provider.GetRequiredService<MeterProvider>();

        using var source = new ActivitySource(name);
        source.StartActivity("probe.span")?.Dispose();
        using var meter = new Meter(name);
        meter.CreateCounter<long>("probe.counter").Add(1);

        using (new AssertionScope())
        {
            tracerProvider.ForceFlush(10_000).Should().BeTrue();
            meterProvider.ForceFlush(10_000).Should().BeTrue();
            received.Select(r => r.Path).Should().BeEquivalentTo("/v1/traces", "/v1/metrics");
            received.Should().OnlyContain(r => r.ProbeHeader == "from-settings");
        }
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("Cookie=route=configured", false, "route=configured")]
    // A host that registers IHttpClientFactory gets its client over HTTP/protobuf, and that client keeps cookies.
    [InlineData(null, true, "route=from-response")]
    public async Task WithOtlpExporter_ShouldKeepResponseCookiesOnlyWithTheHostsHttpClientFactory_WhenTheEndpointSetsOne(
        string? headers, bool hostRegistersHttpClientFactory, string? expectedCookieAfterTheFirstExport)
    {
        var name = "verbara.test.otlp." + Guid.NewGuid().ToString("N");
        var received = new ConcurrentQueue<Received>();
        await using var receiver = await StartReceiverAsync(context =>
        {
            context.Response.Headers.SetCookie = "route=from-response; Path=/";
            return RecordAsync(context, received);
        });
        await using var provider = BuildProvider([], b => b.AddMeter(name).WithOtlpExporter(o =>
        {
            o.Endpoint = new Uri(receiver.Urls.First() + "/v1/metrics");
            o.Protocol = OtlpExportProtocol.HttpProtobuf;
            o.Headers = headers;
        }), services =>
        {
            if (hostRegistersHttpClientFactory)
                services.AddHttpClient();
        });
        var meterProvider = provider.GetRequiredService<MeterProvider>();

        using var meter = new Meter(name);
        var counter = meter.CreateCounter<long>("probe.counter");
        counter.Add(1);
        var first = meterProvider.ForceFlush(10_000);
        counter.Add(1);
        var second = meterProvider.ForceFlush(10_000);

        using (new AssertionScope())
        {
            first.Should().BeTrue();
            second.Should().BeTrue();
            received.Should().HaveCount(2);
            received.Last().Cookie.Should().Be(expectedCookieAfterTheFirstExport);
        }
    }

    [Fact]
    public async Task WithOtlpExporter_ShouldNotHoldTheCallerEndingASpan_WhenTheProcessorIsSimple()
    {
        var name = "verbara.test.otlp." + Guid.NewGuid().ToString("N");
        var received = new ConcurrentQueue<Received>();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var receiver = await StartReceiverAsync(async context =>
        {
            await answer.Task;
            await RecordAsync(context, received);
        });
        await using var provider = BuildProvider([], b => b.AddActivitySource(name).WithOtlpExporter(o =>
        {
            o.Endpoint = new Uri(receiver.Urls.First() + "/v1/traces");
            o.Protocol = OtlpExportProtocol.HttpProtobuf;
            o.ExportProcessorType = ExportProcessorType.Simple;
            o.TimeoutMilliseconds = 60_000;
        }));
        var tracerProvider = provider.GetRequiredService<TracerProvider>();
        using var source = new ActivitySource(name);

        var ending = Task.Run(
            () =>
            {
                source.StartActivity("probe.first")?.Dispose();
                source.StartActivity("probe.second")?.Dispose();
            },
            TestContext.Current.CancellationToken);
        var giveUp = Task.Delay(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken); // fence-allow: GUARD-TIMEOUT — bounds the wait only when ending a span blocks on the export
        var endedBeforeTheAnswer = await Task.WhenAny(ending, giveUp) == ending;
        var receivedBeforeTheAnswer = received.Count;
        answer.SetResult();
        await ending;
        var flushed = tracerProvider.ForceFlush(30_000);

        using (new AssertionScope())
        {
            endedBeforeTheAnswer.Should().BeTrue("a span is exported by a thread of the processor, not by the one that ended it");
            receivedBeforeTheAnswer.Should().Be(0, "ending a span does not mean it was exported");
            flushed.Should().BeTrue("ForceFlush waits for the pending exports");
            received.Should().HaveCount(2, "each span is exported on its own");
            received.First().Body.Should().Contain("probe.first");
            received.Last().Body.Should().Contain("probe.second");
        }
    }

    /// <summary>
    /// Builds the provider over <paramref name="settings"/> alone, so an <c>OTEL_*</c> variable of the machine that
    /// runs the tests cannot decide a result.
    /// </summary>
    private static ServiceProvider BuildProvider(
        Dictionary<string, string?> settings,
        Action<VerbaraOpenTelemetryBuilder> configure,
        Action<IServiceCollection>? configureHost = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        configureHost?.Invoke(services);
        services.AddVerbaraOpenTelemetry(configure);
        return services.BuildServiceProvider();
    }

    private static async Task<WebApplication> StartReceiverAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var receiver = builder.Build();
        receiver.Run(handler);
        await receiver.StartAsync(TestContext.Current.CancellationToken);
        return receiver;
    }

    private static async Task RecordAsync(HttpContext context, ConcurrentQueue<Received> received)
    {
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer);
        received.Enqueue(new Received(
            context.Request.Path,
            Header(context, "Cookie"),
            Header(context, "x-probe"),
            Encoding.UTF8.GetString(buffer.ToArray())));
        context.Response.StatusCode = StatusCodes.Status200OK;
    }

    private static string? Header(HttpContext context, string name)
        => context.Request.Headers.TryGetValue(name, out var values) ? values.ToString() : null;
}
