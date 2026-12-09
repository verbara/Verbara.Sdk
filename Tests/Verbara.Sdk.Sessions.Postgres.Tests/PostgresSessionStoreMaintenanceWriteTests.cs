using Verbara.Sdk.Sessions;
using FluentAssertions;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// What the store writes, and what it leaves alone: a run that owes nothing sends no write, a backlog of dead or
/// retired rows larger than one page is handled in one run, a release applies only to a call that has not ended, an
/// armed batch save takes a row from another owner as a single save does, and an ended call's row keeps its ending time.
/// </summary>
public sealed partial class PostgresSessionStoreActiveRecordTtlTests
{
    private const string StatementCount = "ttl_statement_count";

    /// <summary>Counts every insert, update or delete statement sent to this test's table, whether it changes a row or not.</summary>
    private Task CountStatementsAsync() => ExecAsync($"""
        CREATE TABLE {StatementCount} (n int NOT NULL);
        CREATE OR REPLACE FUNCTION {StatementCount}() RETURNS trigger LANGUAGE plpgsql AS $f$
        BEGIN
          INSERT INTO {StatementCount} VALUES (1);
          RETURN NULL;
        END $f$;
        CREATE TRIGGER {StatementCount} AFTER INSERT OR UPDATE OR DELETE ON {Table}
          FOR EACH STATEMENT EXECUTE FUNCTION {StatementCount}();
        """);

    private Task DropStatementCountAsync() => ExecAsync($"""
        DROP TRIGGER IF EXISTS {StatementCount} ON {Table};
        DROP FUNCTION IF EXISTS {StatementCount}();
        DROP TABLE IF EXISTS {StatementCount};
        """);

    [Fact]
    public async Task MaintainAsync_ShouldSendNoWrite_WhenItsBeatIsFreshAndItsReleasesAreApplied()
    {
        await DropStatementCountAsync();
        var store = CreateStore(Ttl);
        var held = InState("s1", CallSessionState.Connected);
        var released = InState("s2", CallSessionState.Connected, "L2");
        await store.SaveAsync(held, CancellationToken.None);
        await store.SaveAsync(released, CancellationToken.None);
        store.OnReleasedByManager(released);
        await store.MaintainAsync([held], CancellationToken.None);
        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's2'"))
            .Should().BeNull("the first run applied the release");

        try
        {
            await CountStatementsAsync();

            await store.MaintainAsync([held], CancellationToken.None);

            (await ScalarAsync<long>($"SELECT count(*) FROM {StatementCount}"))
                .Should().Be(0, "a fresh beat owes no recovery write, and an applied release is not sent again");
            (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'")).Should().Be(store.OwnerId);
        }
        finally
        {
            await DropStatementCountAsync();
        }
    }

    [Fact]
    public async Task MaintainAsync_ShouldEndEveryDeadRow_WhenThereAreMoreThanOnePageOfThem()
    {
        const int rows = 501;
        var sessions = Enumerable.Range(0, rows)
            .Select(i => InState($"s{i}", CallSessionState.Connected, $"L{i}"))
            .ToList();
        await CreateStore(ttl: null).SaveBatchAsync(sessions, CancellationToken.None);
        await ExecAsync($"UPDATE {Table} SET updated_at = now() - interval '1 hour'");

        await CreateStore(Ttl).MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<long>($"SELECT count(*) FROM {Table} WHERE completed_at IS NULL"))
            .Should().Be(0, "one run keeps reading pages until a pass ends no row");
        (await ScalarAsync<long>($"SELECT count(*) FROM {Table}")).Should().Be(rows);
    }

    [Fact]
    public async Task MaintainAsync_ShouldKeepOwningARow_WhenItsCallEndedBeforeTheManagerReleasedIt()
    {
        var store = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await store.SaveAsync(call, CancellationToken.None);
        // The call ends in memory and the manager lets go of it before its ending is saved.
        call.Transition(CallSessionState.Completed);
        store.OnReleasedByManager(call);

        await store.MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(store.OwnerId, "only a call released before its ending stops being owned");
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldTakeARow_WhenAnotherLiveStoreOwnsIt()
    {
        var first = CreateStore(Ttl);
        var call = InState("s1", CallSessionState.Connected);
        await first.SaveAsync(call, CancellationToken.None);
        await first.MaintainAsync([call], CancellationToken.None);
        var second = CreateStore(Ttl);

        await second.SaveBatchAsync([InState("s1", CallSessionState.Ringing)], CancellationToken.None);

        (await ScalarAsync<string>($"SELECT owner_id FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(second.OwnerId, "an armed batch save writes the row as a single save does");
        (await ScalarAsync<short>($"SELECT state FROM {Table} WHERE session_id = 's1'"))
            .Should().Be((short)CallSessionState.Ringing);
    }

    [Fact]
    public async Task MaintainAsync_ShouldDeleteEveryRetiredRow_WhenThereAreMoreThanOnePageOfThem()
    {
        const int rows = 1001;
        await ExecAsync($$"""
            INSERT INTO {{Table}} (session_id, linked_id, server_id, state, direction, created_at, updated_at, completed_at, snapshot)
            SELECT 'r' || g, 'L' || g, 'server-a', {{(short)CallSessionState.Completed}}, 0, now() - interval '3 hours',
                   now() - interval '2 hours', now() - interval '2 hours', '{}'::jsonb
            FROM generate_series(1, {{rows}}) AS g
            """);

        await CreateStore(ttl: null, retention: TimeSpan.FromHours(1)).MaintainAsync([], CancellationToken.None);

        (await ScalarAsync<long>($"SELECT count(*) FROM {Table}"))
            .Should().Be(0, "one run keeps deleting pages until a page comes back short");
    }

    [Fact]
    public async Task SaveAsync_ShouldWriteTheSessionsOwnEndingTime_WhenItSavesAnEndedCall()
    {
        var endedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var call = InState("s1", CallSessionState.Completed);
        call.CompletedAt = endedAt;

        await CreateStore(ttl: null).SaveAsync(call, CancellationToken.None);

        (await ScalarAsync<DateTime>($"SELECT completed_at FROM {Table} WHERE session_id = 's1'"))
            .Should().Be(endedAt.UtcDateTime, "the row's completed_at is when the call ended, not when it was saved");
    }
}
