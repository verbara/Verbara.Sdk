using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Verbara.Sdk.Data.Npgsql;
using Verbara.Sdk.Sessions.Extensions;
using Verbara.Sdk.Sessions.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Verbara.Sdk.Sessions.Postgres;

/// <summary>
/// Postgres-backed <see cref="SessionStoreBase"/>. Persists active and completed sessions as
/// JSONB rows in a single table, with secondary indexes on <c>linked_id</c> and partial index
/// on active sessions (<c>completed_at IS NULL</c>). All JSON is emitted via
/// <see cref="SessionJsonContext"/> (source-generated) so the store is AOT-safe. Npgsql
/// parameters are passed by value only — table/schema identifiers are validated at
/// registration time and interpolated safely into SQL.
/// </summary>
/// <remarks>
/// With <see cref="PostgresSessionStoreOptions.ActiveRecordTtl"/> set and the store armed by the SDK's sessions host,
/// every row this store writes carries this store's owner id, the host's maintenance beats an owner row in
/// <c>{table}_owners</c>, and any store's maintenance ends the active rows whose owner stopped beating. With
/// <see cref="PostgresSessionStoreOptions.CompletedRetention"/> set, the same maintenance deletes old ended rows. Both
/// need the migration <c>002_add_session_owners.sql</c>; with both unset, or the store never armed, the store sends
/// exactly the SQL it sent before those options existed. Armed, a call the session manager released without its ending
/// stops being owned unless the manager holds its session id again; a call you save through this store yourself
/// after the manager released it is owned again by this store, and stays active until it ends or this process stops
/// beating.
/// </remarks>
public sealed partial class PostgresSessionStore : SessionStoreBase
{
    private static readonly CallSessionState[] TerminalStates =
        [CallSessionState.Completed, CallSessionState.Failed, CallSessionState.TimedOut];

    private readonly NpgsqlDataSource _dataSource;
    private readonly PostgresSessionStoreOptions _options;
    private readonly string _qualifiedTable;
    private readonly string _upsertSql;
    private readonly string _getByIdSql;
    private readonly string _getActiveSql;
    private readonly string _getByLinkedIdSql;
    private readonly string _getByServerAndLinkedIdSql;
    private readonly string _deleteSql;
    private readonly string _upsertOwnedSql;
    private readonly string _recoverOwnedSql;
    private readonly string _heartbeatSql;
    private readonly string _releaseOwnedSql;
    private readonly string _sweepFirstPageSql;
    private readonly string _sweepNextPageSql;
    private readonly string _sweepEndSql;
    private readonly string _deleteDeadOwnersSql;
    private readonly string _deleteRetainedSql;

    /// <summary>How many rows one sweep pass reads.</summary>
    private const int SweepPageSize = 500;

    /// <summary>How many ended rows one retention pass deletes.</summary>
    private const int RetentionPageSize = 1000;

    /// <summary>This store's owner id: the one name its rows and its owner row carry while it is armed.</summary>
    internal string OwnerId { get; } = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Set once by <see cref="ArmMaintenance"/>, when an option of the maintenance is set.</summary>
    private volatile bool _armed;

    /// <summary>
    /// The ids of calls the manager let go of without their ending, whose rows this store stops owning, each with the
    /// value <see cref="_sequence"/> took for it.
    /// </summary>
    private readonly ConcurrentQueue<(string Id, long Seq)> _released = new();

    /// <summary>
    /// One number line for this store's armed saves and its releases. Every armed save writes a value to the row's
    /// <c>owner_seq</c>, which keeps the highest value of its owner's saves, and a release clears the owner only of a
    /// row whose <c>owner_seq</c> is below the release's own value, so a save numbered after the release keeps the row
    /// its own. The manager stops holding a call before it tells the store, so a release numbered at or below the value
    /// a run read before reading the held sessions was already out of that read. A run's recovery write of that read is
    /// numbered at that same value, never above a release told after the read.
    /// </summary>
    private long _sequence;

    // The last save of each call with a save still running, which the call's next save waits for (SaveAsync). An entry
    // leaves when that save ends with none queued behind it. Guarded by _saveTailsGate.
    private readonly Dictionary<string, Task> _saveTails = new(StringComparer.Ordinal);
    private readonly Lock _saveTailsGate = new();

    /// <summary>
    /// Released ids taken off <see cref="_released"/>, with the newest count of each, whose write has not succeeded yet:
    /// kept for the next run until it does. Touched only by a maintenance run; runs never overlap.
    /// </summary>
    private readonly Dictionary<string, long> _releasePending = new(StringComparer.Ordinal);

