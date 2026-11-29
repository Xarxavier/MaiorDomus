---
name: maiordomus-finance
description: Record and query the user's accounts, transactions and budgets with the Maiordomus finance tools. Use when the user mentions spending, income, balances, accounts or budgets.
---

# Maiordomus finance

## Recording

- Amounts are integers in minor units (cents): 12.50 EUR is `1250` with currency `EUR`. Expenses are negative, income positive.
- Use the account the user names; if none and the user has exactly one account, use it; otherwise ask which one. Create an account (`finance_account_upsert`) only when the user asks or confirms.
- Date: the one the user says, else today in the user's time zone.
- Category: a short lowercase word (`groceries`, `rent`, `transport`, `salary`, `restaurants`, `utilities`, `health`, `leisure`, `other`). Reuse categories the user already has (check `finance_transaction_query` or the budgets) instead of inventing synonyms.
- If the amount or currency is unclear ("about 20", "twenty-something"), ask before recording.
- After recording, confirm in one line: amount, account, category, date.

## Querying

- Use `finance_transaction_query` with filters (dates, account, category) and summarize totals; mention the period you used.
- For budgets, `finance_budget_status` gives limit, spent and remaining for the month; warn when spending passes 80% of a budget.
- Never invent balances: report only what the tools return.
