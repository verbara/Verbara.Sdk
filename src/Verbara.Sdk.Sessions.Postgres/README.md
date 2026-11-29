# Verbara.Sdk.Sessions.Postgres

Postgres-backed `SessionStoreBase` implementation for `Verbara.Sdk.Sessions`. Persists active and
completed call sessions as JSONB rows in a shared Postgres database, enabling multi-instance
deployments where multiple SDK hosts share a single durable session store.

## Install

```
dotnet add package Verbara.Sdk.Sessions.Postgres
```

## Configure

```csharp
services.AddVerbaraSessionsBuilder()
        .UsePostgres(opts =>
        {
            opts.ConnectionString = "Host=localhost;Database=asterisk;Username=postgres;Password=secret";
            opts.TableName  = "asterisk_call_sessions"; // default
            opts.SchemaName = "public";                 // default
        });
```

Or pass a pre-built `NpgsqlDataSource` (recommended when you want to share pooling/logging configuration):

```csharp
var dataSource = NpgsqlDataSource.Create("Host=localhost;Database=asterisk;Username=postgres;Password=secret");
services.AddVerbaraSessionsBuilder()
        .UsePostgres(dataSource);
```

## Migrations

The package ships a starter migration at
`contentFiles/any/any/Migrations/001_create_sessions_table.sql`. Apply it to your database before
the application starts (e.g. via your migration runner, psql, or a deployment script):

```sql
CREATE TABLE IF NOT EXISTS asterisk_call_sessions (
    session_id   TEXT        PRIMARY KEY,
    linked_id    TEXT        NOT NULL,
    server_id    TEXT        NOT NULL,
    state        SMALLINT    NOT NULL,
    direction    SMALLINT    NOT NULL,
    created_at   TIMESTAMPTZ NOT NULL,
    updated_at   TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ NULL,
    snapshot     JSONB       NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_asterisk_sessions_linked_id
    ON asterisk_call_sessions (linked_id);
CREATE INDEX IF NOT EXISTS ix_asterisk_sessions_active
    ON asterisk_call_sessions (state) WHERE completed_at IS NULL;
```

A second migration, `002_add_session_owners.sql`, is needed only with `ActiveRecordTtl` or `CompletedRetention`
(below). It is idempotent and adds `owner_id` and `owner_seq` columns, an `<table>_owners` table and an index on
`completed_at`; a store with both options unset reads and writes nothing it adds. It builds that index
`CONCURRENTLY`, so saves go on meanwhile: run each statement on its own, outside a transaction block (`psql -f`
does), and see the session store backends guide for an index left `INVALID` by a cancelled build.

## Notes

- AOT-safe: uses source-generated JSON (`SessionJsonContext`) and parameterized SQL only.
- UPSERT via `INSERT ... ON CONFLICT (session_id) DO UPDATE`.
- `SchemaName`/`TableName` are embedded as SQL identifiers — they are validated against
  `^[A-Za-z_][A-Za-z0-9_]*$` at registration time and must be trusted inputs.
- Partial index on `state` with `WHERE completed_at IS NULL` keeps the active scan fast even at
  scale.
- Two lookups by `linkedid`, both through `ix_asterisk_sessions_linked_id` (no migration needed):
  `GetByLinkedIdAsync(serverId, linkedId, ct)` returns the named server's newest row;
  `GetByLinkedIdAsync(linkedId, ct)` answers only when every row under the id belongs to one server, and returns
  `null` when two or more servers have one. Rows are kept until deleted, so a `linkedid` two servers ever used stays
  ambiguous to the unscoped lookup for as long as both rows are kept: use the scoped one.
- `ActiveRecordTtl` (off by default, at least 30 s; 5 minutes is a reasonable value): under the SDK's sessions host,
  each process writes its rows under its own owner id and beats an owner row every third of the value; any process's
  maintenance ends the active rows whose owner stopped beating and that nobody saved for that long — `Completed` when
  the call was connected, else `Failed`, with no hangup cause and metadata `cause` = `expired`. Without the host the
  option does nothing. Set the same value on every process that shares the table, in the same deploy.
- `CompletedRetention` (off by default): the same maintenance deletes ended rows older than it. Without it, rows are
  kept until deleted.
