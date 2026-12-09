-- 0.0.13 — undelivered replies: a reply the chat app provably did not get is kept as an outbound message with status
-- 'pending' (already allowed by messages_status_check) and handed out again by the server's heartbeat, oldest first per
-- user, for at most two hours. The heartbeat looks for them every 30 s across all users; this keeps that lookup small.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

CREATE INDEX IF NOT EXISTS messages_undelivered_replies_idx
    ON maiordomus.messages (created_at, id)
    WHERE direction = 'outbound' AND status = 'pending';
