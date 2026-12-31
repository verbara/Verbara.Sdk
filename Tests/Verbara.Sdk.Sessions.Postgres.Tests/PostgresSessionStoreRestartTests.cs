using FluentAssertions;
using Npgsql;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// Postgres restarts while a save is inside it: the save fails soon with the database's own error, a batch leaves no row,
/// and the same store works again by itself, on no more connections than it is allowed.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgresSessionStoreRestartTests : IClassFixture<RestartablePostgres>
{
    private const int PoolSize = 5;
    private const string ItIsCaughtItself = "the caller must catch the lost connection itself, not find it in an InnerException";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly RestartablePostgres _postgres;
    private readonly ServerSession _server;
    private readonly string _application = $"restart-{Guid.NewGuid():N}";

    public PostgresSessionStoreRestartTests(RestartablePostgres postgres)
    {
        _postgres = postgres;
        _server = new ServerSession(() => _postgres.DirectConnectionString);
    }

    private NpgsqlDataSource CreateDataSource() => NpgsqlDataSource.Create(
        $"{_postgres.ProxiedConnectionString};Application Name={_application};Maximum Pool Size={PoolSize};Timeout=5");

    private static CallSession Session(string id, string server) => new(id, $"linked-{id}", server, CallDirection.Inbound);

    [Fact]
    public async Task DataSource_ShouldServeAQuery_WhenItWasBuiltBeforePostgresRestarted()
    {
        await using var dataSource = CreateDataSource();
        var before = await StartedAtAsync(dataSource);

        await _postgres.RestartAsync();

        await RetryUntilItWorksAsync(async () => (await StartedAtAsync(dataSource)).Should().BeAfter(before));
    }

    [Fact]
    public async Task SaveAsync_ShouldFailWithTheServersErrorAndRecover_WhenPostgresRestartsUnderIt()
    {
        var caught = await RestartUnderAsync(["s00"], "s00",
            static (store, sessions) => store.SaveAsync(sessions[0], CancellationToken.None));

        caught.Should().BeAssignableTo<NpgsqlException>(ItIsCaughtItself).Which.SqlState.Should().Be("57P01");
    }

    [Fact]
    public async Task SaveBatchAsync_ShouldFailWithTheServersErrorAndRecover_WhenPostgresRestartsUnderIt()
    {
        var caught = await RestartUnderAsync([.. Enumerable.Range(0, 10).Select(static i => $"s{i:D2}")], "s05",
            static (store, sessions) => store.SaveBatchAsync(sessions, CancellationToken.None));

        caught.Should().BeAssignableTo<NpgsqlException>(ItIsCaughtItself).Which.SqlState.Should().Be("57P01");
    }

    /// <summary>
    /// Restarts Postgres while <paramref name="save"/> waits on the lock of <paramref name="lockedId"/>, checks that it wrote
    /// nothing and that the same store and its pool work again, and returns what the save's caller caught.
    /// </summary>
    private async Task<Exception?> RestartUnderAsync(string[] ids, string lockedId, Func<PostgresSessionStore, CallSession[], ValueTask> save)
    {
        await _server.ExecAsync("TRUNCATE asterisk_call_sessions");
        await using var dataSource = CreateDataSource();
        var store = new PostgresSessionStore(dataSource, new PostgresSessionStoreOptions());
        await save(store, [.. ids.Select(static id => Session(id, "old"))]);

        // Prepared, so the lock outlives the server: an ordinary one would go with its connection during the shutdown and
        // could let the save finish.
        await _server.ExecAsync($"""
            BEGIN;
            SELECT 1 FROM asterisk_call_sessions WHERE session_id = '{lockedId}' FOR UPDATE;
            PREPARE TRANSACTION '{_application}';
            """);
        Exception? caught;
        try
        {
            var write = save(store, [.. ids.Select(static id => Session(id, "new"))]).AsTask();
            await _server.WaitForLockAsync(_application);

            var restart = _postgres.RestartAsync();
            caught = await Record.ExceptionAsync(() => write.WaitAsync(Bound, TestContext.Current.CancellationToken));
            await restart;

            (await _server.ScalarAsync("SELECT count(*) FROM asterisk_call_sessions WHERE server_id = 'new'"))
                .Should().Be(0L, "the save that failed wrote nothing");
            await RetryUntilItWorksAsync(() => store.SaveAsync(Session("after", "after"), TestContext.Current.CancellationToken).AsTask());
            await RetryUntilItWorksAsync(async () =>
                (await store.GetAsync(ids[0], TestContext.Current.CancellationToken))!.ServerId.Should().Be("old"));
        }
        finally
        {
            await _server.ExecAsync($"ROLLBACK PREPARED '{_application}'");
        }

        await AssertThePoolIsWholeAsync(dataSource);
        return caught;
    }

    /// <summary>
    /// The pool gives all its places out at once, so the failed save returned its own, and the server counts that many
    /// connections and no more.
    /// </summary>
    private async Task AssertThePoolIsWholeAsync(NpgsqlDataSource dataSource)
    {
        var open = new List<NpgsqlConnection>();
        try
        {
            for (var i = 0; i < PoolSize; i++)
                open.Add(await dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken));
            (await _server.StatesAsync(_application)).Should().HaveCount(PoolSize);
        }
        finally
        {
            foreach (var conn in open)
                await conn.DisposeAsync();
        }
    }

    private static async Task<DateTime> StartedAtAsync(NpgsqlDataSource dataSource)
    {
        await using var cmd = dataSource.CreateCommand("SELECT pg_postmaster_start_time()");
        return (DateTime)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>Tries once a second until it works; after <see cref="Bound"/> it throws the last failure.</summary>
    private static async Task RetryUntilItWorksAsync(Func<Task> attempt)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (true)
        {
            try
            {
                await attempt();
                return;
            }
            catch (NpgsqlException) when (!bound.IsCancellationRequested)
            {
                // The database has just come back: the next attempt, a second later, decides.
            }

            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken); // fence-allow: LOOP-DRIVER — one attempt a second against a database that has just come back; the bound ends the loop
        }
    }
}
