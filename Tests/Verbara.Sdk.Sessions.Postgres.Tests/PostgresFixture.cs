using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Npgsql;
using Xunit;
using Verbara.Sdk.Tests.Docker;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// Testcontainers-backed Postgres fixture. Spins up <c>postgres:18-alpine</c> in a disposable
/// container, runs the package migration, and exposes an <see cref="NpgsqlDataSource"/>
/// ready for tests. Uses <c>pg_isready</c> as the wait strategy (bundled in postgres:18-alpine)
/// to avoid the <c>UntilPortIsAvailable</c> hang seen on GitHub Actions /proc/net/tcp.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string DbUser = "postgres";
    private const string DbPassword = "postgres";
    private const string DbName = "asterisk_sessions_test";

    private IContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public NpgsqlDataSource DataSource =>
        _dataSource ?? throw new InvalidOperationException("Postgres fixture not initialized.");

    public string ConnectionString =>
        $"Host={_container!.Hostname};Port={_container.GetMappedPublicPort(5432)};" +
        $"Database={DbName};Username={DbUser};Password={DbPassword};SSL Mode=Disable";

    public async ValueTask InitializeAsync()
    {
        _container = TestDockerResources.Container("postgres:18-alpine", TestDockerResources.NewRunName("sessions-postgres"))
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_USER", DbUser)
            .WithEnvironment("POSTGRES_PASSWORD", DbPassword)
            .WithEnvironment("POSTGRES_DB", DbName)
            // -d $DbName: wait until the target database is reachable (not just the cluster).
            // pg_isready without -d can return success while POSTGRES_DB init scripts are
            // still running, which resets the first real connection on CI runners.
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilCommandIsCompleted("pg_isready", "-U", DbUser, "-d", DbName))
            .Build();

        await _container.StartAsync();
        _dataSource = NpgsqlDataSource.Create(ConnectionString);

        // Run migration shipped with the package (copied to bin/.../Migrations/).
        var migrationPath = Path.Join(AppContext.BaseDirectory, "Migrations", "001_create_sessions_table.sql");
        var migrationSql = await File.ReadAllTextAsync(migrationPath);

        // Retry the first real connection — CI runners sometimes reset the TCP stream
        // within ~100 ms of pg_isready reporting success.
        await using var conn = await OpenWithRetryAsync(_dataSource, attempts: 10, delay: TimeSpan.FromMilliseconds(500));
        await using var cmd = new NpgsqlCommand(migrationSql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<NpgsqlConnection> OpenWithRetryAsync(NpgsqlDataSource dataSource, int attempts, TimeSpan delay)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                return await dataSource.OpenConnectionAsync();
            }
            catch (NpgsqlException) when (i < attempts - 1)
            {
                await Task.Delay(delay);
            }
            catch (System.Net.Sockets.SocketException) when (i < attempts - 1)
            {
                await Task.Delay(delay);
            }
        }
        throw new InvalidOperationException("Could not open Postgres connection after retries.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null)
            await _dataSource.DisposeAsync();
        if (_container is not null)
            await _container.DisposeAsync();
    }

    /// <summary>Truncate the session table between tests for isolation.</summary>
    public async Task FlushAsync()
    {
        await using var conn = await DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("TRUNCATE asterisk_call_sessions", conn);
        await cmd.ExecuteNonQueryAsync();
    }
}

#pragma warning disable CA1711 // Identifiers should not have incorrect suffix - xunit convention
[CollectionDefinition("Postgres")]
public class PostgresCollection : ICollectionFixture<PostgresFixture>;
#pragma warning restore CA1711
