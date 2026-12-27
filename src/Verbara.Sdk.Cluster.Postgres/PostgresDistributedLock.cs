using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Verbara.Sdk.Cluster.Primitives;
using Verbara.Sdk.Data.Npgsql;

namespace Verbara.Sdk.Cluster.Postgres;

/// <summary>
/// Postgres-backed <see cref="IDistributedLock"/> implementation. Uses a single-row
/// <c>cluster_distributed_lock</c> table with an atomic upsert keyed on
/// <c>resource</c> (primary key); a row is owned by the supplied <em>owner</em> token
/// until either the caller releases it or <c>expires_at</c> elapses. Server-side
/// <c>NOW()</c> comparisons make pod clock skew irrelevant.
/// </summary>
/// <remarks>
/// <para>
/// The acquire SQL is a single statement: an <c>INSERT … ON CONFLICT (resource) DO UPDATE
/// … WHERE owner = EXCLUDED.owner OR expires_at &lt; NOW()</c> with a <c>RETURNING</c>
/// projection that yields a single boolean <c>won</c>. Postgres evaluates the WHERE on the
/// conflicting row atomically; a contender either wins (own row inserted, or the held row
/// was expired / belongs to the same owner) or loses (RETURNING yields no row).
/// </para>
/// <para>
/// <c>acquired_at</c> records since when the current owner <em>name</em> holds the lock, by the server
/// clock: an insert, or a win over an expired row (whoever held it), stamps <c>NOW()</c>; a renewal by the
/// same owner while <c>expires_at</c> has not passed keeps the stored value, including <c>NULL</c>
/// ("unknown") on a row written before the V002 migration or by an earlier SDK. It measures the tenure of
/// the owner name (machine or pod), not of the process: a process restarted under the same name before
/// expiry inherits the dead process's time. A reader that needs its own tenure uses
/// <c>max(acquired_at, its own first observation)</c>, which also covers a staggered deploy, where an
/// earlier SDK's upsert sets only <c>owner</c> and <c>expires_at</c> and leaves the previous value.
/// </para>
/// <para>
/// Release removes the version of the row it read. <see cref="TryReleaseAsync"/> reads the row's <c>xmin</c> in one round
/// trip and sends <c>DELETE WHERE resource = … AND owner = … AND xmin = …</c> in a second. Every acquisition and renewal writes
/// a new version, and the token is checked between the read and the DELETE, so a DELETE that runs late (a stalled
/// connection, a call that was cancelled or timed out) matches nothing the same owner acquired or renewed after the call ended
/// or was cancelled. The version has to travel through the client: read inside the DELETE, by a subselect or a batch, it would
/// be the version of the row that is there when the late request arrives.
/// </para>
/// <para>
/// When the DELETE matches nothing, the row is read again. If it is gone, names another owner, or its <c>acquired_at</c> is not
/// the one read first, the entry this call set out to release no longer exists: the answer is <c>false</c> and the row stays. If
/// <c>acquired_at</c> is the same, the owner renewed the lock meanwhile, and the renewed version is deleted instead. An earlier
/// SDK that does not write <c>acquired_at</c> looks the same when it acquires the expired lock for that owner. Under READ
/// COMMITTED a DELETE that waits on a concurrent write of the row checks the owner and the version again on the new one.
/// <see cref="ReleaseAsync"/> does the same and discards the answer.
/// </para>
/// <para>
/// If the row read again is the very version the DELETE named, nobody wrote it and the database refused the DELETE (a trigger
/// or a row-security policy). The row still names the owner, so the call throws <see cref="InvalidOperationException"/>
/// instead of answering <c>false</c>. A trigger that keeps the row but writes it again cannot be told from a renewal: every
/// read finds a new version with the same <c>acquired_at</c>. So the call also throws
/// <see cref="InvalidOperationException"/>, and the row stays, once 100 DELETEs in a row have removed nothing.
/// Callers that renew the lock within milliseconds of each other while it is released can reach that limit too.
/// </para>
/// <para>
/// Any other call that throws leaves unknown whether the row it read was removed: the server may have committed the DELETE already, or
/// may still run it. The guarantee for later rows rests on transaction ids not being handed out twice while a DELETE is on its
/// way; a server that lost committed transactions in a failover, or used up the 32-bit id space, could repeat one.
/// </para>
/// </remarks>
internal sealed class PostgresDistributedLock : IDistributedLock
{
    private const string AcquireSql = """
        INSERT INTO cluster_distributed_lock (resource, owner, expires_at, acquired_at)
        VALUES (@resource, @owner, NOW() + @expiry_interval, NOW())
        ON CONFLICT (resource) DO UPDATE
        SET owner = EXCLUDED.owner,
            expires_at = EXCLUDED.expires_at,
            acquired_at = CASE
                WHEN cluster_distributed_lock.owner = EXCLUDED.owner
                 AND cluster_distributed_lock.expires_at >= NOW()
                THEN cluster_distributed_lock.acquired_at
                ELSE EXCLUDED.acquired_at
            END
        WHERE cluster_distributed_lock.owner = @owner
           OR cluster_distributed_lock.expires_at < NOW()
        RETURNING owner = @owner AS won;
        """;

    private const string ReadVersionSql = """
        SELECT xmin, acquired_at FROM cluster_distributed_lock
        WHERE resource = @resource AND owner = @owner;
        """;

