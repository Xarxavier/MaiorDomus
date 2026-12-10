-- 0.0.15 — per-user switch: show the user's own prompts, typed at the computer in a terminal tab, in chat before Claude's
-- reply (/echo on, /echo off). On by default.
-- Frozen once deployed: never edit, add a new script instead. Idempotent so a manual re-run is harmless.

ALTER TABLE maiordomus.workspace_selections ADD COLUMN IF NOT EXISTS echo_prompts boolean NOT NULL DEFAULT true;
