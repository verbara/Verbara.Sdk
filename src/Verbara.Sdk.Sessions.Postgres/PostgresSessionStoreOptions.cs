namespace Verbara.Sdk.Sessions.Postgres;

/// <summary>
/// Options controlling the behaviour of <see cref="PostgresSessionStore"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SchemaName"/> and <see cref="TableName"/> are embedded into generated SQL
/// (Dapper/Npgsql do not parameterize identifiers). Only trusted values must be set; the
/// <c>UsePostgres</c> extensions validate both against
/// <c>^[A-Za-z_][A-Za-z0-9_]*$</c> at registration time.
/// </para>
/// </remarks>
public sealed class PostgresSessionStoreOptions
{
    /// <summary>
    /// Optional Npgsql connection string (e.g. <c>"Host=localhost;Database=asterisk;Username=postgres;Password=..."</c>).
    /// When set and no <see cref="global::Npgsql.NpgsqlDataSource"/> is already registered, the
    /// <c>UsePostgres</c> extension will create a singleton data source from this value. When an
    /// external data source is supplied (via <c>UsePostgres(NpgsqlDataSource, ...)</c>) this
    /// property is ignored.
    /// </summary>
    public string? ConnectionString { get; set; }

    /// <summary>
    /// Name of the table that stores session snapshots. Default: <c>asterisk_call_sessions</c>.
    /// Must match <c>^[A-Za-z_][A-Za-z0-9_]*$</c> (validated at registration time).
    /// </summary>
    public string TableName { get; set; } = "asterisk_call_sessions";

    /// <summary>
    /// Name of the schema that owns the sessions table. Default: <c>public</c>.
    /// Must match <c>^[A-Za-z_][A-Za-z0-9_]*$</c> (validated at registration time).
    /// </summary>
    public string SchemaName { get; set; } = "public";

    /// <summary>
    /// How long an active row may go unrefreshed, with no live process owning it, before the store ends it;
    /// <see langword="null"/> (the default) ends no row, as before this option existed. With it set, every process
    /// writes the rows of its calls under its own owner id and beats an owner row every third of this value; any
    /// process's maintenance ends an active row whose owner stopped beating for this long and that nobody saved for as
    /// long. The row ends <see cref="Sessions.CallSessionState.Completed"/> when its call was connected, else
    /// <see cref="Sessions.CallSessionState.Failed"/>, with no hangup cause and the metadata <c>cause</c> =
    /// <c>expired</c>. At least 30 seconds; 5 minutes is a reasonable value.
    /// <para>
    /// Needs the migration <c>002_add_session_owners.sql</c> applied, and the SDK's sessions host, which arms the store
    /// when it starts: a store built and used without that host writes and ends nothing new, whatever this value. Set
    /// the same value on every process that shares the table, in the same deploy: a process without it beats no owner
    /// row, and a quiet call of that process can be ended until its next save.
    /// </para>
    /// </summary>
    public TimeSpan? ActiveRecordTtl { get; set; }

    /// <summary>
    /// How long an ended row is kept before the store's maintenance deletes it; <see langword="null"/> (the default)
    /// deletes no row, as before this option existed. Needs the migration <c>002_add_session_owners.sql</c> (its index
    /// on <c>completed_at</c>) and the SDK's sessions host, like <see cref="ActiveRecordTtl"/>; it works with or
    /// without that option. Greater than zero.
    /// </summary>
    public TimeSpan? CompletedRetention { get; set; }
}
