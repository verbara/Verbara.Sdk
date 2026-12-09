using Verbara.Sdk.Hosting;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// What the store does before it reaches the database: argument checks, a cancelled token, an empty batch and the
/// beat's fresh horizon. The data source points at a closed port, so any call that reaches it fails with a
/// connection error instead of the answer these tests expect.
/// </summary>
public sealed class PostgresSessionStoreArgumentTests : IDisposable
{
    private readonly NpgsqlDataSource _unreachable =
        NpgsqlDataSource.Create("Host=127.0.0.1;Port=9;Database=unused;Timeout=2");

    public void Dispose() => _unreachable.Dispose();

    private PostgresSessionStore CreateStore(bool arm)
    {
        var store = new PostgresSessionStore(_unreachable, new PostgresSessionStoreOptions
        {
            TableName = "asterisk_call_sessions",
            SchemaName = "public",
            ActiveRecordTtl = TimeSpan.FromSeconds(30),
        });
        if (arm) store.ArmMaintenance();
        return store;
    }

    [Fact]
    public void Constructor_ShouldThrowArgumentNull_WhenTheDataSourceIsNull()
    {
        var create = () => new PostgresSessionStore(null!, new PostgresSessionStoreOptions());

        create.Should().Throw<ArgumentNullException>().WithParameterName("dataSource");
    }

    [Fact]
    public void Constructor_ShouldThrowArgumentNull_WhenTheOptionsAreNull()
    {
        var create = () => new PostgresSessionStore(_unreachable, (PostgresSessionStoreOptions)null!);

        create.Should().Throw<ArgumentNullException>().WithParameterName("options");
    }

    [Fact]
    public async Task SaveAsync_ShouldThrowArgumentNull_WhenTheSessionIsNull()
    {
        var save = async () => await CreateStore(arm: true).SaveAsync(null!, CancellationToken.None);

        await save.Should().ThrowAsync<ArgumentNullException>().WithParameterName("session");
    }

    [Fact]
    public async Task GetAsync_ShouldThrowArgumentNull_WhenTheSessionIdIsNull()
    {
        var get = async () => await CreateStore(arm: false).GetAsync(null!, CancellationToken.None);

        await get.Should().ThrowAsync<ArgumentNullException>().WithParameterName("sessionId");
    }

    [Fact]
    public async Task GetByLinkedIdAsync_ShouldThrowArgumentNull_WhenTheLinkedIdIsNull()
    {
        var get = async () => await CreateStore(arm: false).GetByLinkedIdAsync(null!, CancellationToken.None);

        await get.Should().ThrowAsync<ArgumentNullException>().WithParameterName("linkedId");
    }

    [Theory]
    [InlineData(null, "linked-1", "serverId")]
    [InlineData("server-1", null, "linkedId")]
    public async Task GetByLinkedIdAsync_ShouldThrowArgumentNull_WhenTheServerOrTheLinkedIdIsNull(
        string? serverId, string? linkedId, string parameter)
    {
        var get = async () =>
            await CreateStore(arm: false).GetByLinkedIdAsync(serverId!, linkedId!, CancellationToken.None);

        await get.Should().ThrowAsync<ArgumentNullException>().WithParameterName(parameter);
    }

