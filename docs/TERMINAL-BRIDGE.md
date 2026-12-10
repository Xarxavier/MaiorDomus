# Terminal bridge protocol

Lets a terminal application that hosts Claude Code sessions in tabs be driven from chat through the Maiordomus agent running on the same machine. Maiordomus defines the protocol; any terminal can implement it. Users without such a terminal simply never see Work mode.

```
terminal (tabs, one Claude Code session per tab)
    ⇅  terminal bridge: newline-delimited JSON over TCP on 127.0.0.1, token-authenticated
maiordomus-agent (same machine, same OS user)
    ⇅  agent WebSocket (docs/ARCHITECTURE.md)
Maiordomus server ── Telegram: live dashboard + commands
```

## Discovery

Each running terminal window that implements the bridge:

1. listens on `127.0.0.1` on an ephemeral port (never on other interfaces);
2. generates a random token (at least 128 bits, e.g. a UUID v4) per process start;
3. writes `<bridges dir>/<pid>.json` and deletes it on exit:

```json
{ "protocol": 1, "app": "<terminal name>", "pid": 12345, "port": 51234, "token": "<random>", "started": "2026-01-01T10:00:00Z" }
```

`<bridges dir>` is `%LOCALAPPDATA%\maiordomus\bridges` on Windows and `${XDG_STATE_HOME:-~/.local/state}/maiordomus/bridges` elsewhere. The file must be readable only by the current user. The agent ignores files whose `pid` is not a running process and deletes them.

## Framing and authentication

- One JSON object per line (UTF-8, `\n`). Maximum line length 1 MiB; longer lines close the connection.
- The first line from the client must be `{"type":"hello","token":"<token>","client":"maiordomus-agent","protocol":1,"features":["turn_prompt"]}`; the client's `features` (optional) lists the optional behaviors it asks for: `turn_prompt` (see "Turn prompts"). A terminal that does not know the field ignores it. A wrong token closes the connection without a reply. The server answers `{"type":"hello","app":"<name>","version":"<x.y.z>","protocol":1,"machine":"<host name>","features":["delivery_id","send_dropped","install_update"]}`. `features` is optional and lists the optional behaviors the terminal implements: `delivery_id` (see "Delivery ids"), `send_dropped` (it sends the `send_dropped` event), `install_update` (see "Self-update") and `turn_prompt` (see "Turn prompts"). `version` is the terminal's own version (e.g. `1.12.0`). Both sides ignore fields, features and event types they do not know.
- Terminals must process bridge requests and send events whether or not the window is focused, visible, minimized or repainting: the user is usually away from the computer when Maiordomus drives it.
- After hello, requests carry an `id` (integer) and get exactly one response with the same `id`: `{"id":7,"ok":true,"result":{...}}` or `{"id":7,"ok":false,"error":"<code>"}`. Events have no `id` and may arrive at any time.

## Tab model

```json
{
  "tabId": "12345-3",
  "title": "api",
  "cwd": "<absolute path on that machine>",
  "focused": true,
  "claude": { "state": "working", "sessionId": "<uuid or null>", "since": "2026-01-01T10:02:00Z", "reason": "Permission: Bash(npm test)" },
  "remote": true
}
```

- `tabId` is stable for the tab's lifetime and matches `[A-Za-z0-9-]{1,64}`.
- `claude.state`: `none` (no Claude in the tab), `idle`, `working`, `waiting`.
- `waiting` means exactly one thing: **a permission or selection prompt is open** in the tab, so typed text would answer it instead of reaching Claude (`reason` says which prompt). Nothing else may set it. In particular Claude Code's idle reminders (the `Notification` hook with `notification_type` `idle_prompt`, "Claude is waiting for your input") mean the tab is `idle`, never `waiting`: reporting them as `waiting` makes every send to an idle tab fail with `busy`.
- `remote`: whether this tab accepts remote input. Terminals should enable it by default for Claude tabs, show a visible indicator while enabled, and let the user turn it off per tab and per window. Requests that write to a tab with `remote:false` fail with `remote_disabled`.

## Requests (client → terminal)

