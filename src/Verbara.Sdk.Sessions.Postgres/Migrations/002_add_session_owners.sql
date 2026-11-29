-- Needed only with PostgresSessionStoreOptions.ActiveRecordTtl or CompletedRetention; a store with both unset reads
-- and writes nothing this migration adds. Idempotent. Schema: asterisk_call_sessions (default). Substitute
-- schema_name and table_name as needed: the owners table is always named <table_name>_owners.
-- Run each statement on its own, outside a transaction block (psql -f does; do not pass --single-transaction): the
-- index is built CONCURRENTLY, so saves keep going while it scans the ended rows, and that cannot run in a
-- transaction. A concurrent build that fails or is cancelled leaves an INVALID index that IF NOT EXISTS then skips:
-- drop it (DROP INDEX CONCURRENTLY ix_asterisk_sessions_completed_at) and run the last statement again.
ALTER TABLE asterisk_call_sessions ADD COLUMN IF NOT EXISTS owner_id TEXT NULL;
ALTER TABLE asterisk_call_sessions ADD COLUMN IF NOT EXISTS owner_seq BIGINT NULL;
CREATE TABLE IF NOT EXISTS asterisk_call_sessions_owners (
    owner_id TEXT        PRIMARY KEY,
    alive_at TIMESTAMPTZ NOT NULL
);
CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_asterisk_sessions_completed_at
    ON asterisk_call_sessions (completed_at) WHERE completed_at IS NOT NULL;
