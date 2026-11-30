# Self-hosting the Maiordomus server

Generic templates for running the server on a Linux VPS with systemd, nginx and PostgreSQL. Copy them to the server and replace every placeholder (`maiordomus.example.com`, passwords, ports). Real values never go into this repository.

| File | Installed as |
|---|---|
| `maiordomus.service.example` | `/etc/systemd/system/maiordomus.service` |
| `env.example` | `/etc/maiordomus/env` (root, mode 600) |
| `nginx-site.conf.example` | `/etc/nginx/sites-available/<your domain>` |
| `deploy.sh.example` | `/opt/maiordomus/deploy.sh` (root) |
| `../azure-pipelines.yml` | CI for Azure Pipelines (any CI works: build FRONT, copy `dist` into `BACK/Maiordomus.Host/wwwroot`, test, publish) |

## One-time setup

1. Install the ASP.NET Core 10 runtime, PostgreSQL, nginx and certbot.
2. Database: `sudo -u postgres psql -c "create user maiordomus with password '...';" -c "create database maiordomus owner maiordomus;"`, then `create extension if not exists unaccent; create extension if not exists pg_trgm;` inside that database as a superuser (the memory search needs them).
3. System user and folders: `useradd --system --home /opt/maiordomus maiordomus`, `mkdir -p /opt/maiordomus/{app,releases,.aspnet} /etc/maiordomus`.
4. Fill `/etc/maiordomus/env`, install the unit, `systemctl daemon-reload`.
5. nginx site + `certbot --nginx -d <your domain>` (behind a proxying CDN, use a DNS-01 challenge instead).
6. Deploy: unzip the published artifact into `/opt/maiordomus/releases/<n>` and run `/opt/maiordomus/deploy.sh /opt/maiordomus/releases/<n>`.

The app migrates its schema at startup and exposes `/health/live` (process up) and `/health` (database reachable).

## Agent installer

The server distributes the Windows agent: CI runs `scripts/package-agent.sh` into `wwwroot/downloads` (`agent.json` plus the versioned zip), and `GET /install.ps1` serves the installer with `APP_PUBLIC_BASE_URL` filled in (the request origin when it is unset or not a plain http(s) URL), so users run `irm https://<your domain>/install.ps1 | iex`. Without `downloads/agent.json` (a build without that step) the script stops with a clear message.

Optional `APP_REPOSITORY_URL` (for example `https://github.com/OWNER/REPO.git`, https only) is the repository whose Claude Code marketplace the installer adds, so a fork can ship its own plugin. When unset, the installer skips the plugin step.

## Telegram

Create a bot with @BotFather, put its token in `TELEGRAM_BOT_TOKEN`, restart. The bot uses long polling, so no webhook or extra port is needed.

Optional, recommended on mobile: turn on topics for the bot's private chats in @BotFather (bot settings, topics / threaded mode), and preferably disallow users from creating topics. The bot then keeps one topic for the assistant and one per project instead of a single long chat (see "Topic mode" in [docs/ARCHITECTURE.md](../docs/ARCHITECTURE.md)). It notices the change within about 5 minutes; no restart is needed.
