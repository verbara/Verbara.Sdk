using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using FluentAssertions;
using StackExchange.Redis;
using Xunit;

namespace Verbara.Sdk.Sessions.Redis.Tests;

/// <summary>
/// One server can hold two sessions under one <c>linkedid</c>: the engine opens a second one when the call the id names
/// has ended. A save of the older session as ended can reach Redis after the newer session's live save (a script resent
/// after <c>NOSCRIPT</c>, a wrapping store that awaits before it writes, two processes watching one server). Such a save
/// keeps its own record but never takes the server's index entry from the live session (server-scoped-sessions: "The
/// Redis store SHALL NOT let an ended session's save take a live session's linkedid entry"), with and without
/// <see cref="RedisSessionStoreOptions.ActiveRecordTtl"/>. The cases the rule must not change are held here too.
/// </summary>
[Collection("Redis")]
[Trait("Category", "Integration")]
public sealed class RedisSessionStoreEndedSaveTests : IAsyncLifetime
{
    private const string Prefix = "ended:";
    private const string Server = "server-a";
    private const string LinkedId = "1700000000.7";

    private readonly RedisFixture _fixture;

    public RedisSessionStoreEndedSaveTests(RedisFixture fixture) => _fixture = fixture;

    public ValueTask InitializeAsync() => new(_fixture.FlushAsync());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private IDatabase Db => _fixture.Redis.GetDatabase();

    private static RedisKey IndexKey => Prefix + "idx:linked-by-server:" + LinkedId;

    /// <summary>A store without the option, or with it and armed as the sessions host arms it.</summary>
    private RedisSessionStore CreateStore(bool armed, TimeSpan? ttl = null, TimeSpan? retention = null)
    {
        var store = new RedisSessionStore(_fixture.Redis, new RedisSessionStoreOptions
        {
            KeyPrefix = Prefix,
            CompletedRetention = retention ?? TimeSpan.FromMinutes(10),
            ActiveRecordTtl = armed ? ttl ?? TimeSpan.FromMinutes(5) : null,
        });
        if (armed) store.ArmMaintenance();
        return store;
    }

    private static CallSession Live(string sessionId)
    {
        var session = new CallSession(sessionId, LinkedId, Server, CallDirection.Inbound);
        session.Transition(CallSessionState.Dialing);
        return session;
    }

    private static CallSession Ended(string sessionId)
    {
        var session = Live(sessionId);
        session.Transition(CallSessionState.Failed);
        return session;
    }

    private static async Task<(string? Scoped, string? Unscoped)> LookUpAsync(RedisSessionStore store)
    {
        var scoped = await store.GetByLinkedIdAsync(Server, LinkedId, CancellationToken.None);
        var unscoped = await store.GetByLinkedIdAsync(LinkedId, CancellationToken.None);
        return (scoped?.SessionId, unscoped?.SessionId);
    }