    /// <summary>
    /// Set when a beat found this store's owner row missing or stale (its first beat included: its saves carried its
    /// owner id before it beat), or failed to answer (the server may have committed it and used up that reading),
    /// cleared once its held calls were written again: a failed write is retried on the next run, whose beat no longer
    /// says so. Touched only by a maintenance run.
    /// </summary>
    private bool _recoveryPending;

    /// <summary>Test seam: awaited by the sweep between reading the expired rows and ending them.</summary>
    internal Func<ValueTask>? SweepEndHook { get; set; }

    /// <summary>
    /// Test seam: awaited by a run after its beat (and any recovery write that beat asked for), before it takes its
    /// released ids.
    /// </summary>
    internal Func<ValueTask>? ReleaseWriteHook { get; set; }

    /// <summary>
    /// Test seam: awaited by a run right after its beat statement returned, before the run reads the answer: a hook
    /// that throws is a beat the server committed and whose answer the client lost.
    /// </summary>
    internal Func<ValueTask>? BeatAnsweredHook { get; set; }

    /// <summary>
    /// Create a new store from a data source and options value.
    /// Internal to avoid DI ambiguity if a consumer registers <see cref="PostgresSessionStoreOptions"/>
    /// as a singleton directly. Use the <see cref="IOptions{TOptions}"/> ctor from DI; tests reach
    /// this via <c>InternalsVisibleTo</c>.
    /// </summary>
    internal PostgresSessionStore(NpgsqlDataSource dataSource, PostgresSessionStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(options);
        _dataSource = dataSource;
        _options = options;

        _qualifiedTable = $"\"{_options.SchemaName}\".\"{_options.TableName}\"";

        _upsertSql = string.Format(
            CultureInfo.InvariantCulture,
            """
            INSERT INTO {0} (session_id, linked_id, server_id, state, direction, created_at, updated_at, completed_at, snapshot)
            VALUES (@session_id, @linked_id, @server_id, @state, @direction, @created_at, @updated_at, @completed_at, @snapshot)
            ON CONFLICT (session_id) DO UPDATE SET
                linked_id    = EXCLUDED.linked_id,
                server_id    = EXCLUDED.server_id,
                state        = EXCLUDED.state,
                direction    = EXCLUDED.direction,
                updated_at   = EXCLUDED.updated_at,
                completed_at = EXCLUDED.completed_at,
                snapshot     = EXCLUDED.snapshot
            """,
            _qualifiedTable);

        _getByIdSql = string.Format(
            CultureInfo.InvariantCulture,
            "SELECT snapshot FROM {0} WHERE session_id = @id",
            _qualifiedTable);

        _getActiveSql = string.Format(
            CultureInfo.InvariantCulture,
            "SELECT session_id, snapshot FROM {0} WHERE completed_at IS NULL",
            _qualifiedTable);

        _getByLinkedIdSql = string.Format(
            CultureInfo.InvariantCulture,
            "SELECT DISTINCT ON (server_id) snapshot FROM {0} WHERE linked_id = @linked ORDER BY server_id, created_at DESC LIMIT 2",
            _qualifiedTable);

        _getByServerAndLinkedIdSql = string.Format(
            CultureInfo.InvariantCulture,
            "SELECT snapshot FROM {0} WHERE linked_id = @linked AND server_id = @server ORDER BY created_at DESC LIMIT 1",
            _qualifiedTable);

        _deleteSql = string.Format(
            CultureInfo.InvariantCulture,
            "DELETE FROM {0} WHERE session_id = @id",
            _qualifiedTable);

        // The maintenance's SQL. None of it is sent unless the store is armed with an option set; the strings above are
        // the ones every other store sends, unchanged.
        var ownersTable = $"\"{_options.SchemaName}\".\"{_options.TableName}_owners\"";

        // The row's sequence never goes down under one owner: a save that lands after a later-numbered one of the same
        // store keeps the higher number. A save by another owner writes its own (the numbers are per store).
        // Positional placeholders, bound in this order by BindSaveParameters: Npgsql sends positional SQL as written,
        // while it rewrites named SQL into a new string on every execution (plus a substring per placeholder and a name
        // lookup), a per-save allocation that grows with the statement's length. The unarmed upsert keeps its names.
        _upsertOwnedSql = string.Format(
            CultureInfo.InvariantCulture,
            """
            INSERT INTO {0} AS cur (session_id, linked_id, server_id, state, direction, created_at, updated_at, completed_at, snapshot, owner_id, owner_seq)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
            ON CONFLICT (session_id) DO UPDATE SET
                linked_id    = EXCLUDED.linked_id,
                server_id    = EXCLUDED.server_id,
                state        = EXCLUDED.state,
                direction    = EXCLUDED.direction,
                updated_at   = EXCLUDED.updated_at,
                completed_at = EXCLUDED.completed_at,
                snapshot     = EXCLUDED.snapshot,
                owner_id     = EXCLUDED.owner_id,
                owner_seq    = CASE WHEN cur.owner_id = EXCLUDED.owner_id
                                    THEN GREATEST(cur.owner_seq, EXCLUDED.owner_seq)
                                    ELSE EXCLUDED.owner_seq END
            """,
            _qualifiedTable);

        // The recovery write of a store taken for dead: the same upsert, bound the same way plus the expiry ($12),
        // numbered at the mark taken before the read whose snapshots it writes. It restores what this store's own saves
        // established and never makes a new claim over a row another live store owns. It writes over a row only while
        // that row is active or was ended by a sweep (metadata cause = expired), so a call's real ending saved meanwhile
        // stays, and only when the row has no owner, or is this store's and was not saved by it after that mark (whose
        // snapshot is newer than the read's), or is another store's that a sweep could take from it: that store has no
        // owner row younger than the expiry and the row, while active, was saved more than the expiry ago (a store armed
        // but not beaten yet saves under its owner id before its owner row exists).
        _recoverOwnedSql = _upsertOwnedSql + string.Format(
            CultureInfo.InvariantCulture,
            """

            WHERE (cur.completed_at IS NULL OR cur.snapshot -> 'metadata' ->> '{0}' = '{1}')
              AND (
                    cur.owner_id IS NULL
                 OR (cur.owner_id = EXCLUDED.owner_id
                     AND (cur.owner_seq IS NULL OR cur.owner_seq <= EXCLUDED.owner_seq))
                 OR (cur.owner_id <> EXCLUDED.owner_id
                     AND (cur.completed_at IS NOT NULL OR cur.updated_at < now() - $12)
                     AND NOT EXISTS (SELECT 1 FROM {2} o
                                     WHERE o.owner_id = cur.owner_id
                                       AND o.alive_at >= now() - $12))
                  )
            """,
            Manager.CallSessionManager.EndingProvenanceKey,
            Manager.CallSessionManager.EndingProvenanceExpired,
            ownersTable);

        // One statement: the owner row is written, and the value it had before says whether this store may have been
        // taken for dead (a data-modifying CTE runs whether or not it is read; both parts see the same snapshot). The
        // beat judges against a shorter horizon than a sweep does (@fresh, the expiry less one interval): another
        // store's sweep that starts while this beat is still in flight reads the old value against a later now(), so
        // a beat that judged itself by the full expiry could read fresh while that sweep read it dead and ended its rows.
        _heartbeatSql = string.Format(
            CultureInfo.InvariantCulture,
            """
            WITH prev AS (SELECT alive_at FROM {0} WHERE owner_id = @me),
            beat AS (
                INSERT INTO {0} (owner_id, alive_at) VALUES (@me, now())
                ON CONFLICT (owner_id) DO UPDATE SET alive_at = EXCLUDED.alive_at
                RETURNING 1)
            SELECT COALESCE((SELECT alive_at >= now() - @fresh FROM prev), false) AS fresh
            """,
            ownersTable);

        // Each id with its release's number: a row this store saved after the release (a higher owner_seq) stays its
        // own. A row with no owner_seq shows no such save, so the release applies to it.
        _releaseOwnedSql = string.Format(
            CultureInfo.InvariantCulture,
            """
            UPDATE {0} AS s SET owner_id = NULL
            FROM unnest(@ids, @seqs) AS r(session_id, seq)
            WHERE s.session_id = r.session_id AND s.owner_id = @me AND s.completed_at IS NULL
              AND (s.owner_seq IS NULL OR s.owner_seq < r.seq)
            """,
            _qualifiedTable);

        // The first page takes every key from the lowest, the empty string, so a row a host saved under an empty id is
        // read too; each later page starts past the last key read. The same statement and parameters but for that bound.
        _sweepFirstPageSql = SweepPageSql(">=");
        _sweepNextPageSql = SweepPageSql(">");

        string SweepPageSql(string bound) => string.Format(
            CultureInfo.InvariantCulture,
            """
            SELECT s.session_id, s.snapshot, s.updated_at FROM {0} s
            WHERE s.completed_at IS NULL AND s.updated_at < now() - @ttl AND s.session_id {2} @after
              AND NOT EXISTS (SELECT 1 FROM {1} o WHERE o.owner_id = s.owner_id AND o.alive_at >= now() - @ttl)
            ORDER BY s.session_id
            LIMIT @limit
            """,
            _qualifiedTable,
            ownersTable,
            bound);

        // The owner is checked again when the row is ended: a beat that landed after the read keeps the row active.
        _sweepEndSql = string.Format(
            CultureInfo.InvariantCulture,
            """
            UPDATE {0} AS s SET state = @state, completed_at = @completed_at, updated_at = now(), snapshot = @snapshot
            WHERE s.session_id = @id AND s.completed_at IS NULL AND s.updated_at = @seen
              AND NOT EXISTS (SELECT 1 FROM {1} o WHERE o.owner_id = s.owner_id AND o.alive_at >= now() - @ttl)
            """,
            _qualifiedTable,
            ownersTable);

        _deleteDeadOwnersSql = string.Format(
            CultureInfo.InvariantCulture,
            "DELETE FROM {0} WHERE alive_at < now() - 2 * @ttl",
            ownersTable);

        // The cutoff is checked again on the row deleted: a row written again while this statement waits on its lock
        // (restored to active, or ended again just now) is re-read at its new version, the subquery's pick is not.
        _deleteRetainedSql = string.Format(
            CultureInfo.InvariantCulture,
            """
            DELETE FROM {0} WHERE session_id IN (
                SELECT session_id FROM {0} WHERE completed_at < now() - @retention LIMIT @limit)
              AND completed_at < now() - @retention
            """,
            _qualifiedTable);
    }

