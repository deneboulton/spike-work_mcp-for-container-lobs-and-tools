import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  interopBrokerChannelName,
  probeInteropBroker,
  watchInteropBroker,
} from '../src/transport/brokerLifecycle.js';
import { setLogLevel } from '../src/logger.js';

setLogLevel('error');

/**
 * The container's interop broker is an IAB channel provider named `interop-broker-<uuid>`
 * (`openfin-adapter/src/api/interop/Factory.js`: `Channel.create(\`interop-broker-${name}\`)`).
 * Everything here rests on that one fact, so the name is asserted first — if the runtime ever
 * changed it, the probe would silently report `absent` forever and the watch would never fire,
 * which is precisely the silence this module exists to end.
 */
describe('interop broker channel name', () => {
  it('is the adapter\'s own name for the broker provider', () => {
    expect(interopBrokerChannelName('platform-kernel')).toBe('interop-broker-platform-kernel');
  });
});

interface ChannelStub {
  getAllChannels?: () => Promise<Array<{ channelName?: unknown }>>;
  on?: (event: string, listener: (e: { channelName?: unknown }) => void) => Promise<unknown>;
  removeListener?: (event: string, listener: (e: { channelName?: unknown }) => void) => Promise<unknown>;
}

function installFin(channel: ChannelStub | undefined): void {
  (globalThis as { fin?: unknown }).fin = { InterApplicationBus: channel ? { Channel: channel } : {} };
}

afterEach(() => {
  delete (globalThis as { fin?: unknown }).fin;
});

describe('probeInteropBroker', () => {
  it('reports installed when the broker provider is in the channel list', async () => {
    installFin({ getAllChannels: async () => [{ channelName: 'interop-broker-platform-kernel' }] });
    await expect(probeInteropBroker('platform-kernel')).resolves.toBe('installed');
  });

  it('reports absent when the list has other providers but not this one', async () => {
    installFin({ getAllChannels: async () => [{ channelName: 'interop-broker-someone-else' }, {}] });
    await expect(probeInteropBroker('platform-kernel')).resolves.toBe('absent');
  });

  /**
   * The tri-state is the point. "I could not look" must never collapse into "nothing is there":
   * the one caller is the kernel deciding whether to refuse its own broker installation, and
   * an `absent` it did not earn would let a reloaded window install a second broker and
   * reintroduce the silent failure at the exact spot meant to end it.
   */
  it('reports unknown off-container, without a Channel API, and when enumeration throws', async () => {
    await expect(probeInteropBroker('platform-kernel')).resolves.toBe('unknown'); // no fin at all

    installFin(undefined);
    await expect(probeInteropBroker('platform-kernel')).resolves.toBe('unknown');

    installFin({ getAllChannels: async () => { throw new Error('runtime said no'); } });
    await expect(probeInteropBroker('platform-kernel')).resolves.toBe('unknown');
  });
});

describe('watchInteropBroker', () => {
  it('fires onInstalled only for this broker\'s provider', async () => {
    const listeners: Record<string, (e: { channelName?: unknown }) => void> = {};
    installFin({
      on: async (event, listener) => { listeners[event] = listener; return undefined; },
      removeListener: async () => undefined,
    });
    const onInstalled = vi.fn();
    const onLost = vi.fn();
    watchInteropBroker('platform-kernel', { onInstalled, onLost });

    listeners.connected?.({ channelName: 'interop-broker-somebody-else' });
    listeners.connected?.({ channelName: undefined });
    expect(onInstalled).not.toHaveBeenCalled();

    listeners.connected?.({ channelName: 'interop-broker-platform-kernel' });
    expect(onInstalled).toHaveBeenCalledTimes(1);

    listeners.disconnected?.({ channelName: 'interop-broker-platform-kernel' });
    expect(onLost).toHaveBeenCalledTimes(1);
  });

  /**
   * A bus-plane-only app is a normal mode, not an error, so an unwatchable runtime yields an
   * inert unsubscribe rather than a throw — the same stance `attachNativeFdc3` takes.
   */
  it('is inert and safe to unsubscribe when there is no Channel event surface', () => {
    installFin(undefined);
    const off = watchInteropBroker('platform-kernel', { onInstalled: () => undefined });
    expect(() => off()).not.toThrow();
  });

  it('unsubscribes from both events', async () => {
    const removed: string[] = [];
    installFin({
      on: async () => undefined,
      removeListener: async (event) => { removed.push(event); return undefined; },
    });
    watchInteropBroker('platform-kernel', { onInstalled: () => undefined })();
    await Promise.resolve();
    expect(removed.sort()).toEqual(['connected', 'disconnected']);
  });
});
