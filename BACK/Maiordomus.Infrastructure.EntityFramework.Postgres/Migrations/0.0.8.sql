-- 0.0.8 — Telegram topics: one forum topic for the assistant and one per project in the user's private chat.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

-- Bound to the link row: unlinking or relinking deletes the row, and with it every topic of the old chat.
CREATE TABLE IF NOT EXISTS maiordomus.telegram_topics (
    user_id    uuid        NOT NULL REFERENCES maiordomus.telegram_links (user_id) ON DELETE CASCADE,
    key        text        NOT NULL,
    chat_id    bigint      NOT NULL,
    thread_id  integer     NOT NULL,
    title      text        NOT NULL,
    machine    text        NULL,
    tab_id     text        NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    PRIMARY KEY (user_id, key),
    CONSTRAINT telegram_topics_key_check CHECK (char_length(key) BETWEEN 1 AND 220),
    CONSTRAINT telegram_topics_title_check CHECK (char_length(title) BETWEEN 1 AND 128),
    CONSTRAINT telegram_topics_machine_check CHECK (machine IS NULL OR machine ~ '^[A-Za-z0-9._-]{1,64}$'),
    CONSTRAINT telegram_topics_tab_check CHECK (tab_id IS NULL OR tab_id ~ '^[A-Za-z0-9-]{1,64}$')
);

CREATE UNIQUE INDEX IF NOT EXISTS telegram_topics_chat_thread_idx ON maiordomus.telegram_topics (chat_id, thread_id);
