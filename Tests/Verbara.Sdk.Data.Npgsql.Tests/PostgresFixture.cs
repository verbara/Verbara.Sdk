using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;
using Xunit;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.Data.Npgsql.Tests;

public sealed class PostgresFixture : IAsyncLifetime
{
    private const string DbUser = "postgres";
    private const string DbPassword = "postgres";
    private const string DbName = "data_npgsql_test";

    private IContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public NpgsqlDataSource DataSource =>
        _dataSource ?? throw new InvalidOperationException("Postgres fixture not initialized.");

    public string ConnectionString =>
        $"Host={_container!.Hostname};Port={_container.GetMappedPublicPort(5432)};" +
        $"Database={DbName};Username={DbUser};Password={DbPassword};SSL Mode=Disable";

    public async ValueTask InitializeAsync()
    {
        _container = TestDockerResources.Container("postgres:18-alpine", TestDockerResources.NewRunName("npgsql-postgres"))
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_USER", DbUser)
            .WithEnvironment("POSTGRES_PASSWORD", DbPassword)
            .WithEnvironment("POSTGRES_DB", DbName)
            .WithWaitStrategy(Wait.ForUnixContainer()
                .UntilCommandIsCompleted(TestDockerResources.PostgresReadyCommand(DbUser, DbName)))
            .Build();
        await _container.StartAsync();
        _dataSource = NpgsqlDataSource.Create(ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        if (_container is not null) await _container.DisposeAsync();
    }
}

#pragma warning disable CA1711
[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;
#pragma warning restore CA1711
