namespace Verbara.Sdk.Cluster.Primitives;

/// <summary>
/// Abstraction for a cluster-wide mutual-exclusion lock with owner-based semantics and
/// automatic expiry. A lock is scoped by a <em>resource</em> name; ownership is identified
/// by an arbitrary <em>owner</em> token supplied by the caller.
/// </summary>
/// <remarks>
/// Implementations must honor these invariants:
/// <list type="bullet">
/// <item><description>A successful <see cref="TryAcquireAsync"/> call grants exclusive access to <em>resource</em> for the supplied owner until either <see cref="ReleaseAsync"/> or <see cref="TryReleaseAsync"/> removes it or the expiry elapses.</description></item>
/// <item><description>Re-acquisition by the same owner is allowed and refreshes the expiry.</description></item>
/// <item><description><see cref="ReleaseAsync"/> and <see cref="TryReleaseAsync"/> remove the entry naming the owner whether or not it expired; they are a no-op when the entry is absent or names another owner.</description></item>
/// <item><description>A release never removes an entry that the same owner acquired or renewed after the call ended or after its cancellation was requested, whichever came first, however late the removal reaches the store.</description></item>
/// <item><description><see cref="TryReleaseAsync"/> reports whether it removed the entry; <see cref="ReleaseAsync"/> removes the same entries without reporting.</description></item>
/// </list>
/// </remarks>
public interface IDistributedLock
{
    /// <summary>
    /// Attempts to acquire the lock for <paramref name="resource"/> on behalf of
    /// <paramref name="owner"/>, with the supplied <paramref name="expiry"/>.
    /// </summary>
    /// <returns><c>true</c> if the caller now holds the lock; <c>false</c> if it is already held by another owner.</returns>
    ValueTask<bool> TryAcquireAsync(string resource, string owner, TimeSpan expiry, CancellationToken cancellationToken = default);

    /// <summary>Releases the lock for <paramref name="resource"/> when owned by <paramref name="owner"/>.</summary>
    /// <remarks>
    /// Removes the same entries as <see cref="TryReleaseAsync"/> and discards the answer. A no-op when no entry for
    /// <paramref name="resource"/> names <paramref name="owner"/>. Throws where that method throws.
    /// </remarks>
    ValueTask ReleaseAsync(string resource, string owner, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the lock for <paramref name="resource"/> when owned by <paramref name="owner"/>, and reports whether
    /// this call removed it.
    /// </summary>
    /// <param name="resource">The lock's resource name.</param>
    /// <param name="owner">The owner token the entry must name for it to be removed.</param>
    /// <param name="cancellationToken">Cancels the release.</param>
    /// <returns>
    /// <c>true</c> when this call removed an entry for <paramref name="resource"/> that named
    /// <paramref name="owner"/>, including an entry whose expiry had passed and that no other owner had acquired yet.
    /// <c>false</c> when this call removed nothing because no entry for <paramref name="resource"/> named
    /// <paramref name="owner"/>: the entry was absent, already released, or taken over by another owner, whose lock is
    /// left in place. <c>false</c> also covers an entry that the same owner acquired anew while the call ran (after its
    /// expiry, or after a removal): an implementation may keep that entry.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The owner check and the removal are one atomic step, so a takeover that lands while the release runs is never
    /// removed. A renewal of an unexpired entry by the same owner that lands while the release runs does not make it miss:
    /// the renewed entry is removed and the call returns <c>true</c>, unless its cancellation was requested first. A store that
    /// runs at a stricter isolation than its default may throw instead, and so may an implementation whose removal missed many
    /// times in a row; neither then removes anything.
    /// </para>
    /// <para>
    /// A call that throws after the release was sent (a timeout, a cancellation, a lost connection) reports nothing, so
    /// it is unknown whether the entry it set out to release was removed: the removal may already have happened, or may still
    /// happen after the exception. It never reaches an entry that the same owner acquired or renewed after the call ended or
    /// after its cancellation was requested, whichever came first, so the owner may acquire the lock again at once. A later
    /// call that returns <c>false</c> is not proof that another owner took the entry over; it may only mean the earlier call
    /// removed it.
    /// </para>
    /// <para>
    /// An acquisition or renewal that overlaps the call counts from the moment the store applied it, not from the moment it
    /// returned; one started after the call ended or was cancelled is always safe.
    /// </para>
    /// <para>
    /// To an implementer: comparing the owner is not enough, because a removal that arrives late finds the same owner's new
    /// entry. Compare something that every acquisition and renewal changes, read it before the removal is sent, and check
    /// <paramref name="cancellationToken"/> between the two, again before every retry. Against a remote store, limit the
    /// retries and throw at the limit.
    /// </para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">
    /// May be thrown when <paramref name="cancellationToken"/> is cancelled; whether the entry was removed is then unknown.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// May be thrown when the store refuses to remove the entry although it still names <paramref name="owner"/>, or when the
    /// removal keeps missing because the entry is written again each time; the entry is then left in place. A derived type,
    /// such as <see cref="ObjectDisposedException"/>, does not carry this meaning.
    /// </exception>
    ValueTask<bool> TryReleaseAsync(string resource, string owner, CancellationToken cancellationToken = default);
}