    private const string ReleaseSql = """
        DELETE FROM cluster_distributed_lock
        WHERE resource = @resource AND owner = @owner AND xmin = @version;
        """;

    /// <summary>
    /// How many DELETEs in a row may remove nothing, while the row still names the owner with the same <c>acquired_at</c>,
    /// before a release gives up. Why 100: each miss needs a renewal between a read and its DELETE, and a holder renews far less
    /// often than that, so real renewals stay well below it, while a trigger that writes the row again reaches it soon.
    /// </summary>
    private const int MaxConsecutiveMisses = 100;

    private readonly NpgsqlDataSource _dataSource;
    private readonly ILogger<PostgresDistributedLock> _logger;
    private readonly TimeProvider _timeProvider;

    public PostgresDistributedLock(
        NpgsqlDataSource dataSource,
        ILogger<PostgresDistributedLock> logger,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _dataSource = dataSource;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryAcquireAsync(string resource, string owner, TimeSpan expiry, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        ArgumentException.ThrowIfNullOrEmpty(owner);

        // QueryFirstOrDefaultAsync<bool?> would return null when the WHERE clause rejects the
        // conflict update (no RETURNING row). A null result means "lock held by another active
        // owner" → caller did NOT win.
        var won = await _dataSource.QueryFirstOrDefaultAsync<bool?>(
            AcquireSql,
            p =>
            {
                p.Add(new NpgsqlParameter("resource", NpgsqlDbType.Text) { Value = resource });
                p.Add(new NpgsqlParameter("owner", NpgsqlDbType.Text) { Value = owner });
                p.Add(new NpgsqlParameter("expiry_interval", NpgsqlDbType.Interval) { Value = expiry });
            },
            r => r.GetBoolean(0),
            cancellationToken).ConfigureAwait(false);

        return won == true;
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(string resource, string owner, CancellationToken cancellationToken = default)
        => await TryReleaseAsync(resource, owner, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<bool> TryReleaseAsync(string resource, string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resource);
        ArgumentException.ThrowIfNullOrEmpty(owner);

        var first = await ReadVersionAsync(resource, owner, cancellationToken).ConfigureAwait(false);
        var current = first;
        var misses = 0;
        while (current is not null && current.AcquiredAt == first!.AcquiredAt)
        {
            if (misses == MaxConsecutiveMisses)
            {
                throw new InvalidOperationException(
                    $"The lock on '{resource}' was not released: {MaxConsecutiveMisses} DELETEs in a row removed nothing and its row still names the owner. " +
                    "Look for a trigger on cluster_distributed_lock that writes the row again instead of letting it go, or for callers that keep renewing this lock.");
            }

            // After every read and before every DELETE: a version read before the cancellation can never be that of a row
            // acquired after it.
            cancellationToken.ThrowIfCancellationRequested();
            if (await DeleteVersionAsync(resource, owner, current.Version, cancellationToken).ConfigureAwait(false))
                return true;

            misses++;
            var tried = current.Version;
            current = await ReadVersionAsync(resource, owner, cancellationToken).ConfigureAwait(false);

            // Nobody wrote the row, yet the DELETE matched nothing: the database refuses it (a trigger or a row-security
            // policy) and would refuse it for ever. Not false, which says that this owner no longer holds the lock.
            if (current?.Version == tried)
            {
                throw new InvalidOperationException(
                    $"The lock on '{resource}' was not released: the database refused to delete its row, which still names the owner. " +
                    "Look for a trigger or a row-security policy on cluster_distributed_lock.");
            }
        }

        return false;
    }

    private Task<RowVersion?> ReadVersionAsync(string resource, string owner, CancellationToken cancellationToken) =>
        _dataSource.QueryFirstOrDefaultAsync<RowVersion>(
            ReadVersionSql,
            p =>
            {
                p.Add(new NpgsqlParameter("resource", NpgsqlDbType.Text) { Value = resource });
                p.Add(new NpgsqlParameter("owner", NpgsqlDbType.Text) { Value = owner });
            },
            RowVersion.Map,
            cancellationToken);

    private async Task<bool> DeleteVersionAsync(string resource, string owner, uint version, CancellationToken cancellationToken) =>
        await _dataSource.ExecuteAsync(
            ReleaseSql,
            p =>
            {
                p.Add(new NpgsqlParameter("resource", NpgsqlDbType.Text) { Value = resource });
                p.Add(new NpgsqlParameter("owner", NpgsqlDbType.Text) { Value = owner });
                p.Add(new NpgsqlParameter("version", NpgsqlDbType.Xid) { Value = version });
            },
            cancellationToken).ConfigureAwait(false) == 1;

    /// <summary>One version of a lock's row: <c>xmin</c> changes with every write, <c>acquired_at</c> with every new tenure.</summary>
    private sealed class RowVersion
    {
        public required uint Version { get; init; }

        public required DateTimeOffset? AcquiredAt { get; init; }

        public static RowVersion Map(NpgsqlDataReader reader) => new()
        {
            Version = reader.GetFieldValue<uint>(reader.GetOrdinal("xmin")),
            AcquiredAt = reader.GetDateTimeOffsetOrNull("acquired_at"),
        };
    }
}
