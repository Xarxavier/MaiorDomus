-- 0.0.14 — server-owned assistant conversations: Claude sessions per machine, reply taint, message search, rolling summary.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.
-- The server is the source of truth for the conversation (messages, summary, memory); a Claude session is only a cache on
-- the machine that created it, so the server keeps one session id per (conversation, machine).

-- DbUp runs each script in its own transaction: a lock this script cannot get within 5 s (a long transaction on messages)
-- fails the migration at once instead of queueing every request behind the ALTER TABLE. Startup fails and can be retried.
SET LOCAL lock_timeout = '5s';

CREATE TABLE IF NOT EXISTS maiordomus.conversation_sessions (
    conversation_id   uuid        NOT NULL REFERENCES maiordomus.conversations (id) ON DELETE CASCADE,
    machine           text        NOT NULL,
    user_id           uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    claude_session_id text        NOT NULL,
    tainted           boolean     NOT NULL DEFAULT false,
    -- When this session last answered a turn: turns answered on other machines after it are its catch-up.
    last_turn_at      timestamptz NOT NULL,
    created_at        timestamptz NOT NULL,
    updated_at        timestamptz NOT NULL,
    PRIMARY KEY (conversation_id, machine),
    CONSTRAINT conversation_sessions_machine_check CHECK (machine ~ '^[A-Za-z0-9._-]{1,64}$'),
    CONSTRAINT conversation_sessions_session_check CHECK (char_length(claude_session_id) BETWEEN 1 AND 128)
);

CREATE INDEX IF NOT EXISTS conversation_sessions_user_idx ON maiordomus.conversation_sessions (user_id);

-- Outbound only: the reply was written by a run that had email content. Inbound rows stay false.
ALTER TABLE maiordomus.messages ADD COLUMN IF NOT EXISTS tainted boolean NOT NULL DEFAULT false;

-- Outbound only: the prompt a reply answers, so a late reply to a prompt from before /new stays out of the new conversation.
-- No foreign key (a plain reference); NULL for replies stored before this script.
ALTER TABLE maiordomus.messages ADD COLUMN IF NOT EXISTS reply_to_id uuid NULL;

-- Backfill: every reply of a tainted run was stored with the agent's warning in front (Shared/TaintedReplyWarning.cs,
-- Prefix; a test checks this literal against it). Idempotent: rows already marked are skipped.
UPDATE maiordomus.messages
   SET tainted = true
 WHERE direction = 'outbound'
   AND NOT tainted
   AND starts_with(text, E'⚠️ This answer includes email content.');

-- Context build and history: the messages of one conversation in order.
CREATE INDEX IF NOT EXISTS messages_conversation_created_idx
    ON maiordomus.messages (conversation_id, created_at, id);

-- conversation_search: same 'simple' configuration and unaccent wrapper (0.0.4) as the memory search. An expression index,
-- so no column is added and the table is not rewritten. Every search is scoped to one conversation, which the planner
-- usually serves from the conversation index; short terms (ILIKE through a correlated unnest) can use no index at all, so
-- no trigram index is built (checked with EXPLAIN).
CREATE INDEX IF NOT EXISTS messages_search_idx
    ON maiordomus.messages USING gin (to_tsvector('simple'::regconfig, maiordomus.immutable_unaccent(text)));

-- One rolling summary per conversation, overwritten; never versioned (derived data, the messages are the record).
-- covers_until_* name the inbound prompt it was saved during: it covers turns up to and including that one.
CREATE TABLE IF NOT EXISTS maiordomus.conversation_summaries (
    conversation_id         uuid        PRIMARY KEY REFERENCES maiordomus.conversations (id) ON DELETE CASCADE,
    user_id                 uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    text                    text        NOT NULL,
    covers_until_message_id uuid        NOT NULL,
    covers_until_at         timestamptz NOT NULL,
    updated_at              timestamptz NOT NULL,
    CONSTRAINT conversation_summaries_text_check CHECK (char_length(text) BETWEEN 1 AND 4000)
);

-- The legacy conversations.claude_session_id / claude_session_tainted stay for now: the server hands them to the first
-- machine that gets a prompt, then clears them. A later script drops them once no rollback to an older server is needed.
