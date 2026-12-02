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
- Text from a linked chat goes where the user's **mode** says (see "Modes, machines and the dashboard"): in Assistant mode (the default) it becomes an inbound message for that user (see Conversations); in Work mode it is typed into the selected terminal tab and is not stored.
- Bot commands: `/new` (start a fresh Claude session), `/status` (agents online/offline and last seen, one line per named machine, preceded by a line when Work is off or the assistant is asleep), `/panel` (send the live dashboard), `/pcs` and `/tabs` (same dashboard), `/pc <name>`, `/tab <number|title>`, `/work`, `/home` (alias `/asistente`, `/assistant`), `/clear` (Work mode: `/clear` in the selected tab; Assistant mode: same as `/new`), `/workoff`, `/workon`, `/sleep`, `/wake` (see "Work off and sleep"), `/help`. Unknown commands answer `/help` in Assistant mode and are typed into the tab in Work mode (they belong to that Claude: `/compact`, `/model`...); non-text messages are not relayed.
- At startup the bot publishes its command menu with `setMyCommands` (`/panel`, `/work`, `/home`, `/asistente`, `/pcs`, `/pc`, `/tabs`, `/tab`, `/clear`, `/new`, `/workoff`, `/workon`, `/sleep`, `/wake`, `/status`, `/help`, each with a short description); a failure is logged and ignored.
- Replies longer than 4096 characters are split into several messages (at a line break when possible). Message bodies are never logged.
- Message reactions: the chat channel port (`IChatChannel.ReactAsync`) sets one emoji reaction on a user's message through the Bot API `setMessageReaction`. Only Telegram's standard reaction emoji are accepted (bots cannot use custom or paid reactions); the stored id `<chatId>:<messageId>` must belong to the conversation's chat. A refused or failed reaction returns false and never fails the turn.

### Modes, machines and the dashboard

A user may run one agent per machine (see "Agent WebSocket"). Each user has one selection, persisted in `workspace_selections` (`user_id` primary key, `mode` `assistant`|`work`, `machine`, `tab_id`, `updated_at`; DbUp `0.0.6`): names only, resolved against the user's own live machines every time they are used, so a stale or forged name selects nothing.

- **Assistant mode** (default): today's Maiordomus. Prompts go to the selected machine when it is online, else to any online machine of the user, else they are queued.
- **Work mode**: chat text drives a terminal tab through the agent of the selected machine ([TERMINAL-BRIDGE.md](TERMINAL-BRIDGE.md)). Offered only while some online machine has a terminal; `/work` refuses otherwise. With the machine offline or no tab selected the bot says so; nothing is queued.

**Dashboard.** `/panel` sends one message, pins it silently and stores its id on the user's `telegram_links` row (`dashboard_message_id`; relinking drops it). Every change (machine connects or leaves, tab list or state changes, selection changes) edits that message in place, at most once per second per user (later changes fold into the next edit; Telegram's "message is not modified" is ignored; a message that can no longer be edited is sent again and re-pinned). The bot never posts a dashboard the user did not ask for. It shows the machines (🟢 online, ⚪ offline, ▶ selected), the mode, and the tabs of the selected machine with their state (⏳ working, ✅ idle, ❗ waiting with the reason, 💤 no Claude, ▶ selected). Inline keyboard: one row of machines, rows of tabs, then `[🛠️ Trabajo]` (Assistant mode, when a terminal is online) or `[🏠 Asistente]` (Work mode), `[🧹 Clear]`, `[🔄]`.

**Buttons.** Callback data is at most 64 bytes and carries short keys, never names: `m:<k>` machine, `t:<k>` tab, `w` / `h` mode, `c` clear, `r` refresh, `g:<k>:<k>` go to a tab (select it in Work mode), `a:<k>:<k>:<choice>` answer a waiting prompt, where `<k>` is the first 8 hex characters of the SHA-256 of the machine name or tab id. Keys are resolved against the pressing chat's own user; anything that matches nothing is answered "no longer valid" and changes nothing. Every press is answered (`answerCallbackQuery`); presses from non-private or unlinked chats do nothing.

**Terminal action confirmations.** The acting terminal tools (see "MCP server") never act on Claude's word: each creates a pending action for the token owner, kept in server memory for 10 minutes (lost on restart; the user just asks again; at most 10 per user), and the bot sends the user's linked chat a message stating exactly what will happen (machine, repository URL and the exact destination folder the agent resolved, folder to open, tab, title, and the whole prompt or text) with `[✅ Hacer]` (`ok:<key>`) and `[❌ Cancelar]` (`no:<key>`), where `<key>` is 12 random lowercase hex characters. A press is resolved only among the pressing chat's own user's pending actions and decides it once: ✅ runs it in the background (relaying the frames below) and posts the result to the chat; ❌, an expired action or another user's key changes nothing ("no longer valid"). Without a linked chat the tool fails with `msnTerminalConfirmationUnavailable` and nothing is pending. The message is never cut: it is built within Telegram's 4 096 characters so that the action line, machine, folder and footer ("Nothing happens unless you confirm...") always survive. A URL or folder over 300 characters is shown by its start and end with its full length ("(N characters)"); the prompt or text is shown whole, line by line, and a request whose prompt cannot be shown whole (over 3 000 characters, or too many lines to fit next to the rest) is refused with `msnTerminalRequestTooLong` before anything is pending. After `repo_clone` with `open`, the new tab opens in the cloned folder shown in the confirmation, and the terminal types the first prompt only once Claude is confirmed `idle`: if Claude first shows a dialog (such as the workspace-trust question for a new folder, state `waiting`), the prompt waits, so its Enter never accepts that dialog for the user.

