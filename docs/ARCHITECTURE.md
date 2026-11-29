# Maiordomus architecture and contracts

This document is the contract between the server, the web frontend and the local agent. Change it in the same commit as any code that changes a contract.

## Components

| Component | Where it runs | Responsibility |
|---|---|---|
| `BACK/Maiordomus.Host` | Server | Single ASP.NET Core process: `/api/**`, `/api/mcp`, `/api/agent/ws`, health, static site (`wwwroot` = built `FRONT/`). |
| `BACK/Maiordomus.Application` | Server | Entities, use cases (`Features/<Area>/<UseCase>/`), ports. References no other project. |
| `BACK/Maiordomus.Infrastructure.*` | Server | Adapters: EF Core/Postgres (`EntityFramework.Postgres`), SMTP (`Email`), Telegram (`Telegram`). |
| `FRONT/` | Browser | Astro static site: landing page, sign-in, user panel. Same origin as the API. |
| `BACK/Maiordomus.Agent` | User's machine | Worker that connects out to the server and runs the user's own Claude Code. |

The server never runs Claude and never stores Claude credentials.

## Conventions shared by every server feature

- **Use case shape:** `Features/<Area>/<UseCase>/{I<X>Handler.cs, <X>Handler.cs, <X>Request.cs, <X>Response.cs}`; `Task<TResponse> ExecuteAsync(CancellationToken ct, TRequest request)`. Handlers are registered as scoped in the area's `ServiceExtensions` (`Add<Area>Feature`) and called from one minimal-API endpoint file per route under `Host/Endpoints/<Area>/`.
- **Persistence:** entities are plain classes in `Application/Common/Entities/`. Tables are reached through `IMaiordomusDb.Set<T>()`. Mappings are `IEntityTypeConfiguration<T>` classes in `Infrastructure.EntityFramework.Postgres/Configurations/` (picked up automatically). The schema is created only by DbUp scripts `Migrations/<version>.sql` (snake_case tables in schema `maiordomus`, `timestamptz`, `uuid` ids generated in code with `Guid.CreateVersion7`). Scripts are frozen once committed.
- **Tenancy:** every user-owned table has `user_id uuid not null references maiordomus.users(id) on delete cascade`, and every handler filters by the authenticated user id. A handler never accepts a user id from the request body.
- **Errors:** throw `BusinessException(ErrorCodes.X)` / `NotFoundException(ErrorCodes.X)`; the API answers `{"code":400,"message":"msn<Code>","msn":"msnBusinessException"}` (HTTP 200, or 404 for not found). Unexpected errors answer `msnGeneralError`.
- **Time:** inject `TimeProvider`. **Money:** `bigint` minor units + ISO 4217 currency.
- **JSON:** camelCase, enums as camelCase strings.
- **Config:** environment variables mapped in `Host/ConfigHandler.cs`; `appsettings.json` ships every key empty.

## Authentication

Two schemes, both resolving the same user id claim (`ClaimTypes.NameIdentifier` = user id):

1. **Session cookie** (browser): HttpOnly, Secure, SameSite=Strict, sliding 14 days. Issued by `POST /api/auth/verify`.
2. **Personal access token** (agent and MCP): `Authorization: Bearer mdt_<random>`. Stored only as a SHA-256 hash; shown once at creation. Revocable.

Endpoints requiring a user accept either scheme unless stated.

### Sign-in by email code (no passwords)

| Method | Route | Body | Result |
|---|---|---|---|
| POST | `/api/auth/request-code` | `{ "email", "invitationCode"? }` | `204` always (never reveals whether the address exists). A code is emailed only if the address belongs to a user, or `invitationCode` is a valid unused invitation. Rate-limited per IP. |
| POST | `/api/auth/verify` | `{ "email", "code" }` | `200 { "user": Me }` + session cookie. Creates the user on first sign-in when an invitation was used (and consumes it). Wrong/expired/used code → `msnInvalidCode`. Max 5 attempts per code. |
| POST | `/api/auth/logout` | — | `204`, clears the cookie. |
| GET | `/api/me` | — | `200 Me` or `401`. |

`Me = { "id", "email", "displayName"?, "isAdmin": bool, "telegramLinked": bool, "createdAt" }`

Codes: 6 digits, valid 10 minutes, single use, stored hashed; a new request retires older live codes for that address. Emails are queued in an outbox table and sent by a background worker over SMTP (`SMTP_HOST`, `SMTP_PORT`, `SMTP_USER`, `SMTP_PASSWORD`, `SMTP_FROM`). With no SMTP configured in Development, the code is written to the log instead.

### Invitations (admin)

The first admin is the address in `ADMIN_EMAIL`; it can always request a code (bootstrap) and has `isAdmin`.

| Method | Route | Body | Result |
|---|---|---|---|
| POST | `/api/admin/invitations` | `{ "email"?, "note"? }` | `200 { "code", "expiresAt" }` (admin only). |
| GET | `/api/admin/invitations` | — | `200 [{ "code", "email"?, "note"?, "createdAt", "expiresAt", "usedAt"? }]`, newest first (admin only). |

### Personal access tokens

