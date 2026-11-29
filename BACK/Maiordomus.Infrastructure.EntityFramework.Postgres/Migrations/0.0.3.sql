-- 0.0.3 — conversations and the agent relay queue, Telegram chat links.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.
-- Message text is untrusted chat content; link codes are stored only as lowercase hex SHA-256 hashes.

CREATE TABLE IF NOT EXISTS maiordomus.conversations (
    id                uuid        PRIMARY KEY,
    user_id           uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    channel           text        NOT NULL,
    external_chat_id  text        NOT NULL,
    claude_session_id text        NULL,
    created_at        timestamptz NOT NULL,
    updated_at        timestamptz NOT NULL,
    reset_at          timestamptz NULL,
    -- One active conversation per user and channel.
    CONSTRAINT conversations_user_channel_key UNIQUE (user_id, channel)
);

CREATE TABLE IF NOT EXISTS maiordomus.messages (
    id                 uuid        PRIMARY KEY,
    conversation_id    uuid        NOT NULL REFERENCES maiordomus.conversations (id) ON DELETE CASCADE,
    user_id            uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    direction          text        NOT NULL,
    channel_message_id text        NULL,
    text               text        NOT NULL,
    status             text        NOT NULL,
    created_at         timestamptz NOT NULL,
    delivered_at       timestamptz NULL,
    answered_at        timestamptz NULL,
    CONSTRAINT messages_direction_check CHECK (direction IN ('inbound', 'outbound')),
    CONSTRAINT messages_status_check CHECK (status IN ('pending', 'delivered', 'answered', 'failed'))
);

-- Idempotency: a channel update received twice is stored once. NULLs (outbound replies) never collide.
-- The channel message id embeds the chat id, and a conversation belongs to one channel, so this key is
-- unique per channel as the contract requires.
CREATE UNIQUE INDEX IF NOT EXISTS messages_conversation_channel_message_key
    ON maiordomus.messages (conversation_id, channel_message_id);

-- The relay looks up the oldest queued or in-flight prompt of a user.
CREATE INDEX IF NOT EXISTS messages_user_queue_idx
    ON maiordomus.messages (user_id, created_at)
    WHERE status IN ('pending', 'delivered');

CREATE TABLE IF NOT EXISTS maiordomus.telegram_links (
    user_id   uuid        PRIMARY KEY REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    chat_id   bigint      NOT NULL,
    linked_at timestamptz NOT NULL,
    -- A chat speaks for exactly one user.
    CONSTRAINT telegram_links_chat_id_key UNIQUE (chat_id)
);

CREATE TABLE IF NOT EXISTS maiordomus.telegram_link_codes (
    id         uuid        PRIMARY KEY,
    user_id    uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    code_hash  text        NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    used_at    timestamptz NULL,
    CONSTRAINT telegram_link_codes_code_hash_key UNIQUE (code_hash)
);

CREATE INDEX IF NOT EXISTS telegram_link_codes_user_idx
    ON maiordomus.telegram_link_codes (user_id);
