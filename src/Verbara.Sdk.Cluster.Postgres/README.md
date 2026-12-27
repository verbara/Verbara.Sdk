# Verbara.Sdk.Cluster.Postgres

MIT-licensed Postgres-backed implementation of `IDistributedLock` from `Verbara.Sdk.Cluster.Primitives`. AOT-safe (raw Npgsql via the `Verbara.Sdk.Data.Npgsql` facade; no reflection).

## What it does

Implements cluster-wide mutual exclusion against a single Postgres table (`cluster_distributed_lock`) using atomic upserts with TTL. Ships an idempotent migration that creates the table on demand.

| Type | Role |
|---|---|
| `PostgresDistributedLock` (internal) | `IDistributedLock` implementation. Registered via the DI extension below. |
| `ClusterPostgresServiceCollectionExtensions.AddPostgresDistributedLock(...)` | DI registration entry point. |
| `Migrations.MigrationRunner.EnsureSchemaAsync(...)` | One-shot idempotent migration runner. |

The lock semantics match `IDistributedLock`: TryAcquire returns true if the caller now holds the lock; re-acquisition by the same owner refreshes the expiry; Release removes the row naming the supplied owner whether or not it expired, and is a no-op when the row is absent or names another owner; `TryReleaseAsync` also reports whether it removed the row.

A release takes two round trips: it reads the row's version (`xmin`), then deletes that version only. So a release that reaches the server late, after its call was cancelled, timed out or lost its connection, never removes the row the same owner acquired or renewed after the call ended or was cancelled. Whether a call that threw removed the row it set out to release stays unknown. If the owner renews an unexpired lock while its release runs, the renewed row is removed and the answer is `true`; if it acquires the lock anew after the release has read the row (the row had expired, or was removed), the new row stays and the answer is `false`; acquired before that read, the new row is the one released. If the database refuses to delete the row (a trigger or a row-security policy), both release methods throw `InvalidOperationException` and the row stays. A trigger that also rewrites the row it keeps looks like a renewal each time, so after 100 `DELETE`s in a row that removed nothing both methods throw `InvalidOperationException` as well, and the row stays. A release that races callers renewing the same lock within milliseconds of each other can reach that limit too; renewals seconds apart do not come near it.

The data source must send reads and writes to the primary. A read served by a standby that lags behind can miss a held row (the release answers `false` and the row stays), or return an old version twice (it throws as if the database had refused).

The lock sets no isolation level, so it runs at the server's default. At `READ COMMITTED`, the PostgreSQL default, a release that waits for a concurrent change of its row checks the owner and the version again and answers. If `default_transaction_isolation` is `repeatable read`, such a release can fail instead with a serialization error (SQLSTATE `40001`) that removes nothing; release again.

### Since when the owner holds the lock (`acquired_at`)

Each row carries `acquired_at`: the server time at which the current `owner` name took the lock.

- It measures the tenure of the **owner name** (typically the machine or pod name), not of the process. A renewal by the same owner before `expires_at` keeps it, so a process restarted under the same name before expiry inherits the time of the one that died.
- Taking a free row, or winning an expired one (whoever held it, the same owner included), stamps `NOW()`.
- Rows that existed before the column was added stay `NULL` ("unknown"); no time is invented for them, and a renewal by the same owner keeps them `NULL` until the lock expires and is taken again.
- During a staggered deploy, a node still on an earlier SDK sets only `owner` and `expires_at`: its rows are `NULL`, and its takeover of an expired row leaves the previous tenure's `acquired_at` in place. A release that is still running takes such an acquisition by its own owner for a renewal, and removes it.

A reader that needs the tenure of what it is watching therefore uses `max(acquired_at, the time it first observed this owner)` and treats `NULL` as unknown. There is no API for it: read the table.

## Why a separate package

The lock is a generic primitive — both `Verbara.Sdk.Pro.Cluster` (leader election) and any future SDK consumer can depend on it independently of the Pro commercial license. Placing the implementation in the MIT SDK avoids fragmenting cluster-wide locking by deployment tier.

## Install

```sh
dotnet add package Verbara.Sdk.Cluster.Postgres
```

## Quick start

```csharp
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Verbara.Sdk.Cluster.Postgres.DependencyInjection;
using Verbara.Sdk.Cluster.Postgres.Migrations;

services.AddKeyedSingleton<NpgsqlDataSource>("Cluster", (_, _) =>
    NpgsqlDataSource.Create(configuration.GetConnectionString("Cluster")!));

services.AddPostgresDistributedLock(connectionStringName: "Cluster");

// At startup, once:
await MigrationRunner.EnsureSchemaAsync(dataSource, logger, ct);
```

## Schema

```sql
-- V001
CREATE TABLE IF NOT EXISTS cluster_distributed_lock (
    resource TEXT PRIMARY KEY,
    owner    TEXT NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL
);
-- V002 (runs the ALTER only while pg_attribute has no acquired_at column)
ALTER TABLE cluster_distributed_lock ADD COLUMN IF NOT EXISTS acquired_at TIMESTAMPTZ;
```

`EnsureSchemaAsync` runs both, in order, on every call, in one transaction; there is no version table. Each statement is idempotent, and several hosts may run it at once against the same database: a transaction-scoped advisory lock makes their runs wait for each other. Because that lock is released with its transaction, it also holds when hosts reach Postgres through a pooler in transaction mode; this was checked with PgBouncer 1.26.1 (`pool_mode = transaction`), and other poolers have not been tested. Once the column exists, V002 issues no `ALTER TABLE`, so a start no longer takes the `ACCESS EXCLUSIVE` lock that would wait behind an open reader of the table and hold up every acquire behind it. The role that runs `EnsureSchemaAsync` must own the table, as before: V001's `COMMENT ON TABLE` requires it.

## AOT

Trimming/AOT-safe. No reflection, no dynamic code generation. The migration runner reads its embedded `V001__DistributedLockSchema.sql` and `V002__DistributedLockAcquiredAt.sql` resources, a constant ordered list, via `typeof(MigrationRunner).Assembly.GetManifestResourceStream(...)` — the constant-name lookups are AOT-friendly.

## License

MIT. See repository root.
