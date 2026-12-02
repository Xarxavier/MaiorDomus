-- 0.0.9 — the agent vault: one client-side encrypted blob per user (mail account credentials).
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

-- The agent encrypts the blob with a key derived from a passphrase the server never sees: the server only
-- stores it and versions it. revision grows by one per write (optimistic concurrency between machines).
CREATE TABLE IF NOT EXISTS maiordomus.agent_vaults (
    user_id    uuid        PRIMARY KEY REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    blob       text        NOT NULL,
    revision   integer     NOT NULL,
    updated_at timestamptz NOT NULL,
    CONSTRAINT agent_vaults_blob_check CHECK (char_length(blob) BETWEEN 1 AND 65536),
    CONSTRAINT agent_vaults_revision_check CHECK (revision >= 1)
);