| `type` | Fields | Result |
|---|---|---|
| `list` | — | `{ "tabs": [Tab] }` |
| `send_text` | `tabId`, `text` (≤ 16 000 chars, no control characters except `\n`, no line whose first non-blank character is `!`), `deliveryId` (optional, `[A-Za-z0-9-]{1,64}`, see "Delivery ids") | `{}` — typed into the tab as a paste followed by Enter, exactly as if the user typed it |
| `clear` | `tabId` | `{}` — sends `/clear` + Enter to the tab's Claude |
| `answer` | `tabId`, `choice`: `"1"`–`"9"` or `"escape"` | `{}` — answers the visible permission/selection prompt |
| `focus` | `tabId` | `{}` — brings the tab to front (optional; may be a no-op) |
| `last_reply` | `tabId` | `{ "text": "<last assistant text of the current Claude session, ≤ 16 000 chars>", "at": "<timestamp>" }` |
| `install_update` | — (only to terminals listing `install_update` in `features`) | `{ "status": "installing" \| "up_to_date" \| "in_progress", ... }` — see "Self-update" |
| `open_tab` | `cwd` (absolute path of an existing directory), `title` (optional, ≤ 64 chars), `claude` (bool: start Claude Code in the tab), `prompt` (optional, same rules as `send_text` text; only with `claude:true`) | `{ "tabId": "<new tab id>" }` — opens and focuses a new tab in `cwd`; with `claude:true` starts Claude Code there and, only once Claude is confirmed `idle` (never while a dialog such as the workspace-trust question is shown), types `prompt` followed by Enter (the prompt may be a slash command such as `/init` followed by context on the next lines) |

Error codes: `update_check_failed` and `install_unavailable` (`install_update` only, see "Self-update"), `unknown_tab`, `remote_disabled`, `no_claude`, `busy` (a permission or selection prompt is open, or the terminal refuses text while Claude is `working`; terminals should accept `send_text` while `working`, since Claude Code queues typed text for its next turn, and re-check that no prompt opened before pressing the delayed Enter), `invalid`, `not_found` (`open_tab` directory does not exist), `internal`.

### Delivery ids

Additive to protocol 1, for terminals whose hello lists `delivery_id` in `features` (the agent sends `deliveryId` only to them). Such a terminal remembers the delivery ids it handled (at least the last 200, for at least 24 hours) and:

- answers a repeated `send_text` whose id it already typed **and submitted** with `{}` (ok) without typing anything, so the server can retry safely after a `timeout`;
- treats a repeated id whose Enter it skipped (`send_dropped`, below) as the user asking to submit it after all: when the text is still unchanged in the input box it presses Enter, otherwise it types the text again followed by Enter;
- handles a `send_text` without `deliveryId` as before.

A terminal without the feature may simply ignore the field: the server then never retries a timed-out send on its own (the text may have been typed) and asks the user instead.

`open_tab` is refused with `remote_disabled` when remote control is off for the whole window. The new tab follows the terminal's default `remote` setting.

### Self-update

Additive to protocol 1, for terminals whose hello lists `install_update` in `features` (the agent never sends the request to others; the user is told the installed terminal is too old to be updated remotely and must update it once by hand). The request has no parameters:

```json
{ "id": 42, "type": "install_update" }
```

The terminal checks for a newer version (a live network check: the agent waits up to 30 seconds) and answers one of:

