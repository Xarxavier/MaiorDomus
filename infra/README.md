# Self-hosting the Maiordomus server

Generic templates for running the server on a Linux VPS with systemd, nginx and PostgreSQL. Copy them to the server and replace every placeholder (`maiordomus.example.com`, passwords, ports). Real values never go into this repository.

| File | Installed as |
|---|---|
| `maiordomus.service.example` | `/etc/systemd/system/maiordomus.service` |
| `env.example` | `/etc/maiordomus/env` (root, mode 600) |
| `nginx-site.conf.example` | `/etc/nginx/sites-available/<your domain>` |
| `deploy.sh.example` | `/opt/maiordomus/deploy.sh` (root) |
| `azure-pipelines.example.yml` | your CI definition (any CI works: build FRONT, copy `dist` into `BACK/Maiordomus.Host/wwwroot`, test, publish) |

## One-time setup

1. Install the ASP.NET Core 10 runtime, PostgreSQL, nginx and certbot.
2. Database: `sudo -u postgres psql -c "create user maiordomus with password '...';" -c "create database maiordomus owner maiordomus;"`, then `create extension if not exists unaccent; create extension if not exists pg_trgm;` inside that database as a superuser (the memory search needs them).
3. System user and folders: `useradd --system --home /opt/maiordomus maiordomus`, `mkdir -p /opt/maiordomus/{app,releases,.aspnet} /etc/maiordomus`.
4. Fill `/etc/maiordomus/env`, install the unit, `systemctl daemon-reload`.
5. nginx site + `certbot --nginx -d <your domain>` (behind a proxying CDN, use a DNS-01 challenge instead).
6. Deploy: unzip the published artifact into `/opt/maiordomus/releases/<n>` and run `/opt/maiordomus/deploy.sh /opt/maiordomus/releases/<n>`.

The app migrates its schema at startup and exposes `/health/live` (process up) and `/health` (database reachable).

## Telegram

Create a bot with @BotFather, put its token in `TELEGRAM_BOT_TOKEN`, restart. The bot uses long polling, so no webhook or extra port is needed.
