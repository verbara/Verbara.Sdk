using Verbara.Sdk.Cluster.Primitives.InMemory;
using FluentAssertions;
using Xunit;

namespace Verbara.Sdk.Cluster.Primitives.Tests;

public sealed class InMemoryDistributedLockTests
{
    [Fact]
    public async Task TryAcquire_ShouldSucceed_WhenLockUnheld()
    {
        var locks = new InMemoryDistributedLock();

        var acquired = await locks.TryAcquireAsync("resource-1", "owner-A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        acquired.Should().BeTrue();
    }

    [Fact]
    public async Task TryAcquire_ShouldFail_WhenHeldByAnotherOwner()
    {
        var locks = new InMemoryDistributedLock();

        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
        (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task TryAcquire_ShouldSucceed_WhenSameOwnerReacquires()
    {
        var locks = new InMemoryDistributedLock();

        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue("same owner must be able to refresh");
    }

    [Fact]
    public async Task TryAcquire_ShouldSucceed_AfterExpiryElapses()
    {
        var time = new FakeTimeProvider();
        var locks = new InMemoryDistributedLock(time);

        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)).Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(2));
        (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)).Should().BeTrue("B must acquire after A's lock expires");
    }

    [Fact]
    public async Task ReleaseAsync_ShouldBeNoOp_WhenOwnerDoesNotMatch()
    {
        var locks = new InMemoryDistributedLock();

        await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await locks.ReleaseAsync("r", "B", TestContext.Current.CancellationToken); // different owner — no-op

        (await locks.TryAcquireAsync("r", "C", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeFalse("A still owns the lock");
    }

    [Fact]
    public async Task ReleaseAsync_ShouldAllowReacquisitionByAnotherOwner()
    {
        var locks = new InMemoryDistributedLock();

        await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await locks.ReleaseAsync("r", "A", TestContext.Current.CancellationToken);

        (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnTrueAndFreeTheLock_WhenOwnerHoldsIt()
    {
        var locks = new InMemoryDistributedLock();
        var ct = TestContext.Current.CancellationToken;
        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();

        (await locks.TryReleaseAsync("r", "A", ct)).Should().BeTrue("A held the lock and this call removed it");

        (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), ct)).Should().BeTrue("the lock is free after the release");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalse_WhenTheLockWasAlreadyReleased()
    {
        var locks = new InMemoryDistributedLock();
        var ct = TestContext.Current.CancellationToken;
        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();
        (await locks.TryReleaseAsync("r", "A", ct)).Should().BeTrue();

        (await locks.TryReleaseAsync("r", "A", ct)).Should().BeFalse("the second release removes nothing");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalseAndKeepTheNewOwnersLock_WhenAnotherOwnerTookOverAfterExpiry()
    {
        var time = new FakeTimeProvider();
        var locks = new InMemoryDistributedLock(time);
        var ct = TestContext.Current.CancellationToken;
        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(1), ct)).Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(2));
        (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();

        (await locks.TryReleaseAsync("r", "A", ct)).Should().BeFalse("B took the lock over, so A's release removes nothing");

        (await locks.TryAcquireAsync("r", "C", TimeSpan.FromSeconds(30), ct)).Should().BeFalse("B still holds the lock");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnTrueAndRemoveTheEntry_WhenTheExpiredLockWasNotTakenOver()
    {
        var time = new FakeTimeProvider();
        var locks = new InMemoryDistributedLock(time);
        var ct = TestContext.Current.CancellationToken;
        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(1), ct)).Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(2));

        (await locks.TryReleaseAsync("r", "A", ct)).Should().BeTrue("the expired entry still named A and this call removed it");

        (await locks.TryReleaseAsync("r", "A", ct)).Should().BeFalse("the entry is gone");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalseAndKeepTheOtherOwnersLock_WhenAnotherOwnerHoldsItUnexpired()
    {
        var time = new FakeTimeProvider();
        var locks = new InMemoryDistributedLock(time);
        var ct = TestContext.Current.CancellationToken;
        (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();
        time.Advance(TimeSpan.FromSeconds(10));

        (await locks.TryReleaseAsync("r", "A", ct)).Should().BeFalse("the entry names B, so A's release removes nothing");

        (await locks.TryAcquireAsync("r", "C", TimeSpan.FromSeconds(30), ct)).Should().BeFalse("B still holds the unexpired lock");
        (await locks.TryReleaseAsync("r", "B", ct)).Should().BeTrue("B's entry was left in place");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldReturnFalse_WhenTheLockWasNeverTaken()
    {
        var locks = new InMemoryDistributedLock();
        var ct = TestContext.Current.CancellationToken;

        (await locks.TryReleaseAsync("r", "A", ct)).Should().BeFalse("no entry for the resource exists");

        (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), ct)).Should().BeTrue("the release created nothing");
    }

    [Fact]
    public async Task ReleaseAsync_ShouldNotRemoveAnotherOwnersLock_WhenItTakesOverTheExpiredLockConcurrently()
    {
        var lost = await CountTakeoversLostToARacingRelease(async (locks, ct) => await locks.ReleaseAsync("r", "A", ct));

        lost.Should().Be(0, "a release by the previous owner must never delete the lock B now holds");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldNotRemoveAnotherOwnersLock_WhenItTakesOverTheExpiredLockConcurrently()
    {
        var lost = await CountTakeoversLostToARacingRelease(async (locks, ct) => await locks.TryReleaseAsync("r", "A", ct));

        lost.Should().Be(0, "a release by the previous owner must never delete the lock B now holds");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldRemoveTheOwnersLock_WhenTheSameOwnerRenewsItConcurrently()
    {
        var missed = await CountReleasesMissedOnARacingRenewal();

        missed.Should().Be(0, "A's entry names A for the whole race, so A's release must remove it and return true");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldThrowAndKeepTheLock_WhenItsCancellationWasAlreadyRequested()
    {
        var locks = new InMemoryDistributedLock();
        var ct = TestContext.Current.CancellationToken;
        (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();

        await locks.Invoking(async l => await l.TryReleaseAsync("r", "A", new CancellationToken(canceled: true)))
            .Should().ThrowAsync<OperationCanceledException>();

        (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), ct)).Should().BeFalse("A still holds the lock");
    }

    [Fact]
    public async Task TryReleaseAsync_ShouldKeepTheLockItsOwnerAcquiredAgain_WhenItWasCancelledBeforeThatAcquisition()
    {
        var lost = await CountAcquisitionsLostToACancelledRelease();

        lost.Should().Be(0, "a release removes nothing its owner acquired after cancelling it");
    }

    // A holds the lock. A's release races A's own cancellation of it followed by a re-acquisition. The clock stands
    // still, so the new entry has the same owner and the same expiry as the old one: only its identity tells them apart.
    private static async Task<int> CountAcquisitionsLostToACancelledRelease()
    {
        const int iterations = 20_000;
        var time = new FakeTimeProvider();
        var ct = TestContext.Current.CancellationToken;
        var lost = 0;

        for (var i = 0; i < iterations; i++)
        {
            var locks = new InMemoryDistributedLock(time);
            (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();

            using var cancellation = new CancellationTokenSource();
            using var start = new Barrier(2);
            var releasing = Task.Run(
                async () =>
                {
                    start.SignalAndWait(ct);
                    try
                    {
                        await locks.TryReleaseAsync("r", "A", cancellation.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // The cancellation came first.
                    }
                },
                ct);
            var acquiring = Task.Run(
                async () =>
                {
                    start.SignalAndWait(ct);
                    await cancellation.CancelAsync();
                    return await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), ct);
                },
                ct);
            await releasing;
            (await acquiring).Should().BeTrue("A may always acquire its own lock");

            if (await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), ct))
                lost++;
        }

        return lost;
    }

    // A holds the lock. A's release races A's own re-acquisition with the clock advanced, so the renewal
    // writes a different expiry. A renewal never removes the entry, so some entry naming A exists until the
    // release removes it: every release must return true, whichever order the two land in.
    private static async Task<int> CountReleasesMissedOnARacingRenewal()
    {
        const int iterations = 20_000;
        var time = new FakeTimeProvider();
        var ct = TestContext.Current.CancellationToken;
        var missed = 0;

        for (var i = 0; i < iterations; i++)
        {
            var locks = new InMemoryDistributedLock(time);
            (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), ct)).Should().BeTrue();
            time.Advance(TimeSpan.FromSeconds(1));

            using var start = new Barrier(2);
            var releasing = Task.Run(async () => { start.SignalAndWait(ct); return await locks.TryReleaseAsync("r", "A", ct); }, ct);
            var renewing = Task.Run(async () => { start.SignalAndWait(ct); return await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(30), ct); }, ct);
            var released = await releasing;
            (await renewing).Should().BeTrue("A may always renew its own lock");

            if (!released)
                missed++;
        }

        return missed;
    }

    // A's lease has expired but its entry is still stored. A's release and B's takeover race:
    // whichever order they land in, B's lock must survive when B's acquisition reports success.
    private static async Task<int> CountTakeoversLostToARacingRelease(Func<InMemoryDistributedLock, CancellationToken, Task> release)
    {
        const int iterations = 20_000;
        var time = new FakeTimeProvider();
        var ct = TestContext.Current.CancellationToken;
        var lost = 0;

        for (var i = 0; i < iterations; i++)
        {
            var locks = new InMemoryDistributedLock(time);
            (await locks.TryAcquireAsync("r", "A", TimeSpan.FromSeconds(1), ct)).Should().BeTrue();
            time.Advance(TimeSpan.FromSeconds(2));

            using var start = new Barrier(2);
            var releasing = Task.Run(async () => { start.SignalAndWait(ct); await release(locks, ct); }, ct);
            var takeover = Task.Run(async () => { start.SignalAndWait(ct); return await locks.TryAcquireAsync("r", "B", TimeSpan.FromSeconds(30), ct); }, ct);
            await releasing;
            var bWon = await takeover;

            if (bWon && await locks.TryAcquireAsync("r", "C", TimeSpan.FromSeconds(30), ct))
                lost++;
        }

        return lost;
    }
}
