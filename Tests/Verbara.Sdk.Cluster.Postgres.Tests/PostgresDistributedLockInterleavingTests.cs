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
/// production. A release that reaches the server after its call has ended goes through a <see cref="LateDeleteProxy"/>,
/// and a cancellation between two statements of one call is placed with a <see cref="StatementLog"/>.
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryReleaseAsync_ShouldReturnTrueAndDeleteTheRow_WhenItsOwnersRenewalCommitsWhileItWaits(bool acquiredAtKnown)
    {
        var resource = NewResource();
        await using var releaser = new Caller(_fixture);
        await using var renewer = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: false, acquiredAtKnown);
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

    [Theory]
    [InlineData("repeatable read")]
    [InlineData("serializable")]
    public async Task TryReleaseAsync_ShouldThrowAndKeepTheRow_WhenARenewalCommitsWhileItWaitsAtAStricterIsolation(string isolation)
    {
        var resource = NewResource();
        await using var releaser = new Caller(_fixture, isolation: isolation);
        await using var renewer = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: false);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var renewal = renewer.Acquire(resource, "owner-A");
        await WaitUntilBlocked(renewer, renewal);
        var release = releaser.Release(resource, "owner-A");
        await WaitUntilBlocked(releaser, release);
        await gate.CommitAsync();

        (await renewal).Should().BeTrue("owner-A renews its own lock");
        (await release.Invoking(call => call).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);
        (await ReadOwner(resource)).Should().Be("owner-A", "a release that failed to serialize removes nothing");
        (await releaser.Release(resource, "owner-A")).Should().BeTrue("released again, nothing competes for the row");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalseAndKeepTheRow_WhenItsOwnerAcquiresTheExpiredLockAgainWhileItWaits()
    {
        var resource = NewResource();
        await using var releaser = new Caller(_fixture);
        await using var acquirer = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: true);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var acquire = acquirer.Acquire(resource, "owner-A");
        await WaitUntilBlocked(acquirer, acquire);
        var release = releaser.Release(resource, "owner-A");
        await WaitUntilBlocked(releaser, release);
        await gate.CommitAsync();

        (await acquire).Should().BeTrue("the row had expired, so owner-A acquires the lock anew");
        (await release).Should().BeFalse("the tenure it set out to release ended before it got the row");
        (await ReadOwner(resource)).Should().Be("owner-A", "the row belongs to the tenure owner-A began meanwhile");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnTrueAndDeleteTheRow_WhenAnEarlierSdkAcquiresTheExpiredLockForItsOwnerWhileItWaits()
    {
        // Up to 2.10.1 the upsert wrote only owner and expires_at, so this acquisition cannot be told from a renewal.
        var resource = NewResource();
        await using var releaser = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: true);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var release = releaser.Release(resource, "owner-A");
        await WaitUntilBlocked(releaser, release);
        await gate.TakeOverAsync("owner-A");
        await gate.CommitAsync();

        (await release).Should().BeTrue("the acquired_at it read first is still there");
        (await ReadOwner(resource)).Should().BeNull("a release that is still running follows what looks like a renewal");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryReleaseAsync_ShouldKeepTheRowItsOwnerAcquiredAgain_WhenItsDeleteArrivesAfterTheCancellation(bool expired)
    {
        var resource = NewResource();
        await using var proxy = new LateDeleteProxy(ServerPort);
        await using var releaser = new Caller(_fixture, proxy: proxy);
        await using var acquirer = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired);

        using var cancellation = new CancellationTokenSource();
        var release = releaser.Release(resource, "owner-A", cancellation.Token);
        await proxy.DeleteHeld.WaitAsync(GuardTimeout, TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        (await acquirer.Acquire(resource, "owner-A")).Should().BeTrue("owner-A may always acquire its own lock");
        await release.Invoking(call => call).Should().ThrowAsync<Exception>("its DELETE got no answer");
        var deleted = await proxy.DeliverAsync().WaitAsync(GuardTimeout, TestContext.Current.CancellationToken);

        (await ReadOwner(resource)).Should().Be("owner-A", "owner-A acquired the row after it cancelled the release");
        deleted.Should().Be(0, "the late DELETE names a version of the row that no longer exists");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldStillRemoveTheOriginalRow_WhenItsDeleteArrivesAfterTheCancellation()
    {
        var resource = NewResource();
        await using var proxy = new LateDeleteProxy(ServerPort);
        await using var releaser = new Caller(_fixture, proxy: proxy);
        await InsertRow(resource, "owner-A", expired: false);

        using var cancellation = new CancellationTokenSource();
        var release = releaser.Release(resource, "owner-A", cancellation.Token);
        await proxy.DeleteHeld.WaitAsync(GuardTimeout, TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await release.Invoking(call => call).Should().ThrowAsync<Exception>("its DELETE got no answer");
        (await ReadOwner(resource)).Should().Be("owner-A", "the DELETE has not reached the server yet");
        var deleted = await proxy.DeliverAsync().WaitAsync(GuardTimeout, TestContext.Current.CancellationToken);

        deleted.Should().Be(1, "nobody wrote the row since the release read it");
        (await ReadOwner(resource)).Should().BeNull("a call that threw may still remove the entry it set out to release");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldThrowAndSendNoDelete_WhenItIsCancelledAfterItsFirstRead()
    {
        var resource = NewResource();
        using var cancellation = new CancellationTokenSource();
        var log = new StatementLog { ReadCompleted = _ => cancellation.Cancel() };
        await using var releaser = new Caller(_fixture, log);
        await InsertRow(resource, "owner-A", expired: false);

        await releaser.Invoking(caller => caller.Release(resource, "owner-A", cancellation.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        log.ReadsCompleted.Should().Be(1);
        log.DeletesSent.Should().Be(0, "a DELETE sent now could remove an entry acquired after the cancellation");
        (await ReadOwner(resource)).Should().Be("owner-A");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldThrowAndSendNoSecondDelete_WhenItIsCancelledAfterARenewalMadeTheFirstMiss()
    {
        var resource = NewResource();
        using var cancellation = new CancellationTokenSource();
        var log = new StatementLog
        {
            ReadCompleted = count =>
            {
                if (count == 2)
                    cancellation.Cancel();
            },
        };
        await using var releaser = new Caller(_fixture, log);
        await using var renewer = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: false);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var renewal = renewer.Acquire(resource, "owner-A");
        await WaitUntilBlocked(renewer, renewal);
        var release = releaser.Release(resource, "owner-A", cancellation.Token);
        await WaitUntilBlocked(releaser, release);
        await gate.CommitAsync();

        (await renewal).Should().BeTrue("owner-A renews its own lock");
        await release.Invoking(call => call).Should().ThrowAsync<OperationCanceledException>();
        log.ReadsCompleted.Should().Be(2, "the first DELETE matched nothing, so the release read the row again");
        log.DeletesSent.Should().Be(1, "the version it read last may be newer than the cancellation");
        (await ReadOwner(resource)).Should().Be("owner-A", "the renewed row is still there");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldThrowAndKeepTheRow_WhenItIsCancelledWhileItsDeleteWaits()
    {
        var resource = NewResource();
        using var cancellation = new CancellationTokenSource();
        await using var releaser = new Caller(_fixture);
        await InsertRow(resource, "owner-A", expired: false);
        await using var gate = await Gate.HoldRow(_fixture, resource);

        var release = releaser.Release(resource, "owner-A", cancellation.Token);
        await WaitUntilBlocked(releaser, release);
        await cancellation.CancelAsync();

        await release.Invoking(call => call).Should().ThrowAsync<OperationCanceledException>(
            "the cancellation reaches the DELETE, which would otherwise wait for the row until the command timeout");
        await gate.CommitAsync();
        (await ReadOwner(resource)).Should().Be("owner-A", "the server dropped the DELETE before it got the row");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("owner-B")]
    public async Task TryReleaseAsync_ShouldReturnFalseAndSendNoDelete_WhenNoRowNamesTheOwner(string? holder)
    {
        var resource = NewResource();
        var log = new StatementLog();
        await using var releaser = new Caller(_fixture, log);
        if (holder is not null)
            await InsertRow(resource, holder, expired: true);

        (await releaser.Release(resource, "owner-A")).Should().BeFalse("no row names owner-A");

        log.ReadsCompleted.Should().Be(1);
        log.DeletesSent.Should().Be(0, "there is no version to delete");
        (await ReadOwner(resource)).Should().Be(holder);
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldThrowAndKeepTheRow_WhenTheDatabaseRefusesTheDelete()
    {
        var resource = NewResource();
        var log = new StatementLog();
        await using var releaser = new Caller(_fixture, log);
        await InsertRow(resource, "owner-A", expired: false);
        await Execute($"""
            CREATE FUNCTION keep_row() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NULL; END';
            CREATE TRIGGER keep_row BEFORE DELETE ON cluster_distributed_lock
                FOR EACH ROW WHEN (OLD.resource = '{resource}') EXECUTE FUNCTION keep_row();
            """);
        try
        {
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            guard.CancelAfter(GuardTimeout);

            (await releaser.Invoking(caller => caller.Release(resource, "owner-A", guard.Token))
                .Should().ThrowAsync<InvalidOperationException>("false would say that no row names owner-A any more"))
                .WithMessage($"*'{resource}'*refused to delete*");
        }
        finally
        {
            await Execute("DROP TRIGGER keep_row ON cluster_distributed_lock; DROP FUNCTION keep_row();");
        }

        log.DeletesSent.Should().Be(1, "the same version would be refused again, for ever");
        (await ReadOwner(resource)).Should().Be("owner-A", "the database kept the row");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldThrowAfterAHundredDeletesAndKeepTheRow_WhenATriggerWritesTheRowAgainInsteadOfDeletingIt()
    {
        var resource = NewResource();
        var log = new StatementLog();
        await using var releaser = new Caller(_fixture, log);
        await InsertRow(resource, "owner-A", expired: false);
        await Execute($"""
            CREATE FUNCTION rewrite_row() RETURNS trigger LANGUAGE plpgsql AS '
                BEGIN
                    UPDATE cluster_distributed_lock SET expires_at = expires_at WHERE resource = OLD.resource;
                    RETURN NULL;
                END';
            CREATE TRIGGER rewrite_row BEFORE DELETE ON cluster_distributed_lock
                FOR EACH ROW WHEN (OLD.resource = '{resource}') EXECUTE FUNCTION rewrite_row();
            """);
        try
        {
            // No token ends this call. If it does not end by itself, the wait does, and dropping the trigger lets it finish.
            var release = releaser.Release(resource, "owner-A", CancellationToken.None);

            (await release.Invoking(call => call.WaitAsync(GuardTimeout, TestContext.Current.CancellationToken))
                .Should().ThrowAsync<InvalidOperationException>("a trigger that writes the row again would keep the release busy for ever"))
                .WithMessage($"*'{resource}'*trigger*writes the row again*callers that keep renewing*");
        }
        finally
        {
            await Execute("DROP TRIGGER rewrite_row ON cluster_distributed_lock; DROP FUNCTION rewrite_row();");
        }

        log.DeletesSent.Should().Be(100);
        (await ReadOwner(resource)).Should().Be("owner-A", "the trigger kept the row");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(99)]
    public async Task TryReleaseAsync_ShouldReturnTrueAndDeleteTheRow_WhenItsOwnerRenewsBeforeEachOfTheFirstDeletes(int renewals)
    {
        var resource = NewResource();
        await using var renewer = new Caller(_fixture);
        var log = new StatementLog
        {
            ReadCompleted = count =>
            {
                if (count <= renewals)
                    RunNow(() => renewer.Acquire(resource, "owner-A")).Should().BeTrue("owner-A renews its own lock");
            },
        };
        await using var releaser = new Caller(_fixture, log);
        await InsertRow(resource, "owner-A", expired: false);

        (await releaser.Release(resource, "owner-A")).Should().BeTrue("the renewals ended, and the row still names owner-A");

        log.DeletesSent.Should().Be(renewals + 1, "each renewal makes one DELETE miss");
        (await ReadOwner(resource)).Should().BeNull("the release deleted the renewed row");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalse_WhenTheRowIsGoneAfterItsHundredthDeleteMissed()
    {
        var resource = NewResource();
        await using var other = new Caller(_fixture);
        var log = new StatementLog
        {
            ReadCompleted = count =>
            {
                if (count < 100)
                    RunNow(() => other.Acquire(resource, "owner-A")).Should().BeTrue("owner-A renews its own lock");
                else if (count == 100)
                    RunNow(() => other.Release(resource, "owner-A")).Should().BeTrue("another release of owner-A gets the row first");
            },
        };
        await using var releaser = new Caller(_fixture, log);
        await InsertRow(resource, "owner-A", expired: false);

        (await releaser.Release(resource, "owner-A")).Should().BeFalse("no row names owner-A any more, so there is nothing to give up on");

        log.DeletesSent.Should().Be(100);
        (await ReadOwner(resource)).Should().BeNull();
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

    /// <summary>Runs a call to its end from inside a <see cref="StatementLog"/> callback, which cannot await.</summary>
    private static bool RunNow(Func<Task<bool>> call) => Task.Run(call).WaitAsync(GuardTimeout).GetAwaiter().GetResult();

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

    private int ServerPort => new NpgsqlConnectionStringBuilder(_fixture.ConnectionString).Port;

    private async Task Execute(string sql)
    {
        await using var cmd = _fixture.DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

    private async Task InsertRow(string resource, string owner, bool expired, bool acquiredAtKnown = true)
    {
        await using var cmd = _fixture.DataSource.CreateCommand(
            "INSERT INTO cluster_distributed_lock (resource, owner, expires_at, acquired_at) " +
            "VALUES (@r, @o, NOW() + CASE WHEN @expired THEN INTERVAL '-1 second' ELSE INTERVAL '10 minutes' END, CASE WHEN @known THEN NOW() END)");
        cmd.Parameters.AddWithValue("r", resource);
        cmd.Parameters.AddWithValue("o", owner);
        cmd.Parameters.AddWithValue("expired", expired);
        cmd.Parameters.AddWithValue("known", acquiredAtKnown);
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

        public Caller(PostgresFixture fixture, StatementLog? log = null, LateDeleteProxy? proxy = null, string? isolation = null)
        {
            Name = $"caller-{Guid.NewGuid():N}";
            var builder = new NpgsqlDataSourceBuilder(fixture.ConnectionString);
            builder.ConnectionStringBuilder.ApplicationName = Name;
            if (isolation is not null)
                builder.ConnectionStringBuilder.Options = $"-c default_transaction_isolation={isolation.Replace(" ", "\\ ", StringComparison.Ordinal)}";
            if (log is not null)
                builder.UseLoggerFactory(log);
            if (proxy is not null)
            {
                builder.ConnectionStringBuilder.Host = "127.0.0.1";
                builder.ConnectionStringBuilder.Port = proxy.Port;
                builder.ConnectionStringBuilder.CancellationTimeout = -1; // no wait for an answer to a lost cancel request

                // A token cancelled in the instant between the driver sending a command and waiting for its answer ends
                // the call only at the command timeout. The outcome is the same; this keeps the test short.
                builder.ConnectionStringBuilder.CommandTimeout = 3;
            }

            _dataSource = builder.Build();
            _lock = new PostgresDistributedLock(_dataSource, NullLogger<PostgresDistributedLock>.Instance, TimeProvider.System);
        }

        public string Name { get; }

        public Task<bool> Acquire(string resource, string owner) =>
            _lock.TryAcquireAsync(resource, owner, Expiry, TestContext.Current.CancellationToken).AsTask();

        public Task<bool> Release(string resource, string owner, CancellationToken? cancellationToken = null) =>
            _lock.TryReleaseAsync(resource, owner, cancellationToken ?? TestContext.Current.CancellationToken).AsTask();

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