    /// <summary>Create a new store from an <see cref="NpgsqlDataSource"/> and bound <see cref="IOptions{TOptions}"/>.</summary>
    public PostgresSessionStore(NpgsqlDataSource dataSource, IOptions<PostgresSessionStoreOptions> options)
        : this(dataSource, (options ?? throw new ArgumentNullException(nameof(options))).Value)
    {
    }

    private static bool IsTerminal(CallSessionState state) =>
        Array.IndexOf(TerminalStates, state) >= 0;

    private static string Serialize(CallSessionSnapshot snapshot) =>
        JsonSerializer.Serialize(snapshot, SessionJsonContext.Default.CallSessionSnapshot);

    private static CallSessionSnapshot? Deserialize(string? json) =>
        string.IsNullOrEmpty(json)
            ? null
            : CallSessionSnapshot.ReadOne(json);

    /// <summary>The live rows' owner while the store is armed with an expiry, else <see langword="null"/>.</summary>
    private string? ArmedOwner => _armed && _options.ActiveRecordTtl is not null ? OwnerId : null;

    /// <summary>The upsert for this save: the one of every store, or, armed, the same with this store's owner id.</summary>
    internal string UpsertSql(string? owner) => owner is null ? _upsertSql : _upsertOwnedSql;

    /// <summary>The next value of <see cref="_sequence"/> for an armed save, or 0 for an unarmed one (not sent).</summary>
    private long NextSaveSequence(string? owner) => owner is null ? 0 : Interlocked.Increment(ref _sequence);

