import { afterEach, describe, expect, it } from 'vitest';
import { attachNativeFdc3 } from '../src/transport/nativeFdc3.js';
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
