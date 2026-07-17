import { afterEach, describe, expect, it } from 'vitest';
import { attachNativeFdc3, unwrapNativeResult, wrapNativeResult } from '../src/transport/nativeFdc3.js';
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

  it('passes through results that were never wrapped (bus plane, foreign contexts)', () => {
    expect(unwrapNativeResult({ type: 'demo.fx.order', pair: 'EURUSD' })).toEqual({ type: 'demo.fx.order', pair: 'EURUSD' });
    expect(unwrapNativeResult('raw')).toBe('raw');
    expect(unwrapNativeResult(undefined)).toBeUndefined();
  });
});
