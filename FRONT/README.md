# Maiordomus web frontend

Static [Astro](https://astro.build) site: landing page, email-code sign-in, user panel and admin page.
It is built into `dist/` and served by the .NET Host from the same origin as the API
(see `docs/ARCHITECTURE.md` for the API contract).

## Requirements

Node.js 22.23 or newer.

## Commands

Run from `FRONT/`:

```sh
npm ci            # install dependencies from the lockfile
npm run dev       # dev server; /api is proxied to the Host at http://localhost:5180
npm run check     # astro check (TypeScript and .astro diagnostics)
npm test          # vitest unit tests (API client)
npm run build     # static build into dist/
```

For local development start the Host first (from `BACK/`):
`DB_PROVIDER=InMemory dotnet run --project Maiordomus.Host`. With no SMTP configured in
Development, sign-in codes are written to the Host log.

## Configuration

| Variable | Purpose |
|---|---|
| `PUBLIC_REPOSITORY_URL` | Source code link on the landing page (build time). Defaults to a placeholder. |

## Layout

- `src/pages/` — `index`, `login`, `app`, `admin`, `404` (built as `*.html`, no trailing slashes).
- `src/lib/api.ts` — the only API client: error envelope parsing and `msn*` code messages.
- `src/content/site.ts` — product copy and site configuration.
- `tests/` — unit tests.
