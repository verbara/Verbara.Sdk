using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Verbara.Sdk.Cluster.Postgres;
using Verbara.Sdk.Cluster.Primitives;
using Xunit;

namespace Verbara.Sdk.Cluster.Postgres.Tests;

/// <summary>
/// Integration tests for <see cref="PostgresDistributedLock"/> against a real Postgres 18 container.
/// Tests pick unique <c>resource</c> names per case (<see cref="Guid.NewGuid"/>) so the shared
/// fixture does not need a TRUNCATE between tests — isolation is resource-keyed and faster.
/// </summary>
[Collection("Postgres")]
[Trait("Category", "Integration")]
public sealed class PostgresDistributedLockTests
{
    private readonly PostgresFixture _fixture;

    public PostgresDistributedLockTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private PostgresDistributedLock CreateLock() => new(
        _fixture.DataSource,
        NullLogger<PostgresDistributedLock>.Instance,
        TimeProvider.System);

    private static string NewResource() => $"r-{Guid.NewGuid():N}";

    [Fact]
    public async Task TryAcquireAsync_ShouldReturnTrue_WhenLockIsFree()
    {
        var lk = CreateLock();
        var resource = NewResource();

        var acquired = await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        acquired.Should().BeTrue();
    }

    [Fact]
    public async Task TryAcquireAsync_ShouldReturnFalse_WhenLockHeldByOther()
    {
        var lk = CreateLock();
        var resource = NewResource();

        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
        (await lk.TryAcquireAsync(resource, "owner-B", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task TryAcquireAsync_ShouldReturnTrue_WhenReacquiringOwnLock()
    {
        var lk = CreateLock();
        var resource = NewResource();

        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue("same owner refreshes expiry");
    }

    [Fact]
    public async Task TryAcquireAsync_ShouldRefreshExpiry_WhenReacquiringOwnLock()
    {
        var lk = CreateLock();
        var resource = NewResource();

        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).Should().BeTrue();
        var initialExpiry = await ReadExpiresAt(resource);

        // Small delay so NOW() advances by at least a few ms when we re-acquire.
        await Task.Delay(50, TestContext.Current.CancellationToken);

        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
        var refreshedExpiry = await ReadExpiresAt(resource);

        refreshedExpiry.Should().BeAfter(initialExpiry, "re-acquisition by same owner must extend expires_at");
    }

    [Fact]
    public async Task TryAcquireAsync_ShouldReturnTrue_WhenPreviousLockExpired()
    {
        var lk = CreateLock();
        var resource = NewResource();

        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken)).Should().BeTrue();

        // Wait past TTL so Postgres NOW() > expires_at on the next attempt.
        await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        (await lk.TryAcquireAsync(resource, "owner-B", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue("expired locks are reclaimable");
    }

    [Fact]
    public async Task TryAcquireAsync_ShouldElectExactlyOneWinner_WhenManyOwnersContendConcurrently()
    {
        var lk = CreateLock();
        var resource = NewResource();
        const int contenderCount = 100;

        var tasks = Enumerable.Range(0, contenderCount)
            .Select(i => Task.Run(async () =>
                await lk.TryAcquireAsync(resource, $"owner-{i:D3}", TimeSpan.FromSeconds(30))))
            .ToArray();

        bool[] results;
        try
        {
            results = await Task.WhenAll(tasks);
        }
        finally
        {
            // A hundred concurrent contenders open up to a hundred physical connections in the collection's
            // shared pool, and the pool keeps them idle for minutes: that is every slot of the container's
            // max_connections, so any later test of the collection that opens its own data source would be
            // refused with 53300. Close them here, whatever order the runner gives the tests.
            _fixture.DataSource.Clear();
        }

        results.Count(won => won).Should().Be(1, "Postgres atomic upsert must elect exactly one winner");
    }

    [Fact]
    public async Task ReleaseAsync_ShouldRemoveLock_WhenOwnerMatches()
    {
        var lk = CreateLock();
        var resource = NewResource();

        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
        await lk.ReleaseAsync(resource, "owner-A", TestContext.Current.CancellationToken);

        // Another owner must now be able to acquire freely.
        (await lk.TryAcquireAsync(resource, "owner-B", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task ReleaseAsync_ShouldBeNoOp_WhenOwnerDoesNotMatch()
    {
        var lk = CreateLock();
        var resource = NewResource();

        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();

        await lk.ReleaseAsync(resource, "owner-B", TestContext.Current.CancellationToken); // wrong owner — must be no-op

        // owner-A still holds it: a fresh contender must be rejected.
        (await lk.TryAcquireAsync(resource, "owner-C", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task ReleaseAsync_ShouldBeNoOp_WhenLockDoesNotExist()
    {
        var lk = CreateLock();
        var resource = NewResource();

        var act = async () => await lk.ReleaseAsync(resource, "owner-A");

        await act.Should().NotThrowAsync("Release on a non-existent lock is a no-op");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnTrueAndFreeTheLock_WhenOwnerHoldsIt()
    {
        var lk = CreateLock();
        var resource = NewResource();
        var ct = TestContext.Current.CancellationToken;
        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();

        (await lk.TryReleaseAsync(resource, "owner-A", ct)).Should().BeTrue("owner-A held the row and this call deleted it");

        (await CountRows(resource)).Should().Be(0);
        (await lk.TryAcquireAsync(resource, "owner-B", TimeSpan.FromSeconds(30), ct)).Should().BeTrue("the lock is free after the release");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalse_WhenTheLockWasAlreadyReleased()
    {
        var lk = CreateLock();
        var resource = NewResource();
        var ct = TestContext.Current.CancellationToken;
        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();
        (await lk.TryReleaseAsync(resource, "owner-A", ct)).Should().BeTrue();

        (await lk.TryReleaseAsync(resource, "owner-A", ct)).Should().BeFalse("the second release deletes nothing");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalseAndKeepTheNewOwnersLock_WhenAnotherOwnerTookOverAfterExpiry()
    {
        var lk = CreateLock();
        var resource = NewResource();
        var ct = TestContext.Current.CancellationToken;
        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();
        await ExpireRow(resource);
        (await lk.TryAcquireAsync(resource, "owner-B", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();

        (await lk.TryReleaseAsync(resource, "owner-A", ct)).Should().BeFalse("owner-B took the row over, so owner-A's release deletes nothing");

        (await lk.TryAcquireAsync(resource, "owner-C", TimeSpan.FromSeconds(30), ct)).Should().BeFalse("owner-B still holds the lock");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnTrueAndDeleteTheRow_WhenTheExpiredLockWasNotTakenOver()
    {
        var lk = CreateLock();
        var resource = NewResource();
        var ct = TestContext.Current.CancellationToken;
        (await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();
        await ExpireRow(resource);

        (await lk.TryReleaseAsync(resource, "owner-A", ct)).Should().BeTrue("the expired row still named owner-A and this call deleted it");

        (await CountRows(resource)).Should().Be(0, "the row is gone");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalseAndKeepTheOtherOwnersLock_WhenAnotherOwnerHoldsItUnexpired()
    {
        var lk = CreateLock();
        var resource = NewResource();
        var ct = TestContext.Current.CancellationToken;
        (await lk.TryAcquireAsync(resource, "owner-B", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();
        var expiresAt = await ReadExpiresAt(resource);

        (await lk.TryReleaseAsync(resource, "owner-A", ct)).Should().BeFalse("the row names owner-B, so owner-A's release deletes nothing");

        (await CountRows(resource)).Should().Be(1, "owner-B's row stays");
        (await ReadExpiresAt(resource)).Should().Be(expiresAt, "the release left owner-B's row untouched");
        (await lk.TryAcquireAsync(resource, "owner-C", TimeSpan.FromSeconds(30), ct)).Should().BeFalse("owner-B still holds the unexpired lock");
        (await lk.TryReleaseAsync(resource, "owner-B", ct)).Should().BeTrue("owner-B's row was left in place");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalse_WhenTheLockWasNeverTaken()
    {
        var lk = CreateLock();
        var resource = NewResource();
        var ct = TestContext.Current.CancellationToken;

        (await lk.TryReleaseAsync(resource, "owner-A", ct)).Should().BeFalse("no row for the resource exists");

        (await CountRows(resource)).Should().Be(0, "the release created nothing");
    }

    [Fact]
    public async Task TryAcquireAsync_ShouldHandleVeryShortExpiry_WithoutNegativeInterval()
    {
        var lk = CreateLock();
        var resource = NewResource();

        var acquired = await lk.TryAcquireAsync(resource, "owner-A", TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);

        acquired.Should().BeTrue("1-second TTL is the lower bound used by the leader-election service");
    }

    /// <summary>
    /// Move a lock row's <c>expires_at</c> into the past by the server clock, so the test controls expiry
    /// without waiting for wall-clock time to pass (test-only helper).
    /// </summary>
    private async Task ExpireRow(string resource)
    {
        await using var conn = await _fixture.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE cluster_distributed_lock SET expires_at = NOW() - INTERVAL '1 second' WHERE resource = @r", conn);
        cmd.Parameters.AddWithValue("r", resource);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1, "the row to expire must exist");
    }

    /// <summary>Count the lock rows stored for a given resource (test-only helper).</summary>
    private async Task<long> CountRows(string resource)
    {
        await using var conn = await _fixture.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(*) FROM cluster_distributed_lock WHERE resource = @r", conn);
        cmd.Parameters.AddWithValue("r", resource);
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    /// <summary>Read the current <c>expires_at</c> for a given resource (test-only helper).</summary>
    private async Task<DateTime> ReadExpiresAt(string resource)
    {
        await using var conn = await _fixture.DataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT expires_at FROM cluster_distributed_lock WHERE resource = @r", conn);
        cmd.Parameters.AddWithValue("r", resource);
        var raw = await cmd.ExecuteScalarAsync();
        return raw is DateTime dt
            ? dt
            : throw new InvalidOperationException($"No lock row found for resource {resource}.");
    }
}
