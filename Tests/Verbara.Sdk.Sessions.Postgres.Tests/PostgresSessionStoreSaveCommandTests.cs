using Verbara.Sdk.Enums;
using Verbara.Sdk.Sessions;
using Verbara.Sdk.Sessions.Serialization;
using FluentAssertions;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// The text and the parameters of the save's upsert, read without a database. Unarmed, the store sends the upsert it
/// sent before the maintenance options existed, bound by name. Armed, it sends its owner upsert with positional
/// placeholders: Npgsql sends positional SQL as written, while it rewrites named SQL into a new string on every
/// execution, so the armed save would otherwise allocate more than the unarmed one for the two columns it adds.
/// </summary>
public sealed class PostgresSessionStoreSaveCommandTests : IDisposable
{
    private readonly NpgsqlDataSource _dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Database=unused");

    public void Dispose() => _dataSource.Dispose();

    private PostgresSessionStore CreateStore() => new(_dataSource, new PostgresSessionStoreOptions
    {
        TableName = "asterisk_call_sessions",
        SchemaName = "public",
        ActiveRecordTtl = TimeSpan.FromSeconds(30),
    });

    private static (CallSession Session, CallSessionSnapshot Snapshot) Session()
    {
        var session = new CallSession("s-1", "linked-1", "server-1", CallDirection.Inbound);
        return (session, CallSessionSnapshot.FromSession(session));
    }

    [Fact]
    public void UpsertSql_ShouldSendTheUpsertOfEveryStoreBoundByName_WhenTheSaveIsUnarmed()
    {
        var store = CreateStore();
        var (session, snapshot) = Session();
        using var cmd = new NpgsqlCommand();

        var sql = store.UpsertSql(owner: null);
        PostgresSessionStore.BindSaveParameters(cmd.Parameters, session, snapshot, "{}", owner: null, seq: 0);

        sql.Should().Be(
            """
            INSERT INTO "public"."asterisk_call_sessions" (session_id, linked_id, server_id, state, direction, created_at, updated_at, completed_at, snapshot)
            VALUES (@session_id, @linked_id, @server_id, @state, @direction, @created_at, @updated_at, @completed_at, @snapshot)
            ON CONFLICT (session_id) DO UPDATE SET
                linked_id    = EXCLUDED.linked_id,
                server_id    = EXCLUDED.server_id,
                state        = EXCLUDED.state,
                direction    = EXCLUDED.direction,
                updated_at   = EXCLUDED.updated_at,
                completed_at = EXCLUDED.completed_at,
                snapshot     = EXCLUDED.snapshot
            """);
        cmd.Parameters.Select(p => p.ParameterName).Should().Equal(
            "session_id", "linked_id", "server_id", "state", "direction", "created_at", "updated_at", "completed_at",
            "snapshot");
        cmd.Parameters[0].Value.Should().Be("s-1");
        cmd.Parameters[8].NpgsqlDbType.Should().Be(NpgsqlDbType.Jsonb);
    }

    [Fact]
    public void UpsertSql_ShouldSendTheOwnerUpsertWithPositionalPlaceholdersInBindOrder_WhenTheSaveIsArmed()
    {
        var store = CreateStore();
        var (session, snapshot) = Session();
        using var cmd = new NpgsqlCommand();

        var sql = store.UpsertSql(owner: "owner-1");
        PostgresSessionStore.BindSaveParameters(cmd.Parameters, session, snapshot, "{}", owner: "owner-1", seq: 42);

        sql.Should().Be(
            """
            INSERT INTO "public"."asterisk_call_sessions" AS cur (session_id, linked_id, server_id, state, direction, created_at, updated_at, completed_at, snapshot, owner_id, owner_seq)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
            ON CONFLICT (session_id) DO UPDATE SET
                linked_id    = EXCLUDED.linked_id,
                server_id    = EXCLUDED.server_id,
                state        = EXCLUDED.state,
                direction    = EXCLUDED.direction,
                updated_at   = EXCLUDED.updated_at,
                completed_at = EXCLUDED.completed_at,
                snapshot     = EXCLUDED.snapshot,
                owner_id     = EXCLUDED.owner_id,
                owner_seq    = CASE WHEN cur.owner_id = EXCLUDED.owner_id
                                    THEN GREATEST(cur.owner_seq, EXCLUDED.owner_seq)
                                    ELSE EXCLUDED.owner_seq END
            """);
        cmd.Parameters.Should().HaveCount(11);
        cmd.Parameters.Select(p => p.ParameterName).Should().OnlyContain(n => n.Length == 0,
            "Npgsql sends SQL bound by position as written, and rewrites SQL bound by name on every execution");
        cmd.Parameters[0].Value.Should().Be("s-1");
        cmd.Parameters[1].Value.Should().Be("linked-1");
        cmd.Parameters[2].Value.Should().Be("server-1");
        cmd.Parameters[3].Value.Should().Be((short)snapshot.State);
        cmd.Parameters[4].Value.Should().Be((short)CallDirection.Inbound);
        cmd.Parameters[5].Value.Should().Be(snapshot.CreatedAt);
        cmd.Parameters[6].Value.Should().BeOfType<DateTimeOffset>();
        cmd.Parameters[7].Value.Should().Be(DBNull.Value);
        cmd.Parameters[8].NpgsqlDbType.Should().Be(NpgsqlDbType.Jsonb);
        cmd.Parameters[8].Value.Should().Be("{}");
        cmd.Parameters[9].NpgsqlDbType.Should().Be(NpgsqlDbType.Text);
        cmd.Parameters[9].Value.Should().Be("owner-1");
        cmd.Parameters[10].NpgsqlDbType.Should().Be(NpgsqlDbType.Bigint);
        cmd.Parameters[10].Should().BeOfType<NpgsqlParameter<long>>().Which.TypedValue.Should().Be(42L);
    }

    [Fact]
    public void BindSaveParameters_ShouldAddTheExpiryAsTheTwelfthPositionalParameter_WhenTheSaveIsARecovery()
    {
        var (session, snapshot) = Session();
        using var armed = new NpgsqlCommand();
        using var recovery = new NpgsqlCommand();

        PostgresSessionStore.BindSaveParameters(armed.Parameters, session, snapshot, "{}", owner: "owner-1", seq: 42);
        PostgresSessionStore.BindSaveParameters(
            recovery.Parameters, session, snapshot, "{}", owner: "owner-1", seq: 42, recoveryTtl: TimeSpan.FromSeconds(30));

        armed.Parameters.Should().HaveCount(11, "the armed save keeps its eleven parameters");
        recovery.Parameters.Should().HaveCount(12);
        recovery.Parameters[11].ParameterName.Should().BeEmpty();
        recovery.Parameters[11].NpgsqlDbType.Should().Be(NpgsqlDbType.Interval);
        recovery.Parameters[11].Value.Should().Be(TimeSpan.FromSeconds(30));
    }
}
