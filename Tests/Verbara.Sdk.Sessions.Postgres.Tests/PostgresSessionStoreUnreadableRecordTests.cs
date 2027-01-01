using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// A stored row this release cannot read (a later release's shape, a record with no key) is skipped by a read of
/// several rows, which returns the rest, and by the maintenance's sweep, which ends every readable expired row and
/// pages past it in key order; a read of that one row still fails. A left-alone call is stored as a connected one plus
/// its mark. These tests use a table of their own with both migrations.
/// </summary>
[Collection("Postgres")]
[Trait("Category", "Integration")]
public sealed class PostgresSessionStoreUnreadableRecordTests : IAsyncLifetime
{
    private const string Table = "unread_sessions";
    private const string Owners = "unread_sessions_owners";
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    /// <summary>A record whose state no release knows: the reader fails on it.</summary>
    private const string Unreadable = """{"sessionId":"x","linkedId":"x","serverId":"server-a","state":"NoSuchState"}""";

    /// <summary>A record that parses but cannot be rebuilt into a call: it names no server.</summary>
    private const string NoServer =
        """{"sessionId":"x","linkedId":"x","serverId":null,"state":"Connected"}""";

    /// <summary>A record with every key whose only participant is null: rebuilt, the call fails when its caller is read.</summary>
    private const string NullParticipant =
        """{"sessionId":"x","linkedId":"x","serverId":"server-a","state":"Connected","participants":[null]}""";

    private const string NullEvent =
        """{"sessionId":"x","linkedId":"x","serverId":"server-a","state":"Connected","events":[null]}""";

    /// <summary>A record whose hold time cannot take the running hold: rebuilt, the call fails when it is ended.</summary>
    private const string HoldTimeTooLong =
        """{"sessionId":"x","linkedId":"x","serverId":"server-a","state":"OnHold","holdStartedAt":"2026-12-01T10:00:00+00:00","accumulatedHoldTime":"10675199.02:48:05.4775807"}""";

    /// <summary>A record whose hold time makes the call's talk time longer than a duration can be.</summary>
    private const string HoldTimeTooShort =
        """{"sessionId":"x","linkedId":"x","serverId":"server-a","state":"Connected","connectedAt":"2026-12-01T10:00:00+00:00","accumulatedHoldTime":"-10675199.02:48:05.4775808"}""";

    /// <summary>A record whose state is a number this release has no state for.</summary>
    private const string UndefinedState =
        """{"sessionId":"x","linkedId":"x","serverId":"server-a","state":99}""";

    private readonly PostgresFixture _fixture;
    private readonly UnreadableKeyLogger _log = new();

    public PostgresSessionStoreUnreadableRecordTests(PostgresFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        await _fixture.FlushAsync();
        foreach (var file in new[] { "001_create_sessions_table.sql", "002_add_session_owners.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Join(AppContext.BaseDirectory, "Migrations", file));
            var lines = sql.Split('\n').Where(static l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal));
            foreach (var statement in string.Join('\n', lines)
                         .Replace("asterisk_call_sessions", Table, StringComparison.Ordinal)
                         .Replace("ix_asterisk_sessions_", $"ix_{Table}_", StringComparison.Ordinal)
                         .Split(';').Select(static st => st.Trim()).Where(static st => st.Length > 0))
                await ExecAsync(statement);
        }

        await ExecAsync($"TRUNCATE {Table}; TRUNCATE {Owners};");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private PostgresSessionStore CreateStore(TimeSpan? ttl = null, bool arm = false)
    {
        var store = new PostgresSessionStore(_fixture.DataSource, new PostgresSessionStoreOptions
        {
            TableName = Table,
            SchemaName = "public",
            ActiveRecordTtl = ttl,
        });
        if (arm) store.ArmMaintenance();
        store.MaintenanceLogger = _log;
        return store;
    }

    private static CallSession Connected(string sessionId)
    {
        var session = new CallSession(sessionId, "L-" + sessionId, "server-a", CallDirection.Inbound);
        session.Transition(CallSessionState.Dialing);
        session.Transition(CallSessionState.Connected);
        return session;
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = await _fixture.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var conn = await _fixture.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    private Task SpoilAsync(string where, string record = Unreadable) =>
        ExecAsync($"UPDATE {Table} SET snapshot = '{record}'::jsonb WHERE {where}");

    private Task AgeAsync(string where) =>
        ExecAsync($"UPDATE {Table} SET updated_at = now() - interval '1 hour' WHERE {where}");

    private Task<long> ActiveCountAsync(string where) =>
        ScalarAsync<long>($"SELECT count(*) FROM {Table} WHERE completed_at IS NULL AND ({where})");

    [Fact]
    public async Task GetActiveAsync_ShouldReturnTheReadableRows_WhenOneRowCannotBeRead()
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await store.SaveAsync(Connected(id), CancellationToken.None);
        await SpoilAsync("session_id = 's-2'");

        var active = await store.GetActiveAsync(CancellationToken.None);

        active.Select(s => s.SessionId).Should().BeEquivalentTo(["s-1", "s-3"]);
        _log.Keys.Should().Equal(["s-2"], "the unreadable row's key is logged");
    }

    [Fact]
    public async Task GetActiveAsync_ShouldReturnTheReadableRows_WhenOneRowNamesNoServer()
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await store.SaveAsync(Connected(id), CancellationToken.None);
        await SpoilAsync("session_id = 's-2'", NoServer);

        var active = await store.GetActiveAsync(CancellationToken.None);

        active.Select(s => s.SessionId).Should().BeEquivalentTo(["s-1", "s-3"]);
        _log.Keys.Should().Equal(["s-2"], "a row that parses but names no server is unreadable too, and logged");
    }

