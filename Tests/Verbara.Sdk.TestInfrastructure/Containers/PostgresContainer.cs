using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.TestInfrastructure.Containers;

/// <summary>Wraps a PostgreSQL 17 container for Asterisk realtime configuration.</summary>
public sealed class PostgresContainer : IAsyncDisposable
{
    private const string DbUser = "asterisk";
    private const string DbPassword = "asterisk";
    private const string DbName = "asterisk";

    private readonly IContainer _container;

    public string Host => _container.Hostname;
    public int Port => _container.GetMappedPublicPort(5432);
    public string ContainerName => _container.Name;

    public string ConnectionString =>
        $"Host={Host};Port={Port};Database={DbName};Username={DbUser};Password={DbPassword}";

    /// <summary>A Postgres container, not yet started, with 5432 published on a random host port.</summary>
    /// <param name="network">The network the container joins under the alias <c>postgres</c>, when not the default bridge.</param>
    /// <param name="name">
    /// The container's name, which must start with the run's prefix (<see cref="TestDockerResources.Prefix"/>); a new
    /// run name of purpose <c>postgres</c> when omitted.
    /// </param>
    public PostgresContainer(INetwork? network = null, string? name = null)
    {
        var builder = TestDockerResources.Container("postgres:18-alpine", name ?? TestDockerResources.NewRunName("postgres"))
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_USER", DbUser)
            .WithEnvironment("POSTGRES_PASSWORD", DbPassword)
            .WithEnvironment("POSTGRES_DB", DbName)
            .WithBindMount(DockerPaths.FunctionalSqlDir, "/docker-entrypoint-initdb.d", AccessMode.ReadOnly)
            // UntilPortIsAvailable(5432) polls /proc/net/tcp which is never populated in
            // GitHub Actions CI, causing a 30-minute hang. pg_isready is bundled in
            // postgres:18-alpine and performs a real connection readiness check without
            // relying on /proc/net/tcp visibility.
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilCommandIsCompleted(TestDockerResources.PostgresReadyCommand(DbUser, DbName)));

        if (network is not null)
            builder = builder.WithNetwork(network).WithNetworkAliases("postgres");

        _container = builder.Build();
    }

    public Task StartAsync(CancellationToken ct = default) => _container.StartAsync(ct);

    public Task<ExecResult> ExecAsync(IList<string> command, CancellationToken ct = default)
        => _container.ExecAsync(command, ct);

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
