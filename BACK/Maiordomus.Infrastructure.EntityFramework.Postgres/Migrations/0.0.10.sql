-- 0.0.10 — the agent reports when a Claude session has had email content in its context (prompt-injection taint).
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

-- Sent back with every prompt that resumes the session, so the agent keeps the run restricted even if its own record
-- was lost; cleared together with claude_session_id (/new).
ALTER TABLE maiordomus.conversations ADD COLUMN IF NOT EXISTS claude_session_tainted boolean NOT NULL DEFAULT false;