| Response | Meaning |
|---|---|
| `{"id":42,"ok":true,"result":{"status":"installing","from":"1.11.1","to":"1.12.0","restart":"auto"}}` | The install really started. `restart: "auto"`: the terminal swaps its executable and restarts by itself, resuming its tabs and sessions (it may still fall back to asking the user locally if something starts running meanwhile). `restart: "confirm"`: it installed but waits for the user to confirm the restart on that machine, because processes, unsent input or a Claude turn are running. |
| `{"id":42,"ok":true,"result":{"status":"up_to_date","version":"1.11.1"}}` | Nothing newer (also when the offered version is not strictly newer). |
| `{"id":42,"ok":true,"result":{"status":"in_progress","to":"1.12.0"}}` | An update is already running (also one started from the terminal's own UI, or one waiting for its restart). |
| `{"id":42,"ok":false,"error":"update_check_failed"}` | The update check failed; the terminal window shows why. |
| `{"id":42,"ok":false,"error":"install_unavailable"}` | The local install could not start; the terminal window shows why. |
| `{"id":42,"ok":false,"error":"internal"}` | The terminal did not decide in time; nothing started, it is safe to ask again later. |

Terminals may cache a result (failures included) for about a minute; clients do not retry on their own. Clients treat every field as untrusted: versions are shown only when they match `^[0-9]{1,6}(\.[0-9]{1,6}){1,3}(-[0-9A-Za-z][0-9A-Za-z.-]{0,19})?$` (at most 40 characters), an unknown `status` is an error, and any `restart` other than `"auto"` (missing included) is handled as `"confirm"`.

After `installing` (and after a request that got no answer in time, or whose connection dropped before the answer: the terminal may be updating), the client follows that terminal instance (its process, i.e. its discovery file), one per instance, so updates of several terminals never replace each other:

- the connection dropping is the expected restart, not an error; the restarted terminal is found through its new discovery file as usual;
- the first terminal of the same `app` that says hello on the announced `to` version is reported once as updated ("updated to 1.12.0"); when no valid `to` was announced, a version other than the one before counts; when neither version is known, an update is never announced;
- one that comes back on its old version after the drop is reported once as "restarted but still on 1.11.1; the update may have failed", which ends it;
- with `restart: "auto"`, a connection that has not dropped within 5 minutes is reported once, gently: "it may be waiting for your confirmation on the PC, or the install failed; the terminal window shows which" (the terminal may fall back to asking locally). `"confirm"` and unanswered requests get no such warning;
- a dropped terminal that has not come back within 5 minutes is reported once: "it may still be installing, or the install failed";
- a followed update is dropped silently after 30 minutes (`auto`) or 24 hours (`confirm`, unanswered).

These notices are best effort: they live in the agent's memory, so an agent restart (or turning Work off) forgets the updates it was following, and the server shows them only for an update the user confirmed on that machine and terminal, until its final notice or 25 hours.

## Events (terminal → client)

| `type` | Fields | When |
|---|---|---|
| `tabs` | `tabs`: [Tab] | Any change to the tab list or a tab's `title`, `focused`, `claude`, `remote` (coalesced, at most every 250 ms) |
| `turn_finished` | `tabId`, `title`, `durationMs`, `text` (last assistant text, ≤ 16 000 chars) | A Claude turn ends (`working` → `idle`), for every tab, focused or not |
| `turn_finished` (with `turn_prompt`) | adds, for a turn started by a user message: `prompt`, `promptTruncated`, `promptSource`, `deliveryId` | See "Turn prompts" |
| `needs_you` | `tabId`, `title`, `reason`, `options` (optional list of `{ "choice":"1", "label":"Yes" }`) | A permission or selection prompt opens (the tab turns `waiting`) |
| `send_dropped` | `tabId`, `title`, `deliveryId` (when the `send_text` carried one) | Optional. The terminal typed a `send_text` but did not press its delayed Enter because a prompt opened meanwhile (pressing it would have answered the prompt): the text sits unsubmitted in the input box |

Clients ignore events whose `type` they do not know.

### Turn prompts

Additive to protocol 1. The client opts in by listing `turn_prompt` in the `features` of its own hello (at most 16 entries of at most 64 characters). The client speaks first, so it cannot know the terminal's features yet: it always lists it, and a terminal without the feature ignores the field. A terminal whose hello lists `turn_prompt` sends the fields below only to clients that opted in; the Maiordomus agent also forwards them only from terminals whose hello lists `turn_prompt`. Otherwise `turn_finished` is exactly as above. With both, a `turn_finished` whose turn was started by a user message also carries:

| Field | Meaning |
|---|---|
| `prompt` | The user message that preceded the reply, plain text, at most 4 000 Unicode code points (not UTF-16 units); IDE and context blocks are stripped by the terminal |
| `promptTruncated` | `true` only when the terminal cut the message; omitted otherwise |
| `promptSource` | Present whenever `prompt` is. `"terminal"`: typed by the user in the terminal; `"bridge"`: the text came from a `send_text` request (written in chat) |
| `deliveryId` | Only with `"bridge"`, when the `send_text` carried one |

```json
{"type":"turn_finished","tabId":"77-1","title":"api","durationMs":4210,"text":"Done.","prompt":"fix the login bug","promptSource":"bridge","deliveryId":"d-7"}
```

All four are omitted for turns not started by a user message. Clients treat them as untrusted. The Maiordomus agent:

- treats a `prompt` without `promptSource`, or with any other value, as no prompt;
- drops a `prompt` over 4 000 code points (it never trusts a terminal to have cut it) or blank once cleaned; removes control characters except line breaks (tabs become spaces) and invisible format characters (U+200D kept for emoji);
- keeps `deliveryId` only with `"bridge"` and only when it matches `[A-Za-z0-9-]{1,64}`;
- relabels as `"bridge"` a `"terminal"` prompt equal to a text it typed into that tab from chat (a very long paste can come back as `"terminal"` without a delivery id). It remembers, in memory only and as hashes only, the last 10 texts per tab (`send_text`, and an `open_tab` prompt under the new tab's id; at most 50 tabs, the least recently used going first), and compares after normalizing whitespace and line endings. A text is kept for the whole turn it starts: nothing of a tab expires while the tab is `working` or `waiting`, and the 15-minute window starts over when it turns idle or a turn finishes there. A cut prompt (`promptTruncated`) matches a sent text longer than 4 000 code points only at the cuts a terminal makes: its first 4 000 code points, or 3 999 plus `…`, or 3 997 plus `...`. A matched text is consumed (whatever the reported source), so the same words typed later at the terminal are shown as typed there;
- replaces anything shaped like a secret with `•••` before forwarding (after the match above, which uses the text as typed; the server masks again, see docs/ARCHITECTURE.md "Terminal events");
- never logs the text.

The server shows the user's own message in the chat, quoted, before Claude's reply, only for `promptSource: "terminal"` in a tab with `remote` on, and never for a `deliveryId` that names a text sent from chat (that text is already in the chat).

## Agent behavior

- The agent rescans `<bridges dir>` on every change it sees and every 5 seconds, so a terminal that starts, restarts on a new port or exits is picked up without restarting the agent.
- After hello it sends `list`, then relies on `tabs` events. It forwards `tabId`, `title`, `cwd`, `focused`, `remote`, `claude.state` and `claude.reason` to the server (the `cwd` lets the owner's Claude pick a tab by project; it is never shown on the chat dashboard); `sessionId` stays on the machine. It also forwards `project`, the normalized git remote of the repository containing the tab's `cwd` (`host/path`, lowercase, e.g. `github.com/owner/repo`; credentials and port never forwarded; path escapes such as `%20` decoded and any character outside `[a-z0-9._~-]` turned into `-`; the Azure DevOps ssh and `visualstudio.com` forms rewritten to `dev.azure.com/<org>/<project>/_git/<repo>`), which it reads from that repository's git config itself (`.git` folders and `gitdir:` files of worktrees and submodules, remote `origin` else the first remote), so the same repository open on several machines is the same project; it is omitted when the tab has no `cwd`, is not in a repository, or the remote is local or unrecognized. Terminals need not do anything for it.
- A request without a response within 10 seconds (30 seconds for `install_update`) is reported to the server as `timeout`.
- The machine's Maiordomus agent must be 0.7.0 or later (it announces the `terminal_update` capability to the server); with an older agent the server refuses at once, before sending anything, and tells the user to run `maiordomus-agent update`.
- Before asking the user, the server learns from the agent which terminal an update would go to (`bridge_update_target`: the window with the focused tab, else the most recently started one; its app, version and process id), and the confirmation names it. A terminal without `install_update` is refused there, before any confirmation. `install_update` then goes only to that same instance: if it is gone (another window, a restart) nothing is sent and the user is asked again. Turning Work off forgets the updates being followed (no later notice).
- `last_reply` is asked when the user switches to a tab from chat, to show where its conversation stands; a terminal that does not implement it answers an error (or nothing) and the chat simply shows nothing more.
- When the user turns Work off (or puts the assistant to sleep) the agent closes every bridge connection and stops scanning the bridges directory until Work is turned back on; terminals need not do anything (they keep their discovery file and accept the agent again later).
- `turn_finished` already reaches the user's chat; a terminal should not also call `maiordomus-agent notify` for the same turn.
- It asks for `turn_prompt` in its hello and forwards the prompt fields of `turn_finished` (checked, see "Turn prompts") only from terminals whose hello lists `turn_prompt`, relabelling a prompt that matches a text it recently typed into that tab from chat.
- It forwards `deliveryIds: true` on each tab whose terminal advertised `delivery_id`, passes the server's `deliveryId` with `send_text` only to such terminals, and forwards `send_dropped` (with its `deliveryId` when valid). Other unknown events are ignored.
- Chat text for a tab is never lost on the way: the server keeps it in a delivery outbox until the tab takes it (docs/ARCHITECTURE.md, "Terminal delivery outbox"), so a closed or restarting terminal, an offline agent or an open prompt only delays it.

## Security

- Loopback only, per-process random token, discovery file readable only by the user: other OS users and remote hosts cannot connect.
- The terminal never executes anything except typing text into a tab whose `remote` flag is on; it is the user's own interactive Claude session with the permissions the user gave it.
- The agent forwards only text, `/clear`, prompt answers, focus, new-tab and self-update requests, and reads tab lists and last replies; it never asks the terminal to run shell commands. A self-update installs the terminal's own published version, never a file or URL the client names.