    private async Task<long> IndexPttlAsync() => (long)await Db.ExecuteAsync("PTTL", IndexKey);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAsync_ShouldKeepTheNewerLiveSessionFound_WhenAnOlderSessionOfTheServerEndsAfterIt(bool armed)
    {
        var store = CreateStore(armed);
        await store.SaveAsync(Live("session-new"), CancellationToken.None);

        await store.SaveAsync(Ended("session-old"), CancellationToken.None);

        (await LookUpAsync(store)).Should().Be(("session-new", "session-new"),
            "an ended session's save never takes the line of another session of its server that is live");
        (await Db.HashGetAsync(IndexKey, Server)).ToString().Should().Be("0|session-new");
        (await store.GetAsync("session-old", CancellationToken.None))!.State.Should().Be(CallSessionState.Failed,
            "the ended save still writes its own record");
        if (armed) (await IndexPttlAsync()).Should().BePositive("an armed index key never loses its expiry");
        else (await IndexPttlAsync()).Should().Be(-1, "an unarmed index key with a live field has no expiry");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveBatchAsync_ShouldKeepTheNewerLiveSessionFound_WhenAnOlderSessionOfTheServerEndsAfterIt(bool armed)
    {
        var store = CreateStore(armed);
        await store.SaveAsync(Live("session-new"), CancellationToken.None);

        await store.SaveBatchAsync([Ended("session-old")], CancellationToken.None);

        (await LookUpAsync(store)).Should().Be(("session-new", "session-new"));
        (await store.GetAsync("session-old", CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task SaveAsync_ShouldAnswerNothing_WhenTheLiveSessionKeepingTheLineDiedAndAnOlderOneEnds()
    {
        // The trade-off: the script cannot read another key, so a live line whose process died still keeps it. The
        // per-server lookup then answers nothing instead of the ended session; the field leaves with the key.
        var ttl = TimeSpan.FromMilliseconds(1000);
        var retention = TimeSpan.FromMilliseconds(3000);
        var store = CreateStore(armed: true, ttl, retention);
        await store.SaveAsync(Live("session-new"), CancellationToken.None);
        await Task.Delay(1600, TestContext.Current.CancellationToken); // fence-allow: SETTLE — lets Redis's own clock pass the live record's expiry, the behaviour under test
        (await store.GetAsync("session-new", CancellationToken.None)).Should().BeNull("nobody refreshed it");

        await store.SaveAsync(Ended("session-old"), CancellationToken.None);

        (await LookUpAsync(store)).Should().Be(default((string?, string?)),
            "a dead live line answers nothing, never the ended session in its place");
        (await Db.HashGetAsync(IndexKey, Server)).ToString().Should().Be("0|session-new");
        (await store.GetAsync("session-old", CancellationToken.None)).Should().NotBeNull();
        var indexPttl = await IndexPttlAsync();
        indexPttl.Should().BeInRange(1, 3000,
            "the live field still sets the key's expiry: the later of the ttl and the retention");

        await Task.Delay(TimeSpan.FromMilliseconds(indexPttl + 200), TestContext.Current.CancellationToken); // fence-allow: SETTLE — lets Redis's own clock pass the index key's expiry, the behaviour under test
        (await Db.KeyExistsAsync(IndexKey)).Should().BeFalse("the field left with the index key");
        (await LookUpAsync(store)).Should().Be(default((string?, string?)),
            "the ended session's field was never written, so it is not found by linkedid after the key leaves either");
        (await store.GetAsync("session-old", CancellationToken.None)).Should().NotBeNull(
            "within its retention the ended session is still found by its id");
    }

    [Fact]
    public async Task SaveAsync_ShouldKeepAnsweringTheLiveSession_WhenTheStoreIsUnarmedAndItsProcessDied()
    {
        // Unarmed, nothing tells a dead process's live session from a held one: its record and the index key have no
        // expiry, so the lookups keep answering it, not null and not the ended session, until it is saved, ended or
        // deleted.
        var store = CreateStore(armed: false);
        await store.SaveAsync(Live("session-new"), CancellationToken.None);
        // session-new's process dies here: nothing saves, ends or deletes it again.

        await store.SaveAsync(Ended("session-old"), CancellationToken.None);

        (await LookUpAsync(store)).Should().Be(("session-new", "session-new"),
            "an unarmed store keeps answering the dead live session");
        ((long)await Db.ExecuteAsync("PTTL", Prefix + "session:session-new")).Should().Be(-1,
            "an unarmed live record never expires");
        (await IndexPttlAsync()).Should().Be(-1, "an unarmed index key with a live field has no expiry");
        (await store.GetAsync("session-old", CancellationToken.None)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAsync_ShouldTakeTheLine_WhenTheLiveSessionItNamesEnds(bool armed)
    {
        var store = CreateStore(armed);
        await store.SaveAsync(Live("session-1"), CancellationToken.None);

        await store.SaveAsync(Ended("session-1"), CancellationToken.None);

        (await LookUpAsync(store)).Should().Be(("session-1", "session-1"));
        var field = (await Db.HashGetAsync(IndexKey, Server)).ToString();
        field.Should().EndWith("|session-1").And.NotStartWith("0|", "the field now carries the ended session's expiry");
        (await IndexPttlAsync()).Should().BePositive("no live field is left, so the key expires with the ended one");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SaveAsync_ShouldTakeAnEndedLine_WhetherTheNextSessionIsLiveOrEnded(bool armed, bool nextIsLive)
    {
        var store = CreateStore(armed);
        await store.SaveAsync(Ended("session-x"), CancellationToken.None);

        await store.SaveAsync(nextIsLive ? Live("session-y") : Ended("session-y"), CancellationToken.None);

        (await LookUpAsync(store)).Should().Be(("session-y", "session-y"));
        (await Db.HashGetAsync(IndexKey, Server)).ToString().Should().EndWith("|session-y");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAsync_ShouldTakeTheLineOfAnotherLiveSession_WhenTheNewSessionIsLive(bool armed)
    {
        var store = CreateStore(armed);
        await store.SaveAsync(Live("session-x"), CancellationToken.None);

        await store.SaveAsync(Live("session-y"), CancellationToken.None);

        (await LookUpAsync(store)).Should().Be(("session-y", "session-y"), "a live save always takes its server's line");
    }
}
