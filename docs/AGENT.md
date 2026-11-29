# Maiordomus Agent

The agent is a small .NET program that runs on **your** machine. It keeps an outbound WebSocket to the Maiordomus server, receives the messages you send from chat, runs your locally installed and logged-in Claude Code headless, and sends the answer back. The server never runs Claude and never sees your Claude credentials.

The wire contract is in [ARCHITECTURE.md](ARCHITECTURE.md) ("Agent WebSocket" and "Local agent").

## Install

Requirements:

- [.NET 10 SDK](https://dotnet.microsoft.com/) (to build) or runtime (to run a published build).
- Claude Code installed and logged in (`claude --version` works, and `claude -p "hi"` answers).
- A personal access token created in the Maiordomus panel (shown once; starts with `mdt_`).

Build a self-contained executable from the repository root:

```sh
dotnet publish BACK/Maiordomus.Agent -c Release -o <install-dir>
```

`<install-dir>` now contains `maiordomus-agent` (`maiordomus-agent.exe` on Windows) and `hooks.example.json`. Add `<install-dir>` to your `PATH` or call the executable by its full path.

## Configure

```sh
maiordomus-agent config path                                   # where the config file lives
maiordomus-agent config set serverUrl https://maiordomus.example.com
maiordomus-agent config set token mdt_<your-token>
maiordomus-agent config set workingDirectory <folder Claude runs in>
maiordomus-agent config set claudePath claude                  # optional, default "claude"
maiordomus-agent config set model sonnet                       # optional; empty value clears it
maiordomus-agent config show                                   # token is masked
maiordomus-agent doctor                                        # checks config, Claude, server
```

`serverUrl` must use `https://`: the token is sent as a bearer header on every request (the WebSocket upgrade and each MCP call), so plain `http://` would expose it. `config set serverUrl`, `run` and `doctor` refuse `http://` unless the host is `localhost`, `127.0.0.1` or `[::1]` (local development against a server on the same machine).

The config file is `maiordomus-agent.json` in the per-user application data folder (`<AppData>/maiordomus` on Windows, `~/.config/maiordomus` on Linux and macOS). Set the environment variable `MAIORDOMUS_AGENT_CONFIG_DIR` to use another folder. The file holds your token: on Linux and macOS it is created readable only by you.

`workingDirectory` is the folder Claude Code starts in. Use an empty folder dedicated to the agent; Claude can read files there.

On Windows, if Claude Code was installed through npm, `claude` resolves to a `claude.cmd` shim. Windows starts `.cmd` and `.bat` files through `cmd.exe`, which re-parses their arguments as shell syntax, so chat text could inject commands. The agent therefore refuses such a `claudePath`: `doctor` reports it and `run` stops with a message. Set `claudePath` to the full path of the native Claude Code executable instead (the native installer provides `claude.exe`).

## Run

```sh
maiordomus-agent run
```

The agent sends `hello`, answers `ping`, and processes prompts one at a time. If the connection drops it reconnects with exponential backoff (1 s up to 60 s, with jitter). Ctrl+C (or SIGTERM) stops it gracefully and kills a Claude run in progress; a second Ctrl+C exits immediately.

Each prompt runs:

```text
claude -p --output-format json [--resume <sessionId>] --mcp-config <temp file> --strict-mcp-config
       --permission-mode dontAsk --allowedTools mcp__maiordomus__* mcp__hooks__* [--model <model>] -- <text>
```

- The temporary MCP config declares the remote `maiordomus` server (`<serverUrl>/api/mcp`, bearer token) and the local `hooks` server (this executable with `mcp-hooks`). It is deleted after the run.
- `--strict-mcp-config` ignores your other MCP servers; `--permission-mode dontAsk` denies every tool that would ask for approval (Bash, file edits, web access), so Claude only acts through the two MCP servers. Tools that need no approval in Claude Code (such as reading files inside `workingDirectory`) remain available.
- The prompt text is passed after `--` as a single argument, so chat text can never be read as a CLI option.
- A run that exceeds 10 minutes is killed (whole process tree) and answered with `msnAgentClaudeTimeout`. A run whose output passes 256 KiB (262 144 characters) is killed the same way and answered with `msnAgentClaudeOutputTooLarge`, so a runaway run never fills memory or sends a giant frame. Any other failure is answered with `msnAgentClaudeFailed`.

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

Claude Code's login belongs to your user account, so run the agent as your user, not as a system service:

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
- The token is stored in the config file and written to a temporary MCP config for each run (deleted afterwards). Revoke it in the panel if the machine is lost.
