using System.Globalization;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Verbara.Sdk.TestInfrastructure.Containers;
using Verbara.Sdk.Tests.Docker;
using Xunit;

namespace Verbara.Sdk.Push.Nats.IntegrationTests;

/// <summary>One client connection as the broker lists it.</summary>
public sealed record BrokerConnection(string Name, IReadOnlyList<string> Subscriptions);

/// <summary>
/// A NATS broker that a test can stop and start while the clients keep their addresses. The bridge and the test's own
/// observer each reach it through a proxy of their own, so the observer can be back before the bridge is: Core NATS
/// replays nothing, and an event delivered with nobody listening would read as one the bridge lost.
/// </summary>
/// <remarks>
/// The broker runs in the network namespace of the proxy's container. Its address then survives the stop, and a stopped
/// broker refuses a connection at once; at an address of its own, the proxy keeps dialling a broker that is gone and does
/// not answer a request to close until that ends.
/// </remarks>
public sealed class RestartableNats : IAsyncLifetime
{
    private const string BridgeProxy = "bridge";
    private const string ObserverProxy = "observer";
    private const int BridgePort = 14222;
    private const int ObserverPort = 14223;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private ToxiproxyContainer? _proxy;
    private IContainer? _broker;

    public string BridgeUrl => At("nats", BridgePort);

    public string ObserverUrl => At("nats", ObserverPort);

    private string At(string scheme, int port) =>
        string.Create(CultureInfo.InvariantCulture, $"{scheme}://{_proxy!.NetworkAddress}:{port}");

    public async ValueTask InitializeAsync()
    {
        var run = TestDockerResources.NewRunName("nats-restart");
        _proxy = new ToxiproxyContainer(name: run + "-proxy");
        await _proxy.StartAsync();
        _broker = TestDockerResources.Container("nats:2.10-alpine", run + "-broker")
            .WithCreateParameterModifier(p => p.HostConfig!.NetworkMode = "container:" + run + "-proxy")
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilInternalTcpPortIsAvailable(4222)
                    .UntilInternalTcpPortIsAvailable(8222))
            .Build();
        await _broker.StartAsync();
        await PostAsync("proxies", $$"""{"name":"{{BridgeProxy}}","listen":"0.0.0.0:{{BridgePort}}","upstream":"127.0.0.1:4222","enabled":true}""");
        await PostAsync("proxies", $$"""{"name":"{{ObserverProxy}}","listen":"0.0.0.0:{{ObserverPort}}","upstream":"127.0.0.1:4222","enabled":true}""");
    }

    /// <summary>
    /// Stops the broker as an operator does, both ways to it still open, so its clients see its own shutdown; then closes
    /// both, so none returns before the test lets it.
    /// </summary>
    public async Task StopAsync()
    {
        await _broker!.StopAsync();
        await SetProxyAsync(ObserverProxy, enabled: false);
        await SetProxyAsync(BridgeProxy, enabled: false);
    }

    /// <summary>Starts the broker again; returns once it accepts connections. Its clients stay out until their proxy opens.</summary>
    public Task StartAsync() => _broker!.StartAsync();

    public Task LetObserverInAsync() => SetProxyAsync(ObserverProxy, enabled: true);

    public Task LetBridgeInAsync() => SetProxyAsync(BridgeProxy, enabled: true);

    /// <summary>The client connections the broker holds now.</summary>
    public async Task<IReadOnlyList<BrokerConnection>> ConnectionsAsync()
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(new Uri(At("http", 8222) + "/connz?subs=1")));
        return [.. doc.RootElement.GetProperty("connections").EnumerateArray().Select(static c => new BrokerConnection(
            c.TryGetProperty("name", out var name) ? name.GetString()! : "",
            c.TryGetProperty("subscriptions_list", out var subjects) ? [.. subjects.EnumerateArray().Select(static s => s.GetString()!)] : []))];
    }

    /// <summary>The messages the broker has taken from its clients since it started; a restart sets it back to zero.</summary>
    public async Task<long> MessagesInAsync()
    {
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(new Uri(At("http", 8222) + "/varz")));
        return doc.RootElement.GetProperty("in_msgs").GetInt64();
    }

    public async ValueTask DisposeAsync()
    {
        if (_broker is not null)
            await _broker.DisposeAsync();
        if (_proxy is not null)
            await _proxy.DisposeAsync();
    }

    private Task SetProxyAsync(string name, bool enabled) =>
        PostAsync("proxies/" + name, enabled ? """{"enabled":true}""" : """{"enabled":false}""");

    private async Task PostAsync(string route, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync(new Uri($"{At("http", 8474)}/{route}"), content);
        response.EnsureSuccessStatusCode();
    }
}
