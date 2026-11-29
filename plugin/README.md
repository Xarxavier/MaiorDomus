# Maiordomus plugin

Skills that teach Claude Code to behave as Maiordomus when the Maiordomus agent forwards your chat messages.

## Install

```sh
claude plugin marketplace add https://github.com/<owner>/<repo>.git   # HTTPS: the owner/repo shorthand clones over SSH
claude plugin install maiordomus@maiordomus
```

## Skills

| Skill | Purpose |
|---|---|
| `maiordomus-assistant` | Chat reply style, tool boundaries, untrusted content. |
| `maiordomus-memory` | What to remember and how (types, `topic_key`, private data). |
| `maiordomus-finance` | Amounts in minor units, accounts, categories, budgets. |
| `maiordomus-notes-reminders` | Notes, and reminders with resolved dates and time zones. |
| `maiordomus-hooks` | When and how to run your local hooks safely. |

Bump `version` in `.claude-plugin/plugin.json` with every change so installed copies update.
