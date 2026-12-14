import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

type ApiModule = typeof import('../../../src/api/api');

let api: ApiModule;

const ok = (body = '{"value":1}', status = 200, headers?: HeadersInit) =>
    new Response(body, { status, headers });

const failed = (status: number, body = '', statusText = 'Failure', headers?: HeadersInit) =>
    new Response(body, { status, statusText, headers });

const abortError = () => Object.assign(new Error('request aborted'), { name: 'AbortError' });

async function flushRetry(delay = 0) {
    await Promise.resolve();
    await vi.advanceTimersByTimeAsync(delay);
}

describe('apiFetch', () => {
    beforeEach(async () => {
        // A fresh module is the only public way to restore its private token provider to "no provider".
        vi.resetModules();
        api = await import('../../../src/api/api');
        vi.spyOn(api.telemetry, 'log').mockImplementation(() => undefined);
    });

    afterEach(() => {
        vi.clearAllTimers();
        vi.useRealTimers();
        vi.unstubAllGlobals();
        vi.restoreAllMocks();
    });

    it('sends default GET, JSON headers, and a supplied bearer token', async () => {
        const provider = vi.fn().mockResolvedValue('token');
        const fetchMock = vi.fn().mockResolvedValue(ok('{"answer":42}'));
        api.setAuthTokenProvider(provider);
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/items')).resolves.toEqual({ answer: 42 });
        expect(fetchMock).toHaveBeenCalledWith('https://api.test/items', expect.objectContaining({
            headers: { 'Content-Type': 'application/json', Authorization: 'Bearer token' },
        }));
        expect(provider).toHaveBeenCalledOnce();
    });

    it('preserves custom request options and normalizes the telemetry method', async () => {
        const fetchMock = vi.fn().mockResolvedValue(ok());
        vi.stubGlobal('fetch', fetchMock);

        await api.apiFetch('https://api.test', '/items', {
            method: 'patch', body: '{"name":"A"}', headers: { 'X-Request-Id': 'request-1' },
        });

        expect(fetchMock).toHaveBeenCalledWith('https://api.test/items', expect.objectContaining({
            method: 'patch', body: '{"name":"A"}',
            headers: { 'Content-Type': 'application/json', 'X-Request-Id': 'request-1' },
            signal: expect.any(AbortSignal) as unknown as AbortSignal,
        }));
        expect(api.telemetry.log).toHaveBeenLastCalledWith(expect.objectContaining({ method: 'PATCH' }));
    });

    it('omits Authorization when the provider returns no token or no provider is registered', async () => {
        const fetchMock = vi.fn().mockImplementation(() => Promise.resolve(ok()));
        vi.stubGlobal('fetch', fetchMock);
        await api.apiFetch('https://api.test', '/without-provider');
        api.setAuthTokenProvider(vi.fn().mockResolvedValue(null));
        await api.apiFetch('https://api.test', '/without-token');

        for (const [, init] of fetchMock.mock.calls) {
            expect((init as RequestInit).headers).toEqual({ 'Content-Type': 'application/json' });
        }
    });

    it('bounds a planning write while reading a success body and never replays it', async () => {
        vi.useFakeTimers();
        const response = new Response();
        vi.spyOn(response, 'text').mockReturnValue(new Promise(() => undefined));
        const fetchMock = vi.fn().mockResolvedValue(response);
        vi.stubGlobal('fetch', fetchMock);

        const result = api.apiFetch('https://api.test', '/lineup', { method: 'PUT' }, 100, 5, 'planning-write');
        await Promise.all([
            expect(result).rejects.toMatchObject({ status: undefined, response: expect.objectContaining({ name: 'AbortError' }) as unknown }),
            vi.advanceTimersByTimeAsync(100),
        ]);
        expect(fetchMock).toHaveBeenCalledOnce();
    });

    it('clears the planning timer when a write succeeds', async () => {
        vi.useFakeTimers();
        vi.stubGlobal('fetch', vi.fn().mockResolvedValue(ok()));

        await expect(api.apiFetch('https://api.test', '/lineup', { method: 'PUT' }, 100, 0, 'planning-write')).resolves.toEqual({ value: 1 });
        expect(vi.getTimerCount()).toBe(0);
    });

    it('turns token-provider failures into a connection error without calling fetch', async () => {
        const providerFailure = new Error('Cognito unavailable');
        api.setAuthTokenProvider(vi.fn().mockRejectedValue(providerFailure));
        const fetchMock = vi.fn();
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/items', {}, 100, 0)).rejects.toMatchObject({
            name: 'ApiError', message: 'Connection error', status: undefined, response: providerFailure,
        });
        expect(fetchMock).not.toHaveBeenCalled();
    });

    it('refreshes once after a 401 and retries the request when retry capacity permits', async () => {
        vi.spyOn(Date, 'now').mockReturnValue(1_000);
        const provider = vi.fn().mockResolvedValue('fresh-token');
        const fetchMock = vi.fn().mockResolvedValueOnce(failed(401)).mockResolvedValueOnce(ok('{"ok":true}'));
        api.setAuthTokenProvider(provider);
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/secure', {}, 100, 1)).resolves.toEqual({ ok: true });
        expect(fetchMock).toHaveBeenCalledTimes(2);
        expect(provider).toHaveBeenCalledTimes(3);
        expect(api.telemetry.log).toHaveBeenNthCalledWith(1, {
            endpoint: '/secure', method: 'GET', status: 401, durationMs: 0,
            attempt: 0, isRetry: true, error: 'Token expired, refreshing',
        });
    });

    it('records the 401 and stops before a second fetch when maxRetries is zero', async () => {
        const provider = vi.fn().mockResolvedValue('token');
        const fetchMock = vi.fn().mockResolvedValue(failed(401));
        api.setAuthTokenProvider(provider);
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/secure', {}, 100, 0)).rejects.toMatchObject({
            message: 'Max retries reached for /secure after 0 attempts', status: 401,
        });
        expect(fetchMock).toHaveBeenCalledOnce();
        expect(provider).toHaveBeenCalledTimes(2);
    });

    it('returns the original 401 without refreshing when no token provider is registered', async () => {
        const fetchMock = vi.fn().mockResolvedValue(failed(401, 'unauthorized'));
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/secure', {}, 100, 1)).rejects.toMatchObject({
            message: 'unauthorized', status: 401,
        });
        expect(fetchMock).toHaveBeenCalledOnce();
    });

    it('does not refresh again when the retried request also returns 401', async () => {
        const provider = vi.fn().mockResolvedValue('token');
        const fetchMock = vi.fn().mockImplementation(() => Promise.resolve(failed(401, 'unauthorized')));
        api.setAuthTokenProvider(provider);
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/secure', {}, 100, 2)).rejects.toMatchObject({
            message: 'unauthorized', status: 401,
        });
        expect(fetchMock).toHaveBeenCalledTimes(2);
        expect(provider).toHaveBeenCalledTimes(3);
    });

    describe.each([undefined, 'planning-write', 'strategy'] as const)('session checks with policy %s', policy => {
        it('stops a delayed 401 retry after another tab changes the Cognito account', async () => {
            vi.useFakeTimers();
            let accountMatches = true;
            const provider = vi.fn().mockResolvedValue('original-token');
            let respond!: (response: Response) => void;
            const fetchMock = vi.fn().mockReturnValueOnce(new Promise<Response>(resolve => { respond = resolve; }))
                .mockResolvedValueOnce(ok());
            api.setAuthTokenProvider(provider, () => accountMatches ? 1 : null);
            vi.stubGlobal('fetch', fetchMock);

            const result = api.apiFetch('https://api.test', '/secure', { method: 'POST' }, 100, 1, policy);
            await flushRetry();
            expect(fetchMock).toHaveBeenCalledOnce();
            accountMatches = false;
            respond(failed(401));

            await expect(result).rejects.toMatchObject({ name: 'AbortError' });
            await expect(api.apiFetch('https://api.test', '/secure', {}, 100, 1, policy)).rejects.toMatchObject({ name: 'AbortError' });
            expect(fetchMock).toHaveBeenCalledOnce();
            expect(provider).toHaveBeenCalledOnce();
        });

        it('stops an old request when login changes the session before a delayed 401', async () => {
            vi.useFakeTimers();
            let sessionVersion = 0;
            const readSessionVersion = () => sessionVersion;
            const replacementToken = vi.fn().mockResolvedValue('replacement-token');
            let respond!: (response: Response) => void;
            const fetchMock = vi.fn().mockReturnValueOnce(new Promise<Response>(resolve => { respond = resolve; }))
                .mockResolvedValueOnce(ok());
            api.setAuthTokenProvider(vi.fn().mockResolvedValue('original-token'), readSessionVersion);
            vi.stubGlobal('fetch', fetchMock);

            const result = api.apiFetch('https://api.test', '/secure', { method: 'POST' }, 100, 1, policy);
            await flushRetry();
            expect(fetchMock).toHaveBeenCalledOnce();

            sessionVersion++;
            api.setAuthTokenProvider(replacementToken, readSessionVersion);
            respond(failed(401));

            await expect(result).rejects.toMatchObject({ name: 'AbortError' });
            expect(fetchMock).toHaveBeenCalledOnce();
            expect(replacementToken).not.toHaveBeenCalled();
            expect(api.telemetry.log).not.toHaveBeenCalled();
        });

        it('stops a retry when logout happens while its token is being fetched', async () => {
            vi.useFakeTimers();
            let sessionVersion = 0;
            let provideRetryToken!: (token: string | null) => void;
            const retryToken = new Promise<string | null>(resolve => { provideRetryToken = resolve; });
            const provider = vi.fn().mockResolvedValue('refreshed-token').mockResolvedValueOnce('expired-token');
            if (policy !== 'planning-write') provider.mockResolvedValueOnce('refreshed-token');
            provider.mockReturnValue(retryToken);
            const fetchMock = vi.fn().mockResolvedValueOnce(failed(401)).mockResolvedValueOnce(ok());
            api.setAuthTokenProvider(provider, () => sessionVersion);
            vi.stubGlobal('fetch', fetchMock);

            const result = api.apiFetch('https://api.test', '/secure', { method: 'POST' }, 100, 1, policy);
            await flushRetry();
            expect(fetchMock).toHaveBeenCalledOnce();
            expect(provider).toHaveBeenCalledTimes(policy === 'planning-write' ? 2 : 3);

            sessionVersion++;
            provideRetryToken(null);

            await expect(result).rejects.toMatchObject({ name: 'AbortError' });
            expect(fetchMock).toHaveBeenCalledOnce();
        });

        it('retries a 401 with a refreshed token within the same session', async () => {
            const provider = vi.fn().mockResolvedValue('refreshed-token').mockResolvedValueOnce('expired-token');
            const fetchMock = vi.fn().mockResolvedValueOnce(failed(401)).mockResolvedValueOnce(ok());
            api.setAuthTokenProvider(provider, () => 1);
            vi.stubGlobal('fetch', fetchMock);

            await expect(api.apiFetch('https://api.test', '/secure', { method: 'POST' }, 100, 1, policy)).resolves.toEqual({ value: 1 });
            expect(fetchMock).toHaveBeenCalledTimes(2);
            expect(fetchMock).toHaveBeenNthCalledWith(2, 'https://api.test/secure', expect.objectContaining({
                headers: { 'Content-Type': 'application/json', Authorization: 'Bearer refreshed-token' },
            }));
        });
    });

    it.each([undefined, 'strategy'] as const)('stops a scheduled server retry after logout with policy %s', async policy => {
        vi.useFakeTimers();
        let sessionVersion = 0;
        const provider = vi.fn().mockResolvedValue('original-token');
        const fetchMock = vi.fn().mockResolvedValueOnce(failed(503, 'busy', 'Failure', { 'Retry-After': '1' }))
            .mockResolvedValueOnce(ok());
        api.setAuthTokenProvider(provider, () => sessionVersion);
        vi.stubGlobal('fetch', fetchMock);

        const result = api.apiFetch('https://api.test', '/secure', {}, 100, 1, policy);
        const stopped = expect(result).rejects.toMatchObject({ name: 'AbortError' });
        await flushRetry();
        expect(fetchMock).toHaveBeenCalledOnce();

        sessionVersion++;
        await flushRetry(1_000);

        await stopped;
        expect(fetchMock).toHaveBeenCalledOnce();
        expect(provider).toHaveBeenCalledOnce();
    });

    it('parses JSON, maps an empty successful body to an object, and reports malformed JSON exactly', async () => {
        const fetchMock = vi.fn()
            .mockResolvedValueOnce(ok('{"name":"Ada"}'))
            .mockResolvedValueOnce(new Response(null, { status: 204 }))
            .mockResolvedValueOnce(ok('{bad json'));
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/json')).resolves.toEqual({ name: 'Ada' });
        await expect(api.apiFetch('https://api.test', '/empty')).resolves.toEqual({});
        const malformed = api.apiFetch('https://api.test', '/bad');
        await expect(malformed).rejects.toMatchObject({
            name: 'ApiError', status: 200, response: '{bad json',
        });
        await expect(malformed).rejects.toThrow(/^Invalid JSON response: /);
    });

    it('preserves structured, plain, empty, and malformed HTTP error details', async () => {
        const fetchMock = vi.fn()
            .mockResolvedValueOnce(failed(422, '{"error":"Invalid player","errors":["name is required"]}'))
            .mockResolvedValueOnce(failed(400, 'Plain response'))
            .mockResolvedValueOnce(failed(500, '', 'Server Error'))
            .mockResolvedValueOnce(failed(400, '{not-json'));
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/structured', {}, 100, 0)).rejects.toMatchObject({
            name: 'ApiError', message: 'Invalid player', status: 422,
            response: '{"error":"Invalid player","errors":["name is required"]}', errors: ['name is required'],
        });
        await expect(api.apiFetch('https://api.test', '/plain', {}, 100, 0)).rejects.toMatchObject({
            message: 'Plain response', status: 400, response: 'Plain response', errors: undefined,
        });
        await expect(api.apiFetch('https://api.test', '/empty', {}, 100, 0)).rejects.toMatchObject({
            message: 'Failed to fetch /empty: 500 Server Error', status: 500, response: '', errors: undefined,
        });
        await expect(api.apiFetch('https://api.test', '/malformed', {}, 100, 0)).rejects.toMatchObject({
            message: '{not-json', status: 400, response: '{not-json', errors: undefined,
        });
    });

    it.each([429, 502, 503, 504])('retries HTTP %i and recovers', async (status) => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0);
        const fetchMock = vi.fn().mockResolvedValueOnce(failed(status)).mockResolvedValueOnce(ok('{"recovered":true}'));
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/retry', {}, 100, 1);
        await flushRetry();
        await expect(request).resolves.toEqual({ recovered: true });
        expect(fetchMock).toHaveBeenCalledTimes(2);
    });

    it('does not retry a non-retryable HTTP status', async () => {
        vi.spyOn(Date, 'now').mockReturnValue(1_000);
        const fetchMock = vi.fn().mockResolvedValue(failed(418, 'short and stout'));
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/teapot', {}, 100, 3)).rejects.toMatchObject({ status: 418 });
        expect(fetchMock).toHaveBeenCalledOnce();
        expect(api.telemetry.log).toHaveBeenCalledExactlyOnceWith({
            endpoint: '/teapot', method: 'GET', status: 418, durationMs: 0,
            attempt: 0, error: 'short and stout',
        });
    });

    it('exhausts retryable HTTP responses at the maxRetries boundary', async () => {
        // A zero Retry-After keeps this boundary test independent of fake-timer promise scheduling.
        const fetchMock = vi.fn().mockImplementation(() =>
            Promise.resolve(failed(503, 'unavailable', 'Failure', { 'Retry-After': '0' }))
        );
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/retry', {}, 100, 2)).rejects.toMatchObject({
            message: 'unavailable', status: 503, response: 'unavailable',
        });
        expect(fetchMock).toHaveBeenCalledTimes(3);
    });

    it.each([
        ['numeric', { 'Retry-After': '2' }, 2_000],
        ['zero', { 'Retry-After': '0' }, 0],
        ['future date', { 'Retry-After': 'Wed, 01 Jan 2025 00:00:02 GMT' }, 2_000],
        ['past date', { 'Retry-After': 'Tue, 31 Dec 2024 23:59:58 GMT' }, 0],
        ['malformed', { 'Retry-After': 'later' }, 250],
        ['missing', undefined, 250],
    ] as const)('uses %s Retry-After handling before the retry', async (_kind, headers, delay) => {
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-01-01T00:00:00Z'));
        vi.spyOn(Math, 'random').mockReturnValue(0.5);
        const fetchMock = vi.fn().mockResolvedValueOnce(failed(429, '', 'Too Many Requests', headers)).mockResolvedValueOnce(ok());
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/rate-limited', {}, 9_999, 1);
        await Promise.resolve();
        if (delay > 0) {
            await vi.advanceTimersByTimeAsync(delay - 1);
            expect(fetchMock).toHaveBeenCalledOnce();
            await vi.advanceTimersByTimeAsync(1);
        } else {
            await vi.advanceTimersByTimeAsync(0);
        }
        await expect(request).resolves.toEqual({ value: 1 });
        expect(fetchMock).toHaveBeenCalledTimes(2);
    });

    it('reports timeout retries with their timeout category', async () => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0);
        vi.spyOn(Date, 'now').mockReturnValue(1_000);
        const fetchMock = vi.fn().mockRejectedValueOnce(abortError()).mockResolvedValueOnce(ok());
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/timeout-retry', {}, 100, 1);
        await vi.advanceTimersToNextTimerAsync();
        await expect(request).resolves.toEqual({ value: 1 });
        expect(api.telemetry.log).toHaveBeenNthCalledWith(1, {
            endpoint: '/timeout-retry', method: 'GET', durationMs: 0,
            attempt: 0, isRetry: true, error: 'Timeout. Retrying in 0ms',
        });
    });

    it('uses deterministic full-jitter backoff when Retry-After is unavailable', async () => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0.5);
        const fetchMock = vi.fn().mockResolvedValueOnce(failed(503)).mockResolvedValueOnce(ok());
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/jitter', {}, 9_999, 1);
        await Promise.resolve();
        await vi.advanceTimersByTimeAsync(249);
        expect(fetchMock).toHaveBeenCalledOnce();
        await vi.advanceTimersByTimeAsync(1);
        await expect(request).resolves.toEqual({ value: 1 });
    });

    it('doubles the jitter ceiling for the second retry', async () => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0.5);
        const fetchMock = vi.fn().mockResolvedValueOnce(failed(503)).mockResolvedValueOnce(failed(503)).mockResolvedValueOnce(ok());
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/jitter-growth', {}, 9_999, 2);
        await vi.advanceTimersByTimeAsync(250);
        expect(fetchMock).toHaveBeenCalledTimes(2);
        await vi.advanceTimersByTimeAsync(499);
        expect(fetchMock).toHaveBeenCalledTimes(2);
        await vi.advanceTimersByTimeAsync(1);
        await expect(request).resolves.toEqual({ value: 1 });
        expect(fetchMock).toHaveBeenCalledTimes(3);
    });

    it.each([
        ['numeric values with trailing text', { 'Retry-After': '2s' }, 250],
        ['numeric values with leading text', { 'Retry-After': 'x2' }, 250],
        ['multi-digit numeric values', { 'Retry-After': '20' }, 20_000],
    ] as const)('keeps the Retry-After numeric grammar strict for %s', async (_kind, headers, delay) => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0.5);
        const fetchMock = vi.fn().mockResolvedValueOnce(failed(429, '', 'Too Many Requests', headers)).mockResolvedValueOnce(ok());
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/retry-after-grammar', {}, 9_999, 1);
        await Promise.resolve();
        await vi.advanceTimersByTimeAsync(delay - 1);
        expect(fetchMock).toHaveBeenCalledOnce();
        await vi.advanceTimersByTimeAsync(1);
        await expect(request).resolves.toEqual({ value: 1 });
        expect(fetchMock).toHaveBeenCalledTimes(2);
    });

    it('uses the GET default and an exact successful telemetry event', async () => {
        vi.spyOn(Date, 'now').mockReturnValueOnce(1_000).mockReturnValueOnce(1_015);
        const fetchMock = vi.fn().mockResolvedValue(ok('{"ok":true}'));
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/default-method')).resolves.toEqual({ ok: true });
        expect(api.telemetry.log).toHaveBeenCalledExactlyOnceWith({
            endpoint: '/default-method', method: 'GET', status: 200, durationMs: 15, attempt: 0,
        });
    });

    it('records exact retry telemetry fields for HTTP and network retries', async () => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0);
        vi.spyOn(Date, 'now').mockReturnValue(1_000);
        const fetchMock = vi.fn()
            .mockResolvedValueOnce(failed(503))
            .mockRejectedValueOnce(new TypeError('offline'))
            .mockResolvedValueOnce(ok());
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/telemetry-retry', {}, 100, 2);
        await vi.advanceTimersToNextTimerAsync();
        await vi.advanceTimersToNextTimerAsync();
        await expect(request).resolves.toEqual({ value: 1 });

        expect(api.telemetry.log).toHaveBeenNthCalledWith(1, {
            endpoint: '/telemetry-retry', method: 'GET', status: 503, durationMs: 0,
            attempt: 0, isRetry: true, error: 'Retrying in 0ms',
        });
        expect(api.telemetry.log).toHaveBeenNthCalledWith(2, {
            endpoint: '/telemetry-retry', method: 'GET', durationMs: 0,
            attempt: 1, isRetry: true, error: 'Network error. Retrying in 0ms',
        });
        expect(api.telemetry.log).toHaveBeenNthCalledWith(3, {
            endpoint: '/telemetry-retry', method: 'GET', status: 200, durationMs: 0, attempt: 2,
        });
    });

    it.each([
        ['AbortError', abortError],
        ['TypeError', () => new TypeError('network down')],
    ])('retries a %s and recovers', async (_name, makeError) => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0);
        const fetchMock = vi.fn().mockRejectedValueOnce(makeError()).mockResolvedValueOnce(ok('{"ok":true}'));
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/network', {}, 100, 1);
        await flushRetry();
        await expect(request).resolves.toEqual({ ok: true });
        expect(fetchMock).toHaveBeenCalledTimes(2);
    });

    it('reports a terminal AbortError as a timeout and retains its original cause', async () => {
        vi.spyOn(Date, 'now').mockReturnValue(1_000);
        const aborted = abortError();
        const fetchMock = vi.fn().mockRejectedValue(aborted);
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/timeout', {}, 100, 0)).rejects.toMatchObject({
            name: 'ApiError', message: 'Request timed out after 100ms', status: undefined, response: aborted,
        });
        expect(fetchMock).toHaveBeenCalledOnce();
        expect(api.telemetry.log).toHaveBeenCalledExactlyOnceWith({
            endpoint: '/timeout', method: 'GET', durationMs: 0,
            attempt: 0, error: 'request aborted',
        });
    });

    it('exhausts retryable network failures, but converts unrelated failures without retrying', async () => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0);
        const network = new TypeError('offline');
        const unrelated = new RangeError('bad range');
        const fetchMock = vi.fn().mockRejectedValueOnce(network).mockRejectedValueOnce(network).mockRejectedValueOnce(unrelated);
        vi.stubGlobal('fetch', fetchMock);

        const retrying = api.apiFetch('https://api.test', '/network', {}, 100, 1);
        const retryingRejection = expect(retrying).rejects.toMatchObject({
            message: 'Connection error', status: undefined, response: network,
        });
        await flushRetry();
        await retryingRejection;
        await expect(api.apiFetch('https://api.test', '/unrelated', {}, 100, 3)).rejects.toMatchObject({
            message: 'Connection error', status: undefined, response: unrelated,
        });
        expect(fetchMock).toHaveBeenCalledTimes(3);
    });

    it('retains the most recent HTTP status and the final network cause across mixed failures', async () => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0);
        const network = new TypeError('connection reset');
        const fetchMock = vi.fn().mockResolvedValueOnce(failed(503)).mockRejectedValueOnce(network);
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/mixed', {}, 100, 1);
        const rejection = expect(request).rejects.toMatchObject({
            message: 'Connection error', status: 503, response: network,
        });
        await flushRetry();
        await rejection;
    });

    it('clears completed attempt abort timers and keeps retry sleep separate from the next request timeout', async () => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0.5);
        let firstSignal: AbortSignal | null | undefined;
        const fetchMock = vi.fn()
            .mockImplementationOnce((_url: RequestInfo | URL, init?: RequestInit) => {
                firstSignal = init?.signal;
                return Promise.resolve(failed(503));
            })
            .mockResolvedValueOnce(ok());
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/timers', {}, 100, 1);
        await Promise.resolve();
        await vi.advanceTimersByTimeAsync(100);
        expect(fetchMock).toHaveBeenCalledOnce();
        expect(firstSignal).toBeInstanceOf(AbortSignal);
        expect(firstSignal?.aborted).toBe(false);
        await vi.advanceTimersByTimeAsync(150);
        await expect(request).resolves.toEqual({ value: 1 });
        expect(vi.getTimerCount()).toBe(0);
    });

    it('clears the failed attempt abort timer before waiting to retry', async () => {
        vi.useFakeTimers();
        vi.spyOn(Math, 'random').mockReturnValue(0.5);
        let firstSignal: AbortSignal | null | undefined;
        const fetchMock = vi.fn()
            .mockImplementationOnce((_url: RequestInfo | URL, init?: RequestInit) => {
                firstSignal = init?.signal;
                return Promise.reject(new TypeError('offline'));
            })
            .mockResolvedValueOnce(ok());
        vi.stubGlobal('fetch', fetchMock);

        const request = api.apiFetch('https://api.test', '/failed-timer', {}, 100, 1);
        await vi.advanceTimersByTimeAsync(100);
        expect(fetchMock).toHaveBeenCalledOnce();
        expect(firstSignal).toBeInstanceOf(AbortSignal);
        expect(firstSignal?.aborted).toBe(false);
        await vi.advanceTimersByTimeAsync(150);
        await expect(request).resolves.toEqual({ value: 1 });
        expect(vi.getTimerCount()).toBe(0);
    });

    it('emits structured telemetry without depending on console formatting', async () => {
        const consoleLog = vi.spyOn(console, 'log').mockImplementation(() => { throw new Error('console must not be used'); });
        const fetchMock = vi.fn().mockResolvedValue(ok('{"ok":true}'));
        vi.stubGlobal('fetch', fetchMock);

        await expect(api.apiFetch('https://api.test', '/telemetry', { method: 'post' })).resolves.toEqual({ ok: true });
        expect(consoleLog).not.toHaveBeenCalled();
        expect(api.telemetry.log).toHaveBeenCalledWith(expect.objectContaining({
            endpoint: '/telemetry', method: 'POST', status: 200, attempt: 0, durationMs: expect.any(Number) as unknown as number,
        }));
    });
});

