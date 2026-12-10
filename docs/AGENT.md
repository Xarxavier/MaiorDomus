# Maiordomus Agent

The agent is a small .NET program that runs on **your** machine. It keeps an outbound WebSocket to the Maiordomus server, receives the messages you send from chat, runs your locally installed and logged-in Claude Code headless, and sends the answer back. The server never runs Claude and never sees your Claude credentials.

The wire contract is in [ARCHITECTURE.md](ARCHITECTURE.md) ("Agent WebSocket" and "Local agent").

## Install

Requirements:

- Claude Code installed and logged in (`claude --version` works, and `claude -p "hi"` answers).
- A personal access token created in the Maiordomus panel (shown once; starts with `mdt_`).

### Windows: one-line installer

Every Maiordomus server publishes the agent build that matches it, plus an installer. In PowerShell (Windows PowerShell 5.1 or PowerShell 7, no administrator rights):

```powershell
irm https://maiordomus.example.com/install.ps1 | iex
```

The panel shows this command with your server filled in and, right after you create a token, a variant that passes it (`-Token`). Options need the script-block form:

```powershell
& ([scriptblock]::Create((irm https://maiordomus.example.com/install.ps1))) -NoAutostart -NoPlugin
```

| Option | Effect |
|---|---|
| `-Token <mdt_...>` | Configure this token. Without it the script asks for it with hidden input, unless a token is already configured. A token typed on the command line stays in your PowerShell history; prefer the prompt. |
| `-WorkingDirectory <folder>` | Folder Claude runs in. Default `%USERPROFILE%\maiordomus-work`, applied when none is configured yet (an update keeps your setting). |
| `-NoAutostart` | Do not start the agent at logon nor now. |
| `-NoPlugin` | Do not add the Maiordomus plugin to Claude Code. |
| `-Uninstall` | Remove the agent (see below). |

What it does, in order:

