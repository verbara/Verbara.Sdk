using FluentAssertions;
using Npgsql;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// A batch save that fails gives its caller the exception that ended the batch, never one raised while undoing it, and
/// leaves none of its rows. When the connection is still usable it goes back to the pool with no transaction open.
/// </summary>
/// <remarks>
/// Each batch updates ten rows that already exist and is made to fail after its first five are written in its
/// transaction (all ten, for the refused commit). The order comes from a row lock and from what the server says is
/// waiting on it, not from a delay.
/// </remarks>
[Collection("Postgres")]
[Trait("Category", "Integration")]
public sealed class PostgresSessionStoreFailedBatchTests : IAsyncLifetime
{
    private const string Table = "failed_batch_sessions";
    private const string Refusal = "failed_batch_refuse_commit";
    private const string SixthRow = "s05";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private static readonly string[] Ids = [.. Enumerable.Range(0, 10).Select(static i => $"s{i:D2}")];

    private readonly PostgresFixture _fixture;
    private readonly ServerSession _server;
    private readonly string _application = $"failed-batch-{Guid.NewGuid():N}";

    public PostgresSessionStoreFailedBatchTests(PostgresFixture fixture)
    {
        _fixture = fixture;
        _server = new ServerSession(() => _fixture.ConnectionString);
    }

    public async ValueTask InitializeAsync() => await _server.ExecAsync($"""
        DROP TABLE IF EXISTS {Table};
        CREATE TABLE {Table} (LIKE asterisk_call_sessions INCLUDING ALL);
        """);

    public async ValueTask DisposeAsync() => await _server.ExecAsync($"""
        DROP TABLE IF EXISTS {Table};
        DROP FUNCTION IF EXISTS {Refusal}();
        """);

    /// <summary>A pool of one connection: "the next operation" can only run on the connection the batch used.</summary>
    private NpgsqlDataSource CreateDataSource(string extra = "") => NpgsqlDataSource.Create(
        $"{_fixture.ConnectionString};Application Name={_application};Maximum Pool Size=1;Timeout=5{extra}");

    private static PostgresSessionStore CreateStore(NpgsqlDataSource dataSource) =>
        new(dataSource, new PostgresSessionStoreOptions { TableName = Table });

    private static CallSession[] Batch(string server) =>
        [.. Ids.Select(id => new CallSession(id, $"linked-{id}", server, CallDirection.Inbound))];

    /// <summary>Holds the lock of the batch's sixth row until the returned connection is disposed.</summary>
    private async Task<NpgsqlConnection> LockTheSixthRowAsync()
    {
        var conn = await _server.OpenAsync();
        await using var cmd = new NpgsqlCommand($"BEGIN; SELECT 1 FROM {Table} WHERE session_id = '{SixthRow}' FOR UPDATE", conn);
        await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return conn;
    }

    private async Task<long> RowsOfTheFailedBatchAsync() =>
        (long)(await _server.ScalarAsync($"SELECT count(*) FROM {Table} WHERE server_id = 'new'"))!;

