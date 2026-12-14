/**
 * Generic API error interface
 */
export interface ApiError {
    message?: string;
    error?: string;
    errors?: string[]; // For validation errors
}

/**
 * Generic API error class for handling fetch failures
 */
export class GeneralApiError extends Error {
    public status?: number;
    public response?: unknown;
    public errors?: string[];

    constructor(
        message: string,
        status?: number,
        response?: unknown,
        errors?: string[]
    ) {
        super(message);
        this.status = status;
        this.response = response;
        this.errors = errors;
        this.name = 'ApiError';
    }
}

/**
 * Get authorization headers for API calls
 */
let getAuthToken: (() => Promise<string | null>) | null = null;
let getAuthSessionVersion: (() => number | null) | undefined;

// A null session version means the tab's signed-in account no longer matches browser storage.
export function setAuthTokenProvider(provider: () => Promise<string | null>, sessionVersion?: () => number | null) {
    getAuthToken = provider;
    getAuthSessionVersion = sessionVersion;
}

// --- Telemetry & Observability ---

export interface TelemetryEvent {
    endpoint: string;
    method: string;
    status?: number;
    durationMs: number;
    attempt: number;
    error?: string;
    isRetry?: boolean;
}

export const telemetry = {
    log: (event: TelemetryEvent) => {
        const status = event.status ?? 0;
        const flag = !event.error && status >= 200 && status < 300 ? '✅' : '❌';
        console.log(
            `[API Telemetry] ${flag} ${event.method} ${event.endpoint} | ` +
            `Status: ${String(event.status ?? 'Error')} | Duration: ${String(event.durationMs)}ms | ` +
            `Attempt: ${String(event.attempt + 1)} | ${event.error ? `Error: ${event.error}` : ''}`
        );
    }
};

// --- API Fetch with Resilience ---

const API_HEADERS = {
    'Content-Type': 'application/json',
} as const;

const INITIAL_BACKOFF_MS = 500;
const MAX_BACKOFF_MS = 10000;
const DEFAULT_MAX_RETRIES = 3;
const DEFAULT_TIMEOUT_MS = 15000;
const RETRYABLE_STATUS_CODES = [429, 502, 503, 504];

const sleep = (ms: number) => new Promise(resolve => setTimeout(resolve, ms));

// --- Request Deduplication ---
// Logic removed to simplify code and make each request independent.


/**
 * Full Jitter algorithm to prevent thundering herds
 */
function getJitteredDelay(attempt: number): number {
    const exponentialDelay = Math.min(MAX_BACKOFF_MS, INITIAL_BACKOFF_MS * Math.pow(2, attempt));
    return Math.floor(Math.random() * exponentialDelay);
}

/**
 * Extract Retry-After header value in milliseconds
 */
function getRetryAfterMs(response: Response): number | null {
    const retryAfter = response.headers.get('Retry-After');
    if (!retryAfter) return null;

    if (/^\d+$/.test(retryAfter)) {
        return parseInt(retryAfter, 10) * 1000;
    }

    const date = Date.parse(retryAfter);
    if (!isNaN(date)) {
        return Math.max(0, date - Date.now());
    }

    return null;
}

/**
 * Generic fetch wrapper with advanced resilience patterns
 */
