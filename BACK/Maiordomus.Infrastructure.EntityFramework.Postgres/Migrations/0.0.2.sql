-- 0.0.2 — users, passwordless sign-in, invitations, email outbox, personal access tokens.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.
-- Sign-in codes and access tokens are stored only as lowercase hex SHA-256 hashes. Invitation codes stay
-- readable so the admin can list and share them; alone they only allow creating an account.

CREATE TABLE IF NOT EXISTS maiordomus.users (
    id            uuid        PRIMARY KEY,
    email         text        NOT NULL,
    display_name  text        NULL,
    is_admin      boolean     NOT NULL DEFAULT false,
    created_at    timestamptz NOT NULL,
    last_login_at timestamptz NULL,
    -- Stored lowercase by the application; the check keeps a manual insert from creating a twin account.
    CONSTRAINT users_email_lowercase CHECK (email = lower(email)),
    CONSTRAINT users_email_key UNIQUE (email)
);

CREATE TABLE IF NOT EXISTS maiordomus.invitations (
    id                  uuid        PRIMARY KEY,
    code                text        NOT NULL,
    email               text        NULL,
    note                text        NULL,
    created_by_user_id  uuid        NULL REFERENCES maiordomus.users (id) ON DELETE SET NULL,
    created_at          timestamptz NOT NULL,
    expires_at          timestamptz NOT NULL,
    used_at             timestamptz NULL,
    used_by_user_id     uuid        NULL REFERENCES maiordomus.users (id) ON DELETE SET NULL,
    CONSTRAINT invitations_code_key UNIQUE (code)
);

CREATE TABLE IF NOT EXISTS maiordomus.login_codes (
    id                uuid        PRIMARY KEY,
    email             text        NOT NULL,
    code_hash         text        NOT NULL,
    invitation_id     uuid        NULL REFERENCES maiordomus.invitations (id) ON DELETE CASCADE,
    attempts          integer     NOT NULL DEFAULT 0,
    expires_at        timestamptz NOT NULL,
    consumed_at       timestamptz NULL,
    requested_from_ip text        NULL,
    created_at        timestamptz NOT NULL
);

-- Verify looks up the live code of an address; only unconsumed rows matter.
CREATE INDEX IF NOT EXISTS login_codes_live_email_idx
    ON maiordomus.login_codes (email, created_at DESC)
    WHERE consumed_at IS NULL;

CREATE TABLE IF NOT EXISTS maiordomus.email_outbox (
    id              uuid        PRIMARY KEY,
    to_address      text        NOT NULL,
    subject         text        NOT NULL,
    text_body       text        NOT NULL,
    html_body       text        NULL,
    attempts        integer     NOT NULL DEFAULT 0,
    next_attempt_at timestamptz NOT NULL,
    last_error      text        NULL,
    created_at      timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS email_outbox_next_attempt_idx
    ON maiordomus.email_outbox (next_attempt_at);

CREATE TABLE IF NOT EXISTS maiordomus.personal_access_tokens (
    id           uuid        PRIMARY KEY,
    user_id      uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    name         text        NOT NULL,
    token_hash   text        NOT NULL,
    created_at   timestamptz NOT NULL,
    last_used_at timestamptz NULL,
    revoked_at   timestamptz NULL,
    CONSTRAINT personal_access_tokens_token_hash_key UNIQUE (token_hash)
);

CREATE INDEX IF NOT EXISTS personal_access_tokens_user_idx
    ON maiordomus.personal_access_tokens (user_id);
