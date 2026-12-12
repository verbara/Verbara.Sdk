using Verbara.Sdk.TestInfrastructure.Containers;
using DotNet.Testcontainers.Networks;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.TestInfrastructure.Stacks;

/// <summary>
/// Full functional fixture: Postgres (realtime DB) + Asterisk (realtime) + Toxiproxy.
/// Postgres starts first, then Asterisk + Toxiproxy in parallel. The PSTN emulator and SIPp run in the two-server
/// fixture (<see cref="MultiServerFixture"/>), where a test uses them.
/// </summary>
/// <remarks>
/// The network is <see cref="RunName"/>, <c>{prefix}functional-{run}</c> (see <see cref="TestDockerResources"/>), and
/// the containers are <c>{RunName}-postgres</c>, <c>-asterisk</c> and <c>-toxiproxy</c>, all carrying the prefix label.
/// </remarks>
public sealed class FunctionalFixture : IAsyncLifetime
{
    private INetwork? _network;

    /// <summary>The run's name: the network's, and the prefix of every container's.</summary>
    public string RunName { get; } = TestDockerResources.NewRunName("functional");

    public PostgresContainer Postgres { get; private set; } = null!;
    public AsteriskContainer Asterisk { get; private set; } = null!;
    public ToxiproxyContainer Toxiproxy { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _network = await TestDockerResources.CreateNetworkAsync(RunName).ConfigureAwait(false);
        Postgres = new PostgresContainer(_network, RunName + "-postgres");
        Toxiproxy = new ToxiproxyContainer(_network, RunName + "-toxiproxy");

        var image = await AsteriskContainer.CreateImageAsync().ConfigureAwait(false);
        Asterisk = new AsteriskContainer(_network, image, name: RunName + "-asterisk");

        // Postgres must be ready before Asterisk realtime can connect
        await Postgres.StartAsync().ConfigureAwait(false);

        // Asterisk and Toxiproxy start in parallel
        await Task.WhenAll(
            Asterisk.StartAsync(),
            Toxiproxy.StartAsync()).ConfigureAwait(false);

        // Expose container ports via env vars so AmiConnectionFactory / AriClientFactory /
        // ToxiproxyControl resolve to the actual container host:port at runtime.
        Environment.SetEnvironmentVariable("ASTERISK_HOST", Asterisk.Host);
        Environment.SetEnvironmentVariable("ASTERISK_AMI_PORT", Asterisk.AmiPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable("ASTERISK_ARI_PORT", Asterisk.AriPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable("TOXIPROXY_API_URL", $"http://{Toxiproxy.Host}:{Toxiproxy.ApiPort}");
        Environment.SetEnvironmentVariable("TOXIPROXY_HOST", Toxiproxy.Host);
        Environment.SetEnvironmentVariable("TOXIPROXY_PROXY_PORT", Toxiproxy.ProxyPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public async Task DisposeAsync()
    {
        // Clear env vars so they don't leak into other test collections.
        Environment.SetEnvironmentVariable("ASTERISK_HOST", null);
        Environment.SetEnvironmentVariable("ASTERISK_AMI_PORT", null);
        Environment.SetEnvironmentVariable("ASTERISK_ARI_PORT", null);
        Environment.SetEnvironmentVariable("TOXIPROXY_API_URL", null);
        Environment.SetEnvironmentVariable("TOXIPROXY_HOST", null);
        Environment.SetEnvironmentVariable("TOXIPROXY_PROXY_PORT", null);

        // Any of these is null when InitializeAsync failed before creating it.
        await Task.WhenAll(
            Toxiproxy?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            Asterisk?.DisposeAsync().AsTask() ?? Task.CompletedTask).ConfigureAwait(false);
        if (Postgres is not null)
            await Postgres.DisposeAsync().ConfigureAwait(false);
        if (_network is not null)
            await _network.DisposeAsync().ConfigureAwait(false);
    }
}
