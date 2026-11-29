# Maiordomus

Open-source personal assistant that lets you drive **your own** Claude Code from Telegram: finances and accounts, notes and reminders, a persistent memory, and your own local hooks.

> Status: early development. Nothing is usable yet.

## How it works

- **Server** — a multi-tenant web app (.NET + Astro + PostgreSQL) that stores each user's data, serves the landing page and user panel, exposes `/api` and an MCP endpoint, and runs the Telegram bot. It never runs Claude and never sees Claude credentials.
- **Agent** — a small worker you run on your own machine. It connects out to the server, receives your messages and runs them through your locally installed, logged-in Claude Code.

## Contributing

This repository is public. Before your first commit, enable the privacy hooks:

```sh
git config core.hooksPath .githooks
```

They block commits whose diff or message contains absolute user paths, emails, phone numbers, IP addresses or private keys. Add any extra private terms (your project names, domains, usernames) to a `.privacy-denylist` file at the repository root, one per line — it is gitignored. Install [gitleaks](https://github.com/gitleaks/gitleaks) locally to add secret scanning to the hook; CI always runs both checks.

Audit the whole tree at any time:

```sh
bash scripts/privacy-check.sh --all
```

## License

MIT — see [LICENSE](LICENSE).
