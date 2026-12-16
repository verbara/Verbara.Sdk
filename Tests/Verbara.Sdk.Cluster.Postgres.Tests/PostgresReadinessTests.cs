using System.Text;
using DotNet.Testcontainers.Builders;
using FluentAssertions;
using Npgsql;
using Verbara.Sdk.Tests.Docker;
using Xunit;

namespace Verbara.Sdk.Cluster.Postgres.Tests;

/// <summary>
/// The Postgres image initializes a new data directory behind a temporary server that listens on the unix socket only.
/// A container that counts as started in that phase resets every connection from the host until the phase ends, which
/// on a busy machine takes longer than any retry. This test holds the phase open with a slow init script.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresReadinessTests
{
    [Fact]
    public async Task StartAsync_ShouldReturnOnlyOnceTheHostCanConnect_WhenTheInitializationIsSlow()
    {
        var token = TestContext.Current.CancellationToken;
        await using var container = TestDockerResources.Container(PostgresFixture.Image, TestDockerResources.NewRunName("cluster-postgres-ready"))
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_PASSWORD", "postgres")
            .WithEnvironment("POSTGRES_DB", "verbara_ready")
            .WithResourceMapping(Encoding.UTF8.GetBytes("SELECT pg_sleep(5);"), FilePath.Of("/docker-entrypoint-initdb.d/slow.sql"))
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilCommandIsCompleted(TestDockerResources.PostgresReadyCommand("postgres", "verbara_ready")))
            .Build();

        await container.StartAsync(token);

        await using var dataSource = NpgsqlDataSource.Create(
            $"Host={container.Hostname};Port={container.GetMappedPublicPort(5432)};" +
            "Database=verbara_ready;Username=postgres;Password=postgres;SSL Mode=Disable");
        var open = async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(token);
        };
        await open.Should().NotThrowAsync("a started container accepts the first connection, with no retry");
    }
}