**Last reply when switching conversation.** Selecting a tab (`/tab`, a tab button on the dashboard, or `[▶ Ir a esta pestaña]`) first confirms the selection, then asks that tab for its last Claude reply (`bridge_last_reply`, waited for at most 15 s, off the update path) and posts `💬 Last reply in <tab>:` with the text. Going back to the assistant from Work mode (`/home`, `[🏠 Asistente]`) posts `💬 Last assistant reply:` with the assistant's last stored reply since the last `/new`. A text over 4 096 characters keeps its end, after a `[…]` mark. When the terminal does not support it, has no reply, times out or fails, nothing more is posted.

**Terminal events.** `bridge_turn_finished` sends `✅ <machine> · <tab> (<duration>)` plus the assistant text, split to 4096 characters, with `[▶ Ir a esta pestaña]` when it is not the selected tab in Work mode. `bridge_needs_you` sends the reason with one button per option, `[✖ Esc]` and, when not selected, `[▶ Ir a esta pestaña]`. A failed command (`bridge_result` not ok) is reported in plain words.

### Topic mode (one topic per project)

When the bot has topics enabled for private chats in @BotFather (read from `getMe`'s `has_topics_enabled`, cached 5 minutes), the chat is no longer one long conversation with modes: each conversation has its own forum topic, created by the bot (`createForumTopic`) the first time it is needed. Without that setting everything above works as before.

- **`🏠 Asistente`**: the assistant's topic. Text written there (or outside any topic) goes to the assistant as in Assistant mode; the assistant's replies, notices and terminal-action confirmations are sent there. `/new` and `/clear` start a fresh conversation. It is created eagerly for an awake user: on linking (`/start <code>`), on every message or button press, and on `/wake` (a sleeping user's updates create nothing). Once stored this costs no Telegram call; a failed creation is logged, the update is handled as usual, and eager attempts for that user pause for 5 minutes. `/asistente` (alias `/assistant`) is a bot command in every topic, project topics included (never typed into a tab): it answers once, with a link to the topic (`https://t.me/<bot>/<thread>`), or "I could not open the 🏠 Asistente topic..." when it cannot be created (it ignores the 5-minute pause). Only when the topic was created by that same update does it also post a short greeting in it, which brings it up in the chat list. A stored topic the user deleted is not detected here (that needs a send); it is created again on the next message the bot sends to it. Without topic mode `/asistente` is `/home`.
- **`📁 <project>`**: one topic per project. A project is the normalized git remote the agent reports for a tab's folder (`project` in `bridge_tabs`, e.g. `github.com/owner/repo`; see [TERMINAL-BRIDGE.md](TERMINAL-BRIDGE.md)), so the same repository open on several PCs is **one** topic. A tab without a remote is a project of its own machine and folder (`local:<hash>`; the folder is never shown), or of the tab itself when the folder is unknown. Text and slash commands written there (`/compact`, `/model`...) are typed into the project's tab on the PC chosen for it; `/clear` clears that tab; `/pc` shows that PC with one button per PC the project is open on (`s:<k>:<k>`), and `/pc <name>` or a button sends the project's text to another PC from then on. With no PC chosen yet: the only PC with the project is used; with several the bot asks with those buttons and sends nothing. On the PC, the tab used last wins, else the focused tab, else one with Claude. A project open nowhere answers "<project> is not open in a terminal tab on any online PC.".
- **Dashboard** (`/panel`, sent in the topic it is asked from; pinned and edited as above): PCs first, then the projects open on the selected PC with their most pressing state (❗ waiting, ⏳ working, ✅ idle). A project button (`p:<k>:<k>`) creates its topic when needed, makes that PC the project's, posts `📌 <project> · <PC> · <tab>` (with the PC buttons when it is open on several) and the tab's last reply in the topic, and adds `[↗ Abrir <project>]` to the dashboard, a link to the topic (`https://t.me/<bot>/<thread>`).
- **Terminal events** (`bridge_turn_finished`, `bridge_needs_you`, failed commands) go to the topic of the tab's project, without `[▶ Ir a esta pestaña]`; an event whose tab is gone goes to `🏠 Asistente`.
- Closing a tab keeps its project's topic and its history. A topic the user deleted is created again on the next message for it. Text written in a topic the bot did not create reaches nothing ("This topic is not one of mine..."). `/work`, `/home`, `/tab` point to `/panel`; `/status`, `/workoff`, `/workon`, `/sleep`, `/wake`, `/help`, `/asistente` work in every topic.
- Table `telegram_topics` (DbUp `0.0.8`): `user_id` (references `telegram_links`, so unlinking or relinking deletes the old chat's topics), `key` (`assistant` or a project key; primary key with `user_id`), `chat_id`, `thread_id` (unique per chat), `title`, the chosen `machine` and `tab_id`, timestamps. Topic creation is serialized per user. If a topic cannot be created the message goes to the chat itself.

### Work off and sleep

Two per-user switches for all of the user's machines, stored on `workspace_selections` (`work_enabled` default true, `asleep` default false; DbUp `0.0.7`):

- `/workoff` stores Work off, switches the chat to Assistant mode (machine and tab are kept for later) and sends `work_disabled` to every connected agent of the user, which stops its terminal bridges entirely. While off, the server forgets the machines' tabs, drops any terminal event still arriving (`bridge_tabs`, `bridge_turn_finished`, `bridge_needs_you`), refuses every terminal command, `/work`, `/tab`, the tab, go-to and answer buttons ("Work is off. /workon turns it back on."), and the terminal MCP tools fail with `msnWorkDisabled`. `/workon` stores Work on and sends `work_enabled`; the agents start their bridges again. Every agent connect gets the current switch, so an agent that was disconnected meanwhile obeys it.
- `/sleep` stores the assistant asleep (which implies Work off and Assistant mode; `/workon` is refused on the same row it would write), sends `sleep` to every connected agent of the user and closes their sockets (normal closure, `Assistant asleep`). While asleep, the agent WebSocket upgrade is refused before it is accepted: `409` with header `X-Maiordomus-Agent-State: asleep` and the error envelope `msnAgentAsleep` (a connect that read the switches just before a `/sleep` is accepted, then gets `sleep` and the close). The bot answers every message but `/wake`, `/status` and `/help` with "The assistant is asleep, so this was not kept. /wake wakes it up.": nothing is stored or queued, and buttons do nothing.
- **Prompts at `/sleep` are cancelled for good.** The prompt in flight (its Claude run is killed by the agent) and every prompt still queued are marked `failed`, under the per-user queue lock, and never sent or answered again, even after waking: replaying a killed run could repeat its MCP side effects (a saved note, a transaction). A late reply to one is ignored. The `/sleep` answer says how many were cancelled ("⏹ ... cancelled by /sleep and will not be answered").
- `/wake` stores the assistant awake (the Work switch is as it was before sleeping), lets agents connect again and answers that the PC reconnects within about 30 seconds: sleeping agents poll `GET /api/agent/state` every 30 s ± 10 %.
- The hub keeps both switches in memory with a change counter: the agent endpoint reads the stored switches (and the counter) before accepting the socket, and they take effect before the connection is live unless a switch changed since that read, in which case the hub's newer values win. A storage failure while reading is a plain error response, never an accepted socket.
- The dashboard shows `😴 Asleep` (with only `[🔄]`) or `Assistant mode · Work off`.

| Method | Route | Result |
|---|---|---|
| GET | `/api/agent/state` | `200 { "awake": bool, "workEnabled": bool }` for the token owner (`workEnabled` is false while asleep). Personal access token only (the session cookie gets 401). |

### Notifications from local tools

| Method | Route | Body | Result |
|---|---|---|---|
| POST | `/api/notify` | `{ "text" }` | `200 { "delivered": bool }` — sends `🔔 <text>` to the user's linked chat (`delivered: false` without one). Personal access token only (the session cookie gets 401). `text` is trimmed, required (`msnNotifyTextRequired`) and at most 1000 characters (`msnNotifyTextTooLong`). 30 per user per hour, then `429`. |

The agent's `notify` command calls it. A terminal connected through the bridge does not need it for finished turns: `bridge_turn_finished` already notifies, so a terminal should call `notify` only for other events, or the user gets two messages.

### Agent vault (client-side encrypted)

One opaque blob per user, written and read only by the user's agents; the server cannot decrypt it. Table `agent_vaults` (DbUp `0.0.9`): `user_id` (PK, references `users`, cascade delete), `blob` (text, 1-65536 characters), `revision` (integer ≥ 1, EF concurrency token), `updated_at`. The agent encrypts it with AES-256-GCM under a key derived from a passphrase the server never receives (PBKDF2-HMAC-SHA256, 600,057 iterations for new vaults; envelopes claiming fewer than 600,000 are refused by the agent) — see [AGENT.md](AGENT.md#mail). Today it holds IMAP accounts for the agent's read-only mail tools. The AES-GCM associated data is `maiordomus-vault-v1|rev=<n>` with the revision the blob is stored under, so a blob cannot be replayed under another revision; agents refuse a revision lower than the highest they have opened.

| Method | Route | Body | Result |
|---|---|---|---|
| GET | `/api/agent/vault` | — | `200 { "revision": int, "blob": string }`, or `404` `msnVaultNotFound` when the user has none. |
| PUT | `/api/agent/vault` | `{ "expectedRevision": int, "blob": string }` | Body read up to 128 KB (`413` `msnVaultBlobTooLarge` beyond, before parsing); 60 writes per user per hour (`429`). `200 { "revision": int }` (expected + 1). `expectedRevision` is the revision read (0 creates). Another revision is stored → `409` `msnVaultRevisionConflict` (also when two writers race on the same revision: the update matches no row, or the first insert loses the primary key, SQLSTATE 23505, recognized by the EF adapter; any other database error stays a server error); the agent re-reads and retries once. Blank blob → `msnVaultBlobRequired`; over 65,536 characters → `msnVaultBlobTooLarge` (both 200 with the error envelope); negative revision → `msnBadRequest`. |

Both are personal access token only (the session cookie gets 401) and scoped to the token owner; no route takes a user id. A `ConflictException` is answered `409` with the standard error envelope.

## Conversations and the agent relay

Each linked user has one active conversation per channel. Messages are stored (`conversations`, `messages`) with direction `inbound`/`outbound`, the channel message id (unique per channel, for idempotency), and the Claude session id reported by the agent.

### Agent WebSocket: `GET /api/agent/ws`

The agent connects with `Authorization: Bearer <personal access token>` and `X-Maiordomus-Machine: <machine name>` (1-64 of `A-Z a-z 0-9 . _ -`; missing or invalid counts as `default`, which is what agents older than multi-machine support are). One live connection per machine per user: a new connection with the same machine name replaces the old one (closed with policy violation, `Replaced by a newer agent connection`), connections of different machines coexist. A `hello` whose `machine` differs from the header renames the connection (replacing that machine's previous one). JSON text frames, each with a `type`:

Server → agent:

```json
{ "type": "prompt", "id": "<message uuid>", "conversationId": "<uuid>", "text": "...", "sessionId": "<claude session id or null>" }
{ "type": "reset", "conversationId": "<uuid>" }
{ "type": "ping" }
{ "type": "work_enabled" }
{ "type": "work_disabled" }
{ "type": "sleep" }
```

- `work_enabled` / `work_disabled` is sent right after every connect (before any prompt) and whenever the user changes the Work switch: the agent starts or fully stops its terminal bridges. `sleep` is sent when the user puts the assistant to sleep (and to a connect that raced it; an upgrade while asleep is refused with `409` instead); the server closes the socket right after it (normal closure, `Assistant asleep`). See "Work off and sleep". Agents too old to know these frames ignore them.

Agent → server:

```json
{ "type": "hello", "agentVersion": "0.1.0", "claudeVersion": "2.x", "machine": "<machine name>" }
{ "type": "reply", "id": "<prompt id>", "text": "...", "sessionId": "<claude session id>" }
{ "type": "error", "id": "<prompt id>", "message": "msnAgentClaudeFailed" }
{ "type": "pong" }
```

Terminal bridge frames (Work mode; see [TERMINAL-BRIDGE.md](TERMINAL-BRIDGE.md) for the terminal side). Server → agent; `id` is a server-generated GUID string:

```json
{ "type": "bridge_send_text", "id": "<id>", "tabId": "<tab>", "text": "..." }
{ "type": "bridge_clear", "id": "<id>", "tabId": "<tab>" }
{ "type": "bridge_answer", "id": "<id>", "tabId": "<tab>", "choice": "1" }
{ "type": "bridge_focus", "id": "<id>", "tabId": "<tab>" }
{ "type": "bridge_last_reply", "id": "<id>", "tabId": "<tab>" }
{ "type": "bridge_open_tab", "id": "<id>", "cwd": "<absolute folder>", "title": "rocket", "claude": true, "prompt": "/init\n..." }
{ "type": "workspace_resolve", "id": "<id>", "url": "https://github.com/<owner>/<repo>" }
{ "type": "workspace_clone", "id": "<id>", "url": "https://github.com/<owner>/<repo>" }
```

- `bridge_open_tab` opens a tab with Claude in an existing folder and types `prompt` (optional, same rules as `text`) once Claude is ready; `title` is optional, at most 64 characters. The agent sends it as the terminal's `open_tab` to the terminal window with the focused tab, else the most recently started one; it answers `invalid` for a folder that is not a local absolute path (relative, UNC share `\\host\share` or `//host/share`, device path `\\?\` / `\\.\`, control or format characters), checked before any file system access so a share is never contacted, and `not_found` for one that does not exist. Result: `{ "tabId" }`.
- `bridge_last_reply` asks the terminal (`last_reply`) for the tab's last assistant text; result `{ "text" }` (cleaned of control characters but `\n`, at most 16 000 characters keeping the end; omitted when empty).
- `workspace_resolve` / `workspace_clone` need no terminal. The agent checks the URL (plain `https://host/owner/repo[.git]`, see "Local agent") and computes the destination from its own `projectsRoot` and `cloneLayout`, refusing (`invalid`) a URL it does not accept or a destination outside `projectsRoot`. `workspace_resolve` changes nothing and answers `{ "path", "exists" }` (`exists`: the folder is there and not empty). `workspace_clone` runs git and answers `{ "path" }`, or `repo_exists` (with `path`) for a taken folder, `clone_failed` when git fails, `timeout` after 10 minutes.

Agent → server:

```json
{ "type": "bridge_tabs", "machine": "<name>", "bridges": 1, "tabs": [{ "tabId": "<tab>", "title": "api", "focused": true, "remote": true, "claude": { "state": "working", "reason": "..." }, "cwd": "<folder>" }] }
{ "type": "bridge_turn_finished", "machine": "<name>", "tabId": "<tab>", "title": "api", "durationMs": 65000, "text": "<last assistant text>" }
{ "type": "bridge_needs_you", "machine": "<name>", "tabId": "<tab>", "title": "api", "reason": "Permission: Bash(npm test)", "options": [{ "choice": "1", "label": "Yes" }] }
{ "type": "bridge_result", "id": "<command id>", "ok": false, "error": "busy" }
{ "type": "bridge_result", "id": "<command id>", "ok": true, "result": { "path": "<folder>", "exists": false, "tabId": "<tab>", "text": "<last reply>" } }
```

- `bridge_tabs` is the full merged tab list of every terminal on the machine, sent when it changes and after every (re)connect; the agent sends nothing until a terminal is reachable, and `bridges: 0` once none is any more. A machine counts as having a terminal from its first `bridge_tabs` with `bridges` > 0 on the current connection. Each tab's working directory (`cwd`, cut to 1024 characters) is forwarded so the user's own Claude can find and open folders through `terminal_tabs`; it is never shown on the dashboard. The Claude session id is not forwarded.
- Both ends validate everything with the protocol limits: `tabId` `[A-Za-z0-9-]{1,64}`, `text` 1-16 000 characters with no control character except `\n` and no line whose first character after leading whitespace (zero-width characters included) is `!`, because Claude Code runs such a line as a shell command (the server turns chat `\r\n` into `\n` and tabs into spaces first, and answers a shell-mode line in chat with a specific message instead of typing it), `choice` `"1"`-`"9"` or `"escape"`, titles cut to 100 characters, reasons to 300, option labels to 64, at most 9 options and 50 tabs; malformed entries are dropped. The server refuses an invalid command before it is sent; the agent answers one it still finds invalid with `invalid`.
- The `machine` field of agent frames is informational: the server attributes every frame to the socket's machine and user.
- `bridge_result` error codes are the terminal's (`unknown_tab`, `remote_disabled`, `no_claude`, `busy`, `invalid`, `not_found`, `internal`) plus the agent's `bridge_unavailable` (the terminal's connection broke), `timeout` (no answer in 10 s), `repo_exists` and `clone_failed`; anything else is treated as `internal`. The optional `result` object carries `path` (cut to 1024 characters), `exists`, `tabId` (dropped when not a valid tab id) and `text` (cut to 16 000 characters). Only the connection a command went out on may answer it; the server forgets a command when that connection drops, and unanswered commands after 2 minutes. Commands sent by the terminal tools are waited for instead (15 s for `workspace_resolve`, 11 minutes for `workspace_clone`, 30 s for tab commands): their result goes to the tool or the chat, a dropped connection answers `bridge_unavailable` and the wait ends with `timeout`. An agent too old to know a frame ignores it, so the wait times out (`msnTerminalAgentUnavailable` for `repo_clone`).

- `prompt.sessionId` null means "start a new Claude session". The agent always reports the session it used; the server stores it on the conversation.
- If no agent is connected, the server stores the inbound message as `pending` and replies on the channel that the agent is offline; pending prompts are delivered in order when the agent connects.
- Prompts go to the selected machine when it is online, else to any online machine of the user. `reset` goes to every connected machine. When the machine carrying the in-flight prompt disconnects or is replaced, the prompt is sent again to another online machine; another machine connecting does not resend it. A replaced or removed socket stops being current (its later frames are ignored) before it is closed, so the prompt can already be on the replacing connection while the old socket is still closing; it is never sent while the connection holding it is still current.
- The server sends at most one in-flight prompt per user; the next waits for the reply or a 10-minute timeout (the prompt is then `failed` and the user told on the chat). An `error` frame also fails the prompt and tells the user. Agent error codes are `msnAgentClaudeFailed`, `msnAgentClaudeTimeout` and `msnAgentClaudeOutputTooLarge` (Claude printed more than 256 KiB; the run is killed). The server accepts only `msn` followed by ASCII letters (at most 64 characters) and treats anything else as `msnAgentClaudeFailed`; a rejected value is logged truncated to 200 characters.
- Message statuses: inbound `pending` → `delivered` (in flight, `delivered_at` set) → `answered` | `failed`; outbound replies are stored `delivered`. A prompt still in flight when the agent reconnects is sent again (the agent drops prompts whose connection died). Whether the carrier is gone is decided under the per-user queue lock that also claims prompts and records replies and errors, so a prompt is never sent twice by a connect racing a claim; a claim whose machines all left meanwhile goes back to `pending`. Status changes are conditional on the status read (`status` is a concurrency token), so a prompt is answered, and reaches the chat, once. The agent also ignores a `prompt` whose id it is running, has queued or answered recently (last 256), except one whose reply it could not send.
- Idempotency key: `(conversation_id, channel_message_id)`; Telegram ids are `<chatId>:<messageId>`, because Telegram message ids are only unique per chat.
- A reply never restores a Claude session cleared by `/new` after its prompt was sent.
- The socket accepts the personal access token only (never the session cookie). The server remembers which token opened each socket; revoking that token closes the socket (normal closure, `Token revoked`), later frames on it are ignored, and its in-flight prompt is handled as on any disconnect (sent again on the next connection or failed by the timeout).
- The server pings every 30 s; presence per machine (online, last seen, agent version from `hello`, terminal tabs) is kept in memory and shown by `/status` and the dashboard. Machines seen since the server started stay listed as offline.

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
| `terminal_tabs` | The user's machines (`online`, `selected`, `terminal`) and their tabs (`tabId`, `title`, `state`, `focused`, `remote`, `cwd`, `reason`); optional `machine`. Read-only. |
| `repo_clone` | `url`, `machine`?, `open`?, `prompt`?, `title`?. Asks the agent where it would clone (`workspace_resolve`): a taken folder answers `{ "status": "already_exists", "code": "msnRepoAlreadyExists", "path" }` and nothing is pending; otherwise a confirmation to clone into that folder (and with `open`, to open a Claude tab there with `prompt` afterwards). |
| `terminal_open_tab` | `path`, `prompt`?, `machine`?, `title`?. Confirmation to open a tab with Claude in `path`, typing `prompt` first. |
| `terminal_send` | `tabId`, `text`, `machine`?. Confirmation to type `text` into an existing tab, as in Work mode. |

The three acting tools return `{ "status": "awaiting_confirmation", "id", "machine", "path"?, "expiresAt" }` and run only after the user's `✅` in chat (see "Terminal action confirmations"). `machine` defaults to the user's selected machine when it is online (with a terminal, when one is needed), else the only online machine with a terminal (for a plain clone, else the only online machine), else `msnTerminalNoMachine`. Other codes: `msnTerminalMachineNotFound`, `msnTerminalMachineOffline`, `msnTerminalNoTerminal`, `msnTerminalTabNotFound`, `msnTerminalTextInvalid` (including invisible Unicode format characters, category Cf, such as U+202E or U+2061; U+200D is allowed for emoji), `msnTerminalShellModeNotAllowed` (a prompt or text line whose first character that is neither blank nor a format character is `!`), `msnTerminalPathInvalid` (not a local absolute path `/...` or `X:\...`: relative, UNC and device paths are refused), `msnTerminalTitleInvalid` (over 64 characters, or control or format characters), `msnTerminalRequestTooLong` (the prompt or text is over 3 000 characters or cannot be shown whole in the confirmation), `msnRepoUrlInvalid`, `msnTerminalAgentUnavailable` (the agent did not answer `workspace_resolve`), `msnTerminalConfirmationUnavailable`, `msnTerminalTooManyPending`. Every terminal tool, `terminal_tabs` included, fails with `msnWorkDisabled` while the user has Work off or the assistant asleep. Prompts and texts are normalized like Work-mode chat text (line breaks to `\n`, tabs to spaces, other control characters dropped).

## Memory model ("mini engram")

`observations(id, user_id, type, title, content, topic_key, normalized_hash, revision_count, duplicate_count, pinned, review_after, last_seen_at, created_at, updated_at, deleted_at)` and `observation_versions(observation_id, version, title, content, created_at)`.

- Types: `decision, preference, fact, person, finance, task, learning, other`.
- Save: strip `<private>…</private>` (→ `[REDACTED]`); if `topic_key` matches a live row of the user, snapshot it into `observation_versions` and update it (`revision_count + 1`); else if a live row with the same `normalized_hash` (sha256 of lowercased, whitespace-collapsed content), type and title was created in the last 15 minutes, bump `duplicate_count` and `last_seen_at`; else insert. Content capped at 50 000 characters.
- Extensions: `unaccent` and `pg_trgm` must exist in the database; migration `0.0.4.sql` creates them when the app role may, otherwise create them once as a superuser.
- Search: weighted `tsvector` (title A, topic_key B, content C, `simple` config + `unaccent`) with GIN index, `pg_trgm` fallback for terms under 3 characters; rank `ts_rank_cd × (1 + 0.1·pinned + 0.06·recency + 0.04·stability)`; max 20 results; previews only.
- `review_after` by type: preference/finance 3 months, fact/person 12 months, others 6 months.

## Local agent

`BACK/Maiordomus.Agent` — .NET worker, self-contained (references no server project).

- Config file `maiordomus-agent.json` in the user's config directory (path printed by `maiordomus-agent config path`): `serverUrl` (`https://`; plain `http://` only for `localhost`, `127.0.0.1` or `[::1]`, because the token travels in every request), `token`, `claudePath` (default `claude`), `workingDirectory`, `model`?, `agentName`? (the machine name sent in the upgrade header and `hello`; default the computer name reduced to `A-Z a-z 0-9 . _ -`), `projectsRoot`? (absolute folder repositories are cloned into; default `dev` in the user profile folder), `cloneLayout`? (default `{root}/github/{owner}/{repo}` for github.com and `{root}/{host}/{path}` otherwise; a configured layout starts with `{root}`, contains `{repo}` and uses only `{root}`, `{host}`, `{owner}`, `{repo}`, `{path}`).
- Clones (`workspace_clone`): the URL must be `https://host/owner/repo[.git]` written plainly (no credentials, port, query, fragment, percent-encoding, backslash or whitespace; an ASCII DNS host of `A-Z a-z 0-9 . -`, so no internationalized look-alike; at least two segments of `A-Z a-z 0-9 . _ -`, never only dots, never ending with `.` (Windows would drop it and collide with another folder), never starting with `-`; the repository name keeps these rules once `.git` is stripped), checked on the raw text by both the server and the agent; `owner`/`repo` come from it with `.git` stripped; the destination must be inside `projectsRoot` (itself a local absolute path, never a UNC or device path) after full path normalization; a folder that exists and is not empty is refused (`repo_exists`). git runs as `git clone <url> <destination>` with `ProcessStartInfo.ArgumentList` (no shell), `GIT_TERMINAL_PROMPT=0`, `GCM_INTERACTIVE=never` (Git Credential Manager opens no sign-in window) and a 10-minute timeout.
- Commands: `maiordomus-agent run` (connect and serve), `maiordomus-agent config set <key> <value>`, `maiordomus-agent mcp-hooks` (stdio MCP server exposing local hooks), `maiordomus-agent doctor` (also reports the vault status), `maiordomus-agent notify "<text>"` (`POST /api/notify` with the configured token), `maiordomus-agent mail add | list | remove <name> | test <name>` and `maiordomus-agent vault unlock | lock | status | reset` (the encrypted vault; see below).
- While running it also serves the terminal bridge: it watches the bridges directory, connects to every terminal whose process is alive and relays `bridge_*` frames ([TERMINAL-BRIDGE.md](TERMINAL-BRIDGE.md)). Terminal commands run outside the prompt queue, so typing into a tab never waits for an assistant turn. `work_disabled` stops the bridge entirely (scan loop, directory watch, rescan wait, every terminal connection and its pending requests); terminal commands then answer `bridge_unavailable` until `work_enabled` starts it again.
- The bridge does not run at startup: it starts on the first `work_enabled` (sent on every connect), so a machine with Work off never touches a terminal.
- On `sleep` (or a `409` asleep refusal of the upgrade) it stops the bridge (a failure there is logged, never blocking), cancels the running Claude turn (its process is killed), waits at most 15 s for that turn and any terminal command to finish so nothing answers on a closed socket, closes the WebSocket and goes dormant: the only thing it does is `GET /api/agent/state` every 30 s ± 10 % on one `HttpClient` that sends `Connection: close` and drops idle connections after 1 s, so no socket stays open between polls; the body is read up to 4 KB. Network errors and 401/403 are logged once and polling goes on. Once `awake` is true it reconnects; the bridge starts again only if the server then sends `work_enabled`.
- For each `prompt` it runs the Claude Code CLI headless (arguments as a list, never a shell string):
  `claude -p --output-format json (--resume <sessionId> | --session-id <new uuid>) --mcp-config <generated file> --strict-mcp-config --permission-mode dontAsk --allowedTools mcp__maiordomus__* mcp__hooks__* --tools Skill,ToolSearch --disallowedTools Bash PowerShell Read Write Edit ... --settings <run settings> [--model <model>] -- <text>`
  - `--tools Skill,ToolSearch` removes every other built-in tool (`ToolSearch` loads the deferred MCP tool schemas, `Skill` the plugin skills). Verified with Claude Code 2.1: `dontAsk` alone still let Bash, Read, Glob, Grep and the Agent tool run, and Skill is auto-allowed outside `--allowedTools`.
  - A run that starts tainted (the resumed session is tainted locally or per the server) gets `--allowedTools` = the read-only MCP tools only and `--tools ToolSearch`, so it is restricted without the hook (verified: a broken guard command plus this allowlist still denies a user hook).
  - A new session gets its id up front with `--session-id`, so the hooks server knows which session to record while the run is going.
  - `--settings` points at a per-run settings file with one PreToolUse hook for every tool (`matcher: "*"`): `maiordomus-agent guard`, whose command line names no path: Claude Code quotes a blocking hook's command in its error text, which could reach the chat, so the program (`MAIORDOMUS_GUARD_0`, plus `MAIORDOMUS_GUARD_1` for a framework-dependent dll) and the run directory (`MAIORDOMUS_RUN_STATE`) are environment variables of the Claude process, which hooks inherit, and the command only expands them (on Windows with `"shell": "powershell"`, verified to receive the hook input on stdin; `sh` elsewhere). Nothing in a path is parsed by a shell. The wrapper maps every outcome but a clean 0 to exit 2: a missing variable, a guard that cannot start or crashes, any other exit code. Hook input over 1 MB is not parsed and blocks the call, and `disableAllHooks: false` (flag settings take precedence over user settings). The guard writes a `guard-ran` heartbeat in the run directory before answering. The guard exits 2 with the reason on stderr to block, which Claude Code honors for MCP tools in `-p` mode (verified); a hook that fails to start or times out does not block (verified), so the agent runs the exact hook command line, through the hook's shell and with the run's environment, on a tainted probe before every run and refuses to start Claude unless it answers 2 with the guard's own reason on stderr (so the wrapper's fallback "exit 2" cannot pass for a working guard). On Windows it runs the probe in Windows PowerShell and also in PowerShell 7 (`pwsh`) when installed, since either may serve `"shell": "powershell"`, and every one must pass. The hook timeout is 60 s. The guard's decision is a verdict (`Allow`/`Deny`) from a separate policy function, so a future "ask the user" verdict would only add a case there.
  - The generated MCP config declares two local stdio servers, both this executable: `maiordomus` = `mcp-remote` (the guarded proxy of `<serverUrl>/api/mcp`; it reads the token from the agent config, so the token is not in the file) and `hooks` = `mcp-hooks`; `--strict-mcp-config` ignores any other MCP server the user has configured. The proxy (`RemoteToolProxy`, SDK `HttpClientTransport`, 15-minute request budget for confirmations and clones, 60 s for listing tools, no redirects followed; a transport failure drops the cached connection so the next request reconnects, listing is retried once, a call is not since it may have run) lists the server's tools unchanged and, before each call, reads the run's taint marker: clean forwards everything; tainted or unreadable forwards only `ReadOnlyMcpTools` (shared source `BACK/Shared/ReadOnlyMcpTools.cs`, tied by a server test to the tools annotated `ReadOnly`) and answers a tool error otherwise. It is the place a future "ask the user" verdict would wait before forwarding.
  - `--allowedTools` only pre-approves tools; `--permission-mode dontAsk` is what denies everything else (Bash, edits). Read-only built-in tools stay available inside `workingDirectory`, so point it at a dedicated empty folder.
  - The prompt goes last, after `--`, because `--mcp-config` and `--allowedTools` take a variable number of values and chat text starting with `-` must never be parsed as a flag.
  - It parses `result`, `is_error` and `session_id` from the JSON output; raw Claude output never reaches the server on errors.
- **Hooks are local by design**: defined in `hooks.json` next to the agent config (`name`, `description`, `command`, `args` schema, `timeoutSeconds`), executed only by the agent, never configured from the server — a compromised server cannot make an agent run arbitrary commands.
- **Mail taint and guard**: each run gets a private run directory (`maiordomus-run-<id>` in temp, passed to the hooks server as `MAIORDOMUS_RUN_STATE`, with the run's session id as `MAIORDOMUS_RUN_SESSION`). Without them the mail tools refuse. Before `mail_search`, `mail_read` or `mail_folders` runs, the hooks server checks the guard's heartbeat (absent: no content), writes a `tainted` marker there (write-through) and records the session in `tainted-sessions.json` (cross-process lock file, never evicted; unreadable or JSON `null` = everything tainted and recording fails); if either fails the tool returns no content. From then on it refuses user hooks. After every run, whatever its outcome (a `finally`), the agent records the session again when the run state is not clean. The guard (`ToolGuard`) allows everything in a clean run; in a tainted run it allows only a fixed read-only allowlist (the mail tools, `mem_search`, `mem_get`, `mem_context`, `note_search`, `reminder_list`, `finance_account_list`, `finance_transaction_query`, `finance_budget_status`, `terminal_tabs`, `ToolSearch`; not `Skill`, whose shell preprocessing and subagents the hook cannot see) and blocks the rest, future tools included; unparseable input or an unreadable state blocks too. The agent reports a tainted run with `"tainted": true` on its `reply` or `error` frame (the runner reports taint to the prompt processor through an observer, so timeouts and exceptions carry it too; a run cancelled by `sleep` sends no frame and the local record reports it on the next answer); the server keeps `conversations.claude_session_tainted` (DbUp `0.0.10`; a clean reply on the same session never clears it, a reply on another session starts from that reply's flag) and sends `"sessionTainted": true` with the next `prompt` that resumes the session. The agent treats a session as tainted when either its own record or the server says so. `/new` clears the session and the flag on the server, and the agent ignores the flag for a reset conversation. Both fields are only present when true, so older agents and servers see the frames as before. The reply of a tainted run is defanged (`ReplyDefanger`: any `scheme://` of RFC 3986 syntax and the slash-less `mailto: tel: sms: tg: ton: intent: magnet: data: javascript: vbscript: callto: skype:` lose their colon, http(s) becomes hxxp(s), dots of host names, bare domains, IPv4 and Unicode dots become `[.]`) behind a warning line. The Telegram adapter sends and edits every message with link previews disabled.
- **Mail (read-only)**: the `hooks` stdio server also serves built-in tools `mail_accounts`, `mail_folders`, `mail_search` and `mail_read` (so `mcp__hooks__mail_*`, covered by the existing allowlist). The `mail_` prefix is reserved: `hooks.json` with a hook named `mail_*` (any case) is invalid. Accounts come from the agent vault (`/api/agent/vault`), decrypted with the key cached on the machine by `vault unlock` (`vault-key.json` next to the config: DPAPI CurrentUser on Windows, 0600 elsewhere); a locked machine gets a tool error telling the user to unlock. IMAP through MailKit (folders listed with `LIST "" "*"`, nested ones included), folders opened with EXAMINE (`FolderAccess.ReadOnly`), fetches with `BODY.PEEK` only (both checked against a scripted IMAP server in tests), TLS always (implicit or required STARTTLS), 30 s per operation and 90 s per call; search returns at most 50 messages, read returns at most 16 KB of text and attachment names and sizes only. Every result carrying mail text is wrapped in an untrusted-content banner and begin/end markers with a random id. `MailInspection` reports hidden and disguised content (`HiddenContentReport` kinds: Unicode tag block decoded, zero-width, bidi, other format/control, variation-selector runs, blank look-alikes, hidden HTML by style/attribute/tag/class rule/color, comments, mixed-script words, look-alike domains, display-name spoofing, Reply-To mismatch, link text vs. href mismatch, risky attachments, double extensions, bidi in attachment names); `mail_read` reads the HTML part when there is one (what a mail client shows) and also fetches the text/plain alternative, flagging `alternative-mismatch` when the plain part has at least 8 distinct words, and 20% of its words, that the HTML's visible text lacks (URLs and addresses ignored); attachments are listed up to 50 and more than 20 flag `many-attachments`. `HtmlBody` splits HTML into visible and hidden text with MimeKit's tokenizer (linear; a hidden element popped by a misnested end tag stays hidden until its own end tag, as the browser's adoption agency keeps it; self-closing non-void HTML elements open as in a browser; implied end tags for lists, tables and paragraphs; 256 open elements, past which the rest of the document counts as hidden and flags `unparsed-html`; a document the tokenizer cannot read releases no body), with `HtmlStyle` evaluating inline styles and `<style>` rules from the whole document (a first pass collects them) in three readings, inline only, unconditional rules and all rules, any of which hiding the text hides it. Work is capped for a hostile 2 MB body: 2,000 rules, 5,000 selectors, 128 per rule, 64 declarations per block, 8 compounds per selector, 32 class tokens per element, 4 million selector checks per document (past it the rest counts as hidden), and the call's cancellation is checked throughout. Search snippets of messages with an HTML part are withheld (previews come from the HTML without hidden-text analysis, or from a text/plain part that may not match it). The body Claude reads is the visible text with invisible characters stripped; `mail_read` prefixes a `SUSPICIOUS EMAIL` flag line and adds a separate untrusted block with counts and a 300-character sanitized, defanged preview; `mail_search` adds `suspicious: <flags>` per message. Terminal confirmations sent to Telegram are defanged with the same shared `LinkDefanger` (`BACK/Shared/TextSafety.cs`). A hook named `mail_*` is skipped with a warning. Work-mode terminals never get these tools: only the headless runs use the generated MCP config.
- Reconnects with exponential backoff (1 s → 60 s) and answers `ping`. The delay starts short again only after a connection stayed up 30 s, so a server that accepts and drops at once is retried at most every 60 s.

## Skills

Claude-facing instructions ship as a Claude Code plugin in `plugin/` (marketplace manifest at `.claude-plugin/marketplace.json`). Users install it once; updates arrive as new plugin versions.
