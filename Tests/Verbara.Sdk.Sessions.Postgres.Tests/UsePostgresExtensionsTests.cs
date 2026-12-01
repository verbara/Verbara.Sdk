using Verbara.Sdk.Enums;
using Verbara.Sdk.Hosting;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

[Collection("Postgres")]
[Trait("Category", "Integration")]
public sealed class UsePostgresExtensionsTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;

    public UsePostgresExtensionsTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public ValueTask InitializeAsync() => new(_fixture.FlushAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task UsePostgres_ReplacesDefaultSessionStore_WhenCalledOnBuilder()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder()
            .UsePostgres(_fixture.DataSource);

        // Act
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<SessionStoreBase>();

        // Assert - concrete type check
        store.Should().BeOfType<PostgresSessionStore>();

        // Round-trip through the resolved store to prove Postgres is wired
        var session = new CallSession("builder-1", "linked-builder-1", "server-1", CallDirection.Inbound);
        session.SetMetadata("origin", "builder-test");
        await store.SaveAsync(session, CancellationToken.None);

        var loaded = await store.GetAsync("builder-1", CancellationToken.None);
        loaded.Should().NotBeNull();
        loaded!.Metadata.Should().ContainKey("origin").WhoseValue.Should().Be("builder-test");
    }

    [Fact]
    public void UsePostgres_OverridesInMemoryDefault_WhenCalledAfterBuilderRegistration()
    {
        // Arrange - default builder registers InMemorySessionStore
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder();

        // Sanity check: before UsePostgres, the default store is NOT PostgresSessionStore
        using (var provider1 = services.BuildServiceProvider())
        {
            var defaultStore = provider1.GetRequiredService<SessionStoreBase>();
            defaultStore.Should().NotBeOfType<PostgresSessionStore>();
        }

        // Act - call UsePostgres after AddVerbaraSessionsBuilder
        services.AddVerbaraSessionsBuilder()
            .UsePostgres(_fixture.DataSource);

        // Assert - Replace ensures PostgresSessionStore supersedes InMemorySessionStore
        using var provider2 = services.BuildServiceProvider();
        var store = provider2.GetRequiredService<SessionStoreBase>();
        store.Should().BeOfType<PostgresSessionStore>();

        // ISessionStore must also forward to the same Postgres-backed instance
        var iface = provider2.GetRequiredService<ISessionStore>();
        iface.Should().BeSameAs(store);
    }

    [Fact]
    public async Task UsePostgres_ConnectionString_RegistersDataSource_AndResolves()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder()
            .UsePostgres(_fixture.ConnectionString);

        // Act
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<SessionStoreBase>();

        // Assert
        store.Should().BeOfType<PostgresSessionStore>();

        var session = new CallSession("connstr-1", "linked-connstr-1", "server-1", CallDirection.Inbound);
        await store.SaveAsync(session, CancellationToken.None);

        var loaded = await store.GetAsync("connstr-1", CancellationToken.None);
        loaded.Should().NotBeNull();
        loaded!.SessionId.Should().Be("connstr-1");
    }

    [Theory]
    [InlineData(29, null, "*ActiveRecordTtl*30 seconds*")]
    [InlineData(null, 0, "*CompletedRetention*greater than zero*")]
    [InlineData(null, -1, "*CompletedRetention*greater than zero*")]
    public void UsePostgres_ShouldFailToResolveTheStore_WhenAMaintenanceOptionIsOutOfRange(
        int? ttlSeconds, int? retentionSeconds, string message)
    {
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder()
            .UsePostgres(_fixture.DataSource, opts =>
            {
                opts.ActiveRecordTtl = ttlSeconds is { } t ? TimeSpan.FromSeconds(t) : null;
                opts.CompletedRetention = retentionSeconds is { } r ? TimeSpan.FromSeconds(r) : null;
            });
        using var provider = services.BuildServiceProvider();

        var resolve = () => provider.GetRequiredService<SessionStoreBase>();

        resolve.Should().Throw<OptionsValidationException>().WithMessage(message);
    }

    [Fact]
    public void UsePostgres_ShouldResolveTheStore_WhenTheMaintenanceOptionsAreInRangeOrUnset()
    {
        foreach (var (ttl, retention) in new (TimeSpan?, TimeSpan?)[]
                 {
                     (null, null), (TimeSpan.FromSeconds(30), null), (null, TimeSpan.FromTicks(1)),
                 })
        {
            var services = new ServiceCollection();
            services.AddVerbaraSessionsBuilder()
                .UsePostgres(_fixture.ConnectionString, opts =>
                {
                    opts.ActiveRecordTtl = ttl;
                    opts.CompletedRetention = retention;
                });
            using var provider = services.BuildServiceProvider();

            provider.GetRequiredService<SessionStoreBase>().Should().BeOfType<PostgresSessionStore>();
        }
    }
}