export async function apiFetch<T>(
    baseUrl: string,
    endpoint: string,
    options: RequestInit = {},
    timeoutMs: number = DEFAULT_TIMEOUT_MS,
    maxRetries: number = DEFAULT_MAX_RETRIES,
    policy?: 'strategy' | 'planning-write'
): Promise<T> {
    const url = `${baseUrl}${endpoint}`;
    const method = (options.method ?? 'GET').toUpperCase();

    const strategy = policy === 'strategy' ? { started: Date.now(), refreshedAuthentication: false, lastError: undefined as GeneralApiError | undefined } : undefined;
    const planningWrite = policy === 'planning-write';
    if (strategy) maxRetries = 2;
    if (planningWrite) maxRetries = 1;
    let attempt = 0;
    let lastStatus: number | undefined = undefined;
    const requestStartTime = Date.now();
    const readSessionVersion = getAuthSessionVersion;
    const sessionVersion = readSessionVersion?.();
    const assertSameSession = () => {
        if (sessionVersion === null || getAuthSessionVersion !== readSessionVersion || readSessionVersion?.() !== sessionVersion) {
            throw abortError();
        }
    };

    while (attempt <= maxRetries) {
        assertSameSession();
        if (strategy) {
            try {
                const result = await strategyAttempt(baseUrl, endpoint, options, strategy, attempt, assertSameSession);
                if (result.done) return result.value as T;
                attempt++;
                continue;
            } catch (error) {
                const cancelled = typeof error === 'object' && error !== null && 'name' in error && error.name === 'AbortError';
                const status = error instanceof GeneralApiError ? error.status : undefined;
                if (!cancelled && (status === undefined || status === 200 || status >= 500)) {
                    telemetry.log({ endpoint, method, status, durationMs: Date.now() - strategy.started, attempt,
                        error: error instanceof Error ? error.message : 'Strategy request failed' });
                }
                throw error;
            }
        }
        const controller = new AbortController();
        const timeoutId = setTimeout(() => { controller.abort(); }, timeoutMs);
        const withinTimeout = <R,>(operation: Promise<R>) =>
            planningWrite ? bounded(operation, controller.signal) : operation;

        try {
            const optionsHeaders = options.headers as Record<string, string> | undefined;
            const headers: Record<string, string> = { ...API_HEADERS, ...(optionsHeaders ?? {}) };

            // if (method !== 'GET' && !headers['Idempotency-Key']) {
            //     headers['Idempotency-Key'] = crypto.randomUUID();
            // }

            if (getAuthToken) {
                const token = await withinTimeout(getAuthToken());
                if (token) {
                    headers.Authorization = `Bearer ${token}`;
                }
            }

            assertSameSession();
            const response = await withinTimeout(fetch(url, {
                ...options,
                headers,
                signal: controller.signal,
            }));

            if (!planningWrite) clearTimeout(timeoutId);
            const durationMs = Date.now() - requestStartTime;
            lastStatus = response.status;

            if (!response.ok) {
                // Handle 401 by refreshing token and retrying once
                if (response.status === 401 && attempt === 0 && getAuthToken) {
                    assertSameSession();
                    telemetry.log({
                        endpoint, method, status: 401, durationMs: Date.now() - requestStartTime,
                        attempt, isRetry: true, error: 'Token expired, refreshing'
                    });
                    
                    if (!planningWrite) await getAuthToken();
                    attempt++;
                    continue;
                }

                const retryAfterMs = getRetryAfterMs(response);

                if (!planningWrite && RETRYABLE_STATUS_CODES.includes(response.status) && attempt < maxRetries) {
                    assertSameSession();
                    const delay = retryAfterMs ?? getJitteredDelay(attempt);

                    telemetry.log({
                        endpoint, method, status: response.status, durationMs,
                        attempt, isRetry: true, error: `Retrying in ${String(delay)}ms`
                    });

                    await sleep(delay);
                    attempt++;
                    continue;
                }

                const errorText = await withinTimeout(response.text());
                const responseStatus = response.status;
                let errorMessage = `Failed to fetch ${endpoint}: ${String(responseStatus)} ${response.statusText}`;
                let errorsArray: string[] | undefined = undefined;

                try {
                    const errorData = JSON.parse(errorText) as ApiError;
                    errorMessage = errorData.message ?? errorData.error ?? errorMessage;
                    errorsArray = errorData.errors;
                } catch {
                    errorMessage = errorText || errorMessage;
                }

                telemetry.log({ endpoint, method, status: response.status, durationMs, attempt, error: errorMessage });
                throw new GeneralApiError(errorMessage, response.status, errorText, errorsArray);
            }

            if (planningWrite && response.status !== (method === 'DELETE' ? 204 : 200)) {
                throw new GeneralApiError('Unexpected match planning response', response.status);
            }
            const text = await withinTimeout(response.text());
            let data: T;
            if (text) {
                try {
                    data = JSON.parse(text) as T;
                } catch (e) {
                    throw new GeneralApiError(`Invalid JSON response: ${(e as Error).message}`, response.status, text);
                }
            } else {
                data = {} as T;
            }

            telemetry.log({ endpoint, method, status: response.status, durationMs, attempt });
            return data;

        } catch (error) {
            clearTimeout(timeoutId);
            assertSameSession();
            const durationMs = Date.now() - requestStartTime;

            if (error instanceof GeneralApiError) {
                throw error;
            }

            const isTimeout = error instanceof Error && error.name === 'AbortError';
            const isNetworkError = error instanceof Error && error.name === 'TypeError';

            if (!planningWrite && (isTimeout || isNetworkError) && attempt < maxRetries) {
                const delay = getJitteredDelay(attempt);

                telemetry.log({
                    endpoint, method, durationMs: durationMs, attempt, isRetry: true,
                    error: `${isTimeout ? 'Timeout' : 'Network error'}. Retrying in ${String(delay)}ms`
                });

                await sleep(delay);
                attempt++;
                continue;
            }

            const errorMessage = isTimeout ? `Request timed out after ${String(timeoutMs)}ms` : `Connection error`;
            telemetry.log({ endpoint, method, durationMs: durationMs, attempt, error: (error as Error).message || errorMessage });

            throw new GeneralApiError(errorMessage, planningWrite ? undefined : lastStatus, error);
        } finally {
            clearTimeout(timeoutId);
        }
    }

    throw new GeneralApiError(`Max retries reached for ${endpoint} after ${String(maxRetries)} attempts`, lastStatus);
}

