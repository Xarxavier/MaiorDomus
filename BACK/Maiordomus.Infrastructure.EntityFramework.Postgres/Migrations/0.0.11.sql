-- 0.0.11 — one Telegram topic per normalized project key.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

-- Project keys are compared trimmed, lowercase and with the older Azure DevOps remote forms rewritten to
-- dev.azure.com/<org>/<project>/_git/<repo>: the same rules as WorkspaceProjects.NormalizeKey. A session-only helper,
-- gone when the connection closes.
CREATE OR REPLACE FUNCTION pg_temp.normalize_topic_key(raw text) RETURNS text
LANGUAGE sql IMMUTABLE AS $fn$
    SELECT CASE
        WHEN k ~ '^(ssh\.dev\.azure\.com|vs-ssh\.visualstudio\.com)/v3/[^/]+/[^/]+/[^/]+$'
            THEN regexp_replace(k, '^[^/]+/v3/([^/]+)/([^/]+)/([^/]+)$', 'dev.azure.com/\1/\2/_git/\3')
        WHEN k ~ '^[^/]+\.visualstudio\.com/(defaultcollection/)?[^/]+/_git/[^/]+$' AND k !~ '^vs-ssh\.visualstudio\.com/'
            THEN regexp_replace(k, '^([^/]+)\.visualstudio\.com/(defaultcollection/)?([^/]+)/_git/([^/]+)$', 'dev.azure.com/\1/\3/_git/\4')
        ELSE k
    END
    FROM (SELECT lower(btrim(raw)) AS k) AS input
$fn$;

-- Rows whose keys normalize to the same value are duplicates of one topic: the most recently used one (updated_at,
-- then created_at, then the newest thread) keeps the key; the others are retired to 'retired:<chat>:<thread>' rather
-- than deleted, so their Telegram topics stay known and /topics_reset can still delete them. Two statements, so no
-- row ever takes a key another row still holds.
WITH ranked AS (
    SELECT user_id, key, chat_id, thread_id,
        row_number() OVER (PARTITION BY user_id, pg_temp.normalize_topic_key(key)
                           ORDER BY updated_at DESC, created_at DESC, thread_id DESC) AS rn
    FROM maiordomus.telegram_topics
    WHERE key NOT LIKE 'retired:%'
)
UPDATE maiordomus.telegram_topics t
SET key = 'retired:' || r.chat_id || ':' || r.thread_id
FROM ranked r
WHERE r.rn > 1 AND t.user_id = r.user_id AND t.key = r.key;

UPDATE maiordomus.telegram_topics
SET key = pg_temp.normalize_topic_key(key)
WHERE key NOT LIKE 'retired:%' AND key <> pg_temp.normalize_topic_key(key);

DROP FUNCTION pg_temp.normalize_topic_key(text);

CREATE UNIQUE INDEX IF NOT EXISTS telegram_topics_user_normalized_key_idx
    ON maiordomus.telegram_topics (user_id, lower(btrim(key)));
