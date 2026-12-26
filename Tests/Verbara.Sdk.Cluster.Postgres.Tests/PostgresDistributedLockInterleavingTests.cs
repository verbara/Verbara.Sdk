using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Verbara.Sdk.Cluster.Postgres;
using Xunit;

namespace Verbara.Sdk.Cluster.Postgres.Tests;

/// <summary>
/// A release of <see cref="PostgresDistributedLock"/> against a statement that changes the same row at the same moment,
/// each order forced instead of raced. A gate transaction holds the row lock; each call under test is started only once
/// the server reports the previous one waiting (<c>pg_stat_activity</c>), and Postgres serves the waiters of one row in
/// the order they queued. Ending the gate then runs the calls in that order, each in its own implicit transaction, as in
/// production.
/// </summary>
[Collection("Postgres")]
[Trait("Category", "Integration")]
public sealed class PostgresDistributedLockInterleavingTests
{
    private static readonly TimeSpan Expiry = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GuardTimeout = TimeSpan.FromSeconds(60);

    private readonly PostgresFixture _fixture;

    public PostgresDistributedLockInterleavingTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private static string NewResource() => $"r-{Guid.NewGuid():N}";

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalseAndKeepTheNewOwnersLock_WhenATakeoverCommitsWhileItWaits()
    {
        var resource = NewResource();
        await using var ownerA = new Caller(_fixture);
        await using var ownerB = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: true);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var takeover = ownerB.Acquire(resource, "owner-B");
        await WaitUntilBlocked(ownerB, takeover);
        var release = ownerA.Release(resource, "owner-A");
        await WaitUntilBlocked(ownerA, release);
        await gate.CommitAsync();

        (await takeover).Should().BeTrue("the row had expired, so owner-B takes it over");
        (await release).Should().BeFalse("the row names owner-B by the time the release gets it");
        (await ReadOwner(resource)).Should().Be("owner-B", "a release never removes another owner's lock");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnTrueAndDeleteTheRow_WhenItsOwnersRenewalCommitsWhileItWaits()
    {
        var resource = NewResource();
        await using var releaser = new Caller(_fixture);
        await using var renewer = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: false);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var renewal = renewer.Acquire(resource, "owner-A");
        await WaitUntilBlocked(renewer, renewal);
        var release = releaser.Release(resource, "owner-A");
        await WaitUntilBlocked(releaser, release);
        await gate.CommitAsync();

