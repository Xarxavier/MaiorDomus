# Maiordomus

Open-source personal assistant that lets you drive **your own** Claude Code from Telegram: finances and accounts, notes and reminders, a persistent memory, and your own local hooks.

> Status: early development. Nothing is usable yet.

## How it works

- **Server** — a multi-tenant web app (.NET + Astro + PostgreSQL) that stores each user's data, serves the landing page and user panel, exposes `/api` and an MCP endpoint, and runs the Telegram bot. It never runs Claude and never sees Claude credentials.
- **Agent** — a small worker you run on your own machine (or on several: each PC gets a name and you pick it from chat). It connects out to the server, receives your messages and runs them through your locally installed, logged-in Claude Code. The server keeps the conversation itself (messages, a running summary and your memory), so when a message lands on another PC, or a PC lost its Claude session, the assistant picks up where you left off; `/new` starts over on every PC. Answers written after reading email are never carried over to another session.

Two chat modes, switched with `/work` and `/home` or the buttons of the live dashboard (`/panel`):

- **Assistant** (default) — finances, notes, reminders and memory through a restricted Claude.
- **Work** — with a terminal that implements the [terminal bridge](docs/TERMINAL-BRIDGE.md), drive its Claude tabs from Telegram: pick a PC and a tab, type into it, `/clear` it, answer its permission prompts with buttons, and get its answer when a turn finishes. Text for a tab is never lost: when the PC is offline, the terminal is closed or a prompt is open it waits in a delivery outbox, the bot says why, and it is typed in as soon as the tab can take it (`/queue` lists what waits). Users without such a terminal only see Assistant mode.

**What you type at the computer shows in Telegram too.** With a terminal that supports it (and agent 0.7.1), a message you type in a remote-enabled tab is posted in that project's chat, quoted and labelled `🗣 You · from <PC> · <tab>`, before Claude's reply, so the conversation reads whole on your phone. Anything shaped like a secret (API keys and tokens of well-known formats, `Bearer`/`Basic` credentials, URL passwords, private key blocks, the value of `password=`/`token:`/`api_key=`-style pairs, also in JSON and connection strings) is replaced by `•••` on your PC before it is sent and again on the server, and the message says "(some values hidden)". This is a best-effort net, not a guarantee: `/echo off` stops it (only replies are posted) and `/echo on` brings it back; it is on by default. At most 6 such messages per tab per minute are posted.

`/workoff` turns Work off on all your PCs (their agents stop every terminal connection and only the assistant answers) until `/workon`; `/sleep` puts the assistant to sleep too (your PCs disconnect and only check every 30 seconds whether to wake up; messages are not kept) until `/wake`.

With topic mode on for the bot (@BotFather), every conversation gets its own topic: `🏠 Asistente` and one `📁` topic per project. `/topics_reset` (after a `✅ Borrar todo` confirmation that expires in 2 minutes) deletes every topic the bot made in your chat, with their messages, and starts again from a fresh `🏠 Asistente`; project topics come back when you open a project. Notes, memory, finances and conversations are not touched. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#topic-mode-one-topic-per-project).

From Assistant mode you can also ask Maiordomus to clone a repository on one of your PCs (under the agent's `projectsRoot`, `%USERPROFILE%\dev` by default) and open a terminal tab with Claude there, starting with `/init` and a brief of what you discussed. Every such action waits for your `✅ Hacer` on a confirmation the bot sends you.

Voice notes work too, when the server runs the optional transcription service ([infra/README.md](infra/README.md#voice-notes-transcription)): the server transcribes them (up to 5 minutes) on the same host, never storing the audio, and the assistant gets the text, marked as a transcription of the user's words. A hardened setup (pinned model, hashed dependencies, loopback only, shared token) is provisioned with one script.

Local tools can ping your chat with `maiordomus-agent notify "<text>"`.

The assistant can also read your email (IMAP, read-only) once you add accounts with `maiordomus-agent mail add`. They are stored in a vault encrypted on your PC with a passphrase the server never sees; on each other PC run `maiordomus-agent vault unlock` once. Once mail has been read in a conversation, the assistant can only use read-only tools until you send `/new`, and links in its answers are disabled. See [docs/AGENT.md](docs/AGENT.md#mail).

## Quick start

1. Sign in to your Maiordomus server's panel and create a personal access token.
2. On Windows, with Claude Code installed and logged in, run in PowerShell (the panel shows it with your server filled in):

   ```powershell
   irm https://maiordomus.example.com/install.ps1 | iex
   ```

   It installs the agent, asks for the token, starts the agent at logon and adds the Maiordomus plugin to Claude Code. Run it again to update, or run `maiordomus-agent update` when the agent tells you a newer version is available. Other systems and details: [docs/AGENT.md](docs/AGENT.md).
3. Link Telegram from the panel and start chatting.

## Development

Requirements: .NET SDK 10, Node 24 (frontend), PostgreSQL (optional for local runs). Frontend: `cd FRONT && npm install && npm run dev` (proxies `/api` to the host). Agent: see [docs/AGENT.md](docs/AGENT.md). Server: see [infra/README.md](infra/README.md).

```sh
cd BACK
dotnet test
DB_PROVIDER=InMemory dotnet run --project Maiordomus.Host
# http://localhost:5180/health/live  -> ok
```

To run against PostgreSQL, create an empty database and set `DB_HOST`, `DB_PORT`, `DB_NAME`, `DB_USER` and `DB_PASSWORD`. The schema is created and migrated automatically at startup. Health endpoints: `/health/live` (process up) and `/health` (database reachable, `503` otherwise).

## Contributing

This repository is public. Before your first commit, enable the privacy hooks:

```sh
git config core.hooksPath .githooks
```

They block commits whose diff or message contains absolute user paths, emails, phone numbers, IP addresses or private keys, and commits whose author email is not a no-reply address (set `git config user.email <id>+<login>@users.noreply.github.com`). Add any extra private terms (your project names, domains, usernames) to a `.privacy-denylist` file at the repository root, one per line — it is gitignored. Install [gitleaks](https://github.com/gitleaks/gitleaks) locally to add secret scanning to the hook; CI always runs both checks.

Audit the whole tree at any time:

```sh
bash scripts/privacy-check.sh --all
```

## License

MIT — see [LICENSE](LICENSE).