    private static async Task<int> BackendPidAsync(NpgsqlDataSource dataSource)
    {
        await using var cmd = dataSource.CreateCommand("SELECT pg_backend_pid()");
        return (int)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>The connection the batch used is idle, outside any transaction, and serves the next save.</summary>
    private async Task AssertTheConnectionIsCleanAsync(PostgresSessionStore store, NpgsqlDataSource dataSource, int pid)
    {
        (await _server.StatesAsync(_application)).Should().Equal(["idle"], "a failed batch leaves no transaction open");
        await store.SaveAsync(new CallSession("next", "linked-next", "next", CallDirection.Inbound), TestContext.Current.CancellationToken);
        (await store.GetAsync("next", TestContext.Current.CancellationToken)).Should().NotBeNull();
        (await BackendPidAsync(dataSource)).Should().Be(pid, "the physical connection survived the failure");
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldThrowTheServersError_WhenTheConnectionIsLostMidBatch()
    {
        await using var dataSource = CreateDataSource();
        var store = CreateStore(dataSource);
        await store.SaveBatchAsync(Batch("old"), TestContext.Current.CancellationToken);

        await using (await LockTheSixthRowAsync())
        {
            var batch = store.SaveBatchAsync(Batch("new"), CancellationToken.None).AsTask();
            var pid = await _server.WaitForLockAsync(_application);
            await _server.ExecAsync($"SELECT pg_terminate_backend({pid})");

            var caught = await Record.ExceptionAsync(() => batch.WaitAsync(Bound, TestContext.Current.CancellationToken));

            caught.Should().BeAssignableTo<NpgsqlException>("the caller must catch what the server said, not the failed rollback")
                .Which.SqlState.Should().Be("57P01");
        }

        (await RowsOfTheFailedBatchAsync()).Should().Be(0);
        (await store.GetAsync(Ids[0], TestContext.Current.CancellationToken))!.ServerId.Should().Be("old", "the store works again on a new connection");
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldThrowTheServersError_WhenAStatementIsRefused()
    {
        await using var dataSource = CreateDataSource(";Options=-c lock_timeout=250");
        var store = CreateStore(dataSource);
        await store.SaveBatchAsync(Batch("old"), TestContext.Current.CancellationToken);
        var pid = await BackendPidAsync(dataSource);

        await using (await LockTheSixthRowAsync())
        {
            var batch = store.SaveBatchAsync(Batch("new"), CancellationToken.None).AsTask();

            var caught = await Record.ExceptionAsync(() => batch.WaitAsync(Bound, TestContext.Current.CancellationToken));

            caught.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
        }

        (await RowsOfTheFailedBatchAsync()).Should().Be(0);
        await AssertTheConnectionIsCleanAsync(store, dataSource, pid);
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldThrowTheServersError_WhenTheCommitIsRefused()
    {
        await using var dataSource = CreateDataSource();
        var store = CreateStore(dataSource);
        await store.SaveBatchAsync(Batch("old"), TestContext.Current.CancellationToken);
        var pid = await BackendPidAsync(dataSource);
        await _server.ExecAsync($"""
            CREATE OR REPLACE FUNCTION {Refusal}() RETURNS trigger LANGUAGE plpgsql AS $f$
            BEGIN RAISE EXCEPTION 'refused at the commit' USING ERRCODE = 'check_violation'; END $f$;
            CREATE CONSTRAINT TRIGGER {Refusal} AFTER INSERT OR UPDATE ON {Table} DEFERRABLE INITIALLY DEFERRED
              FOR EACH ROW WHEN (NEW.server_id = 'new') EXECUTE FUNCTION {Refusal}();
            """);

        var batch = store.SaveBatchAsync(Batch("new"), CancellationToken.None).AsTask();
        var caught = await Record.ExceptionAsync(() => batch.WaitAsync(Bound, TestContext.Current.CancellationToken));

        caught.Should().BeOfType<PostgresException>("the caller must catch the refusal, not an error about a completed transaction")
            .Which.MessageText.Should().Be("refused at the commit");
        (await RowsOfTheFailedBatchAsync()).Should().Be(0);
        await AssertTheConnectionIsCleanAsync(store, dataSource, pid);
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldThrowOperationCanceled_WhenTheCallerCancelsMidBatch()
    {
        await using var dataSource = CreateDataSource();
        var store = CreateStore(dataSource);
        await store.SaveBatchAsync(Batch("old"), TestContext.Current.CancellationToken);
        var pid = await BackendPidAsync(dataSource);
        using var cancellation = new CancellationTokenSource();

        await using (await LockTheSixthRowAsync())
        {
            var batch = store.SaveBatchAsync(Batch("new"), cancellation.Token).AsTask();
            (await _server.WaitForLockAsync(_application)).Should().Be(pid);
            await cancellation.CancelAsync();

            var caught = await Record.ExceptionAsync(() => batch.WaitAsync(Bound, TestContext.Current.CancellationToken));

            caught.Should().BeAssignableTo<OperationCanceledException>();
        }

        (await RowsOfTheFailedBatchAsync()).Should().Be(0);
        await AssertTheConnectionIsCleanAsync(store, dataSource, pid);
    }
}