    [Fact]
    public async Task MaintainAsync_ShouldEndTheReadableExpiredRows_WhenOneExpiredRowNamesNoServer()
    {
        var old = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await old.SaveAsync(Connected(id), CancellationToken.None);
        await SpoilAsync("session_id = 's-2'", NoServer);
        await AgeAsync("true");

        var store = CreateStore(Ttl, arm: true);
        await store.MaintainAsync([], CancellationToken.None);

        (await ActiveCountAsync("session_id IN ('s-1', 's-3')")).Should().Be(0, "every readable expired row is ended");
        (await ActiveCountAsync("session_id = 's-2'")).Should().Be(1, "the row with no server stays active, skipped");
        _log.Keys.Should().Equal(["s-2"], "its key is logged");
    }

    [Fact]
    public async Task MaintainAsync_ShouldEndTheExpiredRow_WhenItsSessionIdIsTheEmptyString()
    {
        // The SDK gives every call an id; a host that saves its own CallSession chooses it, and the column takes "".
        var old = CreateStore();
        foreach (var id in new[] { string.Empty, "s-1" })
            await old.SaveAsync(Connected(id), CancellationToken.None);
        await AgeAsync("true");

        var store = CreateStore(Ttl, arm: true);
        await store.MaintainAsync([], CancellationToken.None);

        (await ActiveCountAsync("session_id = 's-1'")).Should().Be(0, "premise: the sweep ran");
        (await ActiveCountAsync("session_id = ''")).Should().Be(0, "the first key in order is part of the first page");
        _log.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task MaintainAsync_ShouldEndEveryExpiredRowOnce_WhenTheEmptyIdOpensTheFirstOfTwoPages()
    {
        // 501 rows, one more than a page: the empty id, unreadable, first; the second page starts past the first's last key.
        var old = CreateStore();
        await old.SaveAsync(Connected(string.Empty), CancellationToken.None);
        await old.SaveBatchAsync([.. Enumerable.Range(0, 500).Select(i => Connected($"s-{i:D3}"))], CancellationToken.None);
        await SpoilAsync("session_id = ''");
        await AgeAsync("true");

        var pages = 0;
        var store = CreateStore(Ttl, arm: true);
        store.SweepEndHook = () => { pages++; return ValueTask.CompletedTask; };
        await store.MaintainAsync([], CancellationToken.None);

        (await ActiveCountAsync("session_id <> ''")).Should().Be(0, "every readable expired row is ended");
        pages.Should().Be(2);
        _log.Keys.Should().Equal([string.Empty], "the unreadable first row is read once, and its key is logged");
    }

    [Theory]
    [InlineData(NullParticipant)]
    [InlineData(NullEvent)]
    [InlineData(HoldTimeTooLong)]
    [InlineData(HoldTimeTooShort)]
    [InlineData(UndefinedState)]
    public async Task GetActiveAsync_ShouldReturnTheReadableRows_WhenAPartOfOneRowCannotBeUsed(string record)
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await store.SaveAsync(Connected(id), CancellationToken.None);
        await SpoilAsync("session_id = 's-2'", record);

        var active = await store.GetActiveAsync(CancellationToken.None);

        active.Select(s => s.SessionId).Should().BeEquivalentTo(["s-1", "s-3"]);
        _log.Keys.Should().Equal(["s-2"], "a row with a part no call can be rebuilt from is unreadable too, and logged");
    }

