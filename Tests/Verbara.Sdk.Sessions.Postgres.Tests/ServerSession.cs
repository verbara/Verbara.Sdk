using Npgsql;
using Xunit;

namespace Verbara.Sdk.Sessions.Postgres.Tests;

/// <summary>
/// What the server itself says about the connections of one store, told apart by their <c>application_name</c>. Every call
/// opens a connection of its own, outside any pool, so it never counts as the store's and works right after a restart.
/// </summary>
internal sealed class ServerSession
{
    private readonly Func<string> _connectionString;

    /// <param name="connectionString">Read on every call: a container that restarted can come back on another host port.</param>
    public ServerSession(Func<string> connectionString) => _connectionString = connectionString;

    /// <summary>Runs <paramref name="sql"/> and returns the first column of its first row.</summary>
    public async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    public Task ExecAsync(string sql) => ScalarAsync(sql);

    /// <summary>A connection of the harness, for a lock a test holds; the caller disposes it.</summary>
    public async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(_connectionString() + ";Pooling=false");
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        return conn;
    }

    /// <summary>The <c>state</c> of each connection named <paramref name="application"/>, such as <c>idle</c>.</summary>
    public async Task<string[]> StatesAsync(string application) =>
        (string[])(await ScalarAsync(
            $"SELECT coalesce(array_agg(state ORDER BY pid), '{{}}') FROM pg_stat_activity WHERE application_name = '{application}'"))!;

    /// <summary>Returns the backend's pid once the connection named <paramref name="application"/> waits on a lock.</summary>
    public async Task<int> WaitForLockAsync(string application)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await ScalarAsync(
                    $"SELECT pid FROM pg_stat_activity WHERE application_name = '{application}' AND wait_event_type = 'Lock'") is int pid)
                return pid;
            await Task.Delay(10, TestContext.Current.CancellationToken); // fence-allow: LOOP-DRIVER — polls pg_stat_activity until the store's statement waits on the row lock; 500 rounds bound the loop
        }

        throw new TimeoutException($"no connection of {application} waited on a lock");
    }
}
