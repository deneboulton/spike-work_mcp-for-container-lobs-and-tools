import { afterEach, describe, expect, it } from 'vitest';
import { attachNativeFdc3, unwrapNativeResult, wrapNativeFault, wrapNativeResult } from '../src/transport/nativeFdc3.js';
import { ErrorCodes, PlatformError } from '../src/errors.js';
import { setLogLevel } from '../src/logger.js';

setLogLevel('error');

describe('attachNativeFdc3', () => {
  afterEach(() => {
    delete (globalThis as { fin?: unknown }).fin;
  });

  it('returns undefined when not running under OpenFin (no fin global)', async () => {
    expect((globalThis as { fin?: unknown }).fin).toBeUndefined();
    // Opportunistic absence is a normal mode: undefined, never a throw.
    await expect(attachNativeFdc3('platform-kernel')).resolves.toBeUndefined();
  });

  it('returns undefined when fin is present but exposes no Interop.connectSync', async () => {
    (globalThis as { fin?: unknown }).fin = { InterApplicationBus: {} };
    await expect(attachNativeFdc3('platform-kernel')).resolves.toBeUndefined();
  });
});

describe('native result envelope', () => {
  it('round-trips arbitrary JSON results, including type-less objects FDC3 would drop', () => {
    for (const value of [{ banner: 'hi', tone: 'ok' }, 'scalar', 42, null, [1, 2], { type: 'custom.context', x: 1 }]) {
      expect(unwrapNativeResult(wrapNativeResult(value))).toEqual(value);
    }
    expect(unwrapNativeResult(wrapNativeResult(undefined))).toBeUndefined();
  });

  it('carries a handler fault as `fault`, never `error`, and unwraps it as a thrown PlatformError', () => {
    const wrapped = wrapNativeFault(new PlatformError(ErrorCodes.HandlerError, 'desk is closed', { details: { pair: 'EURUSD' } }));
    // The runtime's getResult() rejects any result with a truthy `error` member as
    // IntentHandlerRejected, so the member name is load-bearing.
    expect(wrapped).not.toHaveProperty('error');
    expect(wrapped).toEqual({
      type: 'platform.nativeResult',
      fault: { code: 'HANDLER_ERROR', message: 'desk is closed', details: { pair: 'EURUSD' }, retryable: false },
    });
    let thrown: unknown;
    try {
      unwrapNativeResult(wrapped);
    } catch (err) {
      thrown = err;
    }
    expect(thrown).toBeInstanceOf(PlatformError);
    expect(thrown).toMatchObject({ code: 'HANDLER_ERROR', message: 'desk is closed', details: { pair: 'EURUSD' } });
  });

  it('maps a thrown non-PlatformError to HANDLER_ERROR with its message, as the bus does', () => {
    expect(wrapNativeFault(new Error('boom'))).toMatchObject({ fault: { code: 'HANDLER_ERROR', message: 'boom' } });
    expect(() => unwrapNativeResult({ type: 'platform.nativeResult', fault: { code: 'VALIDATION_FAILED', message: 'bad' } })).toThrow(
      expect.objectContaining({ code: 'VALIDATION_FAILED', message: 'bad' }),
    );
  });

  it('passes through results that were never wrapped (bus plane, foreign contexts)', () => {
    expect(unwrapNativeResult({ type: 'demo.fx.order', pair: 'EURUSD' })).toEqual({ type: 'demo.fx.order', pair: 'EURUSD' });
    expect(unwrapNativeResult('raw')).toBe('raw');
    expect(unwrapNativeResult(undefined)).toBeUndefined();
  });
});