    [Theory]
    [InlineData(NullParticipant)]
    [InlineData(NullEvent)]
    [InlineData(HoldTimeTooLong)]
    [InlineData(HoldTimeTooShort)]
    [InlineData(UndefinedState)]
    public async Task MaintainAsync_ShouldEndTheReadableExpiredRows_WhenAPartOfTheFirstRowInKeyOrderCannotBeUsed(string record)
    {
        var old = CreateStore();
        foreach (var id in new[] { "a-1", "s-1", "s-2" })
            await old.SaveAsync(Connected(id), CancellationToken.None);
        await SpoilAsync("session_id = 'a-1'", record);
        await AgeAsync("true");

        var store = CreateStore(Ttl, arm: true);
        var maintain = async () => await store.MaintainAsync([], CancellationToken.None);

        await maintain.Should().NotThrowAsync("one row must not stop the run");
        (await ActiveCountAsync("session_id IN ('s-1', 's-2')")).Should().Be(0, "every readable expired row behind it is ended");
        (await ActiveCountAsync("session_id = 'a-1'")).Should().Be(1, "the row that cannot be used stays active, skipped");
        _log.Keys.Should().Equal(["a-1"], "its key is logged");
    }

    [Fact]
    public async Task MaintainAsync_ShouldEndEveryExpiredRow_WhenTheFirstRecordsEndingIsNotInUtc()
    {
        var old = CreateStore();
        foreach (var id in new[] { "a-1", "s-1", "s-2" })
            await old.SaveAsync(Connected(id), CancellationToken.None);
        // Readable: only its offset is one a timestamptz parameter does not take.
        await SpoilAsync("session_id = 'a-1'",
            """{"sessionId":"a-1","linkedId":"x","serverId":"server-a","state":"Completed","completedAt":"2026-12-01T10:00:00-05:00"}""");
        await AgeAsync("true");

        var store = CreateStore(Ttl, arm: true);
        var maintain = async () => await store.MaintainAsync([], CancellationToken.None);

        await maintain.Should().NotThrowAsync("one row must not stop the run");
        (await ActiveCountAsync("true")).Should().Be(0, "every expired row is ended");
        (await ScalarAsync<DateTime>($"SELECT completed_at FROM {Table} WHERE session_id = 'a-1'"))
            .Should().Be(new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc), "the ending is the same instant");
        _log.Keys.Should().BeEmpty("the record was read");
    }

    [Theory]
    [InlineData(Unreadable)]
    [InlineData(NoServer)]
    [InlineData("null")]
    [InlineData(NullParticipant)]
    [InlineData(NullEvent)]
    [InlineData(HoldTimeTooLong)]
    [InlineData(HoldTimeTooShort)]
    [InlineData(UndefinedState)]
    public async Task GetAsync_ShouldThrow_WhenTheRowAskedForCannotBeRead(string record)
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-1"), CancellationToken.None);
        await SpoilAsync("session_id = 's-1'", record);

        var read = async () => await store.GetAsync("s-1", CancellationToken.None);

        await read.Should().ThrowAsync<JsonException>("a read of one record still fails: the caller asked for that record");
    }

    [Theory]
    [InlineData(Unreadable)]
    [InlineData(NoServer)]
    [InlineData("null")]
    [InlineData(UndefinedState)]
    public async Task DeleteAsync_ShouldRemoveTheRow_WhenItsRecordCannotBeRead(string record)
    {
        var store = CreateStore();
        foreach (var id in new[] { "s-1", "s-2" })
            await store.SaveAsync(Connected(id), CancellationToken.None);
        await SpoilAsync("session_id = 's-1'", record);

        await store.DeleteAsync("s-1", CancellationToken.None);

        (await ScalarAsync<string>($"SELECT string_agg(session_id, ',') FROM {Table}")).Should().Be("s-2",
            "a delete goes by the row's key and reads no record");
    }

    [Fact]
    public async Task GetByLinkedIdAsync_ShouldThrow_WhenTheServersOwnRowNamesNoServer()
    {
        var store = CreateStore();
        await store.SaveAsync(Connected("s-1"), CancellationToken.None);
        await SpoilAsync("session_id = 's-1'", NoServer);

        var lookup = async () => await store.GetByLinkedIdAsync("server-a", "L-s-1", CancellationToken.None);

        await lookup.Should().ThrowAsync<JsonException>(
            "the server's own call is unreadable, not absent: reading it as absent would open a second call for it");
    }

    [Fact]
    public async Task MaintainAsync_ShouldEndTheReadableExpiredRows_WhenOneExpiredRowCannotBeRead()
    {
        var old = CreateStore();
        foreach (var id in new[] { "s-1", "s-2", "s-3" })
            await old.SaveAsync(Connected(id), CancellationToken.None);
        await SpoilAsync("session_id = 's-2'");
        await AgeAsync("true");

        var store = CreateStore(Ttl, arm: true);
        await store.MaintainAsync([], CancellationToken.None);

        (await ActiveCountAsync("session_id IN ('s-1', 's-3')")).Should().Be(0, "every readable expired row is ended");
        (await ActiveCountAsync("session_id = 's-2'")).Should().Be(1, "the unreadable row stays active, skipped");
        _log.Keys.Should().Equal(["s-2"], "the unreadable row's key is logged");
        // The next run reads it again, and still ends nothing it cannot read.
        await store.MaintainAsync([], CancellationToken.None);
        (await ActiveCountAsync("session_id = 's-2'")).Should().Be(1);
    }

    [Fact]
    public async Task MaintainAsync_ShouldEndEveryReadableExpiredRow_WhenTheFirstPageInKeyOrderIsAllUnreadable()
    {
        // More unreadable expired rows than one sweep page (500), first in key order, then readable expired ones.
        await ExecAsync($"""
            INSERT INTO {Table} (session_id, linked_id, server_id, state, direction, created_at, updated_at, snapshot)
            SELECT 'a-' || lpad(i::text, 4, '0'), 'La-' || i, 'server-a', 4, 0, now(), now() - interval '1 hour',
                   '{Unreadable}'::jsonb
            FROM generate_series(1, 520) AS i
            """);
        var old = CreateStore();
        foreach (var id in new[] { "z-1", "z-2" })
            await old.SaveAsync(Connected(id), CancellationToken.None);
        await AgeAsync("session_id LIKE 'z-%'");

        var store = CreateStore(Ttl, arm: true);
        await store.MaintainAsync([], CancellationToken.None);

        (await ActiveCountAsync("session_id LIKE 'z-%'")).Should().Be(0,
            "the sweep pages past the unreadable rows to the readable ones");
        (await ActiveCountAsync("session_id LIKE 'a-%'")).Should().Be(520);
        _log.Keys.Should().HaveCount(520, "each unreadable row's key is logged, on every page")
            .And.OnlyHaveUniqueItems().And.AllSatisfy(k => k.Should().StartWith("a-"));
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

        (await ScalarAsync<short>($"SELECT state FROM {Table} WHERE session_id = 's-1'")).Should().Be((short)CallSessionState.Connected);
        (await ScalarAsync<string>($"SELECT snapshot ->> 'state' FROM {Table} WHERE session_id = 's-1'")).Should().Be("Connected");
        (await ScalarAsync<bool>($"SELECT (snapshot ->> 'leftAlone')::boolean FROM {Table} WHERE session_id = 's-1'")).Should().BeTrue();
        (await store.GetActiveAsync(CancellationToken.None)).Should().ContainSingle().Which.State.Should().Be(CallSessionState.LeftAlone);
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
