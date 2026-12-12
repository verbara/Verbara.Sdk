using Verbara.Sdk.TestInfrastructure.Containers;
using DotNet.Testcontainers.Networks;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.TestInfrastructure.Stacks;

/// <summary>
/// Realtime fixture: shared network, PostgreSQL + Asterisk (realtime mode).
/// Equivalent to the Asterisk half of FunctionalFixture, minus PSTN/SIPp/Toxiproxy.
/// </summary>
/// <remarks>
/// The network is <see cref="RunName"/>, <c>{prefix}realtime-{run}</c> (see <see cref="TestDockerResources"/>), and
/// the containers are <c>{RunName}-postgres</c> and <c>-asterisk</c>, all carrying the prefix label.
/// </remarks>
public sealed class RealtimeFixture : IAsyncLifetime
{
    private INetwork? _network;

    /// <summary>The run's name: the network's, and the prefix of every container's.</summary>
    public string RunName { get; } = TestDockerResources.NewRunName("realtime");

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