    /// <summary>
    /// Binds a save. Unarmed (<paramref name="owner"/> <see langword="null"/>), by name for <see cref="_upsertSql"/>;
    /// armed, by position ($1 to $11, the order below) for <see cref="_upsertOwnedSql"/>, and for
    /// <see cref="_recoverOwnedSql"/> also <paramref name="recoveryTtl"/> as $12.
    /// </summary>
    internal static void BindSaveParameters(
        NpgsqlParameterCollection p, CallSession session, CallSessionSnapshot snapshot, string json, string? owner, long seq,
        TimeSpan? recoveryTtl = null)
    {
        var named = owner is null;
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? completedAt = IsTerminal(snapshot.State) ? snapshot.CompletedAt ?? now : null;
        p.Add(new NpgsqlParameter(named ? "session_id" : null, session.SessionId));
        p.Add(new NpgsqlParameter(named ? "linked_id" : null, (object?)snapshot.LinkedId ?? DBNull.Value));
        p.Add(new NpgsqlParameter(named ? "server_id" : null, (object?)snapshot.ServerId ?? DBNull.Value));
        p.Add(new NpgsqlParameter(named ? "state" : null, (short)snapshot.State));
        p.Add(new NpgsqlParameter(named ? "direction" : null, (short)snapshot.Direction));
        p.Add(new NpgsqlParameter(named ? "created_at" : null, snapshot.CreatedAt));
        p.Add(new NpgsqlParameter(named ? "updated_at" : null, now));
        p.Add(new NpgsqlParameter(named ? "completed_at" : null, (object?)completedAt ?? DBNull.Value));
        p.Add(new NpgsqlParameter(named ? "snapshot" : null, NpgsqlDbType.Jsonb) { Value = json });
        if (named) return;
        p.Add(new NpgsqlParameter(null, NpgsqlDbType.Text) { Value = owner });
        p.Add(new NpgsqlParameter<long> { NpgsqlDbType = NpgsqlDbType.Bigint, TypedValue = seq });
        if (recoveryTtl is { } ttl)
            p.Add(new NpgsqlParameter(null, NpgsqlDbType.Interval) { Value = ttl });
    }

