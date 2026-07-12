import { ErrorCodes, PlatformError } from './errors.js';

/**
 * Exponential backoff with full jitter (AWS-style): delay is uniform random in
 * [0, min(cap, base * 2^attempt)]. Full jitter avoids thundering herds when many
 * apps reconnect to the bridge at once.
 */
export interface BackoffOptions {
  /** Base delay in ms for attempt 0. */
  baseMs: number;
  /** Upper bound for any single delay. */
  capMs: number;
}

export function backoffDelay(attempt: number, opts: BackoffOptions, random: () => number = Math.random): number {
  const exp = Math.min(opts.capMs, opts.baseMs * 2 ** Math.min(attempt, 30));
  return Math.floor(random() * exp);
}

export interface RetryOptions extends BackoffOptions {
  /** Maximum attempts including the first. Infinity is allowed for connection loops. */
  maxAttempts: number;
  /** Abort cancels both in-flight waits and future attempts. */
  signal?: AbortSignal | undefined;
  /** Only errors passing this predicate are retried. Defaults to PlatformError.retryable. */
  shouldRetry?: (err: unknown, attempt: number) => boolean;
  /** Observability hook invoked before each sleep. */
  onRetry?: (err: unknown, attempt: number, delayMs: number) => void;
}

export const DEFAULT_RETRY: Omit<RetryOptions, 'signal'> = {
  baseMs: 250,
  capMs: 10_000,
  maxAttempts: 5,
};

function defaultShouldRetry(err: unknown): boolean {
  return err instanceof PlatformError ? err.retryable : true;
}

export function sleep(ms: number, signal?: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal?.aborted) {
      reject(abortError(signal));
      return;
    }
    const timer = setTimeout(() => {
      signal?.removeEventListener('abort', onAbort);
      resolve();
    }, ms);
    const onAbort = (): void => {
      clearTimeout(timer);
      reject(abortError(signal));
    };
    signal?.addEventListener('abort', onAbort, { once: true });
  });
}

function abortError(signal?: AbortSignal): PlatformError {
  return new PlatformError(ErrorCodes.Aborted, 'operation aborted', {
    cause: signal?.reason,
  });
}

/**
 * Run `fn` with retries. The attempt index (0-based) is passed to `fn` so callers
 * can log or vary behaviour. Non-retryable errors and abort are rethrown immediately.
 */
export async function withRetry<T>(fn: (attempt: number) => Promise<T>, options: Partial<RetryOptions> = {}): Promise<T> {
  const opts: RetryOptions = { ...DEFAULT_RETRY, ...options };
  const shouldRetry = opts.shouldRetry ?? defaultShouldRetry;
  let lastError: unknown;

  for (let attempt = 0; attempt < opts.maxAttempts; attempt++) {
    if (opts.signal?.aborted) throw abortError(opts.signal);
    try {
      return await fn(attempt);
    } catch (err) {
      lastError = err;
      if (err instanceof PlatformError && err.code === ErrorCodes.Aborted) throw err;
      const isLast = attempt + 1 >= opts.maxAttempts;
      if (isLast || !shouldRetry(err, attempt)) throw err;
      const delay = backoffDelay(attempt, opts);
      opts.onRetry?.(err, attempt, delay);
      await sleep(delay, opts.signal);
    }
  }
  // Unreachable when maxAttempts >= 1, but keeps the compiler and callers honest.
  throw PlatformError.from(lastError);
}

/**
 * Await a promise with a deadline. On timeout the returned promise rejects with
 * TIMEOUT; `onTimeout` lets callers clean up (e.g. drop a pending correlation).
 */
export async function withTimeout<T>(
  promise: Promise<T>,
  timeoutMs: number,
  what: string,
  options?: { signal?: AbortSignal; onTimeout?: () => void },
): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  let onAbort: (() => void) | undefined;
  try {
    return await new Promise<T>((resolve, reject) => {
      timer = setTimeout(() => {
        options?.onTimeout?.();
        reject(
          new PlatformError(ErrorCodes.Timeout, `${what} timed out after ${timeoutMs}ms`, {
            details: { timeoutMs },
          }),
        );
      }, timeoutMs);
      if (options?.signal) {
        if (options.signal.aborted) {
          reject(abortError(options.signal));
          return;
        }
        onAbort = () => reject(abortError(options.signal));
        options.signal.addEventListener('abort', onAbort, { once: true });
      }
      promise.then(resolve, reject);
    });
  } finally {
    if (timer !== undefined) clearTimeout(timer);
    if (onAbort && options?.signal) options.signal.removeEventListener('abort', onAbort);
  }
}
