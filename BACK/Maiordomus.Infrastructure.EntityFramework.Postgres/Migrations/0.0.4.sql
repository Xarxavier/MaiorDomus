-- 0.0.4 — memory ("mini engram"): observations, their earlier versions and full-text search.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.
-- CREATE EXTENSION needs a role allowed to create these extensions (a superuser on stock Postgres, or
-- the database owner where they are marked trusted); otherwise create them once by hand before startup.

CREATE EXTENSION IF NOT EXISTS unaccent WITH SCHEMA public;
CREATE EXTENSION IF NOT EXISTS pg_trgm WITH SCHEMA public;

-- unaccent() is only STABLE (it reads a dictionary found through search_path), and generated columns
-- and index expressions require IMMUTABLE functions. Naming the dictionary and function by schema
-- removes the search_path dependency, which is what makes declaring this wrapper IMMUTABLE safe.
CREATE OR REPLACE FUNCTION maiordomus.immutable_unaccent(text)
    RETURNS text
    LANGUAGE sql IMMUTABLE PARALLEL SAFE STRICT
AS $func$
    SELECT public.unaccent('public.unaccent'::regdictionary, $1)
$func$;

CREATE TABLE IF NOT EXISTS maiordomus.observations (
    id              uuid        PRIMARY KEY,
    user_id         uuid        NOT NULL REFERENCES maiordomus.users (id) ON DELETE CASCADE,
    type            text        NOT NULL,
    title           text        NOT NULL,
    content         text        NOT NULL,
    topic_key       text        NULL,
    normalized_hash text        NOT NULL,
    revision_count  integer     NOT NULL DEFAULT 1,
    duplicate_count integer     NOT NULL DEFAULT 1,
    pinned          boolean     NOT NULL DEFAULT false,
    review_after    timestamptz NULL,
    last_seen_at    timestamptz NOT NULL,
    created_at      timestamptz NOT NULL,
    updated_at      timestamptz NOT NULL,
    deleted_at      timestamptz NULL,
    -- Weights: title A, topic key B, content C; 'simple' keeps every word (no language stemming),
    -- since one user may write in several languages.
    search_vector   tsvector    GENERATED ALWAYS AS (
        setweight(to_tsvector('simple'::regconfig, maiordomus.immutable_unaccent(title)), 'A')
        || setweight(to_tsvector('simple'::regconfig, maiordomus.immutable_unaccent(coalesce(topic_key, ''))), 'B')
        || setweight(to_tsvector('simple'::regconfig, maiordomus.immutable_unaccent(content)), 'C')
    ) STORED,
    CONSTRAINT observations_type_check
        CHECK (type IN ('decision', 'preference', 'fact', 'person', 'finance', 'task', 'learning', 'other')),
    CONSTRAINT observations_content_length CHECK (char_length(content) <= 50000)
);

CREATE INDEX IF NOT EXISTS observations_search_vector_idx
    ON maiordomus.observations USING gin (search_vector);

-- Serves the ILIKE fallback for terms too short for the tsvector; same expression as the search query.
CREATE INDEX IF NOT EXISTS observations_text_trgm_idx
    ON maiordomus.observations USING gin (maiordomus.immutable_unaccent(title || ' ' || content) public.gin_trgm_ops);

-- One live row per topic and user; a deleted row frees its key.
CREATE UNIQUE INDEX IF NOT EXISTS observations_user_topic_key_live_idx
    ON maiordomus.observations (user_id, topic_key)
    WHERE deleted_at IS NULL AND topic_key IS NOT NULL;

-- Dedupe lookup on save.
CREATE INDEX IF NOT EXISTS observations_user_hash_live_idx
    ON maiordomus.observations (user_id, normalized_hash, created_at DESC)
    WHERE deleted_at IS NULL;

-- Session context: pinned first, then most recent.
CREATE INDEX IF NOT EXISTS observations_user_context_idx
    ON maiordomus.observations (user_id, pinned DESC, updated_at DESC)
    WHERE deleted_at IS NULL;

CREATE TABLE IF NOT EXISTS maiordomus.observation_versions (
    observation_id uuid        NOT NULL REFERENCES maiordomus.observations (id) ON DELETE CASCADE,
    version        integer     NOT NULL,
    title          text        NOT NULL,
    content        text        NOT NULL,
    created_at     timestamptz NOT NULL,
    PRIMARY KEY (observation_id, version)
);
