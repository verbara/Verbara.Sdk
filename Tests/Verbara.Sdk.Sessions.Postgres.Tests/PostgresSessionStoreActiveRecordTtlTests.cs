using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// With <see cref="PostgresSessionStoreOptions.ActiveRecordTtl"/> set and the store armed, an active row stays active
/// only while the process that wrote it keeps beating its owner row; any store's maintenance ends the rest. With
/// <see cref="PostgresSessionStoreOptions.CompletedRetention"/> set, old ended rows are deleted. These tests use a table
/// of their own with both migrations; the store with no option is held to the fixture's table, which has only the
/// first, so any SQL that names the new column or the owners table fails there.
/// </summary>
[Collection("Postgres")]
[Trait("Category", "Integration")]
public sealed class PostgresSessionStoreActiveRecordTtlTests : IAsyncLifetime
{
    private const string Table = "ttl_sessions";
    private const string Owners = "ttl_sessions_owners";
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _fixture;

    public PostgresSessionStoreActiveRecordTtlTests(PostgresFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.FlushAsync();
        foreach (var file in new[] { "001_create_sessions_table.sql", "002_add_session_owners.sql" })
        {
            var sql = await File.ReadAllTextAsync(Path.Join(AppContext.BaseDirectory, "Migrations", file));
            await ExecAsync(sql.Replace("asterisk_call_sessions", Table, StringComparison.Ordinal)
                .Replace("ix_asterisk_sessions_", "ix_ttl_sessions_", StringComparison.Ordinal));
        }

        await ExecAsync($"TRUNCATE {Table}; TRUNCATE {Owners};");
        await DropFailingWritesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private PostgresSessionStore CreateStore(
        TimeSpan? ttl, TimeSpan? retention = null, bool arm = true, string table = Table)
    {
        var store = new PostgresSessionStore(_fixture.DataSource, new PostgresSessionStoreOptions
        {
            TableName = table,
            SchemaName = "public",
            ActiveRecordTtl = ttl,
            CompletedRetention = retention,
        });
        if (arm) store.ArmMaintenance();
        return store;
    }

    private static CallSession InState(string sessionId, CallSessionState state, string linkedId = "L1")
    {
        var session = new CallSession(sessionId, linkedId, "server-a", CallDirection.Inbound);
        session.Transition(CallSessionState.Dialing);
        if (state == CallSessionState.Ringing) session.Transition(CallSessionState.Ringing);
        if (state is CallSessionState.Connected or CallSessionState.Completed) session.Transition(CallSessionState.Connected);
        if (state == CallSessionState.Completed) session.Transition(CallSessionState.Completed);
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

    private Task AgeRowAsync(string sessionId, string age = "1 hour") =>
        ExecAsync($"UPDATE {Table} SET updated_at = now() - interval '{age}' WHERE session_id = '{sessionId}'");

    private Task AgeOwnerAsync(string ownerId, string age) =>
        ExecAsync($"UPDATE {Owners} SET alive_at = now() - interval '{age}' WHERE owner_id = '{ownerId}'");

    private Task<bool> IsActiveAsync(string sessionId) =>
        ScalarAsync<bool>($"SELECT completed_at IS NULL FROM {Table} WHERE session_id = '{sessionId}'");

    /// <summary>The advisory lock a failing write waits on before it fails, so a test can act while it is in flight.</summary>
    private const long WriteGate = 7_200_001;

    private const string FailingWrite = "ttl_failing_write";

    /// <summary>
    /// Makes every update of a row that matches <paramref name="when"/> fail, as a database that refuses one write would:
    /// the trigger first waits on <see cref="WriteGate"/> (at once when no test holds it), then raises.
    /// </summary>
    private Task FailWritesAsync(string when) => ExecAsync($"""
        CREATE OR REPLACE FUNCTION {FailingWrite}() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          PERFORM pg_advisory_lock_shared({WriteGate});
          PERFORM pg_advisory_unlock_shared({WriteGate});
          PERFORM pg_sleep(0);
          RAISE EXCEPTION 'test: this write fails';
        END $f$;
        CREATE TRIGGER {FailingWrite} BEFORE UPDATE ON {Table} FOR EACH ROW WHEN ({when}) EXECUTE FUNCTION {FailingWrite}();
        """);

    private Task DropFailingWritesAsync() => ExecAsync(
        $"DROP TRIGGER IF EXISTS {FailingWrite} ON {Table}; DROP FUNCTION IF EXISTS {FailingWrite}();");

    /// <summary>
    /// Holds <see cref="WriteGate"/> on a connection of its own until <see cref="ReleaseWriteGateAsync"/>. The unlock is
    /// explicit: a pooled connection keeps a session lock after it is disposed, until the pool reuses it.
    /// </summary>
    private async Task<NpgsqlConnection> HoldWriteGateAsync()
    {
        var conn = await _fixture.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand($"SELECT pg_advisory_lock({WriteGate})", conn);
        await cmd.ExecuteNonQueryAsync();
        return conn;
    }

    private static async Task ReleaseWriteGateAsync(NpgsqlConnection gate)
    {
        await using (var cmd = new NpgsqlCommand($"SELECT pg_advisory_unlock({WriteGate})", gate))
            await cmd.ExecuteNonQueryAsync();
        await gate.DisposeAsync();
    }

    /// <summary>Returns once a failing write waits on <see cref="WriteGate"/>: the write is in flight.</summary>
    private async Task WaitForAWriteOnTheGateAsync()
    {
        for (var i = 0; i < 500; i++)
        {
            if (await ScalarAsync<long>(
                    $"SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND objid = {WriteGate} AND NOT granted") > 0)
                return;
            await Task.Delay(10); // fence-allow: LOOP-DRIVER — polls pg_locks until the failing write waits on the gate; 500 rounds bound the loop
        }

        throw new TimeoutException("no write waited on the gate");
    }

    [Fact]
    public async Task Store_ShouldWorkOnTheFirstMigrationAlone_WhenNoOptionIsSet()
    {
        var table = "asterisk_call_sessions";
        (await ScalarAsync<long>(
                $"SELECT count(*) FROM information_schema.columns WHERE table_name = '{table}' AND column_name = 'owner_id'"))
            .Should().Be(0, "the fixture's table has only the first migration");

        foreach (var store in new[]
                 {
                     CreateStore(ttl: null, table: table),
                     CreateStore(Ttl, TimeSpan.FromHours(1), arm: false, table: table),
                 })
        {
            var live = InState("p1-live", CallSessionState.Connected);
            await store.SaveAsync(live, CancellationToken.None);
            await store.SaveBatchAsync([InState("p1-batch", CallSessionState.Ringing, "L2")], CancellationToken.None);
            await store.MaintainAsync([live], CancellationToken.None);

            (await store.GetAsync("p1-live", CancellationToken.None)).Should().NotBeNull();
            (await store.GetByLinkedIdAsync("L1", CancellationToken.None))!.SessionId.Should().Be("p1-live");
            (await store.GetByLinkedIdAsync("server-a", "L2", CancellationToken.None))!.SessionId.Should().Be("p1-batch");
            (await store.GetActiveAsync(CancellationToken.None)).Should().HaveCount(2);
            await store.DeleteAsync("p1-live", CancellationToken.None);
            await store.DeleteAsync("p1-batch", CancellationToken.None);
            (await store.GetAsync("p1-live", CancellationToken.None)).Should().BeNull();
        }
    }

    [Fact]
    public async Task SaveAsync_ShouldWriteItsOwner_WhenArmed()
    {
        var store = CreateStore(Ttl);

        await store.SaveAsync(InState("s1", CallSessionState.Ringing), CancellationToken.None);
        await store.SaveBatchAsync([InState("s2", CallSessionState.Ringing, "L2")], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(store.OwnerId);
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's2'")).Should().Be(store.OwnerId);
    }

    [Fact]
    public async Task SaveAsync_ShouldNotWriteItsOwner_WhenNeverArmed()
    {
        var store = CreateStore(Ttl, arm: false);

        await store.SaveAsync(InState("s1", CallSessionState.Ringing), CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().BeNull();
    }

    [Theory]
    [InlineData(CallSessionState.Connected, CallSessionState.Completed)]
    [InlineData(CallSessionState.Ringing, CallSessionState.Failed)]
    public async Task MaintainAsync_ShouldEndAnActiveRowWhoseOwnerStoppedBeating(
        CallSessionState from, CallSessionState expected)
    {
        var gone = CreateStore(Ttl);
        await gone.SaveAsync(InState("s1", from), CancellationToken.None);
        await AgeRowAsync("s1");
        var survivor = CreateStore(Ttl);

        await survivor.MaintainAsync([], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeFalse();
        (await ScalarAsync<short>($"SELECT state FROM {Table} WHERE session_id = 's1'")).Should().Be((short)expected);
        var ended = await survivor.GetAsync("s1", CancellationToken.None);
        ended!.State.Should().Be(expected);
        ended.CompletedAt.Should().NotBeNull();
        ended.HangupCause.Should().BeNull();
        ended.Metadata.Should().ContainKey("cause").WhoseValue.Should().Be("expired");
        (await survivor.GetActiveAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task MaintainAsync_ShouldLeaveAQuietRowOfALiveOwner()
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        await owner.MaintainAsync([held], CancellationToken.None);
        await AgeRowAsync("s1");

        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue();
    }

    [Fact]
    public async Task MaintainAsync_ShouldLeaveAFreshRowWhoseOwnerHasNotBeatenYet()
    {
        await CreateStore(Ttl).SaveAsync(InState("s1", CallSessionState.Connected), CancellationToken.None);

        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue();
    }

    [Fact]
    public async Task MaintainAsync_ShouldEndAnOldRowWithNoOwner()
    {
        // The backlog of rows written before the option: no owner id.
        await CreateStore(ttl: null).SaveAsync(InState("s1", CallSessionState.Connected), CancellationToken.None);
        await AgeRowAsync("s1");

        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeFalse();
    }

    [Fact]
    public async Task MaintainAsync_ShouldNotEndARowSavedBetweenTheReadAndTheEnd()
    {
        var gone = CreateStore(Ttl);
        var session = InState("s1", CallSessionState.Connected);
        await gone.SaveAsync(session, CancellationToken.None);
        await AgeRowAsync("s1");
        var survivor = CreateStore(Ttl);
        var hookRan = false;
        survivor.SweepEndHook = async () =>
        {
            hookRan = true;
            await gone.SaveAsync(session, CancellationToken.None);
        };

        await survivor.MaintainAsync([], CancellationToken.None);

        hookRan.Should().BeTrue();
        (await IsActiveAsync("s1")).Should().BeTrue();
    }

    [Fact]
    public async Task MaintainAsync_ShouldSaveItsHeldSessionsAgain_WhenItWasTakenForDead()
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        await owner.MaintainAsync([held], CancellationToken.None);
        await AgeOwnerAsync(owner.OwnerId, "1 hour");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("another store's sweep ended it");

        await owner.MaintainAsync([held], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue();
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(owner.OwnerId);
        (await ScalarAsync<bool>($"SELECT alive_at > now() - interval '5 seconds' FROM {Owners} WHERE owner_id = '{owner.OwnerId}'"))
            .Should().BeTrue();
    }

    [Fact]
    public async Task MaintainAsync_ShouldSaveItsHeldSessionsAgain_WhenTheFirstRecoveryWriteFailed()
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        await owner.MaintainAsync([held], CancellationToken.None);
        await AgeOwnerAsync(owner.OwnerId, "1 hour");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("another store's sweep ended it");
        await FailWritesAsync("OLD.completed_at IS NOT NULL AND NEW.completed_at IS NULL");

        var failed = async () => await owner.MaintainAsync([held], CancellationToken.None);

        await failed.Should().ThrowAsync<PostgresException>();
        await DropFailingWritesAsync();
        // The failed run's beat was written: the owner row is fresh, so the next run is not told it was taken for dead.
        (await ScalarAsync<bool>($"SELECT alive_at > now() - interval '5 seconds' FROM {Owners} WHERE owner_id = '{owner.OwnerId}'"))
            .Should().BeTrue();
        (await IsActiveAsync("s1")).Should().BeFalse();

        await owner.MaintainAsync([held], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue("the recovery stays owed until its write succeeds");
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(owner.OwnerId);
    }

    [Fact]
    public async Task MaintainAsync_ShouldLetGoOfACallAgain_WhenTheFirstReleaseWriteFailed()
    {
        var owner = CreateStore(Ttl);
        var first = InState("s1", CallSessionState.Connected);
        var second = InState("s2", CallSessionState.Connected, "L2");
        await owner.SaveAsync(first, CancellationToken.None);
        await owner.SaveAsync(second, CancellationToken.None);
        await owner.MaintainAsync([first, second], CancellationToken.None);
        owner.OnReleasedByManager(first);
        await FailWritesAsync("OLD.owner_id IS NOT NULL AND NEW.owner_id IS NULL");

        Task failing;
        var gate = await HoldWriteGateAsync();
        try
        {
            failing = owner.MaintainAsync([second], CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            // Released while the failing write is in flight: it must survive both that write and the one that follows.
            owner.OnReleasedByManager(second);
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        var failed = async () => await failing;
        await failed.Should().ThrowAsync<PostgresException>();
        await DropFailingWritesAsync();

        await owner.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().BeNull("a release stays owed until its write succeeds");
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's2'")).Should().BeNull();
        await AgeRowAsync("s1");
        await AgeRowAsync("s2");
        await owner.MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("its owner still beats, but no longer owns it");
        (await IsActiveAsync("s2")).Should().BeFalse();
    }

    [Fact]
    public async Task MaintainAsync_ShouldLetGoOfACallReleasedWithoutEnding()
    {
        var owner = CreateStore(Ttl);
        var released = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(released, CancellationToken.None);
        owner.OnReleasedByManager(released);

        await owner.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().BeNull();
        await AgeRowAsync("s1");
        await owner.MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("its owner still beats, but no longer owns it");
    }

    [Fact]
    public async Task MaintainAsync_ShouldKeepOwningACall_WhenItIsHeldAgainBeforeTheReleaseIsApplied()
    {
        var owner = CreateStore(Ttl);
        var first = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(first, CancellationToken.None);
        owner.OnReleasedByManager(first);
        var again = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(again, CancellationToken.None);

        await owner.MaintainAsync([again], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(owner.OwnerId);
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeTrue("the process that holds it again still beats");
    }

    [Fact]
    public async Task TwoStores_ShouldEndOnlyTheRowsOfTheOneThatStopped()
    {
        var stopped = CreateStore(Ttl);
        var beating = CreateStore(Ttl);
        var a = InState("a", CallSessionState.Connected);
        var b = InState("b", CallSessionState.Connected, "L2");
        await stopped.SaveAsync(a, CancellationToken.None);
        await beating.SaveAsync(b, CancellationToken.None);
        await stopped.MaintainAsync([a], CancellationToken.None);
        await beating.MaintainAsync([b], CancellationToken.None);
        // The stopped store's owner row is older than the expiry but younger than twice it.
        await AgeOwnerAsync(stopped.OwnerId, "45 seconds");
        await AgeRowAsync("a");
        await AgeRowAsync("b");

        await beating.MaintainAsync([b], CancellationToken.None);

        (await IsActiveAsync("a")).Should().BeFalse();
        (await IsActiveAsync("b")).Should().BeTrue();
        (await ScalarAsync<long>($"SELECT count(*) FROM {Owners} WHERE owner_id = '{stopped.OwnerId}'"))
            .Should().Be(1, "an owner row silent for less than twice the expiry is kept");
        await AgeOwnerAsync(stopped.OwnerId, "61 seconds");
        await beating.MaintainAsync([b], CancellationToken.None);
        (await ScalarAsync<long>($"SELECT count(*) FROM {Owners} WHERE owner_id = '{stopped.OwnerId}'"))
            .Should().Be(0, "an owner row silent for twice the expiry is deleted");
    }

    [Fact]
    public async Task MaintainAsync_ShouldDeleteOnlyEndedRowsOlderThanTheRetention()
    {
        var store = CreateStore(ttl: null, retention: TimeSpan.FromHours(1));
        await store.SaveAsync(InState("old-ended", CallSessionState.Completed), CancellationToken.None);
        await store.SaveAsync(InState("recent-ended", CallSessionState.Completed, "L2"), CancellationToken.None);
        await store.SaveAsync(InState("old-active", CallSessionState.Connected, "L3"), CancellationToken.None);
        await ExecAsync($"UPDATE {Table} SET completed_at = now() - interval '2 hours' WHERE session_id = 'old-ended'");
        await ExecAsync($"UPDATE {Table} SET completed_at = now() - interval '10 minutes' WHERE session_id = 'recent-ended'");
        await AgeRowAsync("old-active", "1 day");

        await store.MaintainAsync([], CancellationToken.None);

        (await store.GetAsync("old-ended", CancellationToken.None)).Should().BeNull();
        (await store.GetAsync("recent-ended", CancellationToken.None)).Should().NotBeNull();
        (await store.GetAsync("old-active", CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public void MaintenanceInterval_ShouldFollowTheOptions()
    {
        CreateStore(ttl: null).MaintenanceInterval.Should().BeNull();
        CreateStore(TimeSpan.FromMinutes(3)).MaintenanceInterval.Should().Be(TimeSpan.FromMinutes(1));
        CreateStore(ttl: null, retention: TimeSpan.FromMinutes(5)).MaintenanceInterval.Should().Be(TimeSpan.FromMinutes(1));
        CreateStore(ttl: null, retention: TimeSpan.FromHours(5)).MaintenanceInterval.Should().Be(TimeSpan.FromMinutes(30));
        CreateStore(ttl: null, retention: TimeSpan.FromDays(30)).MaintenanceInterval.Should().Be(TimeSpan.FromHours(1));
    }
}
