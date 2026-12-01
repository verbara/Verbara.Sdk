using Verbara.Sdk.Enums;
using Verbara.Sdk.Hosting;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Extensions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Verbara.Sdk.Sessions.Redis.Tests;

[Collection("Redis")]
[Trait("Category", "Integration")]
public sealed class UseRedisExtensionsTests : IAsyncLifetime
{
    private readonly RedisFixture _fixture;

    public UseRedisExtensionsTests(RedisFixture fixture)
    {
        _fixture = fixture;
    }

    public ValueTask InitializeAsync() => new(_fixture.FlushAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task UseRedis_ReplacesDefaultSessionStore_WhenCalledOnBuilder()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder()
            .UseRedis(_fixture.Redis, opts => opts.KeyPrefix = "builder-test:");

        // Act
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<SessionStoreBase>();

        // Assert - concrete type check
        store.Should().BeOfType<RedisSessionStore>();

        // Round-trip through the resolved store to prove Redis is wired
        var session = new CallSession("builder-1", "linked-builder-1", "server-1", CallDirection.Inbound);
        session.SetMetadata("origin", "builder-test");
        await store.SaveAsync(session, CancellationToken.None);

        var loaded = await store.GetAsync("builder-1", CancellationToken.None);
        loaded.Should().NotBeNull();
        loaded!.Metadata.Should().ContainKey("origin").WhoseValue.Should().Be("builder-test");
    }

    [Fact]
    public void UseRedis_OverridesInMemoryDefault_WhenCalledAfterBuilderRegistration()
    {
        // Arrange - default builder registers InMemorySessionStore
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder();

        // Sanity check: before UseRedis, the default store is NOT RedisSessionStore
        using (var provider1 = services.BuildServiceProvider())
        {
            var defaultStore = provider1.GetRequiredService<SessionStoreBase>();
            defaultStore.Should().NotBeOfType<RedisSessionStore>();
        }

        // Act - call UseRedis after AddVerbaraSessionsBuilder
        services.AddVerbaraSessionsBuilder()
            .UseRedis(_fixture.Redis);

        // Assert - Replace ensures RedisSessionStore supersedes InMemorySessionStore
        using var provider2 = services.BuildServiceProvider();
        var store = provider2.GetRequiredService<SessionStoreBase>();
        store.Should().BeOfType<RedisSessionStore>();

        // ISessionStore must also forward to the same Redis-backed instance
        var iface = provider2.GetRequiredService<ISessionStore>();
        iface.Should().BeSameAs(store);
    }

    [Fact]
    public async Task UseRedis_WithConnectionString_RegistersMultiplexerAndStore()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder()
            .UseRedis(_fixture.ConnectionString, opts => opts.KeyPrefix = "connstr-test:");

        // Act
        using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<SessionStoreBase>();

        // Assert
        store.Should().BeOfType<RedisSessionStore>();

        var session = new CallSession("connstr-1", "linked-connstr-1", "server-1", CallDirection.Inbound);
        await store.SaveAsync(session, CancellationToken.None);

        var loaded = await store.GetAsync("connstr-1", CancellationToken.None);
        loaded.Should().NotBeNull();
        loaded!.SessionId.Should().Be("connstr-1");
    }

    [Theory]
    [InlineData(29)]
    [InlineData(0)]
    public void UseRedis_ShouldFailToResolveTheStore_WhenActiveRecordTtlIsUnderThirtySeconds(int seconds)
    {
        var services = new ServiceCollection();
        services.AddVerbaraSessionsBuilder()
            .UseRedis(_fixture.Redis, opts => opts.ActiveRecordTtl = TimeSpan.FromSeconds(seconds));
        using var provider = services.BuildServiceProvider();

        var resolve = () => provider.GetRequiredService<SessionStoreBase>();

        resolve.Should().Throw<OptionsValidationException>().WithMessage("*ActiveRecordTtl*30 seconds*");
    }

    [Fact]
    public void UseRedis_ShouldResolveTheStore_WhenActiveRecordTtlIsThirtySecondsOrUnset()
    {
        foreach (var ttl in new TimeSpan?[] { null, TimeSpan.FromSeconds(30) })
        {
            var services = new ServiceCollection();
            services.AddVerbaraSessionsBuilder()
                .UseRedis(_fixture.ConnectionString, opts => opts.ActiveRecordTtl = ttl);
            using var provider = services.BuildServiceProvider();

            provider.GetRequiredService<SessionStoreBase>().Should().BeOfType<RedisSessionStore>();
        }
    }
}
