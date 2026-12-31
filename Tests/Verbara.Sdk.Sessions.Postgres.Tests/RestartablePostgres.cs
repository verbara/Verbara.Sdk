using System.Globalization;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Verbara.Sdk.TestInfrastructure.Containers;
using Verbara.Sdk.Tests.Docker;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// A Postgres of its own that a test can restart while a store built before the restart keeps its address. The store
/// connects through a Toxiproxy that stays up: a container that stops and starts can come back on another host port, and
/// a store that lost its server that way could never recover, whatever the store does.
/// </summary>
public sealed class RestartablePostgres : IAsyncLifetime
{
    private const string DbUser = "postgres";
    private const string DbPassword = "postgres";
    private const string DbName = "sessions_restart";
    private const string Alias = "sessions-postgres";

    private static readonly HttpClient Http = new();

    private INetwork? _network;
    private IContainer? _postgres;
    private ToxiproxyContainer? _proxy;

    /// <summary>The address that does not move, for the store under test.</summary>
    public string ProxiedConnectionString => ConnectionStringTo(_proxy!.Host, _proxy.ProxyPort);

    /// <summary>The container's own published port as it is now, for the harness; read it again after a restart.</summary>
    public string DirectConnectionString => ConnectionStringTo(_postgres!.Hostname, _postgres.GetMappedPublicPort(5432));

    private static string ConnectionStringTo(string host, int port) => string.Create(CultureInfo.InvariantCulture,
        $"Host={host};Port={port};Database={DbName};Username={DbUser};Password={DbPassword};SSL Mode=Disable");

    public async ValueTask InitializeAsync()
    {
        var run = TestDockerResources.NewRunName("sessions-postgres-restart");
        _network = await TestDockerResources.CreateNetworkAsync(run);
        _postgres = TestDockerResources.Container("postgres:18-alpine", run + "-db")
            .WithNetwork(_network)
            .WithNetworkAliases(Alias)
            .WithPortBinding(5432, true)
            .WithEnvironment("POSTGRES_USER", DbUser)
            .WithEnvironment("POSTGRES_PASSWORD", DbPassword)
            .WithEnvironment("POSTGRES_DB", DbName)
            // A prepared transaction keeps its row locks through a restart. The default allows none.
            .WithCommand("-c", "max_prepared_transactions=4")
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilCommandIsCompleted(TestDockerResources.PostgresReadyCommand(DbUser, DbName)))
            .Build();
        _proxy = new ToxiproxyContainer(_network, run + "-proxy");
        await Task.WhenAll(_postgres.StartAsync(), _proxy.StartAsync());

        using var body = new StringContent(
            $"{{\"name\":\"postgres\",\"listen\":\"0.0.0.0:15038\",\"upstream\":\"{Alias}:5432\",\"enabled\":true}}", Encoding.UTF8, "application/json");
        using var created = await Http.PostAsync(
            new Uri(string.Create(CultureInfo.InvariantCulture, $"http://{_proxy.Host}:{_proxy.ApiPort}/proxies")), body);
        created.EnsureSuccessStatusCode();

        await new ServerSession(() => DirectConnectionString).ExecAsync(
            await File.ReadAllTextAsync(Path.Join(AppContext.BaseDirectory, "Migrations", "001_create_sessions_table.sql")));
    }

    /// <summary>Stops Postgres as an operator does (a fast shutdown) and starts it on the same data; returns once it accepts connections.</summary>
    public async Task RestartAsync()
    {
        await _postgres!.StopAsync();
        await _postgres.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_proxy is not null)
            await _proxy.DisposeAsync();
        if (_postgres is not null)
            await _postgres.DisposeAsync();
        if (_network is not null)
            await _network.DisposeAsync();
    }
}