    /// <inheritdoc />
    public override async ValueTask SaveAsync(CallSession session, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = CallSessionSnapshot.FromSession(session);
        var json = Serialize(snapshot);
        var owner = ArmedOwner;
        var seq = NextSaveSequence(owner);

        // A call's saves run one after another, in the order they were called: the session manager does not wait for a
        // save before it starts the next, and two saves of one call on two pooled connections could otherwise commit
        // out of order and leave the older record, as one Redis connection never does.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_saveTailsGate)
        {
            previous = _saveTails.TryGetValue(session.SessionId, out var tail) ? tail : Task.CompletedTask;
            _saveTails[session.SessionId] = done.Task;
        }

        try
        {
            // Never faults: each tail completes in its save's finally.
            await previous.ConfigureAwait(false);
            await _dataSource.ExecuteAsync(UpsertSql(owner),
                p => BindSaveParameters(p, session, snapshot, json, owner, seq), ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_saveTailsGate)
            {
                if (_saveTails.TryGetValue(session.SessionId, out var tail) && ReferenceEquals(tail, done.Task))
                    _saveTails.Remove(session.SessionId);
            }

            done.TrySetResult();
        }
    }

    /// <inheritdoc />
    public override async ValueTask<CallSession?> GetAsync(string sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(sessionId);
        var json = await _dataSource.QuerySingleOrDefaultAsync(_getByIdSql,
            p => p.Add(new NpgsqlParameter("id", sessionId)),
            static r => r.GetStringOrNull("snapshot"), ct).ConfigureAwait(false);
        return Deserialize(json)?.ToSession();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Answers with the newest row under <paramref name="linkedId"/> only when every row under it belongs to one
    /// server; when two or more servers have a row it returns <c>null</c>. This store keeps rows until they are
    /// deleted, so a LinkedID that two servers ever used stays ambiguous here for as long as both rows are kept: use
    /// <see cref="GetByLinkedIdAsync(string, string, CancellationToken)"/> to name the server.
    /// </remarks>
    public override async ValueTask<CallSession?> GetByLinkedIdAsync(string linkedId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(linkedId);
        var jsons = await _dataSource.QueryListAsync(_getByLinkedIdSql,
            p => p.Add(new NpgsqlParameter("linked", linkedId)),
            static r => r.GetStringOrNull("snapshot"), ct).ConfigureAwait(false);
        return jsons.Count == 1 ? Deserialize(jsons[0])?.ToSession() : null;
    }

    /// <inheritdoc />
    /// <remarks>Returns the newest row the named server has under <paramref name="linkedId"/>.</remarks>
    public override async ValueTask<CallSession?> GetByLinkedIdAsync(
        string serverId, string linkedId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(serverId);
        ArgumentNullException.ThrowIfNull(linkedId);
        var json = await _dataSource.QueryFirstOrDefaultAsync(_getByServerAndLinkedIdSql,
            p =>
            {
                p.Add(new NpgsqlParameter("linked", NpgsqlDbType.Text) { Value = linkedId });
                p.Add(new NpgsqlParameter("server", NpgsqlDbType.Text) { Value = serverId });
            },
            static r => r.GetStringOrNull("snapshot"), ct).ConfigureAwait(false);
        return Deserialize(json)?.ToSession();
    }

    /// <inheritdoc />
    public override async ValueTask<IEnumerable<CallSession>> GetActiveAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var rows = await _dataSource.QueryListAsync(_getActiveSql,
            static _ => { }, static r => (Id: r.GetString("session_id"), Json: r.GetStringOrNull("snapshot")), ct)
            .ConfigureAwait(false);
        // Each row on its own: one that cannot be read (a later release's shape, a record with no key or with a part
        // no call can be rebuilt from) is skipped and its key logged, and the rest of the list is returned.
        var sessions = new List<CallSession>(rows.Count);
        foreach (var (id, json) in rows)
        {
            if (ReadOneOfMany(json, id) is { } snapshot)
                sessions.Add(snapshot.ToSession());
        }
        return sessions;
    }

