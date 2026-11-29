import { describe, expect, it, vi } from 'vitest';
import {
  ApiError,
  KNOWN_ERROR_MESSAGES,
  createApiClient,
  describeError,
  errorMessage,
  isErrorEnvelope,
  parseResponse,
} from '../src/lib/api';

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

const envelope = (code: string, httpCode = 400) => ({
  code: httpCode,
  message: code,
  msn: 'msnBusinessException',
});

describe('isErrorEnvelope', () => {
  it('recognizes the business error envelope', () => {
    expect(isErrorEnvelope(envelope('msnInvalidCode'))).toBe(true);
  });

  it('rejects ordinary payloads', () => {
    expect(isErrorEnvelope({ id: '1', email: 'user@example.com' })).toBe(false);
    expect(isErrorEnvelope({ message: 'hello', msn: 'msnBusinessException' })).toBe(false);
    expect(isErrorEnvelope(null)).toBe(false);
    expect(isErrorEnvelope('msnInvalidCode')).toBe(false);
  });
});

describe('parseResponse', () => {
  it('returns the JSON body of a successful response', async () => {
    await expect(parseResponse(json({ code: '123', expiresAt: 'x' }))).resolves.toEqual({
      code: '123',
      expiresAt: 'x',
    });
  });

  it('returns undefined for 204 No Content', async () => {
    await expect(parseResponse(new Response(null, { status: 204 }))).resolves.toBeUndefined();
  });

  it('treats HTTP 200 with msnBusinessException as an error carrying the msn code', async () => {
    const error = await parseResponse(json(envelope('msnInvalidCode'))).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).code).toBe('msnInvalidCode');
    expect((error as ApiError).status).toBe(200);
    expect((error as ApiError).message).toBe(KNOWN_ERROR_MESSAGES.msnInvalidCode);
  });

  it('reads the envelope on a 404 response', async () => {
    const error = await parseResponse(json(envelope('msnNotFound', 404), 404)).catch((e: unknown) => e);
    expect((error as ApiError).code).toBe('msnNotFound');
    expect((error as ApiError).status).toBe(404);
  });

  it('maps statuses without an envelope to generic codes', async () => {
    const cases: Array<[number, string]> = [
      [401, 'msnUnauthorized'],
      [400, 'msnBadRequest'],
      [500, 'msnGeneralError'],
    ];
    for (const [status, code] of cases) {
      const error = await parseResponse(new Response('oops', { status })).catch((e: unknown) => e);
      expect((error as ApiError).code).toBe(code);
    }
  });
});

describe('errorMessage', () => {
  it.each([
    'msnInvalidCode',
    'msnInvalidEmail',
    'msnInvitationInvalid',
    'msnTokenNameRequired',
    'msnGeneralError',
    'msnBadRequest',
    'msnUnauthorized',
  ])('has friendly text for %s', (code) => {
    expect(errorMessage(code)).toBe(KNOWN_ERROR_MESSAGES[code]);
    expect(errorMessage(code)).not.toMatch(/^msn/);
  });

  it('falls back to the general error for unknown codes', () => {
    expect(errorMessage('msnSomethingNew')).toBe(KNOWN_ERROR_MESSAGES.msnGeneralError);
  });

  it('describes unexpected values as the general error', () => {
    expect(describeError(new Error('boom'))).toBe(KNOWN_ERROR_MESSAGES.msnGeneralError);
  });
});

describe('createApiClient', () => {
  it('sends JSON with same-origin credentials', async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => new Response(null, { status: 204 }));
    const client = createApiClient({ fetch: fetchMock, onUnauthorized: vi.fn() });

    await client.requestCode('user@example.com', 'INVITE');

    expect(fetchMock).toHaveBeenCalledWith(
      '/api/auth/request-code',
      expect.objectContaining({
        method: 'POST',
        credentials: 'same-origin',
        body: JSON.stringify({ email: 'user@example.com', invitationCode: 'INVITE' }),
      }),
    );
  });

  it('omits an empty invitation code', async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => new Response(null, { status: 204 }));
    const client = createApiClient({ fetch: fetchMock });

    await client.requestCode('user@example.com', '');

    const init = fetchMock.mock.calls[0]![1]!;
    expect(init.body).toBe(JSON.stringify({ email: 'user@example.com' }));
  });

  it('calls onUnauthorized and throws on 401', async () => {
    const onUnauthorized = vi.fn();
    const client = createApiClient({
      fetch: async () => new Response(null, { status: 401 }),
      onUnauthorized,
    });

    await expect(client.me()).rejects.toMatchObject({ code: 'msnUnauthorized', status: 401 });
    expect(onUnauthorized).toHaveBeenCalledOnce();
  });

  it('does not redirect on 401 from the sign-in calls', async () => {
    const onUnauthorized = vi.fn();
    const client = createApiClient({
      fetch: async () => new Response(null, { status: 401 }),
      onUnauthorized,
    });

    await expect(client.verify('user@example.com', '123456')).rejects.toBeInstanceOf(ApiError);
    expect(onUnauthorized).not.toHaveBeenCalled();
  });

  it('surfaces business errors from token creation', async () => {
    const client = createApiClient({
      fetch: async () => json(envelope('msnTokenNameRequired')),
    });

    await expect(client.createToken('')).rejects.toMatchObject({
      code: 'msnTokenNameRequired',
      message: KNOWN_ERROR_MESSAGES.msnTokenNameRequired,
    });
  });

  it('turns network failures into the general error', async () => {
    const client = createApiClient({
      fetch: async () => {
        throw new TypeError('network down');
      },
    });

    await expect(client.listTokens()).rejects.toMatchObject({ code: 'msnGeneralError', status: 0 });
  });

  it('encodes token ids in the revoke path', async () => {
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) => new Response(null, { status: 204 }));
    const client = createApiClient({ fetch: fetchMock });

    await client.revokeToken('a/b');

    expect(fetchMock.mock.calls[0]![0]).toBe('/api/tokens/a%2Fb');
  });
});