| Method | Route | Body | Result |
|---|---|---|---|
| POST | `/api/tokens` | `{ "name" }` | `200 { "id", "name", "token", "createdAt" }` — `token` is returned only here. Cookie only. |
| GET | `/api/tokens` | — | `200 [{ "id", "name", "createdAt", "lastUsedAt"? }]` |
| DELETE | `/api/tokens/{id}` | — | `204`. The token stops authenticating at once, and a live agent socket opened with it is closed (normal closure, reason `Token revoked`). |

## Telegram

One bot for the whole server (`TELEGRAM_BOT_TOKEN`; disabled when unset), long polling.

| Method | Route | Result |
|---|---|---|
| POST | `/api/telegram/link-code` | `200 { "code", "deepLink", "expiresAt" }` — user opens `deepLink` (`https://t.me/<bot>?start=<code>`) or sends `/start <code>`. Codes valid 15 minutes, single use, stored hashed; a new code retires the user's unused ones. Cookie only. `msnTelegramDisabled` without a bot token, `msnTelegramUnavailable` when the bot username cannot be read. |
| DELETE | `/api/telegram/link` | `204`, unlinks (idempotent). |

Tables: `telegram_links` (`user_id` primary key, `chat_id` unique) and `telegram_link_codes`. Linking a chat drops the user's previous chat and any user the chat spoke for before.

Bot behavior:

- Only private chats are served. A message from a group, supergroup or channel gets one short "Maiordomus only works in a private chat with this bot" reply and nothing else: it never links an account (not even `/start <code>`) and never reaches any agent, because anyone in such a chat could speak for the linked user.
- `/start <code>` links the Telegram chat to the user. Unknown chats get a short "link your account at <site>" reply and nothing else; their text never reaches any agent.
- Text from a linked chat becomes an inbound message for that user (see Conversations).
- Bot commands: `/new` (start a fresh Claude session), `/status` (agent online/offline and last seen), `/help`. Unknown commands answer `/help`; non-text messages are not relayed.
- Replies longer than 4096 characters are split into several messages (at a line break when possible). Message bodies are never logged.
- Message reactions: the chat channel port (`IChatChannel.ReactAsync`) sets one emoji reaction on a user's message through the Bot API `setMessageReaction`. Only Telegram's standard reaction emoji are accepted (bots cannot use custom or paid reactions); the stored id `<chatId>:<messageId>` must belong to the conversation's chat. A refused or failed reaction returns false and never fails the turn.

## Conversations and the agent relay

Each linked user has one active conversation per channel. Messages are stored (`conversations`, `messages`) with direction `inbound`/`outbound`, the channel message id (unique per channel, for idempotency), and the Claude session id reported by the agent.

### Agent WebSocket: `GET /api/agent/ws`

The agent connects with `Authorization: Bearer <personal access token>`. One live connection per user; a new connection replaces the old one. JSON text frames, each with a `type`:

Server → agent:

```json
{ "type": "prompt", "id": "<message uuid>", "conversationId": "<uuid>", "text": "...", "sessionId": "<claude session id or null>" }
{ "type": "reset", "conversationId": "<uuid>" }
{ "type": "ping" }
```

Agent → server:

```json
{ "type": "hello", "agentVersion": "0.1.0", "claudeVersion": "2.x" }
{ "type": "reply", "id": "<prompt id>", "text": "...", "sessionId": "<claude session id>" }
{ "type": "error", "id": "<prompt id>", "message": "msnAgentClaudeFailed" }
{ "type": "pong" }
```

- `prompt.sessionId` null means "start a new Claude session". The agent always reports the session it used; the server stores it on the conversation.
- If no agent is connected, the server stores the inbound message as `pending` and replies on the channel that the agent is offline; pending prompts are delivered in order when the agent connects.
- The server sends at most one in-flight prompt per user; the next waits for the reply or a 10-minute timeout (the prompt is then `failed` and the user told on the chat). An `error` frame also fails the prompt and tells the user. Agent error codes are `msnAgentClaudeFailed`, `msnAgentClaudeTimeout` and `msnAgentClaudeOutputTooLarge` (Claude printed more than 256 KiB; the run is killed). The server accepts only `msn` followed by ASCII letters (at most 64 characters) and treats anything else as `msnAgentClaudeFailed`; a rejected value is logged truncated to 200 characters.
- Message statuses: inbound `pending` → `delivered` (in flight, `delivered_at` set) → `answered` | `failed`; outbound replies are stored `delivered`. A prompt still in flight when the agent reconnects is sent again (the agent drops prompts whose connection died).
- Idempotency key: `(conversation_id, channel_message_id)`; Telegram ids are `<chatId>:<messageId>`, because Telegram message ids are only unique per chat.
- A reply never restores a Claude session cleared by `/new` after its prompt was sent.
- The socket accepts the personal access token only (never the session cookie). The server remembers which token opened each socket; revoking that token closes the socket (normal closure, `Token revoked`), later frames on it are ignored, and its in-flight prompt is handled as on any disconnect (sent again on the next connection or failed by the timeout).
- The server pings every 30 s; presence (online, last seen, agent version from `hello`) is kept in memory and shown by `/status`.