const STRATEGY_ATTEMPT_MS = 35_000;
const STRATEGY_TOTAL_MS = 120_000;
const STRATEGY_DELAY_MS = 15_000;

function abortError(): DOMException {
    return new DOMException('Request aborted', 'AbortError');
}

function bounded<T>(operation: Promise<T>, signal: AbortSignal): Promise<T> {
    return new Promise((resolve, reject) => {
        if (signal.aborted) { reject(abortError()); return; }
        const abort = () => { reject(abortError()); };
        signal.addEventListener('abort', abort, { once: true });
        operation.then(resolve, reject).finally(() => { signal.removeEventListener('abort', abort); }).catch(() => undefined);
    });
}

async function strategyAttempt(baseUrl: string, endpoint: string, options: RequestInit,
    state: { started: number; refreshedAuthentication: boolean; lastError: GeneralApiError | undefined },
    attempt: number, assertSameSession: () => void): Promise<{ done: true; value: unknown } | { done: false }> {
    const caller = options.signal;
    const started = state.started;
    if (caller?.aborted) throw abortError();
    const remaining = STRATEGY_TOTAL_MS - (Date.now() - started);
    if (remaining <= 0) throw state.lastError ?? new GeneralApiError('Strategy request timed out');
    const controller = new AbortController();
    const cancel = () => { controller.abort(); };
    caller?.addEventListener('abort', cancel, { once: true });
    const timer = setTimeout(cancel, Math.min(STRATEGY_ATTEMPT_MS, remaining));
    let delay = STRATEGY_DELAY_MS;
    try {
        const headers: Record<string, string> = { ...API_HEADERS, ...(options.headers as Record<string, string> | undefined) };
        if (getAuthToken) {
            const token = await bounded(getAuthToken(), controller.signal);
            if (token) headers.Authorization = `Bearer ${token}`;
        }
        assertSameSession();
        const response = await bounded(fetch(`${baseUrl}${endpoint}`, { ...options, headers, signal: controller.signal }), controller.signal);
        let body: string;
        try {
            body = await bounded(response.text(), controller.signal);
        } catch (error) {
            if (response.status === 404) {
                throw new GeneralApiError('Strategy selection not found', response.status);
            }
            throw error;
        }
        if (response.status === 401 && !state.refreshedAuthentication && attempt < 2 && getAuthToken) {
            assertSameSession();
            await bounded(getAuthToken(), controller.signal);
            state.refreshedAuthentication = true;
            return { done: false };
        }
        if (response.status === 202 || !response.ok) {
            let message = body || `Failed to fetch ${endpoint}: ${String(response.status)} ${response.statusText}`;
            try { const parsed = JSON.parse(body) as ApiError; message = parsed.message ?? parsed.error ?? message; } catch { /* Gateway responses may be plain text. */ }
            state.lastError = new GeneralApiError(message, response.status, body);
            if (!(response.status === 202 || RETRYABLE_STATUS_CODES.includes(response.status)) || attempt === 2) throw state.lastError;
            delay = getRetryAfterMs(response) ?? STRATEGY_DELAY_MS;
        } else {
            try {
                const data = JSON.parse(body) as unknown;
                return { done: true, value: data };
            } catch {
                throw new GeneralApiError('Invalid JSON response', response.status, body);
            }
        }
    } catch (error) {
        assertSameSession();
        if (caller?.aborted) throw abortError();
        if (error instanceof GeneralApiError) throw error;
        if (!(error instanceof TypeError) && !(typeof error === 'object' && error !== null && 'name' in error && error.name === 'AbortError')) throw error;
        state.lastError = new GeneralApiError(error instanceof TypeError ? 'Connection error' : 'Strategy request timed out', undefined, error);
        if (attempt === 2) throw state.lastError;
    } finally {
        clearTimeout(timer);
        caller?.removeEventListener('abort', cancel);
    }
    const remainingAfterAttempt = STRATEGY_TOTAL_MS - (Date.now() - started);
    if (delay >= remainingAfterAttempt) throw state.lastError;
    await new Promise<void>((resolve, reject) => {
        if (caller?.aborted) { reject(abortError()); return; }
        const abort = () => { clearTimeout(wait); reject(abortError()); };
        const wait = setTimeout(() => { caller?.removeEventListener('abort', abort); resolve(); }, delay);
        caller?.addEventListener('abort', abort, { once: true });
    });
    return { done: false };
}
