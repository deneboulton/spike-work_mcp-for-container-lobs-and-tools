import { afterEach, describe, expect, it } from 'vitest';
import { KernelTopics, MemoryHub, MemoryTransport, PlatformBus, setLogLevel } from '@platform/interop';
import { BusKey } from '../src/busKey.js';
import { KernelControlPlane } from '../src/controlPlane.js';

setLogLevel('error');

describe('bus key', () => {
  it('is 32 random bytes, base64url-encoded (43 characters, no padding)', () => {
    const key = BusKey.generate();
    expect(key.value).toMatch(/^[A-Za-z0-9_-]{43}$/);
    expect(BusKey.generate().value).not.toBe(key.value);
  });

  it('encodes exactly the bytes the random source gave', () => {
    const key = BusKey.generate((bytes) => bytes.fill(0xff));
    expect(key.value).toBe('_'.repeat(42) + '8');
  });

  it('matches only the identical string', () => {
    const key = new BusKey('abc');
    expect(key.matches('abc')).toBe(true);
    expect(key.matches('abd')).toBe(false);
    expect(key.matches('ab')).toBe(false);
    expect(key.matches('abcd')).toBe(false);
    expect(key.matches('')).toBe(false);
  });

  it('never prints itself', () => {
    const key = new BusKey('s3cret');
    expect(String(key)).not.toContain('s3cret');
    expect(JSON.stringify({ key })).not.toContain('s3cret');
  });
});

describe('kernel.query.busKey', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  async function kernelWith(busKey?: BusKey): Promise<PlatformBus> {
    const hub = new MemoryHub();
    const kernelBus = new PlatformBus({ appId: 'platform-kernel', transport: new MemoryTransport(hub) });
    await kernelBus.start();
    const kernel = new KernelControlPlane(kernelBus, {
      helloIntervalMs: 60_000,
      sweepIntervalMs: 60_000,
      ...(busKey ? { busKey } : {}),
    });
    kernel.start();
    const router = new PlatformBus({ appId: 'interop-router', transport: new MemoryTransport(hub), requestTimeoutMs: 500 });
    await router.start();
    cleanups.push(async () => {
      kernel.stop();
      await kernelBus.close();
      await router.close();
    });
    return router;
  }

  it('answers the key the hub issued', async () => {
    const router = await kernelWith(new BusKey('issued-key'));
    await expect(router.request(KernelTopics.kernelQuery, { type: 'kernel.query.busKey' })).resolves.toEqual({ key: 'issued-key' });
  });

  it('refuses when this kernel hosts no hub, rather than inventing a key', async () => {
    const router = await kernelWith();
    await expect(router.request(KernelTopics.kernelQuery, { type: 'kernel.query.busKey' })).rejects.toMatchObject({
      code: 'NO_HANDLER',
    });
  });

  it('still answers the handlers query', async () => {
    const router = await kernelWith(new BusKey('issued-key'));
    await expect(router.request(KernelTopics.kernelQuery, { type: 'kernel.query.handlers', intent: 'X' })).resolves.toEqual({
      handlers: [],
    });
  });
});