## MCP server: `/api/mcp`

Streamable HTTP MCP endpoint (official C# SDK) in **stateless** mode: agent runs are short, so no MCP session is kept in server memory and restarts are harmless (the trade-off is no server-to-client requests). It accepts only the personal access token; the browser session cookie is rejected with 401. Every tool acts only on the token owner's data. Business errors come back as tool errors whose text is the `msn*` code. Tool classes live in `Host/Mcp/Tools/` and are discovered by assembly scanning. Tools:

| Tool | Purpose |
|---|---|
| `mem_save` | Save or upsert (by `topic_key`) a memory observation. |
| `mem_search` | Full-text search; returns previews. |
| `mem_get` | Full observation by id. |
| `mem_context` | Recent and pinned observations for the start of a session. |
| `mem_delete` | Soft-delete an observation. |
| `mem_pin` | Pin or unpin an observation so `mem_context` always returns it first. |
| `note_save`, `note_search` | Free-form notes. |
| `reminder_create`, `reminder_list`, `reminder_complete` | Reminders; due reminders are pushed to the user's channel by the server. |
| `message_react` | React with one standard Telegram reaction emoji on the user's current message: the one in flight to the agent, else the one answered last within 10 minutes. Takes no chat or message id. `msnReactionEmojiNotAllowed`, `msnReactionNoMessage`; `reacted=false` when the channel refused it. |
| `finance_account_upsert`, `finance_account_list` | Accounts (name, type, currency). |
| `finance_transaction_add`, `finance_transaction_query` | Movements (amount in minor units, category, description, date). |
| `finance_budget_set`, `finance_budget_status` | Monthly budgets per category and their consumption. |

## Memory model ("mini engram")

`observations(id, user_id, type, title, content, topic_key, normalized_hash, revision_count, duplicate_count, pinned, review_after, last_seen_at, created_at, updated_at, deleted_at)` and `observation_versions(observation_id, version, title, content, created_at)`.

- Types: `decision, preference, fact, person, finance, task, learning, other`.
- Save: strip `<private>…</private>` (→ `[REDACTED]`); if `topic_key` matches a live row of the user, snapshot it into `observation_versions` and update it (`revision_count + 1`); else if a live row with the same `normalized_hash` (sha256 of lowercased, whitespace-collapsed content), type and title was created in the last 15 minutes, bump `duplicate_count` and `last_seen_at`; else insert. Content capped at 50 000 characters.
- Extensions: `unaccent` and `pg_trgm` must exist in the database; migration `0.0.4.sql` creates them when the app role may, otherwise create them once as a superuser.
- Search: weighted `tsvector` (title A, topic_key B, content C, `simple` config + `unaccent`) with GIN index, `pg_trgm` fallback for terms under 3 characters; rank `ts_rank_cd × (1 + 0.1·pinned + 0.06·recency + 0.04·stability)`; max 20 results; previews only.
- `review_after` by type: preference/finance 3 months, fact/person 12 months, others 6 months.

## Local agent

`BACK/Maiordomus.Agent` — .NET worker, self-contained (references no server project).

- Config file `maiordomus-agent.json` in the user's config directory (path printed by `maiordomus-agent config path`): `serverUrl` (`https://`; plain `http://` only for `localhost`, `127.0.0.1` or `[::1]`, because the token travels in every request), `token`, `claudePath` (default `claude`), `workingDirectory`, `model`?.
- Commands: `maiordomus-agent run` (connect and serve), `maiordomus-agent config set <key> <value>`, `maiordomus-agent mcp-hooks` (stdio MCP server exposing local hooks), `maiordomus-agent doctor`.
- For each `prompt` it runs the Claude Code CLI headless (arguments as a list, never a shell string):
  `claude -p --output-format json [--resume <sessionId>] --mcp-config <generated file> --strict-mcp-config --permission-mode dontAsk --allowedTools mcp__maiordomus__* mcp__hooks__* [--model <model>] -- <text>`
  - The generated MCP config declares the remote server (`<serverUrl>/api/mcp`, bearer token) and the local `hooks` stdio server; `--strict-mcp-config` ignores any other MCP server the user has configured.
  - `--allowedTools` only pre-approves tools; `--permission-mode dontAsk` is what denies everything else (Bash, edits). Read-only built-in tools stay available inside `workingDirectory`, so point it at a dedicated empty folder.
  - The prompt goes last, after `--`, because `--mcp-config` and `--allowedTools` take a variable number of values and chat text starting with `-` must never be parsed as a flag.
  - It parses `result`, `is_error` and `session_id` from the JSON output; raw Claude output never reaches the server on errors.
- **Hooks are local by design**: defined in `hooks.json` next to the agent config (`name`, `description`, `command`, `args` schema, `timeoutSeconds`), executed only by the agent, never configured from the server — a compromised server cannot make an agent run arbitrary commands.
- Reconnects with exponential backoff (1 s → 60 s) and answers `ping`.

## Skills

Claude-facing instructions ship as a Claude Code plugin in `plugin/` (marketplace manifest at `.claude-plugin/marketplace.json`). Users install it once; updates arrive as new plugin versions.
