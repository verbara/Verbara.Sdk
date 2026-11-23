-- Needed only with PostgresSessionStoreOptions.ActiveRecordTtl or CompletedRetention; a store with both unset reads
-- and writes nothing this migration adds. Idempotent. Schema: asterisk_call_sessions (default). Substitute
-- schema_name and table_name as needed: the owners table is always named <table_name>_owners.
ALTER TABLE asterisk_call_sessions ADD COLUMN IF NOT EXISTS owner_id TEXT NULL;
ALTER TABLE asterisk_call_sessions ADD COLUMN IF NOT EXISTS owner_seq BIGINT NULL;
CREATE TABLE IF NOT EXISTS asterisk_call_sessions_owners (
    owner_id TEXT        PRIMARY KEY,
    alive_at TIMESTAMPTZ NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_asterisk_sessions_completed_at
    ON asterisk_call_sessions (completed_at) WHERE completed_at IS NOT NULL;
