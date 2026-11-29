-- 0.0.5 — notes, reminders and personal finance (accounts, transactions, monthly budgets).
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.
-- Money is bigint minor units with an uppercase ISO 4217 code; categories are stored lowercase so
-- budgets and filters compare them exactly.

CREATE TABLE IF NOT EXISTS maiordomus.notes (
    id         uuid        PRIMARY KEY,
    user_id    uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    title      text        NOT NULL,
    content    text        NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL
);

-- Search lists a user's notes newest first.
CREATE INDEX IF NOT EXISTS notes_user_updated_idx
    ON maiordomus.notes (user_id, updated_at DESC);

CREATE TABLE IF NOT EXISTS maiordomus.reminders (
    id              uuid        PRIMARY KEY,
    user_id         uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    text            text        NOT NULL,
    due_at          timestamptz NOT NULL,
    created_at      timestamptz NOT NULL,
    notified_at     timestamptz NULL,
    last_attempt_at timestamptz NULL,
    completed_at    timestamptz NULL
);

-- The dispatcher scans only reminders still waiting to be pushed.
CREATE INDEX IF NOT EXISTS reminders_undelivered_due_idx
    ON maiordomus.reminders (due_at)
    WHERE notified_at IS NULL AND completed_at IS NULL;

-- reminder_list shows a user's pending reminders by due time.
CREATE INDEX IF NOT EXISTS reminders_user_pending_idx
    ON maiordomus.reminders (user_id, due_at)
    WHERE completed_at IS NULL;

CREATE TABLE IF NOT EXISTS maiordomus.finance_accounts (
    id         uuid        PRIMARY KEY,
    user_id    uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    name       text        NOT NULL,
    type       text        NOT NULL,
    currency   text        NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    CONSTRAINT finance_accounts_type_check
        CHECK (type IN ('checking', 'savings', 'cash', 'credit', 'investment', 'other')),
    CONSTRAINT finance_accounts_currency_check CHECK (currency ~ '^[A-Z]{3}$'),
    -- Lets transactions reference (id, user_id) so a row can never point at another user's account.
    CONSTRAINT finance_accounts_id_user_key UNIQUE (id, user_id)
);

-- Names are unique per user ignoring case: "Main" and "main" are the same account.
CREATE UNIQUE INDEX IF NOT EXISTS finance_accounts_user_name_key
    ON maiordomus.finance_accounts (user_id, lower(name));

CREATE TABLE IF NOT EXISTS maiordomus.finance_transactions (
    id           uuid        PRIMARY KEY,
    user_id      uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    account_id   uuid        NOT NULL,
    amount_minor bigint      NOT NULL,
    currency     text        NOT NULL,
    category     text        NOT NULL,
    description  text        NULL,
    occurred_on  date        NOT NULL,
    created_at   timestamptz NOT NULL,
    CONSTRAINT finance_transactions_account_fkey
        FOREIGN KEY (account_id, user_id)
        REFERENCES maiordomus.finance_accounts (id, user_id) ON DELETE CASCADE,
    CONSTRAINT finance_transactions_amount_check CHECK (amount_minor <> 0),
    CONSTRAINT finance_transactions_currency_check CHECK (currency ~ '^[A-Z]{3}$'),
    CONSTRAINT finance_transactions_category_check CHECK (category = lower(btrim(category)) AND category <> '')
);

-- Queries filter by user and date range; budgets add category and currency.
CREATE INDEX IF NOT EXISTS finance_transactions_user_date_idx
    ON maiordomus.finance_transactions (user_id, occurred_on DESC);

CREATE INDEX IF NOT EXISTS finance_transactions_user_category_idx
    ON maiordomus.finance_transactions (user_id, category, currency, occurred_on);

CREATE INDEX IF NOT EXISTS finance_transactions_account_idx
    ON maiordomus.finance_transactions (account_id);

CREATE TABLE IF NOT EXISTS maiordomus.finance_budgets (
    id          uuid        PRIMARY KEY,
    user_id     uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    category    text        NOT NULL,
    currency    text        NOT NULL,
    limit_minor bigint      NOT NULL,
    created_at  timestamptz NOT NULL,
    updated_at  timestamptz NOT NULL,
    CONSTRAINT finance_budgets_limit_check CHECK (limit_minor > 0),
    CONSTRAINT finance_budgets_currency_check CHECK (currency ~ '^[A-Z]{3}$'),
    CONSTRAINT finance_budgets_category_check CHECK (category = lower(btrim(category)) AND category <> ''),
    CONSTRAINT finance_budgets_user_category_currency_key UNIQUE (user_id, category, currency)
);
