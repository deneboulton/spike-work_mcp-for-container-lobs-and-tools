import { describe, expect, it } from 'vitest';
import { backoffDelay, withRetry, withTimeout } from '../src/retry.js';
import { ErrorCodes, PlatformError, isPlatformError } from '../src/errors.js';

describe('backoffDelay', () => {
  it('grows exponentially and honours the cap', () => {
    const opts = { baseMs: 100, capMs: 1_000 };
    // random() = 1 → delay equals the (capped) exponential bound
    expect(backoffDelay(0, opts, () => 1)).toBe(100);
    expect(backoffDelay(1, opts, () => 1)).toBe(200);
    expect(backoffDelay(2, opts, () => 1)).toBe(400);
    expect(backoffDelay(10, opts, () => 1)).toBe(1_000);
  });

  it('applies full jitter (never exceeds the bound, can be near zero)', () => {
    const opts = { baseMs: 100, capMs: 1_000 };
    expect(backoffDelay(3, opts, () => 0)).toBe(0);
    expect(backoffDelay(3, opts, () => 0.5)).toBe(400);
  });

  it('does not overflow for huge attempt numbers', () => {
    expect(backoffDelay(10_000, { baseMs: 100, capMs: 5_000 }, () => 1)).toBe(5_000);
  });
});

describe('withRetry', () => {
  it('retries retryable failures then succeeds', async () => {
    let calls = 0;
    const result = await withRetry(
      async () => {
        calls++;
        if (calls < 3) {
          throw new PlatformError(ErrorCodes.Disconnected, 'transient', { retryable: true });
        }
        return 'ok';
      },
      { baseMs: 1, capMs: 2, maxAttempts: 5 },
    );
    expect(result).toBe('ok');
    expect(calls).toBe(3);
  });

  it('does not retry non-retryable platform errors', async () => {
    let calls = 0;
    await expect(
      withRetry(
        async () => {
          calls++;
          throw new PlatformError(ErrorCodes.ValidationFailed, 'bad input');
        },
        { baseMs: 1, capMs: 2, maxAttempts: 5 },
      ),
    ).rejects.toMatchObject({ code: ErrorCodes.ValidationFailed });
    expect(calls).toBe(1);
  });

  it('gives up after maxAttempts', async () => {
    let calls = 0;
    await expect(
      withRetry(
        async () => {
          calls++;
          throw new PlatformError(ErrorCodes.Disconnected, 'down', { retryable: true });
        },
        { baseMs: 1, capMs: 2, maxAttempts: 3 },
      ),
    ).rejects.toMatchObject({ code: ErrorCodes.Disconnected });
    expect(calls).toBe(3);
  });

  it('stops when aborted', async () => {
    const controller = new AbortController();
    let calls = 0;
    const promise = withRetry(
      async () => {
        calls++;
        throw new PlatformError(ErrorCodes.Disconnected, 'down', { retryable: true });
      },
      { baseMs: 50, capMs: 50, maxAttempts: 100, signal: controller.signal },
    );
    controller.abort();
    await expect(promise).rejects.toSatisfy((e: unknown) => isPlatformError(e, ErrorCodes.Aborted));
    expect(calls).toBe(1);
  });
});

describe('withTimeout', () => {
  it('resolves when the promise wins', async () => {
    await expect(withTimeout(Promise.resolve(42), 100, 'thing')).resolves.toBe(42);
  });

  it('rejects with TIMEOUT and runs cleanup when the deadline wins', async () => {
    let cleaned = false;
    const never = new Promise<never>(() => undefined);
    await expect(
      withTimeout(never, 10, 'thing', { onTimeout: () => (cleaned = true) }),
    ).rejects.toMatchObject({ code: ErrorCodes.Timeout });
    expect(cleaned).toBe(true);
  });
});
