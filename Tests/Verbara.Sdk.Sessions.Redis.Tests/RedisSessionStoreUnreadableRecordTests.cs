using System.Text.Json;
using FluentAssertions;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using Xunit;

namespace Verbara.Sdk.Sessions.Redis.Tests;

/// <summary>
/// A stored record this release cannot read (a later release's shape, a damaged value) is skipped by a read of several
/// records, which returns the rest; a read of that one record, and a LinkedID lookup that would have to choose among
/// candidates, still fail. A left-alone call is stored as a connected one plus its mark.
/// </summary>
[Collection("Redis")]
[Trait("Category", "Integration")]
public sealed class RedisSessionStoreUnreadableRecordTests : IAsyncLifetime
{
    private const string Prefix = "unread:";

    /// <summary>A record whose state no release knows: the reader fails on it.</summary>
    private const string Unreadable = """{"sessionId":"%ID%","linkedId":"%L%","serverId":"%S%","state":"NoSuchState"}""";

    private readonly RedisFixture _fixture;

    public RedisSessionStoreUnreadableRecordTests(RedisFixture fixture) => _fixture = fixture;

    public ValueTask InitializeAsync() => new(_fixture.FlushAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private RedisSessionStore CreateStore() =>
        new(_fixture.Redis, new RedisSessionStoreOptions { KeyPrefix = Prefix, CompletedRetention = TimeSpan.FromMinutes(10) });

    private static CallSession Connected(string sessionId, string linkedId = "L-1", string serverId = "server-a")
    {
        var session = new CallSession(sessionId, linkedId, serverId, CallDirection.Inbound);
        session.Transition(CallSessionState.Dialing);
        session.Transition(CallSessionState.Connected);
        return session;
    }

    /// <summary>Overwrites the stored record of <paramref name="sessionId"/> with one no reader can read.</summary>
    private Task<bool> SpoilAsync(string sessionId, string linkedId = "L-1", string serverId = "server-a") =>
        _fixture.Redis.GetDatabase().StringSetAsync($"{Prefix}session:{sessionId}",
            Unreadable.Replace("%ID%", sessionId, StringComparison.Ordinal).Replace("%L%", linkedId, StringComparison.Ordinal)
                .Replace("%S%", serverId, StringComparison.Ordinal));

    [Fact]
    public async Task GetActiveAsync_ShouldReturnTheReadableRecords_WhenOneRecordCannotBeRead()
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await store.SaveAsync(Connected(id, "L-" + id), CancellationToken.None);
        await SpoilAsync("s-2", "L-s-2");

        var active = await store.GetActiveAsync(CancellationToken.None);

        active.Select(s => s.SessionId).Should().BeEquivalentTo(["s-1", "s-3"]);
    }

    [Fact]
    public async Task GetAsync_ShouldThrow_WhenTheRecordAskedForCannotBeRead()
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-1"), CancellationToken.None);
        await SpoilAsync("s-1");

        var read = async () => await store.GetAsync("s-1", CancellationToken.None);

        await read.Should().ThrowAsync<JsonException>("a read of one record still fails: the caller asked for that record");
    }

    [Fact]
    public async Task GetByLinkedIdAsync_ShouldNotAnswerWithTheReadableSession_WhenTheOtherServersRecordCannotBeRead()
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-a", "L-shared", "server-a"), CancellationToken.None);
        await store.SaveAsync(Connected("s-b", "L-shared", "server-b"), CancellationToken.None);
        await SpoilAsync("s-b", "L-shared", "server-b");

        CallSession? found = null;
        var lookup = async () => found = await store.GetByLinkedIdAsync("L-shared", CancellationToken.None);

        // Skipping the unreadable candidate would make server-a's call the unique answer for an id two servers hold.
        await lookup.Should().ThrowAsync<JsonException>("a lookup is a read of one call: an unreadable candidate fails it");
        found.Should().BeNull();
    }

    [Fact]
    public async Task SaveAsync_ShouldStoreALeftAloneCallAsConnectedWithItsMark_AndRestoreItLeftAlone()
    {
        var store = CreateStore();
        var session = Connected("s-1");
        session.Transition(CallSessionState.LeftAlone);
        session.LeftAloneAt = DateTimeOffset.UtcNow;

        await store.SaveAsync(session, CancellationToken.None);

        var raw = (string?)await _fixture.Redis.GetDatabase().StringGetAsync($"{Prefix}session:s-1");
        using (var doc = JsonDocument.Parse(raw!))
        {
            doc.RootElement.GetProperty("state").GetString().Should().Be("Connected");
            doc.RootElement.GetProperty("leftAlone").GetBoolean().Should().BeTrue();
        }
        (await store.GetActiveAsync(CancellationToken.None)).Should().ContainSingle()
            .Which.State.Should().Be(CallSessionState.LeftAlone);
        (await store.GetAsync("s-1", CancellationToken.None))!.State.Should().Be(CallSessionState.LeftAlone);
    }
}
