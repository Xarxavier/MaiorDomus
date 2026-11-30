-- 0.0.7 — per-user switches: Work mode machinery on/off (/workoff, /workon) and the assistant asleep (/sleep, /wake).
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

ALTER TABLE maiordomus.workspace_selections ADD COLUMN IF NOT EXISTS work_enabled boolean NOT NULL DEFAULT true;
ALTER TABLE maiordomus.workspace_selections ADD COLUMN IF NOT EXISTS asleep boolean NOT NULL DEFAULT false;