describe('API telemetry console formatting', () => {
    afterEach(() => { vi.restoreAllMocks(); });

    it.each([
        { error: undefined, icon: '✅' },
        { error: 'Invalid JSON response', icon: '❌' },
    ])('shows $icon for HTTP 200 with error $error', async ({ error, icon }) => {
        const { telemetry } = await import('../../../src/api/api');
        const log = vi.spyOn(console, 'log').mockImplementation(() => undefined);

        telemetry.log({ endpoint: '/strategy', method: 'GET', status: 200, durationMs: 12, attempt: 0, error });

        const details = error ? `Error: ${error}` : '';
        expect(log).toHaveBeenCalledExactlyOnceWith(
            `[API Telemetry] ${icon} GET /strategy | Status: 200 | Duration: 12ms | Attempt: 1 | ${details}`,
        );
    });
});

describe('Strategy polling', () => {
    beforeEach(async () => {
        vi.resetModules();
        api = await import('../../../src/api/api');
        vi.useFakeTimers();
        vi.stubGlobal('fetch', vi.fn());
        vi.spyOn(api.telemetry, 'log').mockImplementation(() => undefined);
        api.setAuthTokenProvider(vi.fn().mockResolvedValue(null));
    });
    afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

    it('waits for Retry-After after a pending response before the next GET', async () => {
        const fetchMock = vi.mocked(fetch);
        fetchMock.mockResolvedValueOnce(new Response('{"code":"strategy_refresh_in_progress"}', { status: 202, headers: { 'Retry-After': '2' } }))
            .mockResolvedValueOnce(new Response('{"value":1}', { status: 200 }));
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        await vi.advanceTimersByTimeAsync(1999);
        expect(fetchMock).toHaveBeenCalledTimes(1);
        await vi.advanceTimersByTimeAsync(1);
        await expect(result).resolves.toEqual({ value: 1 });
        expect(fetchMock).toHaveBeenCalledTimes(2);
        expect(vi.getTimerCount()).toBe(0);
    });

    it('cancels a retry wait without issuing another request', async () => {
        vi.mocked(fetch).mockResolvedValue(new Response('timeout', { status: 504 }));
        const controller = new AbortController();
        const result = api.apiFetch('https://api.test', '/strategy', { signal: controller.signal }, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ name: 'AbortError' });
        await vi.advanceTimersByTimeAsync(1);
        controller.abort();
        await rejection;
        await vi.advanceTimersByTimeAsync(15_000);
        expect(fetch).toHaveBeenCalledTimes(1);
        expect(vi.getTimerCount()).toBe(0);
    });

    it('returns terminal error details without retrying', async () => {
        vi.mocked(fetch).mockResolvedValue(new Response('{"message":"missing","request_id":"abc"}', { status: 404 }));
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toMatchObject({ status: 404, message: 'missing', response: '{"message":"missing","request_id":"abc"}' });
        expect(fetch).toHaveBeenCalledTimes(1);
    });

    it.each([
        { name: 'interrupted', readBody: () => Promise.reject(new TypeError('connection lost')) },
        { name: 'stalled', readBody: () => new Promise<string>(() => undefined) },
    ])('keeps a terminal 404 when its body is $name', async ({ readBody }) => {
        const response = new Response('', { status: 404 });
        vi.spyOn(response, 'text').mockImplementation(readBody);
        vi.mocked(fetch).mockResolvedValue(response);

        const error = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')
            .catch((failure: unknown) => failure);
        await vi.advanceTimersByTimeAsync(120_000);

        expect(await error).toMatchObject({ status: 404, message: 'Strategy selection not found' });
        expect(fetch).toHaveBeenCalledOnce();
        expect(api.telemetry.log).not.toHaveBeenCalled();
        expect(vi.getTimerCount()).toBe(0);
    });

    it('preserves caller cancellation while reading a 404 body', async () => {
        const response = new Response('', { status: 404 });
        const readBody = vi.spyOn(response, 'text').mockImplementation(() => new Promise<string>(() => undefined));
        vi.mocked(fetch).mockResolvedValue(response);
        const controller = new AbortController();

        const error = api.apiFetch('https://api.test', '/strategy', { signal: controller.signal }, 100, 0, 'strategy')
            .catch((failure: unknown) => failure);
        await vi.advanceTimersByTimeAsync(0);
        expect(readBody).toHaveBeenCalledOnce();
        controller.abort();

        expect(await error).toMatchObject({ name: 'AbortError' });
        expect(fetch).toHaveBeenCalledOnce();
        expect(api.telemetry.log).not.toHaveBeenCalled();
        expect(vi.getTimerCount()).toBe(0);
    });

    it('retries an interrupted successful response body', async () => {
        const response = new Response('', { status: 200 });
        vi.spyOn(response, 'text').mockRejectedValue(new TypeError('connection lost'));
        vi.mocked(fetch).mockResolvedValueOnce(response)
            .mockResolvedValueOnce(new Response('{"value":1}', { status: 200 }));

        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        await vi.advanceTimersByTimeAsync(15_000);

        await expect(result).resolves.toEqual({ value: 1 });
        expect(fetch).toHaveBeenCalledTimes(2);
        expect(api.telemetry.log).not.toHaveBeenCalled();
        expect(vi.getTimerCount()).toBe(0);
    });

    it('uses a 15 second fallback and preserves the final 504 after three attempts', async () => {
        vi.mocked(fetch).mockImplementation(() => Promise.resolve(new Response('gateway timeout', { status: 504 })));
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ status: 504, response: 'gateway timeout' });
        await vi.advanceTimersByTimeAsync(29_999);
        expect(fetch).toHaveBeenCalledTimes(2);
        await vi.advanceTimersByTimeAsync(1);
        await rejection;
        expect(fetch).toHaveBeenCalledTimes(3);
        expect(vi.getTimerCount()).toBe(0);
    });

    it('aborts each slow request before a sequential retry', async () => {
        const signals: AbortSignal[] = [];
        vi.mocked(fetch).mockImplementation((_url, init) => {
            if (init?.signal) signals.push(init.signal);
            return new Promise<Response>(() => undefined);
        });
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ message: 'Strategy request timed out' });
        await vi.advanceTimersByTimeAsync(35_000);
        expect(signals[0].aborted).toBe(true);
        expect(fetch).toHaveBeenCalledTimes(1);
        await vi.advanceTimersByTimeAsync(50_000);
        expect(signals[1].aborted).toBe(true);
        await vi.advanceTimersByTimeAsync(35_000);
        await rejection;
        expect(fetch).toHaveBeenCalledTimes(3);
        expect(signals[2].aborted).toBe(true);
        expect(vi.getTimerCount()).toBe(0);
    });

    it('refreshes authentication once within the attempt limit', async () => {
        const token = vi.fn().mockResolvedValue('token');
        api.setAuthTokenProvider(token);
        vi.mocked(fetch).mockResolvedValueOnce(new Response('unauthorized', { status: 401 }))
            .mockResolvedValueOnce(new Response('{"value":1}', { status: 200 }));
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).resolves.toEqual({ value: 1 });
        expect(fetch).toHaveBeenCalledTimes(2);
        expect(token).toHaveBeenCalledTimes(3);
        expect(vi.mocked(fetch).mock.calls[1][1]?.headers).toMatchObject({ Authorization: 'Bearer token' });
    });

    it('aborts an active request immediately on caller cancellation', async () => {
        let signal: AbortSignal | null | undefined;
        vi.mocked(fetch).mockImplementation((_url, options) => { signal = options?.signal; return new Promise<Response>(() => undefined); });
        const controller = new AbortController();
        const result = api.apiFetch('https://api.test', '/strategy', { signal: controller.signal }, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ name: 'AbortError' });
        await vi.advanceTimersByTimeAsync(1);
        controller.abort();
        await rejection;
        expect(signal?.aborted).toBe(true);
        expect(fetch).toHaveBeenCalledTimes(1);
        expect(vi.getTimerCount()).toBe(0);
    });

    it('does not retry malformed JSON from a successful response', async () => {
        vi.mocked(fetch).mockResolvedValue(new Response('{bad', { status: 200 }));
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toMatchObject({ status: 200, response: '{bad' });
        expect(fetch).toHaveBeenCalledTimes(1);
    });

    it('does not wait past the total deadline for a server retry hint', async () => {
        vi.mocked(fetch).mockResolvedValue(new Response('busy', { status: 503, headers: { 'Retry-After': '120' } }));
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toMatchObject({ status: 503, response: 'busy' });
        expect(fetch).toHaveBeenCalledTimes(1);
        expect(vi.getTimerCount()).toBe(0);
    });

    it('retries a network failure after the fallback delay and preserves a final network error', async () => {
        const offline = new TypeError('offline');
        vi.mocked(fetch).mockRejectedValue(offline);
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ message: 'Connection error', response: offline });
        await vi.advanceTimersByTimeAsync(30_000);
        await rejection;
        expect(fetch).toHaveBeenCalledTimes(3);
    });

    it('preserves an empty terminal server response and its status', async () => {
        vi.mocked(fetch).mockResolvedValue(new Response(null, { status: 500, statusText: 'Server Error' }));
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toMatchObject({ status: 500, message: 'Failed to fetch /strategy: 500 Server Error', response: '' });
        expect(fetch).toHaveBeenCalledTimes(1);
    });

    it('ends with the second 401 without another refresh', async () => {
        const token = vi.fn().mockResolvedValue('token');
        api.setAuthTokenProvider(token);
        vi.mocked(fetch).mockImplementation(() => Promise.resolve(new Response('unauthorized', { status: 401 })));
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toMatchObject({ status: 401, message: 'unauthorized' });
        expect(fetch).toHaveBeenCalledTimes(2);
        expect(token).toHaveBeenCalledTimes(3);
    });

    it('does not call the token provider or fetch if already cancelled', async () => {
        const token = vi.fn().mockResolvedValue('token');
        api.setAuthTokenProvider(token);
        const controller = new AbortController();
        controller.abort();
        await expect(api.apiFetch('https://api.test', '/strategy', { signal: controller.signal }, 100, 0, 'strategy')).rejects.toMatchObject({ name: 'AbortError' });
        expect(fetch).not.toHaveBeenCalled();
        expect(token).not.toHaveBeenCalled();
    });

    it('accounts for elapsed time before applying a retry hint', async () => {
        vi.mocked(fetch).mockImplementation(async () => {
            await new Promise(resolve => setTimeout(resolve, 30_000));
            return new Response('busy', { status: 503, headers: { 'Retry-After': '91' } });
        });
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ status: 503, response: 'busy' });
        await vi.advanceTimersByTimeAsync(30_000);
        await rejection;
        expect(fetch).toHaveBeenCalledTimes(1);
    });

    it('passes custom headers and a null token to Strategy fetch', async () => {
        api.setAuthTokenProvider(vi.fn().mockResolvedValue(null));
        vi.mocked(fetch).mockResolvedValue(new Response('{"value":1}', { status: 200 }));
        await api.apiFetch('https://api.test', '/strategy?x=1', { headers: { 'X-Test': 'yes' } }, 100, 0, 'strategy');
        expect(fetch).toHaveBeenCalledWith('https://api.test/strategy?x=1', expect.objectContaining({ headers: { 'Content-Type': 'application/json', 'X-Test': 'yes' } }));
    });

    it('propagates unexpected fetch errors without retrying', async () => {
        const error = new RangeError('unexpected');
        vi.mocked(fetch).mockRejectedValue(error);
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toBe(error);
        expect(fetch).toHaveBeenCalledTimes(1);
    });

    it('preserves caller cancellation during the final active attempt', async () => {
        vi.mocked(fetch).mockResolvedValueOnce(new Response('busy', { status: 503, headers: { 'Retry-After': '0' } }))
            .mockResolvedValueOnce(new Response('busy', { status: 503, headers: { 'Retry-After': '0' } }))
            .mockImplementationOnce(() => new Promise<Response>(() => undefined));
        const controller = new AbortController();
        const result = api.apiFetch('https://api.test', '/strategy', { signal: controller.signal }, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ name: 'AbortError' });
        await vi.advanceTimersByTimeAsync(1);
        expect(fetch).toHaveBeenCalledTimes(3);
        controller.abort();
        await rejection;
        expect(vi.getTimerCount()).toBe(0);
    });

    it('honours cancellation triggered synchronously by the token provider', async () => {
        const controller = new AbortController();
        api.setAuthTokenProvider(() => { controller.abort(); return new Promise<string | null>(() => undefined); });
        await expect(api.apiFetch('https://api.test', '/strategy', { signal: controller.signal }, 100, 0, 'strategy')).rejects.toMatchObject({ name: 'AbortError' });
        expect(fetch).not.toHaveBeenCalled();
        expect(vi.getTimerCount()).toBe(0);
    });

    it('refreshes authentication after a pending response within the three-attempt limit', async () => {
        const token = vi.fn().mockResolvedValue('token');
        api.setAuthTokenProvider(token);
        vi.mocked(fetch).mockResolvedValueOnce(new Response('pending', { status: 202, headers: { 'Retry-After': '0' } }))
            .mockResolvedValueOnce(new Response('unauthorized', { status: 401 }))
            .mockResolvedValueOnce(new Response('{"value":1}', { status: 200 }));
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        const outcome = expect(result).resolves.toEqual({ value: 1 });
        await vi.advanceTimersByTimeAsync(0);
        await outcome;
        expect(fetch).toHaveBeenCalledTimes(3);
        expect(token).toHaveBeenCalledTimes(4);
    });

    it('preserves a final 401 without refreshing when no GET remains', async () => {
        const token = vi.fn().mockResolvedValue('token');
        api.setAuthTokenProvider(token);
        vi.mocked(fetch).mockResolvedValueOnce(new Response('pending', { status: 202, headers: { 'Retry-After': '0' } }))
            .mockResolvedValueOnce(new Response('pending', { status: 202, headers: { 'Retry-After': '0' } }))
            .mockResolvedValueOnce(new Response('unauthorized', { status: 401 }));
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ status: 401, response: 'unauthorized' });
        await vi.advanceTimersByTimeAsync(1);
        await rejection;
        expect(fetch).toHaveBeenCalledTimes(3);
        expect(token).toHaveBeenCalledTimes(3);
    });

    it('allows Strategy calls with no registered token provider', async () => {
        vi.resetModules();
        const freshApi = await import('../../../src/api/api');
        vi.spyOn(freshApi.telemetry, 'log').mockImplementation(() => undefined);
        vi.mocked(fetch).mockResolvedValue(new Response('{"value":1}', { status: 200 }));
        await expect(freshApi.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).resolves.toEqual({ value: 1 });
        expect(fetch).toHaveBeenCalledTimes(1);
    });

    it.each([null, 'unexpected'])('preserves an unexpected non-Error rejection %#', async error => {
        vi.mocked(fetch).mockRejectedValue(error);
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toBe(error);
        expect(fetch).toHaveBeenCalledTimes(1);
    });

    it('removes the caller abort listener after a successful request', async () => {
        const controller = new AbortController();
        const remove = vi.spyOn(controller.signal, 'removeEventListener');
        vi.mocked(fetch).mockResolvedValue(new Response('{"value":1}', { status: 200 }));
        await api.apiFetch('https://api.test', '/strategy', { signal: controller.signal }, 100, 0, 'strategy');
        expect(remove).toHaveBeenCalledWith('abort', expect.any(Function));
    });

    it('reports no telemetry for pending responses, successful retries or client errors', async () => {
        vi.mocked(fetch).mockResolvedValueOnce(new Response('pending', { status: 202, headers: { 'Retry-After': '0' } }))
            .mockResolvedValueOnce(new Response('{"value":1}', { status: 200 }))
            .mockResolvedValueOnce(new Response('bad request', { status: 400 }));
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        const outcome = expect(result).resolves.toEqual({ value: 1 });
        await vi.advanceTimersByTimeAsync(0);
        await outcome;
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toMatchObject({ status: 400 });
        expect(api.telemetry.log).not.toHaveBeenCalled();
    });

    it('reports a terminal runtime failure once with its status', async () => {
        vi.mocked(fetch).mockResolvedValue(new Response('server failed', { status: 500 }));
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toMatchObject({ status: 500 });
        expect(api.telemetry.log).toHaveBeenCalledOnce();
        expect(api.telemetry.log).toHaveBeenCalledWith(expect.objectContaining({ endpoint: '/strategy', status: 500, error: 'server failed' }));
    });

    it('reports invalid successful JSON and non-Error runtime failures', async () => {
        vi.mocked(fetch).mockResolvedValueOnce(new Response('{bad', { status: 200 })).mockRejectedValueOnce('unexpected');
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toMatchObject({ status: 200 });
        await expect(api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy')).rejects.toBe('unexpected');
        expect(api.telemetry.log).toHaveBeenCalledWith(expect.objectContaining({ status: 200, error: 'Invalid JSON response' }));
        expect(api.telemetry.log).toHaveBeenCalledWith(expect.objectContaining({ status: undefined, error: 'Strategy request failed' }));
    });

    it('does not report caller cancellation as a runtime failure', async () => {
        const controller = new AbortController();
        controller.abort();
        await expect(api.apiFetch('https://api.test', '/strategy', { signal: controller.signal }, 100, 0, 'strategy')).rejects.toMatchObject({ name: 'AbortError' });
        expect(api.telemetry.log).not.toHaveBeenCalled();
    });

    it('records elapsed time for a terminal runtime failure', async () => {
        vi.setSystemTime(1000);
        vi.mocked(fetch).mockImplementation(async () => { await new Promise(resolve => setTimeout(resolve, 500)); return new Response('server failed', { status: 500 }); });
        const result = api.apiFetch('https://api.test', '/strategy', {}, 100, 0, 'strategy');
        const rejection = expect(result).rejects.toMatchObject({ status: 500 });
        await vi.advanceTimersByTimeAsync(500);
        await rejection;
        expect(api.telemetry.log).toHaveBeenCalledWith(expect.objectContaining({ durationMs: 500 }));
    });

});
