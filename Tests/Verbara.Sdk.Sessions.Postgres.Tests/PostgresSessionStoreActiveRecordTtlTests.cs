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
public sealed partial class PostgresSessionStoreActiveRecordTtlTests : IAsyncLifetime
{
    private const string Table = "ttl_sessions";
    private const string Owners = "ttl_sessions_owners";
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private readonly PostgresFixture _fixture;

    public PostgresSessionStoreActiveRecordTtlTests(PostgresFixture fixture) => _fixture = fixture;

    public async ValueTask InitializeAsync()
    {
        await _fixture.FlushAsync();
        foreach (var file in new[] { "001_create_sessions_table.sql", "002_add_session_owners.sql" })
        {
            foreach (var statement in await MigrationStatementsAsync(file, Table))
                await ExecAsync(statement);
        }

        await ExecAsync($"TRUNCATE {Table}; TRUNCATE {Owners};");
        await DropFailingWritesAsync();
        await DropGatedBeatsAsync();
        await DropGatedSavesAsync();
        await DropFailingBeatsAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// The statements of a shipped migration, for <paramref name="table"/>, each run on its own as psql runs a file:
    /// one that builds an index concurrently cannot run inside a transaction block.
    /// </summary>
    private static async Task<List<string>> MigrationStatementsAsync(string file, string table)
    {
        var sql = await File.ReadAllTextAsync(Path.Join(AppContext.BaseDirectory, "Migrations", file));
        var lines = sql.Split('\n').Where(static l => !l.TrimStart().StartsWith("--", StringComparison.Ordinal));
        return string.Join('\n', lines)
            .Replace("asterisk_call_sessions", table, StringComparison.Ordinal)
            .Replace("ix_asterisk_sessions_", $"ix_{table}_", StringComparison.Ordinal)
            .Split(';')
            .Select(static st => st.Trim())
            .Where(static st => st.Length > 0)
            .ToList();
    }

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

    /// <summary>The metadata key the matrices give each incarnation of a call, so a test can tell whose snapshot a row holds.</summary>
    private const string IncarnationKey = "incarnation";

    private Task<string?> StoredIncarnationAsync(string sessionId) =>
        ScalarAsync<string>($"SELECT snapshot -> 'metadata' ->> '{IncarnationKey}' FROM {Table} WHERE session_id = '{sessionId}'");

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

    private const string GatedBeat = "ttl_gated_beat";

    /// <summary>
    /// Makes every write of an owner row (of <paramref name="ownerId"/> alone, when given) wait on
    /// <see cref="WriteGate"/> (at once when no test holds it), then go through: a test holding the gate holds a run's
    /// beat in flight.
    /// </summary>
    private Task GateBeatsAsync(string? ownerId = null) => ExecAsync($"""
        CREATE OR REPLACE FUNCTION {GatedBeat}() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          PERFORM pg_advisory_lock_shared({WriteGate});
          PERFORM pg_advisory_unlock_shared({WriteGate});
          RETURN NEW;
        END $f$;
        CREATE TRIGGER {GatedBeat} BEFORE INSERT OR UPDATE ON {Owners} FOR EACH ROW
          {(ownerId is null ? "" : $"WHEN (NEW.owner_id = '{ownerId}')")} EXECUTE FUNCTION {GatedBeat}();
        """);

    private Task DropGatedBeatsAsync() => ExecAsync(
        $"DROP TRIGGER IF EXISTS {GatedBeat} ON {Owners}; DROP FUNCTION IF EXISTS {GatedBeat}();");

    private const string FailingBeat = "ttl_failing_beat";

    /// <summary>Makes every write of an owner row fail, as a database that refuses a store's beats would.</summary>
    private Task FailBeatsAsync() => ExecAsync($"""
        CREATE OR REPLACE FUNCTION {FailingBeat}() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          RAISE EXCEPTION 'test: this beat fails';
        END $f$;
        CREATE TRIGGER {FailingBeat} BEFORE INSERT OR UPDATE ON {Owners} FOR EACH ROW EXECUTE FUNCTION {FailingBeat}();
        """);

    private Task DropFailingBeatsAsync() => ExecAsync(
        $"DROP TRIGGER IF EXISTS {FailingBeat} ON {Owners}; DROP FUNCTION IF EXISTS {FailingBeat}();");

    private const string GatedSave = "ttl_gated_save";

    /// <summary>The metadata key whose value "1" makes a save of this test's table wait on the gate.</summary>
    private const string GateKey = "test-gate";

    /// <summary>
    /// Makes every save whose snapshot carries <see cref="GateKey"/> = "1" wait on <see cref="WriteGate"/> before it
    /// writes, then go through: a test holding the gate holds that save numbered but not landed.
    /// </summary>
    private Task GateMarkedSavesAsync() => ExecAsync($"""
        CREATE OR REPLACE FUNCTION {GatedSave}() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          PERFORM pg_advisory_lock_shared({WriteGate});
          PERFORM pg_advisory_unlock_shared({WriteGate});
          RETURN NEW;
        END $f$;
        CREATE TRIGGER {GatedSave} BEFORE INSERT ON {Table} FOR EACH ROW
          WHEN (NEW.snapshot -> 'metadata' ->> '{GateKey}' = '1') EXECUTE FUNCTION {GatedSave}();
        """);

    private Task DropGatedSavesAsync() => ExecAsync(
        $"DROP TRIGGER IF EXISTS {GatedSave} ON {Table}; DROP FUNCTION IF EXISTS {GatedSave}();");

    /// <summary>Returns once a statement on another connection waits on a row lock of this test's table.</summary>
    private async Task WaitForAStatementOnARowLockAsync(string startsWith)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await ScalarAsync<long>(
                    $"SELECT count(*) FROM pg_stat_activity WHERE pid <> pg_backend_pid() AND wait_event_type = 'Lock' AND query LIKE '{startsWith}%'") > 0)
                return;
            await Task.Delay(10); // fence-allow: LOOP-DRIVER — polls pg_stat_activity until the statement waits on the row lock; 500 rounds bound the loop
        }

        throw new TimeoutException("no statement waited on a row lock");
    }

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

    /// <summary>Returns once the owner row of <paramref name="ownerId"/> is older than the expiry.</summary>
    private async Task WaitUntilOwnerIsOlderThanTheTtlAsync(string ownerId)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await ScalarAsync<bool>(
                    $"SELECT alive_at < now() - interval '{(int)Ttl.TotalSeconds} seconds' FROM {Owners} WHERE owner_id = '{ownerId}'"))
                return;
            await Task.Delay(10); // fence-allow: LOOP-DRIVER — polls the owner row's age until it passes the expiry; 500 rounds bound the loop
        }

        throw new TimeoutException("the owner row did not pass the expiry");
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
    public async Task MaintainAsync_ShouldSaveItsHeldSessionsAgain_WhenItsOwnerRowIsStillThereButOlderThanTheTtl()
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        await owner.MaintainAsync([held], CancellationToken.None);
        // Older than the expiry, younger than twice it: the owner row is kept, and it no longer vouches for the rows.
        await AgeOwnerAsync(owner.OwnerId, "45 seconds");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("another store's sweep ended it");
        (await ScalarAsync<long>($"SELECT count(*) FROM {Owners} WHERE owner_id = '{owner.OwnerId}'")).Should().Be(1);

        await owner.MaintainAsync([held], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue("a beat that finds its owner row older than the ttl was taken for dead");
    }

    [Fact]
    public async Task MaintainAsync_ShouldSaveItsHeldSessionsAgain_WhenAnotherStoreEndedThemWhileItsLateBeatWasInFlight()
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        await owner.MaintainAsync([held], CancellationToken.None);
        await AgeRowAsync("s1");
        // Late but not dead when its beat starts: under the expiry then, over it a moment later.
        await AgeOwnerAsync(owner.OwnerId, "29 seconds");
        await GateBeatsAsync(owner.OwnerId);

        Task run;
        var gate = await HoldWriteGateAsync();
        try
        {
            run = owner.MaintainAsync([held], CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            await WaitUntilOwnerIsOlderThanTheTtlAsync(owner.OwnerId);
            // The other store does not see the beat in flight: the owner row it reads is past the expiry.
            await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
            (await IsActiveAsync("s1")).Should().BeFalse("the other store's sweep read the owner row before the beat landed");
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await run;
        await DropGatedBeatsAsync();

        (await IsActiveAsync("s1")).Should().BeTrue(
            "a beat late enough that a sweep running while it is in flight can take its store for dead writes the held calls again");
    }

    [Fact]
    public async Task MaintainAsync_ShouldNotEndARow_WhenItsOwnerBeatsBetweenTheReadAndTheEnd()
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        await owner.MaintainAsync([held], CancellationToken.None);
        await AgeOwnerAsync(owner.OwnerId, "45 seconds");
        await AgeRowAsync("s1");
        var sweeper = CreateStore(Ttl);
        var hookRan = false;
        sweeper.SweepEndHook = async () =>
        {
            hookRan = true;
            // A beat lands after the sweep read the row, and its run writes nothing (it judged its store alive).
            await ExecAsync($"UPDATE {Owners} SET alive_at = now() WHERE owner_id = '{owner.OwnerId}'");
        };

        await sweeper.MaintainAsync([], CancellationToken.None);

        hookRan.Should().BeTrue();
        (await IsActiveAsync("s1")).Should().BeTrue("the owner beats again by the time the sweep ends the row");
    }

    [Fact]
    public async Task Migration002_ShouldNotBlockSaves_WhileItsIndexBuildWaitsForAnOpenTransaction()
    {
        const string table = "mig_sessions";
        await ExecAsync($"DROP TABLE IF EXISTS {table}; DROP TABLE IF EXISTS {table}_owners;");
        foreach (var statement in await MigrationStatementsAsync("001_create_sessions_table.sql", table))
            await ExecAsync(statement);
        var migration = await MigrationStatementsAsync("002_add_session_owners.sql", table);
        var index = migration.Single(static st => st.Contains("ix_mig_sessions_completed_at", StringComparison.Ordinal));
        foreach (var statement in migration.Where(st => !ReferenceEquals(st, index)))
            await ExecAsync(statement);

        const string insert = "INSERT INTO mig_sessions (session_id, linked_id, server_id, state, direction, created_at, updated_at, snapshot) VALUES ";
        await using var open = await _fixture.DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var tx = await open.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var cmd = new NpgsqlCommand(insert + "('open', 'L1', 'a', 1, 0, now(), now(), '{}')", open, tx))
            await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        var build = ExecAsync(index);
        try
        {
            await WaitForAStatementOnARowLockAsync("CREATE INDEX");

            // A save while the build waits on the open transaction: it goes through, as on a live table.
            var save = async () =>
            {
                await using var conn = await _fixture.DataSource.OpenConnectionAsync();
                await using var cmd = new NpgsqlCommand(
                    "SET statement_timeout = '3s'; " + insert + "('save', 'L2', 'a', 1, 0, now(), now(), '{}')", conn);
                await cmd.ExecuteNonQueryAsync();
            };
            await save.Should().NotThrowAsync("building the index must not hold the lock that stops writes");
        }
        finally
        {
            await tx.CommitAsync(TestContext.Current.CancellationToken);
            await build;
        }

        (await ScalarAsync<bool>(
                "SELECT indisvalid FROM pg_index WHERE indexrelid = 'ix_mig_sessions_completed_at'::regclass"))
            .Should().BeTrue();
        await ExecAsync($"DROP TABLE {table}; DROP TABLE {table}_owners;");
    }

    [Fact]
    public async Task MaintainAsync_ShouldNotLetGoOfARow_WhenAnotherStoreOwnsItNow()
    {
        var first = CreateStore(Ttl);
        var second = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await first.SaveAsync(call, CancellationToken.None);
        // The call moved: another process's store saved it, so the row is that store's.
        await second.SaveAsync(call, CancellationToken.None);
        first.OnReleasedByManager(call);

        await first.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(second.OwnerId, "a store lets go only of a row it owns");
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
    public async Task MaintainAsync_ShouldSaveItsHeldSessionsAgain_WhenAnotherStoreEndedThemBeforeItsFirstBeat()
    {
        // The host arms the store before its first run goes out, so a save can carry the owner id before any beat.
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        await AgeRowAsync("s1");
        var other = CreateStore(Ttl);
        await other.MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("its owner row was never written, so another store's sweep ended it");

        await owner.MaintainAsync([held], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue("the owner's first beat found no owner row and wrote its calls again");
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(owner.OwnerId);
        await owner.MaintainAsync([held], CancellationToken.None);
        await AgeRowAsync("s1");
        await other.MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeTrue("a quiet call of a process that beats stays active past the ttl");
    }

    /// <summary>
    /// The other ways a process's first successful beat can come after another store ended its call: its first run's
    /// beat failed (the owner row was never written), or that beat went through and the recovery write failed.
    /// </summary>
    [Theory]
    [InlineData("beat-failed")]
    [InlineData("recovery-write-failed")]
    public async Task MaintainAsync_ShouldSaveItsHeldSessionsAgain_WhenAnotherStoreEndedThemBeforeItsFirstSuccessfulRun(
        string life)
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        if (life == "beat-failed")
        {
            await FailBeatsAsync();
            var failedBeat = async () => await owner.MaintainAsync([held], CancellationToken.None);
            await failedBeat.Should().ThrowAsync<PostgresException>();
            await DropFailingBeatsAsync();
        }

        await AgeRowAsync("s1");
        var other = CreateStore(Ttl);
        await other.MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse($"{life}: its owner row was never written, so another store ended it");
        if (life == "recovery-write-failed")
        {
            await FailWritesAsync("OLD.completed_at IS NOT NULL AND NEW.completed_at IS NULL");
            var failedRecovery = async () => await owner.MaintainAsync([held], CancellationToken.None);
            await failedRecovery.Should().ThrowAsync<PostgresException>("the first beat asks for the recovery write");
            await DropFailingWritesAsync();
            (await IsActiveAsync("s1")).Should().BeFalse();
        }

        await owner.MaintainAsync([held], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue($"{life}: the first successful run writes the held calls again");
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(owner.OwnerId);
        await owner.MaintainAsync([held], CancellationToken.None);
        await AgeRowAsync("s1");
        await other.MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeTrue($"{life}: a quiet call of a process that beats stays active past the ttl");
    }

    /// <summary>
    /// A beat the server committed and whose answer the client lost (a broken connection after the commit, or a client
    /// timeout while the statement completed): the owner row is fresh again, so the next beat reads fresh. The run that
    /// lost the answer may have been the one that would have said the store was taken for dead, whether it was the
    /// store's first beat or a later one after it went stale.
    /// </summary>
    [Theory]
    [InlineData("first-beat")]
    [InlineData("beaten-then-stale")]
    public async Task MaintainAsync_ShouldSaveItsHeldSessionsAgain_WhenTheBeatThatFoundItStaleCommittedButFailedToAnswer(
        string life)
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        if (life == "beaten-then-stale")
        {
            await owner.MaintainAsync([held], CancellationToken.None);
            await AgeOwnerAsync(owner.OwnerId, "1 hour");
        }

        await AgeRowAsync("s1");
        var other = CreateStore(Ttl);
        await other.MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse($"{life}: another store's sweep ended it");
        var answers = 0;
        owner.BeatAnsweredHook = () => Interlocked.Increment(ref answers) == 1
            ? throw new IOException("test: the beat was committed and its answer was lost")
            : ValueTask.CompletedTask;

        var lost = async () => await owner.MaintainAsync([held], CancellationToken.None);

        await lost.Should().ThrowAsync<IOException>();
        (await ScalarAsync<bool>($"SELECT alive_at > now() - interval '5 seconds' FROM {Owners} WHERE owner_id = '{owner.OwnerId}'"))
            .Should().BeTrue($"{life}: the server committed the beat whose answer was lost");
        (await IsActiveAsync("s1")).Should().BeFalse();

        await owner.MaintainAsync([held], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue(
            $"{life}: a beat that did not answer may have used up the stale reading, so the next run writes the held calls again");
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(owner.OwnerId);
        await AgeRowAsync("s1");
        await other.MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeTrue($"{life}: a quiet call of a process that beats stays active past the ttl");
    }

    [Fact]
    public async Task MaintainAsync_ShouldWriteNoSession_WhenItsFirstBeatHoldsNoLiveCall()
    {
        var owner = CreateStore(Ttl);

        await owner.MaintainAsync([InState("s1", CallSessionState.Completed)], CancellationToken.None);

        (await ScalarAsync<long>($"SELECT count(*) FROM {Table}"))
            .Should().Be(0, "the first beat writes the held live calls again, and an ended call is not one");
        (await ScalarAsync<long>($"SELECT count(*) FROM {Owners} WHERE owner_id = '{owner.OwnerId}'")).Should().Be(1);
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
    public async Task MaintainAsync_ShouldLetGoOfACall_WhenItIsReleasedWhileTheBeatIsInFlight()
    {
        var owner = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(call, CancellationToken.None);
        await owner.MaintainAsync([call], CancellationToken.None);
        await GateBeatsAsync();

        Task run;
        var gate = await HoldWriteGateAsync();
        try
        {
            // The run was handed the held sessions before its beat: the call is in that list.
            run = owner.MaintainAsync([call], CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            // Released while that run's beat is in flight: the list the run holds is older than the release.
            owner.OnReleasedByManager(call);
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await run;
        await DropGatedBeatsAsync();

        await owner.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().BeNull("a release newer than the held list a run was handed is not undone by that list");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("its owner still beats, but no longer owns it");
    }

    [Fact]
    public async Task MaintainAsync_ShouldLetGoOfACall_WhenItIsReleasedWhileTheHeldSessionsAreRead()
    {
        var owner = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(call, CancellationToken.None);
        await owner.MaintainAsync([call], CancellationToken.None);

        // The release lands while the run reads what the manager holds, and that read still sees the call.
        await owner.MaintainAsync(() =>
        {
            owner.OnReleasedByManager(call);
            return [call];
        }, CancellationToken.None);
        await owner.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().BeNull("a read that started before the release cannot say the call is held again");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("its owner still beats, but no longer owns it");
    }

    [Fact]
    public async Task MaintainAsync_ShouldKeepOwningACall_WhenItIsReconstructedAndSavedWhileTheBeatIsInFlight()
    {
        var owner = CreateStore(Ttl);
        var first = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(first, CancellationToken.None);
        await owner.MaintainAsync([first], CancellationToken.None);
        owner.OnReleasedByManager(first);
        await GateBeatsAsync();

        Task run;
        var gate = await HoldWriteGateAsync();
        try
        {
            // The run reads the held calls after the release, and the manager holds none: the release is the run's.
            run = owner.MaintainAsync([], CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            // While that run's beat is in flight the call is reconstructed under the same session id and saved.
            await owner.SaveAsync(InState("s1", CallSessionState.Connected), CancellationToken.None);
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await run;
        await DropGatedBeatsAsync();

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(owner.OwnerId, "a save newer than the release keeps the row its saver's");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeTrue("the process that holds the call again still beats");
    }

    [Fact]
    public async Task MaintainAsync_ShouldLetGoOfACall_WhenItIsReleasedWhileItsRecoveryIsInFlight()
    {
        var owner = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(call, CancellationToken.None);
        await owner.MaintainAsync([call], CancellationToken.None);
        // Taken for dead: the next run's beat finds its owner row stale and writes the held calls again.
        await AgeOwnerAsync(owner.OwnerId, "1 hour");
        await GateBeatsAsync();

        Task run;
        var gate = await HoldWriteGateAsync();
        try
        {
            // The run reads the held calls, the call among them, and its beat is held in flight.
            run = owner.MaintainAsync(() => [call], CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            // Released before the recovery writes the stale read again.
            owner.OnReleasedByManager(call);
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await run;
        await DropGatedBeatsAsync();
        await owner.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().BeNull("a recovery that writes a read older than the release does not out-number the release");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("its owner still beats, but no longer owns it");
    }

    [Fact]
    public async Task MaintainAsync_ShouldNotReopenACall_WhenItEndsWhileItsRecoveryWriteIsInFlight()
    {
        var owner = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(call, CancellationToken.None);
        await owner.MaintainAsync([call], CancellationToken.None);
        // Taken for dead: the next run's beat finds its owner row stale and writes the held calls again.
        await AgeOwnerAsync(owner.OwnerId, "1 hour");
        await GateMarkedSavesAsync();

        Task run;
        var gate = await HoldWriteGateAsync();
        try
        {
            // The recovery takes the live call's snapshot, and its statement is held on the gate before it writes.
            call.SetMetadata(GateKey, "1");
            run = owner.MaintainAsync([call], CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            call.SetMetadata(GateKey, "0");
            // Meanwhile the call ends, and the manager's save of its ending commits.
            call.HangupCause = HangupCause.NormalClearing;
            call.Transition(CallSessionState.Completed);
            await owner.SaveAsync(call, CancellationToken.None);
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await run;
        await DropGatedSavesAsync();

        (await IsActiveAsync("s1")).Should().BeFalse(
            "a recovery whose snapshot was taken before the call ended does not reopen the call's ending");
        (await ScalarAsync<short>($"SELECT state FROM {Table} WHERE session_id = 's1'"))
            .Should().Be((short)CallSessionState.Completed);
        (await owner.GetAsync("s1", CancellationToken.None))!.HangupCause.Should().Be(HangupCause.NormalClearing);
    }

    [Fact]
    public async Task MaintainAsync_ShouldNotReopenACall_WhenAnotherStoreSavedItsEnding()
    {
        var owner = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(held, CancellationToken.None);
        await owner.MaintainAsync([held], CancellationToken.None);
        await AgeOwnerAsync(owner.OwnerId, "1 hour");
        // The call's ending, written by another process's store while this one was taken for dead.
        await CreateStore(Ttl).SaveAsync(InState("s1", CallSessionState.Completed), CancellationToken.None);

        await owner.MaintainAsync([held], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeFalse("a recovery writes again a row a sweep ended, never a call's ending");
        (await ScalarAsync<short>($"SELECT state FROM {Table} WHERE session_id = 's1'"))
            .Should().Be((short)CallSessionState.Completed);
    }

    /// <summary>
    /// A store that saved and beat for <c>s1</c> (its call carries incarnation "a") and is then taken for dead: its
    /// owner row is an hour old, so its next run writes the calls it holds again.
    /// </summary>
    private async Task<(PostgresSessionStore Store, CallSession Held)> StoreTakenForDeadAsync()
    {
        var store = CreateStore(Ttl);
        var held = Incarnation("a");
        await store.SaveAsync(held, CancellationToken.None);
        await store.MaintainAsync([held], CancellationToken.None);
        await AgeOwnerAsync(store.OwnerId, "1 hour");
        return (store, held);
    }

    /// <summary>A live call <c>s1</c> carrying <paramref name="incarnation"/>, so a test can tell whose snapshot a row holds.</summary>
    private static CallSession Incarnation(string incarnation)
    {
        var call = InState("s1", CallSessionState.Connected);
        call.SetMetadata(IncarnationKey, incarnation);
        return call;
    }

    private Task<string?> OwnerIdAsync(string sessionId) =>
        ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = '{sessionId}'");

    /// <summary>
    /// The failover order: store A is taken for dead, store B (which beats) rebuilds the call under the same session id
    /// and saves it, then A comes back with the call still held and runs. A quiet call's row is older than the ttl
    /// while B beats; only B's owner row says it is B's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaintainAsync_ShouldNotOverwriteARow_WhenAnotherLiveStoreSavedItBeforeTheRecoverysRead(bool quiet)
    {
        var (first, held) = await StoreTakenForDeadAsync();
        var second = CreateStore(Ttl);
        await second.MaintainAsync([], CancellationToken.None);
        await second.SaveAsync(Incarnation("b"), CancellationToken.None);
        if (quiet) await AgeRowAsync("s1");

        await first.MaintainAsync([held], CancellationToken.None);

        (await OwnerIdAsync("s1")).Should().Be(second.OwnerId, $"quiet={quiet}: the row is the live store's that saved it");
        (await StoredIncarnationAsync("s1")).Should().Be("b", $"quiet={quiet}: a recovery never writes over a live store's row");
        (await IsActiveAsync("s1")).Should().BeTrue();
    }

    /// <summary>The audit's order: B's save commits after A's run read the calls it holds and before A's statement runs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaintainAsync_ShouldNotOverwriteARow_WhenAnotherLiveStoreSavedItAfterTheRecoverysRead(bool quiet)
    {
        var (first, held) = await StoreTakenForDeadAsync();
        var second = CreateStore(Ttl);
        await second.MaintainAsync([], CancellationToken.None);
        await GateMarkedSavesAsync();

        Task run;
        var gate = await HoldWriteGateAsync();
        try
        {
            held.SetMetadata(GateKey, "1");
            run = first.MaintainAsync([held], CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            held.SetMetadata(GateKey, "0");
            await second.SaveAsync(Incarnation("b"), CancellationToken.None);
            if (quiet) await AgeRowAsync("s1");
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await run;
        await DropGatedSavesAsync();

        (await OwnerIdAsync("s1")).Should().Be(second.OwnerId, $"quiet={quiet}: the row is the live store's that saved it");
        (await StoredIncarnationAsync("s1")).Should().Be("b", $"quiet={quiet}: a recovery never writes over a live store's row");
        (await IsActiveAsync("s1")).Should().BeTrue();
    }

    [Fact]
    public async Task MaintainAsync_ShouldNotOverwriteARow_WhenAnotherStoreSavedItBeforeItsFirstBeat()
    {
        var (first, held) = await StoreTakenForDeadAsync();
        // Armed by its host, not beaten yet: its save carries its owner id while no owner row says it is alive.
        var second = CreateStore(Ttl);
        await second.SaveAsync(Incarnation("b"), CancellationToken.None);

        await first.MaintainAsync([held], CancellationToken.None);

        (await OwnerIdAsync("s1")).Should().Be(second.OwnerId, "a row saved less than a ttl ago is not taken from its store");
        (await StoredIncarnationAsync("s1")).Should().Be("b");
    }

    [Fact]
    public async Task MaintainAsync_ShouldNotEndALiveStoresRow_AfterAStoreTakenForDeadRecoveredAndStopped()
    {
        var (first, held) = await StoreTakenForDeadAsync();
        var second = CreateStore(Ttl);
        await second.MaintainAsync([], CancellationToken.None);
        var rebuilt = Incarnation("b");
        await second.SaveAsync(rebuilt, CancellationToken.None);
        await AgeRowAsync("s1");
        await first.MaintainAsync([held], CancellationToken.None);

        // The first store stops for good; the second keeps beating with its quiet call.
        await AgeOwnerAsync(first.OwnerId, "1 hour");
        await AgeRowAsync("s1");
        await second.MaintainAsync([rebuilt], CancellationToken.None);
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue("the store that holds the call still beats, so no sweep ends its row");
        (await OwnerIdAsync("s1")).Should().Be(second.OwnerId);
    }

    [Fact]
    public async Task MaintainAsync_ShouldLeaveARowEndedAsExpired_ToTheLiveStoreThatOwnsIt()
    {
        var (first, heldFirst) = await StoreTakenForDeadAsync();
        var second = CreateStore(Ttl);
        await second.MaintainAsync([], CancellationToken.None);
        var heldSecond = Incarnation("b");
        await second.SaveAsync(heldSecond, CancellationToken.None);
        // The second store is late too: a sweep ends its row and keeps its owner id on it.
        await AgeOwnerAsync(second.OwnerId, "1 hour");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        (await IsActiveAsync("s1")).Should().BeFalse("another store's sweep ended it");

        // The second store beats again; before its own recovery writes, the first store's run goes.
        bool? activeAfterFirst = null;
        string? ownerAfterFirst = null;
        second.BeatAnsweredHook = async () =>
        {
            second.BeatAnsweredHook = null;
            await first.MaintainAsync([heldFirst], CancellationToken.None);
            activeAfterFirst = await IsActiveAsync("s1");
            ownerAfterFirst = await OwnerIdAsync("s1");
        };
        await second.MaintainAsync([heldSecond], CancellationToken.None);

        activeAfterFirst.Should().BeFalse("a row ended as expired under a store that beats is left to that store's recovery");
        ownerAfterFirst.Should().Be(second.OwnerId);
        (await IsActiveAsync("s1")).Should().BeTrue("the store that owns the row writes it again");
        (await OwnerIdAsync("s1")).Should().Be(second.OwnerId);
        (await StoredIncarnationAsync("s1")).Should().Be("b");
    }

    /// <summary>
    /// The other store stopped: its owner row is missing (it never beat) or older than the ttl, and its row was saved
    /// more than a ttl ago, or a sweep ended it. A recovery takes such a row, as a sweep would.
    /// </summary>
    [Theory]
    [InlineData("owner-missing")]
    [InlineData("owner-stale")]
    [InlineData("ended-under-dead-owner")]
    public async Task MaintainAsync_ShouldTakeARow_WhenItsOtherOwnerStoppedBeating(string life)
    {
        var (first, held) = await StoreTakenForDeadAsync();
        var second = CreateStore(Ttl);
        if (life != "owner-missing") await second.MaintainAsync([], CancellationToken.None);
        await second.SaveAsync(Incarnation("b"), CancellationToken.None);
        await AgeRowAsync("s1");
        if (life == "owner-stale") await AgeOwnerAsync(second.OwnerId, "45 seconds");
        if (life == "ended-under-dead-owner")
        {
            await AgeOwnerAsync(second.OwnerId, "1 hour");
            await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
            (await IsActiveAsync("s1")).Should().BeFalse($"{life}: another store's sweep ended it");
        }

        await first.MaintainAsync([held], CancellationToken.None);

        (await IsActiveAsync("s1")).Should().BeTrue($"{life}: the store that holds the call writes it again");
        (await OwnerIdAsync("s1")).Should().Be(first.OwnerId, $"{life}");
        (await StoredIncarnationAsync("s1")).Should().Be("a", $"{life}");
    }

    /// <summary>
    /// The same question when the save is the store's own recovery write (Q) of a stale read: a run of a store taken
    /// for dead reads the held calls (H), writes them again after its beat (Q), then writes its releases (U), so H, Q
    /// and U keep that order and the manager's release notice (R) takes one of 4 places. Each runs for the old
    /// incarnation (released, never held again) and the new one (R is followed at once by the reconstruction and its
    /// save under the same session id). Steps between H and Q run while the beat is held, steps between Q and U in
    /// <see cref="PostgresSessionStore.ReleaseWriteHook"/>. Then the same settle as the order matrix.
    /// </summary>
    [Theory]
    [InlineData("old", "R H Q U", "cleared")]
    [InlineData("old", "H R Q U", "cleared")]
    [InlineData("old", "H Q R U", "cleared")]
    [InlineData("old", "H Q U R", "cleared")]
    [InlineData("new", "R H Q U", "kept")]
    [InlineData("new", "H R Q U", "kept")]
    [InlineData("new", "H Q R U", "kept")]
    [InlineData("new", "H Q U R", "kept")]
    public Task MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_InEveryOrderOfReleaseReadRecoveryAndWrite(
        string incarnation, string order, string expected) =>
        RecoveryMatrixAsync(incarnation, order, expected, beatFirst: true);

    /// <summary>
    /// The recovery matrix for a store whose run is its first: it saved the call but never beat, so the run's beat finds
    /// no owner row and writes its read again (Q) as a store taken for dead does.
    /// </summary>
    [Theory]
    [InlineData("old", "R H Q U", "cleared")]
    [InlineData("old", "H R Q U", "cleared")]
    [InlineData("old", "H Q R U", "cleared")]
    [InlineData("old", "H Q U R", "cleared")]
    [InlineData("new", "R H Q U", "kept")]
    [InlineData("new", "H R Q U", "kept")]
    [InlineData("new", "H Q R U", "kept")]
    [InlineData("new", "H Q U R", "kept")]
    public Task MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_InEveryOrderOfReleaseReadRecoveryAndWrite_WhenTheStoreNeverBeat(
        string incarnation, string order, string expected) =>
        RecoveryMatrixAsync(incarnation, order, expected, beatFirst: false);

    /// <summary>
    /// The never-beat recovery matrix with the row ended before the run: once the steps before the read (H) have run,
    /// the row is aged and another store's sweep ends it, so the first beat's recovery writes again a row a sweep ended,
    /// while the release lands in each of its 4 places.
    /// </summary>
    [Theory]
    [InlineData("old", "R H Q U", "cleared")]
    [InlineData("old", "H R Q U", "cleared")]
    [InlineData("old", "H Q R U", "cleared")]
    [InlineData("old", "H Q U R", "cleared")]
    [InlineData("new", "R H Q U", "kept")]
    [InlineData("new", "H R Q U", "kept")]
    [InlineData("new", "H Q R U", "kept")]
    [InlineData("new", "H Q U R", "kept")]
    public Task MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_InEveryOrderOfReleaseReadRecoveryAndWrite_WhenTheStoreNeverBeatAndItsRowWasEnded(
        string incarnation, string order, string expected) =>
        RecoveryMatrixAsync(incarnation, order, expected, beatFirst: false, sweptFirst: true);

    private async Task RecoveryMatrixAsync(
        string incarnation, string order, string expected, bool beatFirst, bool sweptFirst = false)
    {
        var owner = CreateStore(Ttl);
        var oldCall = InState("s1", CallSessionState.Connected);
        var newCall = InState("s1", CallSessionState.Connected);
        oldCall.SetMetadata(IncarnationKey, "old");
        newCall.SetMetadata(IncarnationKey, "new");
        await owner.SaveAsync(oldCall, CancellationToken.None);
        if (beatFirst) await owner.MaintainAsync([oldCall], CancellationToken.None);
        var label = beatFirst ? "recovery" : sweptFirst ? "recovery, never beat, swept first," : "recovery, never beat,";
        var reconstructs = incarnation == "new";
        var released = false;

        IReadOnlyList<CallSession> Held() => released ? (reconstructs ? [newCall] : []) : [oldCall];

        async Task ReleaseAsync()
        {
            released = true;
            owner.OnReleasedByManager(oldCall);
            if (reconstructs) await owner.SaveAsync(newCall, CancellationToken.None);
        }

        var steps = order.Split(' ');
        var read = Array.IndexOf(steps, "H");
        var recovery = Array.IndexOf(steps, "Q");
        var write = Array.IndexOf(steps, "U");
        foreach (var _ in steps[..read]) await ReleaseAsync();
        if (sweptFirst)
        {
            await AgeRowAsync("s1");
            await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
            (await IsActiveAsync("s1")).Should().BeFalse($"{label} {incarnation} {order}: another store's sweep ended the row");
        }

        if (beatFirst) await AgeOwnerAsync(owner.OwnerId, "1 hour");
        owner.ReleaseWriteHook = async () =>
        {
            foreach (var _ in steps[(recovery + 1)..write]) await ReleaseAsync();
        };
        await GateBeatsAsync();
        Task run;
        var gate = await HoldWriteGateAsync();
        try
        {
            run = owner.MaintainAsync(() => Held(), CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            foreach (var _ in steps[(read + 1)..recovery]) await ReleaseAsync();
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await run;
        await DropGatedBeatsAsync();
        owner.ReleaseWriteHook = null;
        foreach (var _ in steps[(write + 1)..]) await ReleaseAsync();
        await owner.MaintainAsync(Held(), CancellationToken.None);

        var ownerId = await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'");
        var stored = await StoredIncarnationAsync("s1");
        var activeBeforeSettle = await IsActiveAsync("s1");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        var active = await IsActiveAsync("s1");

        if (expected == "kept")
        {
            ownerId.Should().Be(owner.OwnerId, $"{label} {incarnation} {order}: the process holds the call again");
            stored.Should().Be("new", $"{label} {incarnation} {order}: the row holds the call the process holds, not the one it released");
            active.Should().BeTrue($"{label} {incarnation} {order}: the process that holds the call still beats");
        }
        else
        {
            // A row the sweep ended and nothing wrote again keeps the owner it had: only an active row is let go of.
            if (!sweptFirst || activeBeforeSettle)
                ownerId.Should().BeNull($"{label} {incarnation} {order}: the process no longer holds the call");
            active.Should().BeFalse($"{label} {incarnation} {order}: nobody owns the row once it is older than the ttl");
        }
    }

    /// <summary>
    /// A save numbered before the release notice that lands only after the run's release write: for the old
    /// incarnation a late save of the call, followed by the manager's second notice once it has landed; for the new
    /// one the reconstruction made between the manager's removal of the old call and its notice, which the run's read
    /// holds. The save waits on a gate between its number and its write.
    /// </summary>
    [Theory]
    [InlineData("old", "cleared")]
    [InlineData("new", "kept")]
    public async Task MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_WhenASaveNumberedBeforeTheReleaseLandsAfterItsWrite(
        string incarnation, string expected)
    {
        var owner = CreateStore(Ttl);
        var oldCall = InState("s1", CallSessionState.Connected);
        var newCall = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(oldCall, CancellationToken.None);
        await owner.MaintainAsync([oldCall], CancellationToken.None);
        var reconstructs = incarnation == "new";
        var saving = reconstructs ? newCall : oldCall;
        await GateMarkedSavesAsync();

        Task save;
        var gate = await HoldWriteGateAsync();
        try
        {
            // The save takes its number when it is called; the gate holds its write.
            saving.SetMetadata(GateKey, "1");
            save = owner.SaveAsync(saving, CancellationToken.None).AsTask();
            saving.SetMetadata(GateKey, "0");
            await WaitForAWriteOnTheGateAsync();
            owner.OnReleasedByManager(oldCall);
            // A run reads what the manager holds and writes its releases while the save is still held.
            await owner.MaintainAsync(reconstructs ? [newCall] : [], CancellationToken.None);
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await save;
        await DropGatedSavesAsync();
        // The manager checks again after a save of a call it released meanwhile, and tells the store once more.
        if (!reconstructs) owner.OnReleasedByManager(oldCall);
        await owner.MaintainAsync(reconstructs ? [newCall] : [], CancellationToken.None);

        var ownerId = await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        var active = await IsActiveAsync("s1");

        if (expected == "kept")
        {
            ownerId.Should().Be(owner.OwnerId, $"split {incarnation}: the process holds the call again");
            active.Should().BeTrue($"split {incarnation}: the process that holds the call still beats");
        }
        else
        {
            ownerId.Should().BeNull($"split {incarnation}: the process no longer holds the call");
            active.Should().BeFalse($"split {incarnation}: nobody owns the row once it is older than the ttl");
        }
    }

    /// <summary>
    /// Every order of the four steps that decide whether a released call's row keeps its owner: the manager's release
    /// notice (R), a run's read of the held calls (H), an armed save of the call (S) and that run's release write (U).
    /// H comes before U in one run, so 4!/2 = 12 orders, each run once with the save made by the call's old incarnation
    /// (a late save of the call released; the manager tells the store again after such a save) and once by its new one
    /// (the same session id reconstructed and held again). Steps before H run before the run, steps between H and U
    /// while its beat is held in flight, steps after U after it; one more run then reads what the manager holds at the
    /// end, the row is aged past the ttl and another store sweeps. <see cref="OrderMatrix_ShouldListEveryOrderOnce"/>
    /// checks the list is whole.
    /// </summary>
    [Theory]
    [InlineData("old", "R S H U", "cleared")]
    [InlineData("old", "S R H U", "cleared")]
    [InlineData("old", "R H S U", "cleared")]
    [InlineData("old", "S H R U", "cleared")]
    [InlineData("old", "H R S U", "cleared")]
    [InlineData("old", "H S R U", "cleared")]
    [InlineData("old", "R H U S", "cleared")]
    [InlineData("old", "S H U R", "cleared")]
    [InlineData("old", "H R U S", "cleared")]
    [InlineData("old", "H S U R", "cleared")]
    [InlineData("old", "H U R S", "cleared")]
    [InlineData("old", "H U S R", "cleared")]
    [InlineData("new", "R S H U", "kept")]
    [InlineData("new", "S R H U", "kept")]
    [InlineData("new", "R H S U", "kept")]
    [InlineData("new", "S H R U", "kept")]
    [InlineData("new", "H R S U", "kept")]
    [InlineData("new", "H S R U", "kept")]
    [InlineData("new", "R H U S", "kept")]
    [InlineData("new", "S H U R", "kept")]
    [InlineData("new", "H R U S", "kept")]
    [InlineData("new", "H S U R", "kept")]
    [InlineData("new", "H U R S", "kept")]
    [InlineData("new", "H U S R", "kept")]
    public async Task MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_InEveryOrderOfReleaseReadSaveAndWrite(
        string incarnation, string order, string expected)
    {
        var owner = CreateStore(Ttl);
        var oldCall = InState("s1", CallSessionState.Connected);
        var newCall = InState("s1", CallSessionState.Connected);
        oldCall.SetMetadata(IncarnationKey, "old");
        newCall.SetMetadata(IncarnationKey, "new");
        await owner.SaveAsync(oldCall, CancellationToken.None);
        await owner.MaintainAsync([oldCall], CancellationToken.None);
        var reconstructs = incarnation == "new";
        var released = false;
        var saved = false;

        // What the manager holds now: the new call once reconstructed, the old one until it is released.
        IReadOnlyList<CallSession> Held() =>
            reconstructs && saved ? [newCall] : released ? [] : [oldCall];

        async Task StepAsync(string step)
        {
            if (step == "R")
            {
                released = true;
                owner.OnReleasedByManager(oldCall);
                return;
            }

            saved = true;
            await owner.SaveAsync(reconstructs ? newCall : oldCall, CancellationToken.None);
            // The manager checks again after a save of a call it released meanwhile, and tells the store once more.
            if (!reconstructs && released) owner.OnReleasedByManager(oldCall);
        }

        var steps = order.Split(' ');
        var read = Array.IndexOf(steps, "H");
        var write = Array.IndexOf(steps, "U");
        foreach (var step in steps[..read]) await StepAsync(step);

        await GateBeatsAsync();
        Task run;
        var gate = await HoldWriteGateAsync();
        try
        {
            run = owner.MaintainAsync(Held(), CancellationToken.None).AsTask();
            await WaitForAWriteOnTheGateAsync();
            foreach (var step in steps[(read + 1)..write]) await StepAsync(step);
        }
        finally
        {
            await ReleaseWriteGateAsync(gate);
        }

        await run;
        await DropGatedBeatsAsync();
        foreach (var step in steps[(write + 1)..]) await StepAsync(step);
        await owner.MaintainAsync(Held(), CancellationToken.None);

        var ownerId = await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'");
        var stored = await StoredIncarnationAsync("s1");
        await AgeRowAsync("s1");
        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);
        var active = await IsActiveAsync("s1");

        if (expected == "kept")
        {
            ownerId.Should().Be(owner.OwnerId, $"{incarnation} {order}: the process holds the call again");
            stored.Should().Be("new", $"{incarnation} {order}: the row holds the call the process holds, not the one it released");
            active.Should().BeTrue($"{incarnation} {order}: the process that holds the call still beats");
        }
        else
        {
            ownerId.Should().BeNull($"{incarnation} {order}: the process no longer holds the call");
            active.Should().BeFalse($"{incarnation} {order}: nobody owns the row once it is older than the ttl");
        }
    }

    [Fact]
    public void OrderMatrix_ShouldListEveryOrderOnce()
    {
        static IEnumerable<string[]> Permutations(string[] items) => items.Length == 1
            ? new[] { items }
            : items.SelectMany((x, i) => Permutations(items.Where((_, j) => j != i).ToArray())
                .Select(p => new[] { x }.Concat(p).ToArray()));

        static List<(string, string)> Listed(string method) => typeof(PostgresSessionStoreActiveRecordTtlTests)
            .GetMethod(method)!
            .GetCustomAttributes(typeof(InlineDataAttribute), false)
            .Cast<InlineDataAttribute>()
            .Select(static a => a.Data)
            .Select(static row => ((string)row[0]!, (string)row[1]!))
            .ToList();

        var every = Permutations(["R", "S", "H", "U"])
            .Where(static p => Array.IndexOf(p, "H") < Array.IndexOf(p, "U"))
            .Select(static p => string.Join(' ', p))
            .ToList();
        var listed = Listed(nameof(MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_InEveryOrderOfReleaseReadSaveAndWrite));

        every.Should().HaveCount(12);
        listed.Should().HaveCount(24).And.OnlyHaveUniqueItems();
        listed.Should().BeEquivalentTo(every.SelectMany(static o => new[] { ("old", o), ("new", o) }));

        // The recovery matrix: H, Q and U keep their order inside one run, so R takes one of 4 places.
        var everyRecovery = Permutations(["R", "H", "Q", "U"])
            .Where(static p => Array.IndexOf(p, "H") < Array.IndexOf(p, "Q") && Array.IndexOf(p, "Q") < Array.IndexOf(p, "U"))
            .Select(static p => string.Join(' ', p))
            .ToList();
        var listedRecovery = Listed(nameof(MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_InEveryOrderOfReleaseReadRecoveryAndWrite));

        everyRecovery.Should().HaveCount(4);
        listedRecovery.Should().HaveCount(8).And.OnlyHaveUniqueItems();
        listedRecovery.Should().BeEquivalentTo(everyRecovery.SelectMany(static o => new[] { ("old", o), ("new", o) }));
        Listed(nameof(MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_InEveryOrderOfReleaseReadRecoveryAndWrite_WhenTheStoreNeverBeat))
            .Should().BeEquivalentTo(listedRecovery, "the store that never beat runs the same recovery matrix");
        Listed(nameof(MaintainAsync_ShouldOwnTheRowOnlyWhileTheCallIsHeld_InEveryOrderOfReleaseReadRecoveryAndWrite_WhenTheStoreNeverBeatAndItsRowWasEnded))
            .Should().BeEquivalentTo(listedRecovery, "the store that never beat and whose row was ended runs the same recovery matrix");
    }

    [Fact]
    public async Task SaveAsync_ShouldNeverLowerItsOwnSequence_WhenALaterSaveCarriesALowerOne()
    {
        var owner = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(call, CancellationToken.None);
        // As if a save numbered after every one this store has made so far had already landed.
        await ExecAsync($"UPDATE {Table} SET owner_seq = 9000000000 WHERE session_id = 's1'");

        await owner.SaveAsync(call, CancellationToken.None);
        owner.OnReleasedByManager(call);
        await owner.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<long>($"SELECT owner_seq FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(9_000_000_000, "a save of the same owner never lowers the row's sequence");
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(owner.OwnerId, "a release older than the row's newest save does not clear its owner");
    }

    [Fact]
    public async Task SaveAsync_ShouldTakeTheSaversSequence_WhenAnotherOwnerSaves()
    {
        var first = CreateStore(Ttl);
        var second = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await first.SaveAsync(call, CancellationToken.None);
        await ExecAsync($"UPDATE {Table} SET owner_seq = 9000000000 WHERE session_id = 's1'");

        await second.SaveAsync(call, CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(second.OwnerId);
        (await ScalarAsync<long>($"SELECT owner_seq FROM {Table} WHERE session_id = 's1'"))
            .Should().BeLessThan(9_000_000_000, "another owner's sequence is not this one's");
        second.OnReleasedByManager(call);
        await second.MaintainAsync([], CancellationToken.None);
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().BeNull("the new owner's own release clears it");
    }

    [Fact]
    public async Task MaintainAsync_ShouldLetGoOfAReleasedRow_WhenItCarriesNoSequence()
    {
        var owner = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(call, CancellationToken.None);
        await ExecAsync($"UPDATE {Table} SET owner_seq = NULL WHERE session_id = 's1'");
        owner.OnReleasedByManager(call);

        await owner.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().BeNull("a row with no sequence shows no save newer than the release");
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldNumberEachRow_SoALaterReleaseLetsGoOfIt()
    {
        var owner = CreateStore(Ttl);
        var first = InState("s1", CallSessionState.Connected);
        var second = InState("s2", CallSessionState.Connected, "L2");

        await owner.SaveBatchAsync([first, second], CancellationToken.None);
        var firstSeq = await ScalarAsync<long>($"SELECT owner_seq FROM {Table} WHERE session_id = 's1'");
        var secondSeq = await ScalarAsync<long>($"SELECT owner_seq FROM {Table} WHERE session_id = 's2'");
        owner.OnReleasedByManager(first);
        await owner.MaintainAsync([second], CancellationToken.None);

        firstSeq.Should().BePositive("every armed save of a batch writes the store's next number");
        secondSeq.Should().BePositive("every armed save of a batch writes the store's next number");
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().BeNull("a release told after the batch is newer than the batch's save");
        (await ScalarAsync<long>($"SELECT owner_seq FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(firstSeq, "a release clears the owner, not the number");
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's2'")).Should().Be(owner.OwnerId);
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldKeepTheRowItsOwn_WhenItSavesACallAfterItsRelease()
    {
        var owner = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await owner.SaveAsync(call, CancellationToken.None);
        owner.OnReleasedByManager(call);

        // A direct save through the store after the manager let go of the call, not one the manager made.
        await owner.SaveBatchAsync([call], CancellationToken.None);
        await owner.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(owner.OwnerId, "a save numbered after the release keeps the row its saver's, whoever called it");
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

    [Theory]
    [InlineData("completed_at = NULL, state = 4", "a row restored to active while the delete waited on it is not deleted")]
    [InlineData("completed_at = now()", "a row ended again just now while the delete waited on it is not deleted")]
    public async Task MaintainAsync_ShouldKeepARow_WhenItIsWrittenAgainWhileTheRetentionDeleteWaitsOnIt(
        string write, string because)
    {
        var store = CreateStore(ttl: null, retention: TimeSpan.FromHours(1));
        await store.SaveAsync(InState("old-ended", CallSessionState.Completed), CancellationToken.None);
        await ExecAsync($"UPDATE {Table} SET completed_at = now() - interval '2 hours' WHERE session_id = 'old-ended'");

        // Another connection writes the old ended row again and holds its row lock, uncommitted.
        await using var conn = await _fixture.DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var tx = await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var cmd = new NpgsqlCommand($"UPDATE {Table} SET {write} WHERE session_id = 'old-ended'", conn, tx))
            (await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken)).Should().Be(1);

        // The retention's delete selected the row's committed, ended version and now waits on that lock.
        var retention = store.MaintainAsync([], CancellationToken.None).AsTask();
        await WaitForAStatementOnARowLockAsync($"DELETE FROM \"public\".\"{Table}\"");
        await tx.CommitAsync(TestContext.Current.CancellationToken);
        await retention;

        (await ScalarAsync<long>($"SELECT count(*) FROM {Table} WHERE session_id = 'old-ended'")).Should().Be(1, because);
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