        (await renewal).Should().BeTrue("owner-A renews its own lock");
        (await release).Should().BeTrue("the renewed row still names owner-A");
        (await ReadOwner(resource)).Should().BeNull("the release deleted the renewed row");
    }

    [Fact]
    public async Task TryAcquireAsync_ShouldReturnTrueAndInsertTheRow_WhenTheOwnersReleaseCommitsWhileItWaits()
    {
        var resource = NewResource();
        await using var ownerA = new Caller(_fixture);
        await using var ownerB = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: false);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var release = ownerA.Release(resource, "owner-A");
        await WaitUntilBlocked(ownerA, release);
        var acquire = ownerB.Acquire(resource, "owner-B");
        await WaitUntilBlocked(ownerB, acquire);
        await gate.CommitAsync();

        (await release).Should().BeTrue("the release got the row first, while it named owner-A");
        (await acquire).Should().BeTrue("the row is gone when owner-B's acquire gets to it, so it inserts its own");
        (await ReadOwner(resource)).Should().Be("owner-B");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnTrueAndDeleteTheRow_WhenATakeoverRollsBackWhileItWaits()
    {
        var resource = NewResource();
        await using var ownerA = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: true);
        await using var gate = await Gate.HoldRow(_fixture, resource);
        await gate.TakeOverAsync("owner-B");

        var release = ownerA.Release(resource, "owner-A");
        await WaitUntilBlocked(ownerA, release);
        await gate.RollbackAsync();

        (await release).Should().BeTrue("the takeover never happened, so the row still names owner-A");
        (await ReadOwner(resource)).Should().BeNull();
    }

    [Theory]
    [InlineData("owner-B")]
    [InlineData("owner-A")]
    public async Task TryReleaseAsync_ShouldReturnFalseAndKeepTheNewRow_WhenTheRowIsDeletedAndInsertedAgainWhileItWaits(string nextOwner)
    {
        var resource = NewResource();
        await using var ownerA = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: false);
        await using var gate = await Gate.HoldRow(_fixture, resource);
        await gate.DeleteAndInsertAsync(nextOwner);

        var release = ownerA.Release(resource, "owner-A");
        await WaitUntilBlocked(ownerA, release);
        await gate.CommitAsync();

        (await release).Should().BeFalse("the row it waited for is gone");
        (await ReadOwner(resource)).Should().Be(nextOwner, "the waiting release does not reach the row inserted after it");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalse_WhenAnotherReleaseOfTheSameOwnerIsAheadOfItInTheQueue()
    {
        var resource = NewResource();
        await using var firstReleaser = new Caller(_fixture);
        await using var secondReleaser = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: false);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var firstRelease = firstReleaser.Release(resource, "owner-A");
        await WaitUntilBlocked(firstReleaser, firstRelease);
        var secondRelease = secondReleaser.Release(resource, "owner-A");
        await WaitUntilBlocked(secondReleaser, secondRelease);
        await gate.CommitAsync();

        (await firstRelease).Should().BeTrue("the first release got the row first");
        (await secondRelease).Should().BeFalse("the row it waited for was already released");
        (await ReadOwner(resource)).Should().BeNull();
    }

    /// <summary>Returns once the server reports the caller's statement waiting on a lock.</summary>
    private async Task WaitUntilBlocked(Caller caller, Task<bool> call)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(GuardTimeout);

        await using var conn = await _fixture.DataSource.OpenConnectionAsync(guard.Token);
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM pg_stat_activity WHERE application_name = @name AND state = 'active' AND wait_event_type = 'Lock'", conn);
        cmd.Parameters.AddWithValue("name", caller.Name);
        while ((long)(await cmd.ExecuteScalarAsync(guard.Token))! == 0)
            call.IsCompleted.Should().BeFalse("the call must wait for the row while the gate holds it");
    }

    private async Task InsertRow(string resource, string owner, bool expired)
    {
        await using var cmd = _fixture.DataSource.CreateCommand(
            "INSERT INTO cluster_distributed_lock (resource, owner, expires_at, acquired_at) " +
            "VALUES (@r, @o, NOW() + CASE WHEN @expired THEN INTERVAL '-1 second' ELSE INTERVAL '10 minutes' END, NOW())");
        cmd.Parameters.AddWithValue("r", resource);
        cmd.Parameters.AddWithValue("o", owner);
        cmd.Parameters.AddWithValue("expired", expired);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<string?> ReadOwner(string resource)
    {
        await using var cmd = _fixture.DataSource.CreateCommand("SELECT owner FROM cluster_distributed_lock WHERE resource = @r");
        cmd.Parameters.AddWithValue("r", resource);
        return (string?)await cmd.ExecuteScalarAsync();
    }

    /// <summary>One host: a lock on a data source of its own, whose application name finds its backend on the server.</summary>
    private sealed class Caller : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _dataSource;
        private readonly PostgresDistributedLock _lock;

        public Caller(PostgresFixture fixture)
        {
            Name = $"caller-{Guid.NewGuid():N}";
            _dataSource = NpgsqlDataSource.Create(
                new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { ApplicationName = Name }.ConnectionString);
            _lock = new PostgresDistributedLock(_dataSource, NullLogger<PostgresDistributedLock>.Instance, TimeProvider.System);
        }

        public string Name { get; }

        public Task<bool> Acquire(string resource, string owner) =>
            _lock.TryAcquireAsync(resource, owner, Expiry, TestContext.Current.CancellationToken).AsTask();

        public Task<bool> Release(string resource, string owner) =>
            _lock.TryReleaseAsync(resource, owner, TestContext.Current.CancellationToken).AsTask();

        public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
    }

    /// <summary>An open transaction that holds the lock's row until it is ended.</summary>
    private sealed class Gate : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection;
        private readonly NpgsqlTransaction _transaction;
        private readonly string _resource;

        private Gate(NpgsqlConnection connection, NpgsqlTransaction transaction, string resource)
        {
            _connection = connection;
            _transaction = transaction;
            _resource = resource;
        }

        public static async Task<Gate> HoldRow(PostgresFixture fixture, string resource)
        {
            var connection = await fixture.DataSource.OpenConnectionAsync();
            var gate = new Gate(connection, await connection.BeginTransactionAsync(), resource);
            await gate.ExecuteOnRow("SELECT 1 FROM cluster_distributed_lock WHERE resource = @r FOR UPDATE");
            return gate;
        }

        public Task TakeOverAsync(string owner) => ExecuteOnRow(
            "UPDATE cluster_distributed_lock SET owner = @o, expires_at = NOW() + INTERVAL '10 minutes' WHERE resource = @r", owner);

        public async Task DeleteAndInsertAsync(string owner)
        {
            await ExecuteOnRow("DELETE FROM cluster_distributed_lock WHERE resource = @r");
            await ExecuteOnRow(
                "INSERT INTO cluster_distributed_lock (resource, owner, expires_at, acquired_at) " +
                "VALUES (@r, @o, NOW() + INTERVAL '10 minutes', NOW())", owner);
        }

        public Task CommitAsync() => _transaction.CommitAsync();

        public Task RollbackAsync() => _transaction.RollbackAsync();

        public async ValueTask DisposeAsync()
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }

        private async Task ExecuteOnRow(string sql, string? owner = null)
        {
            await using var cmd = new NpgsqlCommand(sql, _connection, _transaction);
            cmd.Parameters.AddWithValue("r", _resource);
            if (owner is not null)
                cmd.Parameters.AddWithValue("o", owner);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