    /// <inheritdoc />
    public override async ValueTask DeleteAsync(string sessionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(sessionId);
        await _dataSource.ExecuteAsync(_deleteSql,
            p => p.Add(new NpgsqlParameter("id", sessionId)), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override ValueTask SaveBatchAsync(IReadOnlyList<CallSession> sessions, CancellationToken ct) =>
        SaveBatchAsync(sessions, numberedAt: null, ct);

    /// <summary>
    /// The batch save. Armed, each row takes the next value of <see cref="_sequence"/>, or, with
    /// <paramref name="numberedAt"/>, that value: the recovery write of a run's read, numbered at the mark taken before
    /// that read and sent with <see cref="_recoverOwnedSql"/>.
    /// </summary>
    private async ValueTask SaveBatchAsync(IReadOnlyList<CallSession> sessions, long? numberedAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(sessions);
        if (sessions.Count == 0) return;
        var owner = ArmedOwner;
        var recovers = numberedAt is not null && owner is not null;
        var upsert = recovers ? _recoverOwnedSql : UpsertSql(owner);
        var recoveryTtl = recovers ? _options.ActiveRecordTtl : null;
        var conn = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var connRelease = conn.ConfigureAwait(false);
        var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        // No RollbackAsync here: disposing a transaction that is still open rolls it back and never replaces the exception
        // in flight. An explicit rollback throws on a transaction that a lost connection or a refused commit has already
        // ended, and the caller would catch that instead of the database's error.
        await using var txRelease = tx.ConfigureAwait(false);
        foreach (var session in sessions)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = CallSessionSnapshot.FromSession(session);
            var json = Serialize(snapshot);
            var seq = numberedAt ?? NextSaveSequence(owner);
            await conn.ExecuteAsync(upsert,
                p => BindSaveParameters(p, session, snapshot, json, owner, seq, recoveryTtl), tx, ct).ConfigureAwait(false);
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A third of <see cref="PostgresSessionStoreOptions.ActiveRecordTtl"/>; with only
    /// <see cref="PostgresSessionStoreOptions.CompletedRetention"/> set, a tenth of it, between one minute and one hour;
    /// <see langword="null"/> with both unset.
    /// </remarks>
    internal override TimeSpan? MaintenanceInterval
    {
        get
        {
            if (_options.ActiveRecordTtl is { } ttl) return ttl / 3;
            if (_options.CompletedRetention is not { } retention) return null;
            var interval = retention / 10;
            if (interval < TimeSpan.FromMinutes(1)) return TimeSpan.FromMinutes(1);
            return interval > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : interval;
        }
    }

    /// <inheritdoc />
    internal override void ArmMaintenance()
    {
        if (_options.ActiveRecordTtl is not null || _options.CompletedRetention is not null)
            _armed = true;
    }

    /// <inheritdoc />
    /// <remarks>Queues the call's id, when it has not ended, for the next run to stop owning its row. No I/O.</remarks>
    internal override void OnReleasedByManager(CallSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (ArmedOwner is not null && !IsTerminal(session.State))
            _released.Enqueue((session.SessionId, Interlocked.Increment(ref _sequence)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// The same run as the reader overload, with <paramref name="heldActive"/> taken as read when this is called: it
    /// judges the releases told before the call, so a caller that read it earlier, while calls were being released,
    /// passes a reader instead.
    /// </remarks>
    internal override ValueTask MaintainAsync(IReadOnlyList<CallSession> heldActive, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(heldActive);
        return MaintainAsync(() => heldActive, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// With <see cref="PostgresSessionStoreOptions.ActiveRecordTtl"/>: beats this store's owner row (and, when it found
    /// that row missing or older than two thirds of the expiry, its first beat included, saves the held live sessions again), lets go of the rows of calls released without
    /// their ending, ends the active rows whose owner stopped beating, and deletes owner rows silent for twice the
    /// expiry. With <see cref="PostgresSessionStoreOptions.CompletedRetention"/>: deletes ended rows older than it.
    /// <para>
    /// The sequence is read before the held sessions are: a call released after that may still be in the read, so the
    /// read judges only the releases numbered before it, and a later one waits for the next run's read. A save that
    /// the read did not see (numbered after it) is protected by the row instead: the release's write skips a row whose
    /// <c>owner_seq</c> is at or above the release's number. The recovery write of a store taken for dead writes the
    /// read again numbered at the value read before it, so it never out-numbers a release told after the read.
    /// </para>
    /// </remarks>
    internal override async ValueTask MaintainAsync(Func<IReadOnlyList<CallSession>> readHeld, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(readHeld);
        if (!_armed) return;
        var heldMark = Interlocked.Read(ref _sequence);
        var heldActive = readHeld();
        ArgumentNullException.ThrowIfNull(heldActive, nameof(readHeld));

        var ended = 0L;
        if (_options.ActiveRecordTtl is { } ttl)
        {
            await HeartbeatAsync(heldActive, heldMark, ttl, ct).ConfigureAwait(false);
            if (ReleaseWriteHook is { } hook)
                await hook().ConfigureAwait(false);
            await ReleaseOwnedAsync(heldActive, heldMark, ct).ConfigureAwait(false);
            ended = await SweepAsync(ttl, ct).ConfigureAwait(false);
            await _dataSource.ExecuteAsync(_deleteDeadOwnersSql,
                p => p.Add(new NpgsqlParameter("ttl", NpgsqlDbType.Interval) { Value = ttl }), ct).ConfigureAwait(false);
        }

        var deleted = 0L;
        if (_options.CompletedRetention is { } retention)
            deleted = await DeleteRetainedAsync(retention, ct).ConfigureAwait(false);

        if (ended > 0 || deleted > 0)
            LogMaintained(MaintenanceLogger, ended, deleted);
    }

    /// <summary>
    /// How recent this store's owner row must be for its beat to owe no recovery: the expiry less one maintenance
    /// interval (two thirds of it). A sweep that starts while the beat is in flight judges the old value against a
    /// later clock; it can take this store for dead only when the beat took longer than an interval to land.
    /// </summary>
    internal static TimeSpan FreshHorizon(TimeSpan ttl) => ttl - (ttl / 3);

    private async ValueTask HeartbeatAsync(
        IReadOnlyList<CallSession> heldActive, long heldMark, TimeSpan ttl, CancellationToken ct)
    {
        bool fresh;
        try
        {
            fresh = await _dataSource.QuerySingleAsync(_heartbeatSql,
                p =>
                {
                    p.Add(new NpgsqlParameter("me", NpgsqlDbType.Text) { Value = OwnerId });
                    p.Add(new NpgsqlParameter("fresh", NpgsqlDbType.Interval) { Value = FreshHorizon(ttl) });
                },
                static r => r.GetBoolean("fresh"), ct).ConfigureAwait(false);
            if (BeatAnsweredHook is { } answered)
                await answered().ConfigureAwait(false);
        }
        catch
        {
            // A beat that did not answer may still have been committed (the connection broke after the commit, or the
            // client gave up while the statement completed): its owner row is fresh now, so the next beat reads fresh
            // even if this one found it stale. The recovery is owed as if it had: an extra one only writes the held
            // calls again, numbered at the mark.
            _recoveryPending = true;
            throw;
        }

        if (!fresh) _recoveryPending = true;
        if (!_recoveryPending) return;

        // This store's owner row was missing or older than the fresh horizon: another store may have ended its rows. That
        // includes the first beat: the host arms the store before its first run, so a save can carry the owner id while
        // no owner row says it is alive. The calls it still holds are written again, whole, under its owner id. The beat
        // above already made the owner row fresh, so the recovery stays owed until this write succeeds.
        // The rows are numbered at the mark taken before the read, not when they are written: a call released after
        // the read is in it, and a number taken now would be above that release and keep the row (GREATEST keeps any
        // higher number a save of this store already wrote). A release at or below the mark is of a call out of the read.
        // The write leaves a row whose call ended meanwhile, that this store saved after the mark, or that another store
        // still owns (see the SQL): a row yielded to another store is not claimed again later.
        var live = heldActive.Where(static s => !IsTerminal(s.State)).ToList();
        if (live.Count > 0)
            await SaveBatchAsync(live, numberedAt: heldMark, ct).ConfigureAwait(false);
        _recoveryPending = false;
    }

    private async ValueTask ReleaseOwnedAsync(IReadOnlyList<CallSession> heldActive, long heldMark, CancellationToken ct)
    {
        // Ids released while this run's write is in flight stay queued for the next run; the ones taken here stay
        // pending until the write that lets go of them succeeds.
        while (_released.TryDequeue(out var released))
        {
            if (!_releasePending.TryGetValue(released.Id, out var seq) || seq < released.Seq)
                _releasePending[released.Id] = released.Seq;
        }

        if (_releasePending.Count == 0) return;

        // A call the manager holds again under the same session id (a reconstruction after its server returned) is
        // this store's once more: its row keeps the owner id its save wrote. Only a release numbered before the held
        // sessions were read can be judged by that read; a later one may be the call the read still saw, and waits.
        foreach (var heldAgain in heldActive
                     .Select(static s => s.SessionId)
                     .Where(id => _releasePending.TryGetValue(id, out var seq) && seq <= heldMark))
        {
            _releasePending.Remove(heldAgain);
        }

        // The read did not see a save made after it: the write itself leaves a row saved after its release (see the SQL).
        // A release that changes no row is done, not retried: the row is not this store's, has ended, or carries a number
        // at or above the release's, which only a save numbered after the release writes, and the same number would
        // change nothing on a retry. Such a save is the manager's (of the call held again, or a late save of the old
        // call, which the manager follows with a newer notice) or a direct save through the store's public API, which
        // makes the row this store's again as asked.
        var due = _releasePending.Where(p => p.Value <= heldMark).ToArray();
        if (due.Length == 0) return;
        var ids = due.Select(static p => p.Key).ToArray();
        var seqs = due.Select(static p => p.Value).ToArray();
        await _dataSource.ExecuteAsync(_releaseOwnedSql,
            p =>
            {
                p.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = ids });
                p.Add(new NpgsqlParameter("seqs", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = seqs });
                p.Add(new NpgsqlParameter("me", NpgsqlDbType.Text) { Value = OwnerId });
            }, ct).ConfigureAwait(false);
        foreach (var id in ids) _releasePending.Remove(id);
    }

    private sealed class ExpiredRow
    {
        public required string SessionId { get; init; }
        public string? Snapshot { get; init; }
        public required DateTime UpdatedAt { get; init; }

        public static ExpiredRow Map(NpgsqlDataReader r) => new()
        {
            SessionId = r.GetString("session_id"),
            Snapshot = r.GetStringOrNull("snapshot"),
            UpdatedAt = r.GetDateTime("updated_at"),
        };
    }

    /// <summary>
    /// Ends, page after page in key order, the active rows nobody saved for the expiry and no beating owner holds; a row
    /// saved since it was read is left alone. Each page starts past the last key the previous one read, whether that row
    /// was ended or skipped (a row with no record, or one that cannot be read, which is logged with its key), so a page
    /// that ends nothing does not stop the run; the run stops at a page shorter than the page size.
    /// </summary>
    private async ValueTask<long> SweepAsync(TimeSpan ttl, CancellationToken ct)
    {
        var total = 0L;
        string? after = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var cursor = after;
            var rows = await _dataSource.QueryListAsync(cursor is null ? _sweepFirstPageSql : _sweepNextPageSql,
                p =>
                {
                    p.Add(new NpgsqlParameter("ttl", NpgsqlDbType.Interval) { Value = ttl });
                    p.Add(new NpgsqlParameter("after", NpgsqlDbType.Text) { Value = cursor ?? string.Empty });
                    p.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = SweepPageSize });
                },
                ExpiredRow.Map, ct).ConfigureAwait(false);
            if (rows.Count == 0) return total;
            after = rows[^1].SessionId;

            if (SweepEndHook is { } hook)
                await hook().ConfigureAwait(false);

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (ReadOneOfMany(row.Snapshot, row.SessionId) is not { } stored)
                    continue;
                var session = stored.ToSession();
                session.TryEndUntracked();
                var snapshot = CallSessionSnapshot.FromSession(session);
                var json = Serialize(snapshot);
                // In UTC, the only offset a timestamptz parameter takes: a stored ending with another one would throw here.
                var completedAt = (snapshot.CompletedAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
                total += await _dataSource.ExecuteAsync(_sweepEndSql,
                    p =>
                    {
                        p.Add(new NpgsqlParameter("state", NpgsqlDbType.Smallint) { Value = (short)snapshot.State });
                        p.Add(new NpgsqlParameter("completed_at", NpgsqlDbType.TimestampTz) { Value = completedAt });
                        p.Add(new NpgsqlParameter("snapshot", NpgsqlDbType.Jsonb) { Value = json });
                        p.Add(new NpgsqlParameter("id", NpgsqlDbType.Text) { Value = row.SessionId });
                        p.Add(new NpgsqlParameter("seen", NpgsqlDbType.TimestampTz) { Value = row.UpdatedAt });
                        p.Add(new NpgsqlParameter("ttl", NpgsqlDbType.Interval) { Value = ttl });
                    }, ct).ConfigureAwait(false);
            }

            if (rows.Count < SweepPageSize) return total;
        }
    }

    /// <summary>
    /// One record of a list read or of the sweep: <see langword="null"/> for a row with no record, and for a record that
    /// cannot be read, which is logged with its session id. A read of one session deserializes with
    /// <see cref="Deserialize"/> instead and fails on such a record.
    /// </summary>
    private CallSessionSnapshot? ReadOneOfMany(string? json, string sessionId)
    {
        if (string.IsNullOrEmpty(json)) return null;
        if (CallSessionSnapshot.TryReadOneOfMany(json, out var snapshot, out var error)) return snapshot;
        LogUnreadableRecord(MaintenanceLogger, error, sessionId);
        return null;
    }

    private async ValueTask<long> DeleteRetainedAsync(TimeSpan retention, CancellationToken ct)
    {
        var total = 0L;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var deleted = await _dataSource.ExecuteAsync(_deleteRetainedSql,
                p =>
                {
                    p.Add(new NpgsqlParameter("retention", NpgsqlDbType.Interval) { Value = retention });
                    p.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = RetentionPageSize });
                }, ct).ConfigureAwait(false);
            total += deleted;
            if (deleted < RetentionPageSize) return total;
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information,
        Message = "Session store maintenance: {Ended} active rows no live process owned were ended as expired, and {Deleted} ended rows past their retention were deleted.")]
    private static partial void LogMaintained(ILogger logger, long ended, long deleted);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
        Message = "Session store skipped the stored record of session {SessionId}: it could not be read. The rest of the rows were read.")]
    private static partial void LogUnreadableRecord(ILogger logger, Exception? exception, string sessionId);
}
