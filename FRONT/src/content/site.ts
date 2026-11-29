// Product copy and site configuration.

const DEFAULT_REPOSITORY_URL = 'https://github.com/OWNER/REPO';

export const site = {
  name: 'Maiordomus',
  tagline: 'Your own Claude Code, one Telegram message away.',
  description:
    'Maiordomus is an open-source assistant you drive from Telegram, powered by your own Claude Code running on your own machine.',
  /** Override at build time with PUBLIC_REPOSITORY_URL. */
  repositoryUrl: import.meta.env.PUBLIC_REPOSITORY_URL || DEFAULT_REPOSITORY_URL,
  license: 'MIT',
} as const;

export const steps = [
  {
    title: 'Sign in',
    body: 'Enter your email and we send you a one-time code. No passwords to remember or leak.',
  },
  {
    title: 'Link Telegram',
    body: 'Generate a link code in your panel and open it in Telegram. Your chat is now tied to your account.',
  },
  {
    title: 'Install the agent',
    body: 'Create a personal token, give it to the small Maiordomus agent on your machine and run it. It uses the Claude Code you already have.',
  },
] as const;

export const features = [
  {
    icon: 'wallet',
    title: 'Finances & budgets',
    body: 'Track accounts and movements in plain language and set monthly budgets per category. Ask how much is left before payday.',
  },
  {
    icon: 'note',
    title: 'Notes & reminders',
    body: 'Jot down ideas and ask to be reminded. Due reminders arrive right in your Telegram chat.',
  },
  {
    icon: 'memory',
    title: 'Persistent memory',
    body: 'Decisions, preferences and facts are remembered across conversations, with history, so you never repeat yourself.',
  },
  {
    icon: 'hook',
    title: 'Local hooks you control',
    body: 'Expose your own scripts as tools. Hooks are defined and executed only on your machine, never configured from the server.',
  },
] as const;

export const privacyPoints = [
  {
    title: 'Your Claude, your machine',
    body: 'The server never runs Claude and never sees your Claude credentials. Every reply is produced by the Claude Code you are signed in to locally.',
  },
  {
    title: 'Hooks run only locally',
    body: 'A compromised server cannot make your agent run arbitrary commands: the hook list lives in a file on your computer.',
  },
  {
    title: 'Isolated per user',
    body: 'Every record is scoped to its owner in the backend. Isolation is enforced by the server, never left to the model.',
  },
  {
    title: 'Narrow tool access',
    body: 'Claude only acts through a closed list of typed tools: no shell, no file writes. Chat text is treated as untrusted input.',
  },
] as const;
