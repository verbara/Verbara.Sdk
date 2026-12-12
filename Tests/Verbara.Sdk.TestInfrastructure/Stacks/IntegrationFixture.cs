using Verbara.Sdk.TestInfrastructure.Containers;
using DotNet.Testcontainers.Networks;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.TestInfrastructure.Stacks;

/// <summary>
/// Integration fixture: PostgreSQL (for Realtime) + Asterisk (unified, realtime mode).
/// PostgreSQL starts first so Asterisk can connect on boot.
/// </summary>
/// <remarks>
/// The network is <see cref="RunName"/>, <c>{prefix}integration-{run}</c> (see <see cref="TestDockerResources"/>), and
/// the containers are <c>{RunName}-postgres</c> and <c>-asterisk</c>, all carrying the prefix label.
/// </remarks>
public sealed class IntegrationFixture : IAsyncLifetime
{
    private INetwork? _network;

    /// <summary>The run's name: the network's, and the prefix of every container's.</summary>
    public string RunName { get; } = TestDockerResources.NewRunName("integration");

    public PostgresContainer Postgres { get; private set; } = null!;
    public AsteriskContainer Asterisk { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        _network = await TestDockerResources.CreateNetworkAsync(RunName).ConfigureAwait(false);
        Postgres = new PostgresContainer(_network, RunName + "-postgres");

        var image = await AsteriskContainer.CreateImageAsync().ConfigureAwait(false);
        Asterisk = new AsteriskContainer(_network, image, name: RunName + "-asterisk");

        await Postgres.StartAsync().ConfigureAwait(false);
        await Asterisk.StartAsync().ConfigureAwait(false);
    }

    public async Task DisposeAsync()
    {
        // Any of these is null when InitializeAsync failed before creating it.
        if (Asterisk is not null)
            await Asterisk.DisposeAsync().ConfigureAwait(false);
        if (Postgres is not null)
            await Postgres.DisposeAsync().ConfigureAwait(false);
        if (_network is not null)
            await _network.DisposeAsync().ConfigureAwait(false);
    }
}
