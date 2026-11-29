-- 0.0.6 — chat modes, machines and terminal tabs (Work mode), and the live Telegram dashboard.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

-- One row per user: what their chat drives. Machine and tab are names reported by the user's own
-- agents and resolved against them at use time, so they need no foreign key.
CREATE TABLE IF NOT EXISTS maiordomus.workspace_selections (
    user_id    uuid        PRIMARY KEY REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    mode       text        NOT NULL,
    machine    text        NULL,
    tab_id     text        NULL,
    updated_at timestamptz NOT NULL,
    CONSTRAINT workspace_selections_mode_check CHECK (mode IN ('assistant', 'work')),
    CONSTRAINT workspace_selections_machine_check CHECK (machine IS NULL OR machine ~ '^[A-Za-z0-9._-]{1,64}$'),
    CONSTRAINT workspace_selections_tab_check CHECK (tab_id IS NULL OR tab_id ~ '^[A-Za-z0-9-]{1,64}$')
);

-- The bot message showing the user's live dashboard. On the link row, so relinking forgets it.
ALTER TABLE maiordomus.telegram_links ADD COLUMN IF NOT EXISTS dashboard_message_id integer NULL;