    [Fact]
    public async Task DeleteAsync_ShouldThrowArgumentNull_WhenTheSessionIdIsNull()
    {
        var delete = async () => await CreateStore(arm: false).DeleteAsync(null!, CancellationToken.None);

        await delete.Should().ThrowAsync<ArgumentNullException>().WithParameterName("sessionId");
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldThrowArgumentNull_WhenTheListIsNull()
    {
        var save = async () => await CreateStore(arm: true).SaveBatchAsync(null!, CancellationToken.None);

        await save.Should().ThrowAsync<ArgumentNullException>().WithParameterName("sessions");
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldThrowOperationCanceled_WhenTheListIsEmptyAndTheTokenIsCancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var save = async () => await CreateStore(arm: true).SaveBatchAsync([], cts.Token);

        await save.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveBatchAsync_ShouldNotReachTheDatabase_WhenTheListIsEmpty(bool arm)
    {
        var save = async () => await CreateStore(arm).SaveBatchAsync([], CancellationToken.None);

        await save.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnReleasedByManager_ShouldThrowArgumentNull_WhenTheSessionIsNull(bool arm)
    {
        var release = () => CreateStore(arm).OnReleasedByManager(null!);

        release.Should().Throw<ArgumentNullException>().WithParameterName("session");
    }

    [Fact]
    public async Task MaintainAsync_ShouldThrowArgumentNull_WhenTheHeldListIsNull()
    {
        var maintain = async () =>
            await CreateStore(arm: false).MaintainAsync((IReadOnlyList<CallSession>)null!, CancellationToken.None);

        await maintain.Should().ThrowAsync<ArgumentNullException>().WithParameterName("heldActive");
    }

    [Fact]
    public async Task MaintainAsync_ShouldThrowArgumentNull_WhenTheReaderIsNull()
    {
        var maintain = async () =>
            await CreateStore(arm: false).MaintainAsync((Func<IReadOnlyList<CallSession>>)null!, CancellationToken.None);

        await maintain.Should().ThrowAsync<ArgumentNullException>().WithParameterName("readHeld");
    }

    [Fact]
    public async Task MaintainAsync_ShouldThrowArgumentNullBeforeItBeats_WhenTheReaderReturnsNull()
    {
        var maintain = async () =>
            await CreateStore(arm: true).MaintainAsync(() => null!, CancellationToken.None);

        await maintain.Should().ThrowAsync<ArgumentNullException>().WithParameterName("readHeld");
    }

    [Fact]
    public void FreshHorizon_ShouldBeTheExpiryLessOneMaintenanceInterval()
    {
        PostgresSessionStore.FreshHorizon(TimeSpan.FromSeconds(30)).Should().Be(TimeSpan.FromSeconds(20));
        PostgresSessionStore.FreshHorizon(TimeSpan.FromMinutes(3)).Should().Be(TimeSpan.FromMinutes(2));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void UsePostgres_ShouldFailToResolveTheStore_WhenNoDataSourceAndNoConnectionStringIsGiven(string? connectionString)
    {
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder().UsePostgres(opts => opts.ConnectionString = connectionString);
        using var provider = services.BuildServiceProvider();

        var resolve = () => provider.GetRequiredService<SessionStoreBase>();

        resolve.Should().Throw<InvalidOperationException>().WithMessage("*ConnectionString*");
    }

    private const string UnreachableConnection = "Host=127.0.0.1;Port=9;Database=unused;Timeout=2";

    /// <summary>Registers the store through one of the three <c>UsePostgres</c> overloads, applying <paramref name="configure"/>.</summary>
    private ServiceProvider Register(string overload, Action<PostgresSessionStoreOptions> configure)
    {
        var services = new ServiceCollection();
        var builder = services.AddVerbaraSessionsBuilder();
        _ = overload switch
        {
            "options" => builder.UsePostgres(o =>
            {
                o.ConnectionString = UnreachableConnection;
                configure(o);
            }),
            "connection-string" => builder.UsePostgres(UnreachableConnection, configure),
            _ => builder.UsePostgres(_unreachable, configure),
        };
        return services.BuildServiceProvider();
    }

    public static TheoryData<string, string, int?, int?> RejectedOptions()
    {
        var data = new TheoryData<string, string, int?, int?>();
        foreach (var overload in new[] { "options", "connection-string", "data-source" })
        {
            data.Add(overload, "bad;table", null, null);
            data.Add(overload, "bad;schema", null, null);
            data.Add(overload, "", 29, null);
            data.Add(overload, "", null, 0);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RejectedOptions))]
    public void UsePostgres_ShouldFailToResolveTheStore_WhenAnOptionIsInvalid(
        string overload, string identifier, int? ttlSeconds, int? retentionSeconds)
    {
        using var provider = Register(overload, o =>
        {
            if (identifier == "bad;table") o.TableName = identifier;
            if (identifier == "bad;schema") o.SchemaName = identifier;
            o.ActiveRecordTtl = ttlSeconds is { } t ? TimeSpan.FromSeconds(t) : null;
            o.CompletedRetention = retentionSeconds is { } r ? TimeSpan.FromSeconds(r) : null;
        });

        var resolve = () => provider.GetRequiredService<SessionStoreBase>();

        resolve.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("options")]
    [InlineData("connection-string")]
    [InlineData("data-source")]
    public void UsePostgres_ShouldResolveTheStore_WhenTheExpiryIsTheShortestAccepted(string overload)
    {
        using var provider = Register(overload, o =>
        {
            o.TableName = "custom_sessions";
            o.ActiveRecordTtl = TimeSpan.FromSeconds(30);
        });

        provider.GetRequiredService<SessionStoreBase>().Should().BeOfType<PostgresSessionStore>();
        provider.GetRequiredService<IOptions<PostgresSessionStoreOptions>>().Value.TableName
            .Should().Be("custom_sessions", "every overload applies the caller's configuration");
    }

    [Fact]
    public void UsePostgres_ShouldThrowArgumentNull_WhenTheBuilderIsNull()
    {
        ISessionsBuilder builder = null!;

        ((Action)(() => builder.UsePostgres())).Should().Throw<ArgumentNullException>().WithParameterName("builder");
        ((Action)(() => builder.UsePostgres(UnreachableConnection))).Should().Throw<ArgumentNullException>()
            .WithParameterName("builder");
        ((Action)(() => builder.UsePostgres(_unreachable))).Should().Throw<ArgumentNullException>()
            .WithParameterName("builder");
    }

    [Fact]
    public void UsePostgres_ShouldThrowArgumentNull_WhenTheDataSourceIsNull()
    {
        var builder = new ServiceCollection().AddVerbaraSessionsBuilder();

        var register = () => builder.UsePostgres((NpgsqlDataSource)null!);

        register.Should().Throw<ArgumentNullException>().WithParameterName("dataSource");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void UsePostgres_ShouldThrowArgument_WhenTheConnectionStringIsBlank(string connectionString)
    {
        var builder = new ServiceCollection().AddVerbaraSessionsBuilder();

        var register = () => builder.UsePostgres(connectionString);

        register.Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString));
    }
}
