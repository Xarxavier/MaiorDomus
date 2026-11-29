# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project

Maiordomus is an open-source personal assistant that lets each user drive **their own** Claude Code from a chat app (Telegram first). Users manage finances and accounts, notes and reminders, a persistent memory, and user-defined hooks by chatting with it.

Status: MVP deployed. Work happens directly on `main`; every push to `main` runs the CI (`azure-pipelines.yml`: front build + tests, backend tests, publish) and, when green, deploys to production. Keep `main` releasable. Contracts between server, frontend and agent live in `docs/ARCHITECTURE.md`; the agent is documented in `docs/AGENT.md`, self-hosting in `infra/README.md`.

## System shape

Two deployables:

1. **Server (multi-tenant web app)** — .NET 10 Host serving:
   - `/` — Astro static site: product landing page, sign-up/login, user panel.
   - `/api/**` — per-user data (finance, notes, reminders, memory, hooks, chat relay). Every table is scoped by `user_id`; no query may cross tenants.
   - `/api/mcp` — MCP server exposing typed tools to each user's Claude, authenticated with a per-user personal token issued in the panel.
   - The Telegram bot (one central bot) runs here: it maps the Telegram account to a user and relays messages to that user's agent.
   - **The server never runs Claude and never holds Claude credentials.**
2. **Maiordomus Agent (runs on each user's machine)** — small .NET worker that keeps an outbound WebSocket to the server, receives that user's messages, invokes the locally installed and logged-in Claude Code CLI headless (resuming the user's session, `--mcp-config` pointing at `/api/mcp`, closed `--allowedTools` list — no Bash/file-write), and returns the reply. If the agent is offline the server tells the user and queues the message.

Skills that shape Claude's behavior are shipped as a Claude Code plugin from this repository (marketplace), versioned in git; the agent can update them on request from chat.

## Architecture conventions

Hexagonal, feature-sliced (same conventions as the reference project this was modeled on):

- `BACK/` .NET solution (`.slnx`):
  - `*.Application` — entities, use cases and ports; references no other project. Use cases live in `Features/<Area>/<UseCase>/` as `I<X>Handler`, `<X>Handler`, `<X>Request`, `<X>Response`, all with `ExecuteAsync(CancellationToken ct, TRequest request)`. No MediatR.
  - `*.Infrastructure.EntityFramework.Postgres` — DbContext implementing the DB port; **DbUp owns the schema** via embedded, frozen, idempotent `Migrations/*.sql` applied at startup. EF Core only maps; no EF migrations.
  - `*.Infrastructure.<Adapter>` — one project per adapter (Telegram, …). Adding a channel = a new `IChatChannel` adapter only.
  - `*.Host` — composition root: minimal-API endpoints (one file per route under `Endpoints/<Area>/`), security, MCP, static site, health (`/health/live` without DB, `/health` with DB).
  - Tests: xUnit v3; handlers over EF InMemory; host tests via `WebApplicationFactory<Program>`; real-Postgres tests tagged `[Trait("Category","Sql")]`, skipped unless a test connection string env var is set.
- `FRONT/` Astro static build, copied by CI into the Host `wwwroot` (same origin). In dev, Vite proxies `/api` to the Host.
- Business errors return a stable `msn*` error-code envelope mirrored in the frontend.
- Configuration comes from environment variables mapped through a single config handler; `appsettings.json` ships keys empty.
- Time via injected `TimeProvider`; money as integer minor units.

## Memory module ("mini engram")

Postgres port of engram's model: `observations` (type, title, content, topic_key, normalized_hash, revision/duplicate counts, pinned, review_after, soft delete) + `observation_versions`. Save = strip `<private>` blocks → upsert by `topic_key` (snapshot previous version) → else dedupe by content hash within 15 min → else insert. Search with weighted `tsvector` + GIN, `unaccent`, `pg_trgm` for short terms; progressive disclosure (search previews → get full observation). Claude decides what to save through MCP tools.

## Security rules

- Chat text is untrusted input to Claude; Claude only acts through validated MCP tools.
- Tenant isolation is enforced in the backend, never delegated to the LLM.

## Public-repo privacy rules (enforced)

The repository is public. Nothing that identifies a contributor's machine or infrastructure may be committed:

- No absolute user paths (`C:\Users\...`, `/home/...`, `/Users/...`), usernames, hostnames, IPs, emails, phone numbers, tokens or deployment-specific domains in any tracked file — code, tests, fixtures, docs, configs or commit messages.
- Never name or reference other private projects, organizations, providers or deployment targets of contributors. Reuse ideas, not names.
- Infrastructure lives only as generic templates (`infra/*.example`); real values stay on the server or in gitignored files. The CI build (`azure-pipelines.yml`) is generic and names no agent pool; release/deployment definitions and anything organization-specific live outside this repository.
- Commit author email must be a no-reply address (the hook enforces it).
- Working notes (`odd/`) and the private term list (`.privacy-denylist`) are gitignored.
- Guards: `git config core.hooksPath .githooks` enables `scripts/privacy-check.sh` on pre-commit and commit-msg; CI runs `scripts/privacy-check.sh --all` plus gitleaks.
- Machine-specific notes go in `CLAUDE.local.md` (gitignored).
- Before every commit, review the staged diff for paths or personal data and report any finding. A pre-commit/CI scan (gitleaks + path regex) must block such commits.

## Working conventions

- Code, comments and documentation in English.
- Domain logic test-first.
- Keep README installation instructions current with every setup change.

## Commands

Backend (run from `BACK/`; tests use Microsoft.Testing.Platform via `global.json`):

```sh
dotnet build                                            # warnings are errors
dotnet test                                             # all tests
dotnet test -- --filter-class "*HealthEndpointTests"    # one class
dotnet test -- --filter-method "*Health_answers_503*"   # one test
DB_PROVIDER=InMemory dotnet run --project Maiordomus.Host   # local run without Postgres (Development only), http://localhost:5180
```

Against Postgres, set `DB_HOST`, `DB_PORT`, `DB_NAME`, `DB_USER`, `DB_PASSWORD` (or `dotnet user-secrets --project Maiordomus.Host set "ConnectionStrings:Maiordomus" "..."`). DbUp applies `Migrations/*.sql` at startup.

Privacy audit of the whole tree: `bash scripts/privacy-check.sh --all`.
