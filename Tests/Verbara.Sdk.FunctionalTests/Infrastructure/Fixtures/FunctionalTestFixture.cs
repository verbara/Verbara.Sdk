using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;
using Verbara.Sdk.TestInfrastructure.Containers;
using Verbara.Sdk.TestInfrastructure.Stacks;

namespace Verbara.Sdk.FunctionalTests.Infrastructure.Fixtures;

/// <summary>
/// xunit-aware wrapper around <see cref="FunctionalFixture"/> that implements
/// <see cref="Xunit.IAsyncLifetime"/> so the collection lifecycle is properly invoked.
/// </summary>
public sealed class FunctionalTestFixture : Xunit.IAsyncLifetime
{
    private readonly FunctionalFixture _inner = new();

    /// <summary>The run's name: the network's, and the prefix of every container's.</summary>
    public string RunName => _inner.RunName;

    public AsteriskContainer Asterisk => _inner.Asterisk;
    public PostgresContainer Postgres => _inner.Postgres;
    public ToxiproxyContainer Toxiproxy => _inner.Toxiproxy;

    public async ValueTask InitializeAsync()
    {
        await _inner.InitializeAsync().ConfigureAwait(false);

        // At this point _inner has started all containers AND set env vars (ASTERISK_*,
        // TOXIPROXY_*), so ToxiproxyControl.ApiUrl and AmiConnectionFactory.Port read
        // the real container ports.  Configure the Toxiproxy proxy here rather than in
        // ToxiproxyFixture.InitializeAsync() to guarantee correct ordering: collection
        // fixture init order is not always reliable, and doing it here (inside the inner
        // fixture initializer) removes any ordering dependency.
        await ToxiproxyControl.ResetAsync().ConfigureAwait(false);
        await ToxiproxyControl.CreateProxyAsync(
            ToxiproxyFixture.AmiProxyName,
            "0.0.0.0:15038",
            "asterisk:5038").ConfigureAwait(false);

        // Expose the AsteriskContainer so DockerControl.Kill/Start/Restart use the
        // Testcontainers-native lifecycle API instead of the docker CLI. This avoids
        // the docker-CLI-managed restart failing silently in CI.
        DockerControl.Container = _inner.Asterisk;
        // And its name, for the docker CLI verbs called without one (pause, unpause).
        DockerControl.DefaultContainerName = _inner.Asterisk.ContainerName.TrimStart('/');
    }

    public async ValueTask DisposeAsync()
    {
        // Clear both so a DockerControl call after this fixture refuses instead of acting on a stale container.
        DockerControl.Container = null;
        DockerControl.DefaultContainerName = null;
        await _inner.DisposeAsync().ConfigureAwait(false);
    }
}
