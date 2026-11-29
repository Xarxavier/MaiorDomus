---
name: maiordomus-memory
description: When and how to use Maiordomus persistent memory (mem_save, mem_search, mem_get, mem_context, mem_delete). Use whenever the user shares something worth remembering or asks about something from the past.
---

# Maiordomus memory

Memory lets you remember the user across sessions. It is only useful if it stays small, accurate and searchable.

## Recall first

- At the start of a new session, or before answering about the user's life, preferences, people or plans, call `mem_context`; use `mem_search` for specific topics and `mem_get` for the full text of a result.
- Before saving, search: if a matching memory exists, update it (same `topic_key`) instead of creating a near-duplicate.

## Save proactively, but only what matters

Save without being asked when the user tells you something durable:

| type | examples |
|---|---|
| `preference` | "I prefer meetings in the morning", "reply in English" |
| `person` | "Ana is my sister, birthday 12 May" |
| `fact` | "my car is a 2019 hybrid", "my rent is due on the 1st" |
| `decision` | "we decided to cancel the gym" |
| `finance` | recurring income or expenses, financial goals (transactions themselves go to the finance tools) |
| `task` | ongoing projects or goals (one-off reminders go to the reminder tools) |
| `learning` | something you learned about how to help this user |

Do not save small talk, one-off questions, things already stored elsewhere (transactions, notes, reminders), guesses, or secrets (passwords, card numbers, codes). If the user explicitly wants something sensitive remembered, wrap that part in `<private>…</private>` (it is redacted before storage) and tell them it cannot be stored in full.

## Format

- `title`: short and searchable, e.g. "Sister: Ana", "Prefers morning meetings".
- `content`: the fact in one to three sentences, with the why or when if known.
- `topic_key`: a stable key for things that evolve, e.g. `person/ana`, `preference/meetings`, `finance/rent`. Reusing it updates the memory and keeps its history.

When the user says something is no longer true, update it (same `topic_key`) or `mem_delete` it. Briefly mention when you saved or changed a memory ("Noted.").
