using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using Xunit;

namespace Verbara.Sdk.Sessions.Redis.Tests;

/// <summary>
/// A stored record this release cannot read (a later release's shape, a record with no key) is skipped by a read of
/// several records, which returns the rest; a read of that one record, and a LinkedID lookup that would have to choose
/// among candidates, still fail. A left-alone call is stored as a connected one plus its mark.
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

    /// <summary>A record that parses but cannot be rebuilt into a call: it names no server.</summary>
    private const string NoServer =
        """{"sessionId":"%ID%","linkedId":"%L%","serverId":null,"state":"Connected"}""";

    /// <summary>A record with every key whose only participant is null: rebuilt, the call fails when its caller is read.</summary>
    private const string NullParticipant =
        """{"sessionId":"%ID%","linkedId":"%L%","serverId":"%S%","state":"Connected","participants":[null]}""";

    private const string NullEvent =
        """{"sessionId":"%ID%","linkedId":"%L%","serverId":"%S%","state":"Connected","events":[null]}""";

    /// <summary>A record whose hold time makes the call's talk time longer than a duration can be.</summary>
    private const string HoldTimeTooShort =
        """{"sessionId":"%ID%","linkedId":"%L%","serverId":"%S%","state":"Connected","connectedAt":"2026-12-01T10:00:00+00:00","accumulatedHoldTime":"-10675199.02:48:05.4775808"}""";

    /// <summary>A record whose state is a number this release has no state for.</summary>
    private const string UndefinedState =
        """{"sessionId":"%ID%","linkedId":"%L%","serverId":"%S%","state":99}""";

    private readonly UnreadableKeyLogger _log = new();

    private RedisSessionStore CreateStore(TimeSpan? ttl = null)
    {
        var store = new RedisSessionStore(_fixture.Redis, new RedisSessionStoreOptions
        {
            KeyPrefix = Prefix,
            CompletedRetention = TimeSpan.FromMinutes(10),
            ActiveRecordTtl = ttl,
        });
        if (ttl is not null) store.ArmMaintenance();
        store.MaintenanceLogger = _log;
        return store;
    }

    private static CallSession Connected(string sessionId, string linkedId = "L-1", string serverId = "server-a")
    {
        var session = new CallSession(sessionId, linkedId, serverId, CallDirection.Inbound);
        session.Transition(CallSessionState.Dialing);
        session.Transition(CallSessionState.Connected);
        return session;
    }

    /// <summary>Overwrites the stored record of <paramref name="sessionId"/> with one no reader can read.</summary>
    private Task<bool> SpoilAsync(string sessionId, string linkedId = "L-1", string serverId = "server-a",
        string record = Unreadable) =>
        _fixture.Redis.GetDatabase().StringSetAsync($"{Prefix}session:{sessionId}",
            record.Replace("%ID%", sessionId, StringComparison.Ordinal)
                .Replace("%L%", linkedId, StringComparison.Ordinal)
                .Replace("%S%", serverId, StringComparison.Ordinal));

    /// <summary>Leaves the session's key holding an empty string, or a list instead of a string.</summary>
    private async Task SpoilWithNoRecordAsync(string sessionId, bool anotherType)
    {
        var db = _fixture.Redis.GetDatabase();
        await db.StringSetAsync($"{Prefix}session:{sessionId}", "");
        if (!anotherType) return;
        await db.KeyDeleteAsync($"{Prefix}session:{sessionId}");
        await db.ListRightPushAsync($"{Prefix}session:{sessionId}", "x");
    }

    [Fact]
    public async Task GetActiveAsync_ShouldReturnTheReadableRecords_WhenOneRecordCannotBeRead()
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await store.SaveAsync(Connected(id, "L-" + id), CancellationToken.None);
        await SpoilAsync("s-2", "L-s-2");

        var active = await store.GetActiveAsync(CancellationToken.None);

        active.Select(s => s.SessionId).Should().BeEquivalentTo(["s-1", "s-3"]);
        _log.Keys.Should().Equal(["s-2"], "the unreadable record's key is logged");
    }

    [Fact]
    public async Task GetActiveAsync_ShouldReturnTheReadableRecords_WhenOneRecordNamesNoServer()
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await store.SaveAsync(Connected(id, "L-" + id), CancellationToken.None);
        await SpoilAsync("s-2", "L-s-2", record: NoServer);

        var active = await store.GetActiveAsync(CancellationToken.None);

        active.Select(s => s.SessionId).Should().BeEquivalentTo(["s-1", "s-3"]);
        _log.Keys.Should().Equal(["s-2"], "a record that parses but names no server is unreadable too, and logged");
    }

    [Theory]
    [InlineData(NullParticipant)]
    [InlineData(NullEvent)]
    [InlineData(HoldTimeTooShort)]
    [InlineData(UndefinedState)]
    public async Task GetActiveAsync_ShouldReturnTheReadableRecords_WhenAPartOfOneRecordCannotBeUsed(string record)
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await store.SaveAsync(Connected(id, "L-" + id), CancellationToken.None);
        await SpoilAsync("s-2", "L-s-2", record: record);

        var active = await store.GetActiveAsync(CancellationToken.None);

        active.Select(s => s.SessionId).Should().BeEquivalentTo(["s-1", "s-3"]);
        _log.Keys.Should().Equal(["s-2"], "a record with a part no call can be rebuilt from is unreadable too, and logged");
    }

    [Theory]
    [InlineData(NullParticipant)]
    [InlineData(NullEvent)]
    [InlineData(HoldTimeTooShort)]
    [InlineData(UndefinedState)]
    public async Task MaintainAsync_ShouldGiveTheReadableRecordsADeadline_WhenAPartOfOneRecordCannotBeUsed(string record)
    {
        var old = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await old.SaveAsync(Connected(id, "L-" + id), CancellationToken.None);
        await SpoilAsync("s-2", "L-s-2", record: record);

        await CreateStore(TimeSpan.FromMinutes(5)).MaintainAsync([], CancellationToken.None);

        var db = _fixture.Redis.GetDatabase();
        (await db.KeyTimeToLiveAsync($"{Prefix}session:s-1")).Should().NotBeNull();
        (await db.KeyTimeToLiveAsync($"{Prefix}session:s-3")).Should().NotBeNull();
        _log.Keys.Should().Equal(["s-2"], "the record that cannot be used is skipped and its key logged");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetActiveAsync_ShouldReturnAndLogTheRest_WhenOneKeyHoldsNoRecord(bool anotherType)
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await store.SaveAsync(Connected(id, "L-" + id), CancellationToken.None);
        await SpoilWithNoRecordAsync("s-2", anotherType);

        var active = await store.GetActiveAsync(CancellationToken.None);

        active.Select(s => s.SessionId).Should().BeEquivalentTo(["s-1", "s-3"]);
        _log.Keys.Should().Equal(["s-2"], "a key that exists and holds no record is not dropped silently");
    }

    [Fact]
    public async Task GetActiveAsync_ShouldThrow_WhenTheServerRefusesAReadForAnotherReasonThanItsType()
    {
        var old = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await old.SaveAsync(Connected(id, "L-" + id), CancellationToken.None);
        await SpoilWithNoRecordAsync("s-1", anotherType: true);
        var db = _fixture.Redis.GetDatabase();
        // A user that may read the active set and every call but s-2: one read is of the wrong type, one is refused.
        await db.ExecuteAsync("ACL", "SETUSER", "partial", "reset", "on", ">pw", "+@all",
            $"~{Prefix}sessions:*", $"~{Prefix}session:s-1", $"~{Prefix}session:s-3");
        try
        {
            await using var redis = await ConnectionMultiplexer.ConnectAsync(
                _fixture.ConnectionString + ",user=partial,password=pw");
            var store = new RedisSessionStore(redis, new RedisSessionStoreOptions { KeyPrefix = Prefix });

            var read = async () => await store.GetActiveAsync(CancellationToken.None);

            await read.Should().ThrowAsync<RedisException>("a read the server refused is not an unreadable record");
        }
        finally
        {
            await db.ExecuteAsync("ACL", "DELUSER", "partial");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MaintainAsync_ShouldGiveTheReadableRecordsADeadline_WhenOneKeyHoldsNoRecord(bool anotherType)
    {
        var old = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await old.SaveAsync(Connected(id, "L-" + id), CancellationToken.None);
        await SpoilWithNoRecordAsync("s-2", anotherType);

        await CreateStore(TimeSpan.FromMinutes(5)).MaintainAsync([], CancellationToken.None);

        var db = _fixture.Redis.GetDatabase();
        (await db.KeyTimeToLiveAsync($"{Prefix}session:s-1")).Should().NotBeNull();
        (await db.KeyTimeToLiveAsync($"{Prefix}session:s-3")).Should().NotBeNull();
        _log.Keys.Should().Equal(["s-2"], "the key that holds no record is skipped and logged");
    }

    [Fact]
    public async Task MaintainAsync_ShouldGiveTheDeadlineToTheKeyItRead_WhenItsRecordNamesAnotherSession()
    {
        var old = CreateStore();
        await old.SaveAsync(Connected("s-1"), CancellationToken.None);
        await _fixture.Redis.GetDatabase().StringSetAsync($"{Prefix}session:s-1",
            NullEvent.Replace("[null]", "[]", StringComparison.Ordinal).Replace("%ID%", "s-other", StringComparison.Ordinal));

        await CreateStore(TimeSpan.FromMinutes(5)).MaintainAsync([], CancellationToken.None);

        (await _fixture.Redis.GetDatabase().KeyTimeToLiveAsync($"{Prefix}session:s-1"))
            .Should().NotBeNull("the key that was read is the one without an expiry");
    }

    private const string NoLinkedId = """{"sessionId":"%ID%","linkedId":null,"serverId":"%S%","state":"Connected"}""";
    private const string CutShort = """{"sessionId":"%ID%","linkedId":"%L%","serverId":"%S%","state":"Conn""";
    private const string AnotherType = "another type than a string";

    /// <summary>What a lookup's index holds: the per-server entries and the one earlier versions wrote.</summary>
    private async Task<(string[] Entries, string? Earlier)> IndexOfAsync(string linkedId)
    {
        var db = _fixture.Redis.GetDatabase();
        var entries = await db.HashGetAllAsync($"{Prefix}idx:linked-by-server:{linkedId}");
        return ([.. entries.Select(static e => $"{e.Name}={e.Value}").Order(StringComparer.Ordinal)],
            (string?)await db.StringGetAsync($"{Prefix}idx:linked:{linkedId}"));
    }

    private Task SpoilWithAsync(string sessionId, string record) => record == AnotherType
        ? SpoilWithNoRecordAsync(sessionId, anotherType: true)
        : SpoilAsync(sessionId, "L-shared", record: record);

    /// <summary>
    /// A record that cannot be read is deleted like any other. The entries of the LinkedID index go with it when the
    /// record still says its LinkedID; when it does not, its entry names a session that is gone, which no lookup counts.
    /// </summary>
    [Theory]
    [InlineData(Unreadable, true)]
    [InlineData(UndefinedState, true)]
    [InlineData(NullParticipant, true)]
    [InlineData(NoServer, true)]
    [InlineData(CutShort, true)]
    [InlineData(NoLinkedId, false)]
    [InlineData("null", false)]
    [InlineData("[1]", false)]
    [InlineData("not a record", false)]
    [InlineData("{\"linkedId\":\"\\ud800\"}", false)]
    [InlineData("", false)]
    [InlineData(AnotherType, false)]
    public async Task DeleteAsync_ShouldRemoveTheSessionAndNoOtherCallsEntry_WhenItsRecordCannotBeRead(string record,
        bool saysItsLinkedId)
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-1", "L-shared"), CancellationToken.None);
        await store.SaveAsync(Connected("s-b", "L-shared", "server-b"), CancellationToken.None);
        var db = _fixture.Redis.GetDatabase();
        await db.StringSetAsync($"{Prefix}idx:linked:L-shared", "s-1");
        await db.SortedSetAddAsync($"{Prefix}sessions:completed", "s-1", 1);
        await SpoilWithAsync("s-1", record);

        await store.DeleteAsync("s-1", CancellationToken.None);

        (await db.KeyExistsAsync($"{Prefix}session:s-1")).Should().BeFalse("the caller asked for it to be removed");
        (await db.SetMembersAsync($"{Prefix}sessions:active")).Select(static m => m.ToString()).Should().Equal("s-b");
        (await db.SortedSetLengthAsync($"{Prefix}sessions:completed")).Should().Be(0);
        var (entries, earlier) = await IndexOfAsync("L-shared");
        entries.Should().Equal(saysItsLinkedId ? ["server-b=0|s-b"] : ["server-a=0|s-1", "server-b=0|s-b"]);
        earlier.Should().Be(saysItsLinkedId ? null : "s-1");
        (await store.GetByLinkedIdAsync("server-a", "L-shared", CancellationToken.None)).Should().BeNull();
        (await store.GetByLinkedIdAsync("L-shared", CancellationToken.None))!.SessionId
            .Should().Be("s-b", "the other server's call is the only one left under that LinkedID");
    }

    [Theory]
    [InlineData(Unreadable)]
    [InlineData(NoServer)]
    public async Task DeleteAsync_ShouldKeepTheServersEntry_WhenItNamesANewerCallThanTheUnreadableOne(string record)
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-1", "L-shared"), CancellationToken.None);
        await store.SaveAsync(Connected("s-2", "L-shared"), CancellationToken.None);
        await _fixture.Redis.GetDatabase().StringSetAsync($"{Prefix}idx:linked:L-shared", "s-2");
        await SpoilWithAsync("s-1", record);

        await store.DeleteAsync("s-1", CancellationToken.None);

        var (entries, earlier) = await IndexOfAsync("L-shared");
        entries.Should().Equal("server-a=0|s-2");
        earlier.Should().Be("s-2");
    }

    [Fact]
    public async Task DeleteAsync_ShouldThrowAndRemoveNothing_WhenTheServerRefusesTheReadForAnotherReasonThanItsType()
    {
        await CreateStore().SaveAsync(Connected("s-1"), CancellationToken.None);
        var db = _fixture.Redis.GetDatabase();
        await db.ExecuteAsync("ACL", "SETUSER", "noget", "reset", "on", ">pw", "+@all", "-get", "~*");
        try
        {
            await using var redis = await ConnectionMultiplexer.ConnectAsync(
                _fixture.ConnectionString + ",user=noget,password=pw");
            var store = new RedisSessionStore(redis, new RedisSessionStoreOptions { KeyPrefix = Prefix });

            var delete = async () => await store.DeleteAsync("s-1", CancellationToken.None);

            await delete.Should().ThrowAsync<RedisException>("a refused read says nothing about the record");
            (await db.KeyExistsAsync($"{Prefix}session:s-1")).Should().BeTrue();
        }
        finally
        {
            await db.ExecuteAsync("ACL", "DELUSER", "noget");
        }
    }

    [Theory]
    [InlineData(Unreadable)]
    [InlineData(NoServer)]
    [InlineData("null")]
    [InlineData("")]
    [InlineData(NullParticipant)]
    [InlineData(NullEvent)]
    [InlineData(HoldTimeTooShort)]
    [InlineData(UndefinedState)]
    public async Task GetAsync_ShouldThrow_WhenTheRecordAskedForCannotBeRead(string record)
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-1"), CancellationToken.None);
        await SpoilAsync("s-1", record: record);

        var read = async () => await store.GetAsync("s-1", CancellationToken.None);

        await read.Should().ThrowAsync<JsonException>("a read of one record still fails: the caller asked for that record");
    }

    [Theory]
    [InlineData(Unreadable)]
    [InlineData(NoServer)]
    [InlineData("null")]
    [InlineData("")]
    [InlineData(NullParticipant)]
    [InlineData(NullEvent)]
    [InlineData(HoldTimeTooShort)]
    [InlineData(UndefinedState)]
    public async Task GetByLinkedIdAsync_ShouldNotAnswerWithTheReadableSession_WhenTheOtherServersRecordCannotBeRead(
        string record)
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-a", "L-shared", "server-a"), CancellationToken.None);
        await store.SaveAsync(Connected("s-b", "L-shared", "server-b"), CancellationToken.None);
        await SpoilAsync("s-b", "L-shared", "server-b", record);

        CallSession? found = null;
        var lookup = async () => found = await store.GetByLinkedIdAsync("L-shared", CancellationToken.None);

        // Skipping the unreadable candidate would make server-a's call the unique answer for an id two servers hold.
        await lookup.Should().ThrowAsync<JsonException>("a lookup is a read of one call: an unreadable candidate fails it");
        found.Should().BeNull();
    }

    [Fact]
    public async Task GetByLinkedIdAsync_ShouldThrow_WhenTheServersOwnRecordNamesNoServer()
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-b", "L-shared", "server-b"), CancellationToken.None);
        await SpoilAsync("s-b", "L-shared", "server-b", NoServer);

        var lookup = async () => await store.GetByLinkedIdAsync("server-b", "L-shared", CancellationToken.None);

        await lookup.Should().ThrowAsync<JsonException>(
            "the server's own call is unreadable, not absent: reading it as absent would open a second call for it");
    }

    /// <summary>
    /// Every member a save point writes (the visit and its leave, the abandon report, the PBX's answer, the answer in the
    /// initial state, the caller's recorded cause, the left-alone entry and the held-channel set) comes back from this
    /// store as it was saved, on a call left alone after an unanswered visit with its caller still held.
    /// </summary>
    [Fact]
    public async Task SaveAsync_ShouldRestoreEverySavePointMember_WhenALeftAloneCallIsReadBack()
    {
        var store = CreateStore();
        var at = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var session = Connected("s-sp");
        session.AddParticipant(new SessionParticipant
        {
            UniqueId = "uid-caller", Channel = "PJSIP/trunk-00000001", Technology = "PJSIP", Role = ParticipantRole.Caller,
            JoinedAt = at,
        });
        session.PbxAnsweredAt = at.AddSeconds(1);
        session.RestoreAnswerInInitialState(at.AddSeconds(1));
        session.StateBeforeQueueVisit = CallSessionState.Connected;
        session.Transition(CallSessionState.Queued);
        session.QueueVisitAbandonReported = true;
        session.QueueVisitLeft = true;
        session.StartHold("uid-caller");
        session.Transition(CallSessionState.LeftAlone);
        session.LeftAloneAt = at.AddSeconds(40);
        session.RecordCallerHangup("uid-caller", HangupCause.NormalClearing);

        await store.SaveAsync(session, CancellationToken.None);
        var restored = (await store.GetAsync("s-sp", CancellationToken.None))!;

        restored.State.Should().Be(CallSessionState.LeftAlone);
        restored.LeftAloneAt.Should().Be(at.AddSeconds(40));
        restored.StateBeforeQueueVisit.Should().Be(CallSessionState.Connected);
        restored.QueueVisitAbandonReported.Should().BeTrue();
        restored.QueueVisitLeft.Should().BeTrue();
        restored.PbxAnsweredAt.Should().Be(at.AddSeconds(1));
        restored.AnsweredInInitialStateAt.Should().Be(at.AddSeconds(1));
        restored.CallerHangupCause.Should().Be(HangupCause.NormalClearing);
        restored.IsHoldRunning.Should().BeTrue();
        restored.IsHeldChannel("uid-caller").Should().BeTrue();
        restored.HasBeenConnected.Should().BeTrue();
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

    /// <summary>Keeps the session id of each unreadable record the store logs (its event 2).</summary>
    private sealed class UnreadableKeyLogger : ILogger
    {
        private readonly List<string> _keys = [];

        public IReadOnlyList<string> Keys { get { lock (_keys) return [.. _keys]; } }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id != 2 || state is not IReadOnlyList<KeyValuePair<string, object?>> values) return;
            foreach (var (name, value) in values)
            {
                if (string.Equals(name, "SessionId", StringComparison.OrdinalIgnoreCase) && value is string key)
                    lock (_keys) _keys.Add(key);
            }
        }
    }
}
