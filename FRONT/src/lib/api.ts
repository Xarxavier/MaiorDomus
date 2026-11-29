// Typed client for the Maiordomus API (see docs/ARCHITECTURE.md).
// Same origin as the site: the session cookie travels with `credentials: 'same-origin'`.

export interface Me {
  id: string;
  email: string;
  displayName?: string | null;
  telegramLinked: boolean;
  isAdmin?: boolean;
  createdAt: string;
}

export interface TelegramLinkCode {
  code: string;
  deepLink: string;
  expiresAt: string;
}

export interface CreatedToken {
  id: string;
  name: string;
  token: string;
  createdAt: string;
}

export interface TokenSummary {
  id: string;
  name: string;
  createdAt: string;
  lastUsedAt?: string | null;
}

export interface CreatedInvitation {
  code: string;
  expiresAt: string;
}

/** List shape is not fixed by the contract yet; every field but `code` is optional. */
export interface InvitationSummary {
  code: string;
  email?: string | null;
  note?: string | null;
  createdAt?: string | null;
  expiresAt?: string | null;
  usedAt?: string | null;
}

export const KNOWN_ERROR_MESSAGES: Readonly<Record<string, string>> = {
  msnInvalidCode: 'That code is not valid or has expired. Request a new one and try again.',
  msnInvalidEmail: 'Please enter a valid email address.',
  msnInvitationInvalid: 'That invitation code is not valid or has already been used.',
  msnTokenNameRequired: 'Give the token a name so you can recognize it later.',
  msnTokenNameTooLong: 'That token name is too long. Use a shorter one.',
  msnTokenNotFound: 'That token no longer exists. Refresh the list.',
  msnInvitationNoteTooLong: 'That note is too long. Keep it short.',
  msnTelegramDisabled: 'Telegram is not enabled on this server yet.',
  msnTelegramUnavailable: 'Telegram could not be reached. Please try again in a moment.',
  msnGeneralError: 'Something went wrong on our side. Please try again in a moment.',
  msnBadRequest: 'The request was not valid. Check the fields and try again.',
  msnUnauthorized: 'Your session has ended. Please sign in again.',
};

/** Friendly English text for an `msn*` error code; unknown codes fall back to the general error. */
export function errorMessage(code: string): string {
  return KNOWN_ERROR_MESSAGES[code] ?? KNOWN_ERROR_MESSAGES.msnGeneralError!;
}

export class ApiError extends Error {
  readonly code: string;
  readonly status: number;

  constructor(code: string, status: number) {
    super(errorMessage(code));
    this.name = 'ApiError';
    this.code = code;
    this.status = status;
  }
}

interface ErrorEnvelope {
  code: number;
  message: string;
  msn: string;
}

/** True for `{ code, message: "msn…", msn: "msn…" }`, the server's business error envelope. */
export function isErrorEnvelope(body: unknown): body is ErrorEnvelope {
  if (typeof body !== 'object' || body === null) return false;
  const candidate = body as Record<string, unknown>;
  return (
    typeof candidate.msn === 'string' &&
    candidate.msn.startsWith('msn') &&
    typeof candidate.message === 'string' &&
    candidate.message.startsWith('msn')
  );
}

function codeForStatus(status: number): string {
  if (status === 401) return 'msnUnauthorized';
  if (status === 400 || status === 422) return 'msnBadRequest';
  return 'msnGeneralError';
}

async function readJson(response: Response): Promise<unknown> {
  const text = await response.text();
  if (text.trim() === '') return undefined;
  try {
    return JSON.parse(text) as unknown;
  } catch {
    return undefined;
  }
}

/**
 * Turns a fetch Response into data or throws ApiError.
 * HTTP 200 carrying an error envelope is an error, as is any non-2xx status.
 */
export async function parseResponse<T>(response: Response): Promise<T> {
  const body = await readJson(response);
  if (isErrorEnvelope(body)) {
    throw new ApiError(body.message, response.status);
  }
  if (!response.ok) {
    throw new ApiError(codeForStatus(response.status), response.status);
  }
  return body as T;
}

export interface ApiClientOptions {
  /** Defaults to the global fetch. */
  fetch?: typeof fetch;
  /** Called on HTTP 401 before the error is thrown (the browser default redirects to /login). */
  onUnauthorized?: () => void;
}

interface RequestOptions {
  method?: 'GET' | 'POST' | 'DELETE';
  body?: unknown;
  /** Set to false on calls where 401 is an expected answer (for example the sign-in page). */
  redirectOnUnauthorized?: boolean;
}

export function redirectToLogin(): void {
  if (typeof window === 'undefined') return;
  window.location.assign('/login?reason=session-ended');
}

export function createApiClient(options: ApiClientOptions = {}) {
  const doFetch = options.fetch ?? ((input, init) => globalThis.fetch(input, init));
  const onUnauthorized = options.onUnauthorized ?? redirectToLogin;

  async function request<T>(path: string, req: RequestOptions = {}): Promise<T> {
    const init: RequestInit = {
      method: req.method ?? 'GET',
      credentials: 'same-origin',
      headers: { Accept: 'application/json' },
    };
    if (req.body !== undefined) {
      init.headers = { Accept: 'application/json', 'Content-Type': 'application/json' };
      init.body = JSON.stringify(req.body);
    }

    let response: Response;
    try {
      response = await doFetch(path, init);
    } catch {
      throw new ApiError('msnGeneralError', 0);
    }

    if (response.status === 401 && req.redirectOnUnauthorized !== false) {
      onUnauthorized();
    }
    return parseResponse<T>(response);
  }

  return {
    request,

    // Authentication
    requestCode: (email: string, invitationCode?: string) =>
      request<void>('/api/auth/request-code', {
        method: 'POST',
        body: invitationCode ? { email, invitationCode } : { email },
        redirectOnUnauthorized: false,
      }),
    verify: (email: string, code: string) =>
      request<{ user: Me }>('/api/auth/verify', {
        method: 'POST',
        body: { email, code },
        redirectOnUnauthorized: false,
      }),
    logout: () =>
      request<void>('/api/auth/logout', { method: 'POST', redirectOnUnauthorized: false }),
    me: () => request<Me>('/api/me'),

    // Telegram
    createTelegramLinkCode: () =>
      request<TelegramLinkCode>('/api/telegram/link-code', { method: 'POST' }),
    unlinkTelegram: () => request<void>('/api/telegram/link', { method: 'DELETE' }),

    // Personal access tokens
    createToken: (name: string) =>
      request<CreatedToken>('/api/tokens', { method: 'POST', body: { name } }),
    listTokens: () => request<TokenSummary[]>('/api/tokens'),
    revokeToken: (id: string) =>
      request<void>(`/api/tokens/${encodeURIComponent(id)}`, { method: 'DELETE' }),

    // Admin
    createInvitation: (email?: string, note?: string) =>
      request<CreatedInvitation>('/api/admin/invitations', {
        method: 'POST',
        body: { ...(email ? { email } : {}), ...(note ? { note } : {}) },
      }),
    listInvitations: () => request<InvitationSummary[]>('/api/admin/invitations'),
  };
}

export type ApiClient = ReturnType<typeof createApiClient>;

/** Browser client used by the pages. */
export const api: ApiClient = createApiClient();

/** Message to show for any thrown value. */
export function describeError(error: unknown): string {
  if (error instanceof ApiError) return error.message;
  return errorMessage('msnGeneralError');
}
