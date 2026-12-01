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

The agent sends `hello`, answers `ping`, and processes prompts one at a time. If the connection drops it reconnects with exponential backoff (1 s up to 60 s, with jitter); the delay only starts short again after a connection stayed up 30 seconds. Ctrl+C (or SIGTERM) stops it gracefully and kills a Claude run in progress; a second Ctrl+C exits immediately.

Each prompt runs:

```text
claude -p --output-format json [--resume <sessionId>] --mcp-config <temp file> --strict-mcp-config
       --permission-mode dontAsk --allowedTools mcp__maiordomus__* mcp__hooks__* [--model <model>] -- <text>
```

- The temporary MCP config declares the remote `maiordomus` server (`<serverUrl>/api/mcp`, bearer token) and the local `hooks` server (this executable with `mcp-hooks`). It is deleted after the run.
- `--strict-mcp-config` ignores your other MCP servers; `--permission-mode dontAsk` denies every tool that would ask for approval (Bash, file edits, web access), so Claude only acts through the two MCP servers. Tools that need no approval in Claude Code (such as reading files inside `workingDirectory`) remain available.
- The prompt text is passed after `--` as a single argument, so chat text can never be read as a CLI option.
- A run that exceeds 10 minutes is killed (whole process tree) and answered with `msnAgentClaudeTimeout`. A run whose output passes 256 KiB (262 144 characters) is killed the same way and answered with `msnAgentClaudeOutputTooLarge`, so a runaway run never fills memory or sends a giant frame. Any other failure is answered with `msnAgentClaudeFailed`.

### Terminal tabs (Work mode)

If you use a terminal that implements the [terminal bridge](TERMINAL-BRIDGE.md), `run` also drives its tabs from chat: no configuration needed. The agent watches the bridges directory (`%LOCALAPPDATA%\maiordomus\bridges` on Windows, `${XDG_STATE_HOME:-~/.local/state}/maiordomus/bridges` elsewhere; `MAIORDOMUS_BRIDGES_DIR` overrides it), connects over `127.0.0.1` to every terminal whose process is running (files of dead processes are deleted), and reconnects when a terminal restarts. It forwards the tab list (title, state, focus, remote flag and working directory, which only your own Claude sees through the `terminal_tabs` tool, plus the tab's project: the git remote of the repository it is in as `host/path`, read by the agent from that repository's git config, never with credentials; never the Claude session id), finished turns and waiting prompts to the server, and types into a tab only what the server sends for it: text, `/clear`, a prompt answer or a focus request. It also opens a new tab with Claude in an existing folder (`bridge_open_tab`) on the terminal window you are on (the one with the focused tab, else the most recently started), after you confirmed it in chat, and reads a tab's last Claude reply (`bridge_last_reply`) so the chat can show it when you switch to that tab. A tab whose `remote` flag is off refuses all of them. The bridge token is never logged.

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
| `name` | Tool name, 1-64 of `A-Z a-z 0-9 _ -`, unique. |
| `description` | Required; tells Claude when to use the hook. |
| `command` | Executable to start (looked up on `PATH`, or a full path). On Windows it must not resolve to a `.cmd` or `.bat` script. |
| `args` | Fixed argument list. `{param}` placeholders are replaced by the tool arguments. Optional. |
| `parameters` | Parameter name to description. All parameters are required strings. Optional. |
| `timeoutSeconds` | 1-3600, default 30. The process tree is killed on timeout. |

The tool result contains the exit code, stdout and stderr (each truncated to 16 KB). A non-zero exit or a timeout is reported as a tool error. `maiordomus-agent doctor` validates the file; an invalid file exposes no hooks at all.

## Security notes

- **Hooks are local by design.** Only you define them, on your machine; the server cannot add, change or trigger anything that is not in your `hooks.json`. A compromised server can at most call the hooks you exposed, with string arguments.
- Hooks never run through a shell. On Windows a `.cmd` or `.bat` file always runs through `cmd.exe`, even when started without a shell, and `cmd.exe` interprets characters such as `&` inside a quoted argument; so a hook `command` that resolves to one, by path or through `PATH`/`PATHEXT`, makes the whole `hooks.json` invalid, and the same check runs again right before any process (hook or Claude) starts. Expose a native executable instead of a batch script. Each `args` entry is exactly one process argument and values are substituted once (a value cannot add arguments or expand other placeholders); values containing NUL are rejected. Still, a value is passed to the program as-is: a value starting with `-` may be read as an option by that program, so put `"--"` before placeholders when the command supports it, and do not expose commands that are dangerous with arbitrary input (`sh -c`, `cmd /c`, interpreters, `rm`, ...).
- Chat text is untrusted input to Claude. Keep the agent's `workingDirectory` free of secrets, and expose only hooks you would be comfortable running with any argument.
- Cloning a repository, opening a terminal tab and typing into one from the terminal tools always wait for your button press in chat; read the confirmation (machine, URL, folder, first lines of the prompt) before pressing `✅ Hacer`.
- The token is stored in the config file and written to a temporary MCP config for each run (deleted afterwards). Revoke it in the panel if the machine is lost.
