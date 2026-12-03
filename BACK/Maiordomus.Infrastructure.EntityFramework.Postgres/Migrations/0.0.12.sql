-- 0.0.12 — terminal delivery outbox: chat text for a terminal tab is stored first and typed in by the server's
-- outbox, so it survives an offline agent, a closed terminal, a busy tab or a server restart.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

-- id is the delivery id sent to the terminal with send_text (deduplication); rows are FIFO per user, machine and tab
-- (created_at, then id: ids are time-ordered UUIDv7). notice_ref is the chat adapter's opaque reference to the
-- message that shows the delivery's state, so it can be edited when the state changes. uncertain marks a text an
-- attempt may already have typed (no answer, or typed without Enter): it is never sent again on its own to another tab.
-- Finished rows (delivered, failed, expired, cancelled) are deleted by the server 10 minutes after they finished.
CREATE TABLE IF NOT EXISTS maiordomus.terminal_deliveries (
    id              uuid        PRIMARY KEY,
    user_id         uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    machine         text        NOT NULL,
    tab_id          text        NOT NULL,
    project_key     text        NULL,
    text            text        NOT NULL,
    status          text        NOT NULL,
    attempts        integer     NOT NULL DEFAULT 0,
    uncertain       boolean     NOT NULL DEFAULT false,
    last_error      text        NULL,
    next_attempt_at timestamptz NOT NULL,
    created_at      timestamptz NOT NULL,
    updated_at      timestamptz NOT NULL,
    delivered_at    timestamptz NULL,
    notice_ref      text        NULL,
    CONSTRAINT terminal_deliveries_machine_check CHECK (machine ~ '^[A-Za-z0-9._-]{1,64}$'),
    CONSTRAINT terminal_deliveries_tab_check CHECK (tab_id ~ '^[A-Za-z0-9-]{1,64}$'),
    CONSTRAINT terminal_deliveries_project_check CHECK (project_key IS NULL OR char_length(project_key) BETWEEN 1 AND 220),
    CONSTRAINT terminal_deliveries_text_check CHECK (char_length(text) BETWEEN 1 AND 16000),
    CONSTRAINT terminal_deliveries_status_check
        CHECK (status IN ('pending', 'sending', 'attention', 'delivered', 'failed', 'expired', 'cancelled')),
    CONSTRAINT terminal_deliveries_attempts_check CHECK (attempts >= 0),
    CONSTRAINT terminal_deliveries_error_check CHECK (last_error IS NULL OR char_length(last_error) <= 64),
    CONSTRAINT terminal_deliveries_notice_check CHECK (notice_ref IS NULL OR char_length(notice_ref) <= 128)
);

-- The user's queue of one tab, oldest first; the sweep's due rows.
CREATE INDEX IF NOT EXISTS terminal_deliveries_queue_idx
    ON maiordomus.terminal_deliveries (user_id, machine, tab_id, created_at, id)
    WHERE status IN ('pending', 'sending', 'attention');
CREATE INDEX IF NOT EXISTS terminal_deliveries_due_idx
    ON maiordomus.terminal_deliveries (next_attempt_at)
    WHERE status IN ('pending', 'sending');
