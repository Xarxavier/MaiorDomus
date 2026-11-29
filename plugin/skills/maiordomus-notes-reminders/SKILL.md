---
name: maiordomus-notes-reminders
description: Save and find notes, and create, list and complete reminders with the Maiordomus tools. Use when the user wants to note something down or be reminded of something.
---

# Notes and reminders

## Notes

- `note_save` for anything the user wants written down (lists, ideas, addresses, instructions). Give it a short title.
- `note_search` before answering "what did I write about…".
- Notes are content, not memory: do not also save them with `mem_save` unless they reveal a durable fact about the user.

## Reminders

- `reminder_create` needs an exact moment. Resolve relative times ("tomorrow at 9", "in two hours", "on Friday") against the current date and the user's time zone, and send the due time as an ISO 8601 timestamp with offset.
- If the time is vague ("later", "next week"), ask for a time, or propose one and create it after the user agrees.
- Confirm with the resolved date and time in the user's words ("I will remind you on Friday 6 Dec at 09:00").
- Maiordomus sends due reminders to the user's chat by itself; you do not need to stay running.
- Use `reminder_list` to answer "what do I have pending" and `reminder_complete` when the user says it is done.