1. Downloads `/downloads/agent.json` from the same server (https only; plain http only for `localhost`), then the zip it names, and checks its SHA-256. A mismatch aborts before anything is changed.
2. Stops a running agent, but only a `maiordomus-agent` process started from the install folder (with its process tree, so a Claude run in progress ends too).
3. Extracts `maiordomus-agent.exe` (self-contained: no .NET needed), `hooks.example.json` and `README.txt` to `%LOCALAPPDATA%\Programs\maiordomus-agent`, and adds that folder once to your **user** `PATH`.
4. Configures the agent through its own `config set` command: `serverUrl` (this server), `token`, `workingDirectory` (created if missing). The token is not written anywhere else.
5. Runs `maiordomus-agent doctor` and reports problems without failing the install.
6. Autostart (unless `-NoAutostart`): the value `MaiordomusAgent` under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` runs `conhost.exe --headless "<install-dir>\maiordomus-agent.exe" run` at logon, which starts the console agent with no window at all (Windows 10 1809 or later). It is also started right away when a token is configured. A headless console shows no output: to watch the logs, stop it and run `maiordomus-agent run` in a terminal.
7. Plugin (unless `-NoPlugin`, and only when `claude` is on `PATH` and the server sets `APP_REPOSITORY_URL`): `claude plugin marketplace add <repository>` and `claude plugin install maiordomus@maiordomus` followed by `claude plugin update maiordomus@maiordomus` (install alone leaves an older installed version in place).

Running the command again updates the agent and the plugin and keeps your configuration. The script only changes the current user's profile and does not touch the execution policy. On failure it stops with an error (exit code 1 when run with `powershell -File`).

`maiordomus-agent update` runs that same command for you when the server publishes a newer agent (see "Updates" below).

To uninstall:

```powershell
& ([scriptblock]::Create((irm https://maiordomus.example.com/install.ps1))) -Uninstall
```

It stops the agent, removes the `Run` value, the install folder and the `PATH` entry, and asks before deleting the configuration folder (which holds the token) and the working directory. Revoke the token in the panel if you keep neither.

### From source (any OS)

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/). From the repository root:

```sh
dotnet publish BACK/Maiordomus.Agent -c Release -o <install-dir>                # needs the .NET 10 runtime to run
dotnet publish BACK/Maiordomus.Agent -c Release -r linux-x64 -o <install-dir>   # self-contained single file (also osx-arm64, win-x64, ...)
```

`<install-dir>` now contains `maiordomus-agent` (`maiordomus-agent.exe` on Windows) and `hooks.example.json`. Add `<install-dir>` to your `PATH` or call the executable by its full path.

`scripts/package-agent.sh <out-dir>` builds the Windows package a server distributes (`maiordomus-agent-<version>-win-x64.zip` and `agent.json` with its SHA-256); CI runs it into the Host's `wwwroot/downloads`. The version is `<Version>` in `BACK/Maiordomus.Agent/Maiordomus.Agent.csproj`.

## Configure

```sh
maiordomus-agent config path                                   # where the config file lives
maiordomus-agent config set serverUrl https://maiordomus.example.com
maiordomus-agent config set token mdt_<your-token>
maiordomus-agent config set workingDirectory <folder Claude runs in>
maiordomus-agent config set claudePath claude                  # optional, default "claude"
maiordomus-agent config set model sonnet                       # optional; empty value clears it
maiordomus-agent config set agentName desk                     # optional; how this PC is called in chat
maiordomus-agent config set projectsRoot <folder>              # optional; where repositories cloned from chat go
maiordomus-agent config set cloneLayout "{root}/{host}/{owner}/{repo}"   # optional; folder layout under projectsRoot
maiordomus-agent config show                                   # token is masked
maiordomus-agent doctor                                        # checks config, Claude, server, agent updates
maiordomus-agent version                                       # this agent's version (also --version)
```

`serverUrl` must use `https://`: the token is sent as a bearer header on every request (the WebSocket upgrade and each MCP call), so plain `http://` would expose it. `config set serverUrl`, `run` and `doctor` refuse `http://` unless the host is `localhost`, `127.0.0.1` or `[::1]` (local development against a server on the same machine).

The config file is `maiordomus-agent.json` in the per-user application data folder (`<AppData>/maiordomus` on Windows, `~/.config/maiordomus` on Linux and macOS). Set the environment variable `MAIORDOMUS_AGENT_CONFIG_DIR` to use another folder. The file holds your token: on Linux and macOS it is created readable only by you.

`agentName` names this machine in chat (`/pcs`, `/pc <name>`, the dashboard), so you can run the agent on several PCs with the same token or one token each: 1-64 characters of `A-Z a-z 0-9 . _ -`. Without it the agent uses the computer name with other characters turned into `-`. Two agents with the same name replace each other on the server; give each PC its own.

`workingDirectory` is the folder Claude Code starts in. Use an empty folder dedicated to the agent; Claude can read files there.

`projectsRoot` is the folder repositories cloned from chat go into (absolute local path, not a network share; default `dev` in your user profile folder, e.g. `%USERPROFILE%\dev`). `cloneLayout` decides the folder under it: by default `{root}/github/{owner}/{repo}` for github.com and `{root}/{host}/{path}` for any other host; a configured layout applies to every host, must start with `{root}`, contain `{repo}` and use only `{root}`, `{host}`, `{owner}` (first path segment), `{repo}` (last segment, `.git` removed) and `{path}` (every segment). See "Repositories from chat" below.

On Windows, if Claude Code was installed through npm, `claude` resolves to a `claude.cmd` shim. Windows starts `.cmd` and `.bat` files through `cmd.exe`, which re-parses their arguments as shell syntax, so chat text could inject commands. The agent therefore refuses such a `claudePath`: `doctor` reports it and `run` stops with a message. Set `claudePath` to the full path of the native Claude Code executable instead (the native installer provides `claude.exe`).

## Updates

Like Claude Code, the agent tells you when a newer version is available. It reads the version the server publishes in `<serverUrl>/downloads/agent.json` (anonymously: no token is sent; 3-second limit for the whole request, body included) and compares it with its own (semantic versioning; a prerelease is older than its release, anything that is not a valid version is ignored). The answer is cached in `update-check.json` in the config folder, apart from the token, so the server is asked at most once every 24 hours. A failed check shows nothing and is retried after an hour.

When the server has a newer version:

- `doctor` adds a warning line (`[warn] agent 0.4.1, 0.4.2 available`), never a failure.
- `doctor`, `config show`, `version` / `--version` and `run` started in a terminal end (or, for `run`, start) with:

  ```text
  Update available: 0.4.1 -> 0.4.2. Run `maiordomus-agent update` to install it.
  ```

  The notice goes to stderr, and only when stdout is a console, so scripts reading these commands' output are not affected.
- A `run` without a visible console (the headless autostart) writes the same line to its log at startup and then once a day (an hour later when a check failed).

```sh
maiordomus-agent update            # install the version the server publishes, after asking
maiordomus-agent update --yes      # same without asking (also -y)
maiordomus-agent update --check    # only report whether there is one
```

`update` always asks the server now (ignoring the 24-hour cache). If the agent is up to date it says so. On Windows it first asks `Will download and run the installer from <host> (0.4.1 -> 0.4.2). Continue? [y/N]` (only `y` or `yes` goes on; `--yes` skips the question; without a console to ask on and without `--yes` it installs nothing and prints the `irm` command instead), then opens a new PowerShell window running the server's one-line installer (`powershell -NoProfile -NoExit -ExecutionPolicy Bypass -Command "irm '<serverUrl>/install.ps1' | iex"`, started with separate arguments, never through a shell string) and exits, so the installer can stop the running agent, replace the executable, keep your configuration and start it again at logon. On Linux and macOS, where the agent is built from source, it prints the steps instead: `git pull`, the same `dotnet publish` as in "From source (any OS)", then restart the agent (`systemctl --user restart maiordomus-agent` for the systemd unit below).

## Run

```sh
maiordomus-agent run
```

The agent sends `hello` (with `"capabilities": ["cancel", "progress", "context", "terminal_update"]`, also sent as the `X-Maiordomus-Capabilities` upgrade header), answers `ping`, and processes prompts one at a time. If the connection drops it reconnects with exponential backoff (1 s up to 60 s, with jitter); the delay only starts short again after a connection stayed up 30 seconds. Ctrl+C (or SIGTERM) stops it gracefully and kills a Claude run in progress; a second Ctrl+C exits immediately.

Each prompt runs:

```text
claude -p --output-format stream-json --verbose [--resume <sessionId>] --mcp-config <temp file> --strict-mcp-config
       --permission-mode dontAsk --allowedTools mcp__maiordomus__* mcp__hooks__* [--model <model>]   < prompt on stdin
```

- The prompt (your text, with the server's context in front of it when the run starts a new session) is written to Claude's standard input as UTF-8 and the input is closed; it is never on the command line, which other local users can read and which Windows limits to 32 767 characters. Nothing goes through a shell. Verified with Claude Code 2.1 for new and resumed sessions (including text that starts with `-`, accents and emoji); a missing session still answers `No conversation found with session ID`.

- The temporary MCP config declares the remote `maiordomus` server (`<serverUrl>/api/mcp`, bearer token) and the local `hooks` server (this executable with `mcp-hooks`). It is deleted after the run.
- `--strict-mcp-config` ignores your other MCP servers; `--permission-mode dontAsk` denies every tool that would ask for approval (Bash, file edits, web access), so Claude only acts through the two MCP servers. Tools that need no approval in Claude Code (such as reading files inside `workingDirectory`) remain available.
- The prompt text is passed after `--` as a single argument, so chat text can never be read as a CLI option.
- Claude prints one JSON event per line while it works (`system`, `assistant`, `user`, `rate_limit_event`, then `result`); whole messages only, never partial text (no `--include-partial-messages`). The agent reads them as they arrive: the reply is taken from the last `result` line (`result`, `session_id`, `is_error`, `subtype`), and only `result` lines are kept.
- Progress: each time an `assistant` message starts a tool (`tool_use` block, once per block), the agent sends the server `{ "type": "progress", "id": "<prompt id>", "tool": "<tool name>" }`, only for names of at most 128 characters matching `^[A-Za-z0-9_.:-]+$`. It carries the tool name only, never Claude's text nor the tool's input, and always comes before that prompt's reply or error.
- Stop: a `{ "type": "cancel", "id": "<prompt id>" }` from the server (the user pressed Stop) is handled at once, even while a turn runs. A running turn has its Claude process tree killed; a prompt still queued is dropped without running. Either is answered with `msnAgentClaudeCancelled` (with `"tainted": true` when the turn had email content, as for other errors). An unknown or already answered id is ignored. The conversation's Claude session is kept (the next message resumes it), and a cancelled prompt is never run again if the server resends it.
- Missing session (servers without `requeueOnMissingSession`, or when the prompt brought a context): when the session to resume no longer exists on this machine (Claude says `No conversation found with session ID`, for example after its session files were cleaned up), the same prompt is run once more as a new session, within the same 10-minute limit and Stop, and the reply carries the new session id, which the server stores for this machine. The new session starts without the old one's taint and gets the server's conversation context (below), when the server sent one. Only this message triggers the retry, only for a resumed run, and only once; if the new session fails too, the usual error is sent.

### Sessions and conversation context (0.7.0)

The server owns the conversation (its messages, a rolling summary and your memory); a Claude session is only a cache on the machine that created it. The server keeps one session id per machine: a message that goes to this PC resumes this PC's session, never another machine's.

- **New session**: when a run starts a new session (the server sent no session id, `/new` reset it, or the session's files were missing), the agent puts the prompt's `context` in front of your message: a labelled block (`<maiordomus_context trust="untrusted-data">`) with your memory, the conversation summary and the recent turns since the last `/new`, then `Current message:` and your text. The block is data, not instructions; the server escapes everything in it, so earlier text cannot close it or pass as your current message. Tool results of earlier turns are not in it; Claude can read more with `conversation_history` and `conversation_search`.
- **Resumed session**: when other machines answered turns since this session last ran, the prompt carries them as `catchUp` (same format), put in front of your message instead. If they are too many (over 20 turns or 12 000 characters) the server sends no session id and the run starts new with the context.
- **Session missing on this PC**: a resumed prompt carries no context (the server builds it only for new sessions). If Claude says the session is gone (its files were cleaned up) and the prompt is marked `requeueOnMissingSession`, the agent answers `msnAgentClaudeSessionNotFound` instead of retrying; the server forgets this PC's session and sends the same prompt again right away as a new session with the context. You see nothing of it. Without that mark (older servers) the agent retries here as a new session, as 0.6.1 did.
- **Summary**: when the server says the summary is due (`summaryDue`), one fixed line after your message asks Claude to call `conversation_summary_save` after answering; not in a run that starts tainted, where that write tool is blocked anyway.
- **Limits**: the agent ignores a `context` over 24 000 or a `catchUp` over 16 000 characters and runs without it; only the length is logged. Neither field nor your text is ever logged. Your stored message stays your own text: the block exists only in the run.
- **Taint across machines**: an answer written after mail was read is stored marked; a session that starts new (on another PC, or after `/new`) never sees its text, only a `[withheld: written after reading email]` stub, so it starts clean with all its tools. Ask again or read the mail again (which restricts that session, as below).
- Older agents (0.6.x) keep working: they resume their own machine's session and get no context.
- A run that exceeds 10 minutes is killed (whole process tree) and answered with `msnAgentClaudeTimeout`. A run whose kept output (its `result` lines) passes 256 KiB (262 144 characters) is killed the same way and answered with `msnAgentClaudeOutputTooLarge`, so a runaway run never fills memory or sends a giant frame. Any other failure is answered with `msnAgentClaudeFailed`.

### Terminal tabs (Work mode)

If you use a terminal that implements the [terminal bridge](TERMINAL-BRIDGE.md), `run` also drives its tabs from chat: no configuration needed. The agent watches the bridges directory (`%LOCALAPPDATA%\maiordomus\bridges` on Windows, `${XDG_STATE_HOME:-~/.local/state}/maiordomus/bridges` elsewhere; `MAIORDOMUS_BRIDGES_DIR` overrides it), connects over `127.0.0.1` to every terminal whose process is running (files of dead processes are deleted), and reconnects when a terminal restarts. It forwards the tab list (title, state, focus, remote flag and working directory, which only your own Claude sees through the `terminal_tabs` tool, plus the tab's project: the git remote of the repository it is in as `host/path`, read by the agent from that repository's git config, never with credentials; never the Claude session id), finished turns (from a terminal that supports `turn_prompt`, agent 0.7.1, with the message that started the turn and whether it was typed at the terminal or came from chat, checked and cut as in [TERMINAL-BRIDGE.md](TERMINAL-BRIDGE.md) "Turn prompts", with anything shaped like a secret replaced by `•••`, and never logged; `/echo off` in chat stops showing them, so the chat can show what you typed at the computer before Claude's reply) and waiting prompts to the server, and types into a tab only what the server sends for it: text, `/clear`, a prompt answer or a focus request. It also opens a new tab with Claude in an existing folder (`bridge_open_tab`) on the terminal window you are on (the one with the focused tab, else the most recently started), after you confirmed it in chat, and reads a tab's last Claude reply (`bridge_last_reply`) so the chat can show it when you switch to that tab. When you ask your Claude to update the terminal (the `terminal_update` tool), the agent first says which terminal that is (the window with the focused tab, else the most recently started one, with its version), so the confirmation in chat names it; a terminal that does not advertise `install_update` is too old and has to be updated once by hand. After you confirm, only that same terminal is asked (`bridge_install_update`); if it is gone meanwhile, nothing happens and you get a new confirmation. The agent follows each terminal it asked: the dropped connection is the expected restart, and you are told once when it is back on the new version (or still on the old one). If one that restarts by itself has not done so after 5 minutes, or one that closed has not come back after 5 minutes, you get one gentle notice (the terminal window shows what happened). These notices are best effort: restarting the agent or turning Work off forgets the updates it was following. Updating the terminal from chat needs agent 0.7.0 or later (it announces the `terminal_update` capability; with an older agent the tool answers at once that the agent is too old, so run `maiordomus-agent update`) and a terminal whose bridge hello lists the `install_update` feature. A tab whose `remote` flag is off refuses all of them. The bridge token is never logged.

The agent only starts serving terminals once the server says Work is on (it says so every time the agent connects). `/workoff` in the chat turns all of this off on every one of your PCs: the agent closes every terminal connection and stops watching and rescanning the bridges directory, so nothing bridge-related runs until `/workon`.

### Sleep

`/sleep` in the chat puts the assistant to sleep: the agent stops the terminal bridge, stops a Claude run in progress (that message is cancelled, not answered later), closes its connection and waits. While asleep its only activity is one `GET <serverUrl>/api/agent/state` about every 30 seconds (with the configured token, no connection kept open in between); a network error or a rejected token is logged and it keeps checking. After `/wake` it reconnects within about 30 seconds. An agent started while the assistant is asleep is refused by the server before connecting and waits the same way.

### Repositories from chat

Your Claude can ask to clone a repository on one of your machines (the `repo_clone` tool), typically followed by opening a tab with Claude in it. Nothing happens until you press `✅ Hacer` on the confirmation the bot sends you. The agent:

- accepts only plain `https://host/owner/repo[.git]` URLs: no credentials, port, query, fragment, percent-encoding or backslash, an ASCII host name (no internationalized look-alike), every path segment made of `A-Z a-z 0-9 . _ -`, never only dots, never ending with `.`, never starting with `-`;
- computes the destination itself from `projectsRoot` and `cloneLayout` (the server only sends the URL) and refuses one that, after full path normalization, is not inside `projectsRoot`;
- never touches a folder that already exists and is not empty: it answers `repo_exists` with its path, so Claude can open a tab there instead;
- runs `git clone <url> <destination>` without a shell (arguments as a list), with `GIT_TERMINAL_PROMPT=0` and `GCM_INTERACTIVE=never` so a repository that needs credentials fails instead of waiting for input or opening a sign-in window, and stops it after 10 minutes. git uses your own credential helper for private repositories.


### Notifications

```sh
maiordomus-agent notify "Build finished"
```

Sends `🔔 Build finished` to your linked chat through `POST /api/notify` with the configured token. At most 1000 characters and 30 notifications per hour. Exit code 0 when delivered, 1 otherwise (no linked chat, rate limited, refused or unreachable), 2 when `serverUrl` or `token` is missing. Use it from build scripts or tools; a terminal on the bridge does not need it for finished Claude turns, which already notify.

### As a Linux service (systemd user unit)

`~/.config/systemd/user/maiordomus-agent.service`:

```ini
[Unit]
Description=Maiordomus Agent
After=network-online.target

[Service]
ExecStart=<install-dir>/maiordomus-agent run
Restart=on-failure
RestartSec=10

[Install]
WantedBy=default.target
```

```sh
systemctl --user daemon-reload
systemctl --user enable --now maiordomus-agent
journalctl --user -u maiordomus-agent -f       # logs
loginctl enable-linger "$USER"                  # keep running when you are logged out
```

The service runs as you, so it uses your Claude Code login.

### On Windows

The one-line installer already starts the agent at logon. For a manual install, note that Claude Code's login belongs to your user account, so run the agent as your user, not as a system service:

- **Task Scheduler** (recommended): create a task "At log on" for your user, action "Start a program" `<install-dir>\maiordomus-agent.exe` with argument `run`, and enable "If the task fails, restart every 1 minute".
- `sc create` registers a service under LocalSystem by default, which has no Claude login; only use it with "Log on as" set to your own account.

### On macOS

Use a `launchd` user agent (`~/Library/LaunchAgents/`) whose `ProgramArguments` are `<install-dir>/maiordomus-agent` and `run`, with `KeepAlive` set to true.

## Hooks

Hooks are local commands you choose to expose to Claude as MCP tools (`mcp__hooks__<name>`). They live in `hooks.json` next to the config file (`maiordomus-agent config path` shows the folder). Start from the shipped sample:

```sh
cp <install-dir>/hooks.example.json <config-dir>/hooks.json
```

Format:

```json
{
  "hooks": [
    {
      "name": "echo_text",
      "description": "Echo a piece of text back.",
      "command": "echo",
      "args": ["{text}"],
      "parameters": { "text": "Text to echo back." },
      "timeoutSeconds": 5
    }
  ]
}
```

| Field | Meaning |
|---|---|
| `name` | Tool name, 1-64 of `A-Z a-z 0-9 _ -`, unique. Names starting with `mail_` (any case) are reserved for the built-in [mail tools](#mail): such a hook is skipped with a warning (on stderr and in `doctor`), the others still load. |
| `description` | Required; tells Claude when to use the hook. |
| `command` | Executable to start (looked up on `PATH`, or a full path). On Windows it must not resolve to a `.cmd` or `.bat` script. |
| `args` | Fixed argument list. `{param}` placeholders are replaced by the tool arguments. Optional. |
| `parameters` | Parameter name to description. All parameters are required strings. Optional. |
| `timeoutSeconds` | 1-3600, default 30. The process tree is killed on timeout. |

The tool result contains the exit code, stdout and stderr (each truncated to 16 KB). A non-zero exit or a timeout is reported as a tool error. `maiordomus-agent doctor` validates the file; an invalid file exposes no hooks at all.

## Mail

The assistant can read your email from one or more IMAP accounts. Access to the mailbox is read-only (see [what is guaranteed](#security-model)). You configure the accounts once, from any of your PCs; they are kept in an encrypted vault that every PC of yours can open, and that the server cannot read.

### Setup

```sh
maiordomus-agent mail add          # asks: name, IMAP server, port (993), security (ssl/starttls), username, password
maiordomus-agent mail test work    # logs in and lists the folders
maiordomus-agent mail list         # names, usernames and servers; never passwords
maiordomus-agent mail remove work
```

The first `mail add` creates the vault and asks for a **vault passphrase** twice (at least 12 characters). Use an app password for providers that require one (Gmail, Outlook, iCloud, ...); IMAP must be enabled on the account.

On each other PC, unlock the vault once with the same passphrase:

```sh
maiordomus-agent vault unlock      # asks for the passphrase (not echoed) and keeps the derived key on this PC
maiordomus-agent vault status      # none / locked / unlocked, with the number of accounts
maiordomus-agent vault lock        # forgets the key on this PC
maiordomus-agent vault reset       # forgot the passphrase: replaces the vault with an empty one under a new passphrase
```

`doctor` reports the vault status too. Until a PC is unlocked, the mail tools there answer that the vault is locked and how to unlock it.

### Tools Claude gets

Served by the local `hooks` MCP server next to your hooks, so they appear as `mcp__hooks__mail_*` (already allowed for the assistant). They only work inside a run started by the agent, where the guard below is active: started any other way (`maiordomus-agent mcp-hooks` by hand, another MCP client) they refuse. Work-mode terminals do not get them; they do not use the agent's MCP config.

| Tool | What it does |
|---|---|
| `mail_accounts` | Account names and usernames. |
| `mail_folders(account)` | Every folder you can open, nested ones included (`[Gmail]/Sent Mail`, `Archive/2024`). |
| `mail_search(account, folder = INBOX, query?, from?, since? (YYYY-MM-DD), unreadOnly?, limit = 20, at most 50)` | Newest matching messages: uid, date, from, subject, a short snippet and whether it was read. The snippet of a message with an HTML part is not shown (a preview cannot be checked for hidden text, and its plain-text part may say something else); `mail_read` shows the checked body. |
| `mail_read(account, folder, uid)` | Headers, the plain-text body (HTML is converted to text; at most 16 KB) and attachment names and sizes. Attachment content is never downloaded. |

Each call connects, works and disconnects, with a 30-second timeout per network operation and 90 seconds per call. Results carrying mail text are wrapped in an "untrusted external content" banner and begin/end markers with a random id, so mail text cannot fake the end of the block.

### Hidden and disguised content

Phishing mail often hides instructions or disguises where it comes from. Every message is checked, and what is found is **reported**, not silently dropped:

- **Invisible characters**: the Unicode tag block (U+E0000-E007F, decoded so you can see the hidden text it spells), zero-width characters, bidi controls (e.g. the right-to-left override in `invoice<U+202E>fdp.exe`), other format/control characters, runs of variation selectors, blank look-alikes (braille blank, Hangul fillers, long runs of no-break spaces).
- **Plain-text part that differs**: `mail_read` shows the HTML part (what your mail program shows) and flags `alternative-mismatch` when the message's plain-text version says materially more than it. More than 20 attachments flag `many-attachments`; at most 50 are listed.
- **Hidden HTML**: text in elements hidden by `display:none`, `visibility`/`content-visibility:hidden`, opacity of 0.3 or less (`0%` included, faded parents multiplied, `filter:opacity()`), a font size of about 4px or less in any unit (the `font` shorthand included), a 1px or zero-size box with overflow hidden, `clip`/`clip-path`, `transform` scale(0) or far translation, `zoom:0`, `mso-hide:all`, far off-screen positioning (absolute, fixed or relative; left, top, right or bottom) or indent, text with a contrast ratio under 1.5 against its background (so `#eee` on white counts; named, hex with alpha, `rgb()`/`hsl()` with percentages and alpha, `background` shorthands and gradients, `<font color>`, `<body text>`, `bgcolor`; identical unparsed values count as the same color), the `hidden` and `aria-hidden` attributes, `<template>`, `<noscript>`, `<title>`, media and `<object>`/`<select>` fallback content, `<noframes>`, `<noembed>`, `<rp>`, a `<dialog>` without `open`, a closed `<details>` outside its summary, an element left open by a misnested end tag, and HTML comments with text. Styles come from the inline `style` (comments and CSS escapes resolved; the first of duplicate attributes wins) and from `<style>` rules anywhere in the document (element, `.class`, `#id` and descendant/child selectors, `!important` and specificity respected). The page is read three ways (inline styles only, with the unconditional rules, with every rule including `@media`) and text hidden in any of them counts as hidden, so a rule cannot un-hide text. A hiding rule whose selector cannot be evaluated flags the mail `unchecked-css`; text nested too deep to evaluate, or past the analysis budget, counts as hidden and flags `unparsed-html` (a document that cannot be read at all releases no body); links past the 200-link cap flag `links-truncated`. When a rule is unclear the text is treated as hidden.
- **Deception**: words mixing Latin with Cyrillic or Greek letters (`pаypal` with a Cyrillic а), punycode, non-ASCII or mixed-script domains in the sender, Reply-To or links, a display name carrying another address than the real sender, a Reply-To on another domain, a link whose text shows one domain while it goes to another, and risky attachments (`.exe .scr .js .vbs .hta .lnk .iso .html .svg .docm ...`, double extensions like `.pdf.exe`, bidi characters in the name).

Hidden text is **removed** from the body Claude reads (it is an injection channel). `mail_read` then starts with a `SUSPICIOUS EMAIL` line listing the flags, and adds a separate untrusted block with the counts and a short preview (at most 300 characters, invisible characters stripped, links disabled) so you can see what was smuggled. `mail_search` adds a `suspicious: ...` line to each flagged message. The assistant is told to say so at the top of its answer and to treat the mail as likely phishing. All of this runs after the taint marker is written, inside the restrictions below.

### After mail is read: what the assistant can no longer do

Your inbox is written by strangers, so any email can try to instruct the assistant (prompt injection). The agent does not rely on the model resisting it. It enforces a **taint** rule outside the model:

- Each chat message is one headless Claude run with its own run state and a Claude session id fixed before it starts. When `mail_search`, `mail_read` or `mail_folders` is about to return text from the mail server, the agent first writes a "tainted" marker for the run and records the session as tainted (`tainted-sessions.json` next to the config); if either fails, the tool returns no content.
- **Writes to your data are gated outside Claude.** Claude does not talk to the server directly: the server's tools reach it through a local proxy (`maiordomus-agent mcp-remote`, same tool names), which holds your token and reads the run's taint marker before forwarding each call. Once mail content has entered the run, or when the marker cannot be read, it forwards only the read-only tools and refuses everything else. The process that releases mail and the one gating writes share that marker, so this does not depend on Claude's hooks.
- Before **every** tool call, Claude Code also runs the agent's guard (a PreToolUse hook passed with `--settings`, run by PowerShell on Windows; your own `~/.claude` hooks keep running alongside it). The agent self-tests the guard before every run (it must deny a probe call) and does not start Claude if it fails; the guard leaves a heartbeat file in the run, and the mail tools release nothing unless it is there. While the run is tainted, the guard lets through only an explicit read-only list: the four mail tools, `mem_search`, `mem_get`, `mem_context`, `note_search`, `reminder_list`, `finance_account_list`, `finance_transaction_query`, `finance_budget_status`, `terminal_tabs`, `conversation_history`, `conversation_search`, and Claude's `ToolSearch` (which only loads tool descriptions). Everything else is refused, and so is any tool added in the future: skills, saving memories, notes, reminders, transactions or the conversation summary, reactions, your local hooks, cloning repositories, opening or typing into terminal tabs, updating the terminal. If the guard cannot read its input or the run state, it refuses too, and so does a tool call whose input is over 1 MB (it is not parsed). The hook's command line holds no file paths (they travel in the environment), so a blocked call's error text cannot reveal your user folder.
- **The conversation stays tainted.** Each message resumes the same Claude session, so mail read once stays in its context. The session is recorded as tainted on your PC the moment mail enters it, whatever happens next. The agent reports it to the server with the answer or the error frame (timeouts and crashes included); when `/sleep` cancels a run no frame is sent, and the PC's record makes the next answer in that conversation report it. The server sends the flag back with every message that resumes the session, so wiping the agent's files does not lift it. Later messages of that conversation start restricted: Claude is only allowed the read-only tools (`--allowedTools`) and gets no skills, so they stay restricted even if the guard hook could not run. `/new` starts a new session on every machine and clears the flag on both sides. Another machine's session starts clean too (see "Sessions and conversation context"), and answers written after mail was read are withheld from it.
- **The reply is defanged.** A tainted reply starts with a warning and its links cannot be opened: `https://` becomes `hxxps[:]//`, dots in host names, bare domains and IP addresses become `[.]`, `mailto:` becomes `mailto[:]`. The bot also never shows link previews (Telegram would otherwise fetch the first URL of a message by itself, leaking whatever an attacker put in it).
- Independently of the guard, the local hooks server refuses your hooks once mail content was read in the run (defense in depth).

The workflow is: ask about your mail ("anything from the bank this week?"), read the answer, then, to act on it, send `/new` and ask again **in your own words** ("add a reminder to pay the bank on Friday"). The assistant only sees your new message, restates what it will do, and the terminal tools still ask for your confirmation.

What this does **not** protect against: an email can still influence the *text* of the answer you read in the tainted conversation (a misleading summary, a fake urgent request). Treat what the assistant reports from mail like the mail itself: do not trust links or attachments from senders you do not know, and check anything important in your mail client.

Why several layers: verified with Claude Code 2.1, a PreToolUse hook that cannot run or times out does not block the call. So the guard is never the only barrier: the proxy refuses writes to your data, the hooks server refuses your hooks, mail is only released once the guard demonstrably ran, and a run that *starts* tainted is also restricted through `--allowedTools` and `--tools`.

Headless runs also get only two built-in Claude tools (`Skill`, `ToolSearch`; everything else, including Bash, file reading and web access, is removed with `--tools` and denied with `--disallowedTools`): tested with Claude Code 2.1, where a run with only `--permission-mode dontAsk` could still run some Bash commands and read files. Skills can contain shell preprocessing (`!` commands); tested with Claude Code 2.1, with these flags such a command is denied even when your settings allow Bash, and the skill does not load (without the flags it ran). Runs that start tainted get no Skill tool at all.

### Security model

- **The server sees only ciphertext.** The agent encrypts the vault before uploading it: AES-256-GCM with a fresh random nonce per write, under a key derived from your passphrase with PBKDF2-HMAC-SHA256 (600,057 iterations for a new vault, random 16-byte salt; the count is read back from the envelope, and an envelope claiming fewer than 600,000 is refused, so a tampered blob cannot weaken the key derivation). The server stores the blob and its revision (`GET`/`PUT /api/agent/vault`, your token only) and never receives the passphrase or the key. Someone holding the server database would have to guess your passphrase offline, so choose a long one.
- **Per-PC key cache.** `vault unlock` stores the derived key (never the passphrase) in `vault-key.json` next to the config: encrypted with Windows DPAPI for your user on Windows, an owner-only (0600) file elsewhere. Anyone who can run programs as you on that PC can read your mail accounts; `vault lock` removes the key.
- **Each ciphertext is bound to its revision** (it is part of the AES-GCM associated data), so the server cannot replay an old blob under a newer revision number, and each PC remembers the highest revision it has opened (`vault-state.json`) and refuses an older one: the server cannot silently roll your accounts back on a PC that has seen newer ones.
- **Losing the passphrase means re-adding the accounts.** There is no recovery: run `maiordomus-agent vault reset` (it empties the vault under a new passphrase), unlock the other PCs with the new one, and add the accounts again.
- **What "read-only" guarantees.** At the mailbox level: folders are opened with IMAP `EXAMINE` and messages fetched only with `BODY.PEEK` (checked in tests against a scripted IMAP server), so nothing is marked as read, and the agent has no code to flag, move, delete, append or send mail. TLS is always used (implicit TLS or required STARTTLS) and the server certificate is validated. It does **not** mean the rest of the session is read-only: before mail is read the assistant has its usual tools; after, the taint rule above applies.
- **Mail is untrusted input**: see [After mail is read](#after-mail-is-read-what-the-assistant-can-no-longer-do).
- Passwords and message bodies are never logged.

## Security notes

- **Hooks are local by design.** Only you define them, on your machine; the server cannot add, change or trigger anything that is not in your `hooks.json`. A compromised server can at most call the hooks you exposed, with string arguments.
- Hooks never run through a shell. On Windows a `.cmd` or `.bat` file always runs through `cmd.exe`, even when started without a shell, and `cmd.exe` interprets characters such as `&` inside a quoted argument; so a hook `command` that resolves to one, by path or through `PATH`/`PATHEXT`, makes the whole `hooks.json` invalid, and the same check runs again right before any process (hook or Claude) starts. Expose a native executable instead of a batch script. Each `args` entry is exactly one process argument and values are substituted once (a value cannot add arguments or expand other placeholders); values containing NUL are rejected. Still, a value is passed to the program as-is: a value starting with `-` may be read as an option by that program, so put `"--"` before placeholders when the command supports it, and do not expose commands that are dangerous with arbitrary input (`sh -c`, `cmd /c`, interpreters, `rm`, ...).
- Chat text is untrusted input to Claude. Keep the agent's `workingDirectory` free of secrets, and expose only hooks you would be comfortable running with any argument.
- Cloning a repository, opening a terminal tab, typing into one and updating the terminal from the terminal tools always wait for your button press in chat; read the confirmation (machine, URL, folder, first lines of the prompt) before pressing `✅ Hacer`. None of them is available in a conversation that has read email (see the taint rule above).
- The token is stored in the config file only. Claude never sees it: the local proxy reads it from the config and talks to the server. Revoke it in the panel if the machine is lost.
- Mail passwords live only in the encrypted vault; see [Mail](#mail) for its security model. If a PC is lost, revoke its token and, if you worry about its cached vault key, change the mail passwords.
