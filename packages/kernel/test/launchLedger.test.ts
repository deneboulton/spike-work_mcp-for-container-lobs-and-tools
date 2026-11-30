import { afterEach, describe, expect, it } from 'vitest';
import {
  KernelTopics,
  MemoryHub,
  MemoryTransport,
  PlatformBus,
  Topics,
  TypedEmitter,
  setLogLevel,
  type AttestedIdentity,
  type CapabilityRegistration,
  type Envelope,
  type RegistrationAck,
  type Transport,
  type TransportSession,
} from '@platform/interop';
import { LaunchLedger, attestedAppId } from '../src/attestation.js';
import { KernelControlPlane } from '../src/controlPlane.js';
import type { ContainerLifecycleEvents, LifecycleSource } from '../src/lifecycleWatcher.js';

setLogLevel('error');

/**
 * The launch ledger and the kernel's ownership rules: who a window under the router's uuid is,
 * and who owns a channel id. Driven through the real control plane over a memory bus that stamps
 * the identity the container bus hub would (`AttestingTransport`), because the properties are
 * end-to-end ones — a refused report or item is seen by the sender, and nothing is recorded.
 */

class AttestingTransport implements Transport {
  readonly name = 'attesting-memory';
  private readonly inner: MemoryTransport;
  constructor(
    hub: MemoryHub,
    private readonly attestations: ReadonlyMap<string, AttestedIdentity>,
  ) {
    this.inner = new MemoryTransport(hub);
  }
  connect(session: TransportSession): Promise<void> {
    return this.inner.connect({
      onEnvelope: (env) => {
        const attested = this.attestations.get(env.source.appId);
        session.onEnvelope(attested ? { ...env, attested } : env);
      },
      onDown: (reason) => session.onDown(reason),
    });
  }
  subscribe(topic: string): Promise<void> {
    return this.inner.subscribe(topic);
  }
  unsubscribe(topic: string): Promise<void> {
    return this.inner.unsubscribe(topic);
  }
  send(env: Envelope): Promise<void> {
    return this.inner.send(env);
  }
  close(): Promise<void> {
    return this.inner.close();
  }
}

class FakeLifecycle implements LifecycleSource {
  readonly events = new TypedEmitter<ContainerLifecycleEvents>();
  start(): void {}
  stop(): void {}
}

const ROUTER: AttestedIdentity = { uuid: 'interop-router', name: 'interop-router', entityType: 'window', role: 'router' };

function withChannel(appId: string, instanceId: string, channelId: string, via: 'resource' | 'result'): CapabilityRegistration {
  return {
    appId,
    instanceId,
    tools:
      via === 'result'
        ? [
            {
              name: 'stream-quotes',
              description: 'quotes',
              inputSchema: { type: 'object' },
              binding: {
                type: 'intent',
                intent: 'StreamQuotes',
                contextType: 'fdc3.instrument',
                resultType: 'channel<fdc3.instrument>',
                resultChannelId: channelId,
              },
            },
          ]
        : [],
    resources: via === 'resource' ? [{ uri: `fx://${appId}/${channelId}`, name: 'stream', binding: { type: 'channel', channelId } }] : [],
  };
}

describe('the launch ledger', () => {
  it('does not let a second report replace a live entry, and an abort removes only its own launch', () => {
    const ledger = new LaunchLedger();
    expect(ledger.record('interop-router', 'fx-sales', { appId: 'fx-sales', launchId: 'L1', entityType: 'window' })).toBe(true);
    ledger.markConnected('interop-router', 'fx-sales', 'window');
    // A relaunch of the same name beside the live window: not recorded, and its abort is a no-op.
    expect(ledger.record('interop-router', 'fx-sales', { appId: 'fx-sales', launchId: 'L2', entityType: 'window' })).toBe(false);
    expect(ledger.forgetLaunch('interop-router', 'fx-sales', 'L2')).toBe(false);
    expect(ledger.appIdOf('interop-router', 'fx-sales', 'window')).toBe('fx-sales');
    expect(ledger.forgetLaunch('interop-router', 'fx-sales', 'L1')).toBe(true);
    expect(ledger.appIdOf('interop-router', 'fx-sales', 'window')).toBeUndefined();
  });

  it('believes a name only for the entity type the launcher created', () => {
    const ledger = new LaunchLedger();
    ledger.record('interop-router', 'fx-sales', { appId: 'fx-sales', launchId: 'L1', entityType: 'window' });
    expect(ledger.appIdOf('interop-router', 'fx-sales', 'view')).toBeUndefined();
    expect(ledger.appIdOf('interop-router', 'fx-sales', undefined)).toBeUndefined();
    expect(ledger.appIdOf('interop-router', 'fx-sales', 'window')).toBe('fx-sales');
    const hosting = new Set(['interop-router']);
    expect(attestedAppId({ uuid: 'interop-router', name: 'fx-sales', entityType: 'view' }, hosting, ledger)).toBeUndefined();
    expect(attestedAppId({ uuid: 'interop-router', name: 'fx-sales', entityType: 'window' }, hosting, ledger)).toBe('fx-sales');
  });

  it('drops an entry still pending (no connection) after 120 s, and keeps one whose window connected', () => {
    let clock = 0;
    const ledger = new LaunchLedger(() => clock);
    ledger.record('interop-router', 'fx-sales', { appId: 'fx-sales', launchId: 'L1', entityType: 'window' });
    ledger.record('interop-router', 'fx-trader', { appId: 'fx-trader', launchId: 'L2', entityType: 'window' });
    ledger.markConnected('interop-router', 'fx-trader', 'window');
    clock = 119_999;
    expect(ledger.appIdOf('interop-router', 'fx-sales', 'window')).toBe('fx-sales');
    clock = 120_001;
    expect(ledger.appIdOf('interop-router', 'fx-sales', 'window')).toBeUndefined();
    expect(ledger.appIdOf('interop-router', 'fx-trader', 'window')).toBe('fx-trader');
  });

  it('clears pending only for a connection of the entry\'s entity type', () => {
    const ledger = new LaunchLedger();
    ledger.record('interop-router', 'fx-sales', { appId: 'fx-sales', launchId: 'L1', entityType: 'window' });
    ledger.markConnected('interop-router', 'fx-sales', 'iframe');
    ledger.markConnected('interop-router', 'fx-sales', 'view');
    expect(ledger.entryOf('interop-router', 'fx-sales')?.pending).toBe(true);
    ledger.markConnected('interop-router', 'fx-sales', 'window');
    expect(ledger.entryOf('interop-router', 'fx-sales')?.pending).toBe(false);
  });

  it('forgets a window only when told the window is gone', () => {
    const ledger = new LaunchLedger();
    ledger.record('interop-router', 'fx-sales', { appId: 'fx-sales', launchId: 'L1', entityType: 'window' });
    ledger.forgetWindow('interop-router', 'fx-sales');
    expect(ledger.appIdOf('interop-router', 'fx-sales', 'window')).toBeUndefined();
  });
});

describe('the kernel and the launch ledger', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  async function harness(attestations: Record<string, AttestedIdentity>, liveIdentities: string[] = []) {
    const hub = new MemoryHub();
    const map = new Map(Object.entries(attestations));
    const lifecycle = new FakeLifecycle();
    const kernelBus = new PlatformBus({ appId: 'platform-kernel', transport: new AttestingTransport(hub, map), requestTimeoutMs: 800 });
    await kernelBus.start();
    const kernel = new KernelControlPlane(kernelBus, {
      helloIntervalMs: 60_000,
      sweepIntervalMs: 60_000,
      forwardTimeoutMs: 200,
      lifecycle,
      identityLive: (uuid, name) => liveIdentities.includes(`${uuid}/${name}`),
    });
    kernel.start();
    cleanups.push(async () => {
      kernel.stop();
      await kernelBus.close();
    });
    async function appBus(appId: string, instanceId: string): Promise<PlatformBus> {
      const b = new PlatformBus({ appId, instanceId, transport: new MemoryTransport(hub), requestTimeoutMs: 800 });
      await b.start();
      cleanups.push(() => b.close());
      return b;
    }
    return { kernel, lifecycle, appBus };
  }

  const launch = (name: string, launchId: string) => ({ type: 'kernel.query.launch', name, appId: name, launchId });

  it('accepts launch reports only from the router role', async () => {
    const { kernel, appBus } = await harness({
      'interop-router': ROUTER,
      // A window under the hosting uuid that is NOT the router (a launched desk)…
      'fx-trader': { uuid: 'interop-router', name: 'fx-trader', entityType: 'window' },
      // …and a role connection that is not the router.
      'mcp-bridge': { uuid: 'interop-router', name: 'interop-router', entityType: 'external connection', role: 'bridge' },
    });
    for (const appId of ['fx-trader', 'mcp-bridge']) {
      const sender = await appBus(appId, `${appId}-1`);
      await expect(sender.request(KernelTopics.kernelQuery, launch('fx-sales', 'L1'))).rejects.toMatchObject({ code: 'UNAUTHORIZED' });
    }
    expect(kernel.launchLedger.entryOf('interop-router', 'fx-sales')).toBeUndefined();
    const router = await appBus('interop-router', 'router-1');
    await expect(router.request(KernelTopics.kernelQuery, launch('fx-sales', 'L1'))).resolves.toEqual({ recorded: true });
  });

  it('refuses a report for a name a live connection already holds', async () => {
    const { kernel, appBus } = await harness({ 'interop-router': ROUTER }, ['interop-router/fx-sales']);
    const router = await appBus('interop-router', 'router-1');
    await expect(router.request(KernelTopics.kernelQuery, launch('fx-sales', 'L1'))).rejects.toMatchObject({
      code: 'UNAUTHORIZED',
      message: expect.stringContaining('already held'),
    });
    expect(kernel.launchLedger.entryOf('interop-router', 'fx-sales')).toBeUndefined();
  });

  it('an aborted relaunch beside a live window leaves the live window its app id', async () => {
    const { kernel, appBus } = await harness({ 'interop-router': ROUTER });
    const router = await appBus('interop-router', 'router-1');
    await router.request(KernelTopics.kernelQuery, launch('fx-sales', 'L1'));
    kernel.launchLedger.markConnected('interop-router', 'fx-sales', 'window');
    await expect(router.request(KernelTopics.kernelQuery, launch('fx-sales', 'L2'))).resolves.toEqual({ recorded: false });
    await router.request(KernelTopics.kernelQuery, { type: 'kernel.query.launchAborted', name: 'fx-sales', launchId: 'L2' });
    expect(kernel.launchLedger.appIdOf('interop-router', 'fx-sales', 'window')).toBe('fx-sales');
  });

  it('keeps a frozen window its app id through grace eviction and recovery, and forgets it when it closes', async () => {
    const { kernel, lifecycle, appBus } = await harness({ 'interop-router': ROUTER });
    const router = await appBus('interop-router', 'router-1');
    await router.request(KernelTopics.kernelQuery, launch('fx-sales', 'L1'));
    lifecycle.events.emit('evict', {
      identity: { uuid: 'interop-router', name: 'fx-sales' },
      reason: 'window-not-responding (grace elapsed)',
      gone: false,
    });
    expect(kernel.launchLedger.appIdOf('interop-router', 'fx-sales', 'window')).toBe('fx-sales');
    lifecycle.events.emit('evict', { identity: { uuid: 'interop-router', name: 'fx-sales' }, reason: 'window-closed', gone: true });
    expect(kernel.launchLedger.entryOf('interop-router', 'fx-sales')).toBeUndefined();
  });
});

describe('one owner per channel id', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  async function harness() {
    const hub = new MemoryHub();
    const kernelBus = new PlatformBus({ appId: 'platform-kernel', transport: new MemoryTransport(hub), requestTimeoutMs: 800 });
    await kernelBus.start();
    const kernel = new KernelControlPlane(kernelBus, { helloIntervalMs: 60_000, sweepIntervalMs: 60_000, forwardTimeoutMs: 200 });
    kernel.start();
    cleanups.push(async () => {
      kernel.stop();
      await kernelBus.close();
    });
    async function register(registration: CapabilityRegistration): Promise<RegistrationAck> {
      const b = new PlatformBus({
        appId: registration.appId,
        instanceId: registration.instanceId,
        transport: new MemoryTransport(hub),
        requestTimeoutMs: 800,
      });
      await b.start();
      cleanups.push(() => b.close());
      return b.request<RegistrationAck>(Topics.control, { type: 'capabilities.register', registration });
    }
    return { kernel, register };
  }

  it("refuses, per item, a resource whose channel a live instance of another app declares", async () => {
    const { kernel, register } = await harness();
    await register(withChannel('fx-trader', 'trader-1', 'blotter', 'resource'));
    const ack = await register(withChannel('fx-sales', 'sales-1', 'blotter', 'resource'));
    expect(ack.accepted).toBe(false);
    expect(ack.resources?.[0]).toMatchObject({ accepted: false, error: expect.stringContaining('blotter') });
    expect(kernel.registry.channelOwner('blotter')).toBe('fx-trader');
    expect(kernel.registry.get('sales-1')?.registration.resources).toEqual([]);
  });

  it('refuses, per item, a tool whose resultChannelId another app owns', async () => {
    const { kernel, register } = await harness();
    await register(withChannel('fx-trader', 'trader-1', 'quotes', 'resource'));
    const ack = await register(withChannel('fx-sales', 'sales-1', 'quotes', 'result'));
    expect(ack.tools?.[0]).toMatchObject({ name: 'stream-quotes', accepted: false });
    expect(kernel.registry.get('sales-1')?.registration.tools).toEqual([]);
  });

  it('lets the owner re-register, and a second instance of the owner declare the same channel', async () => {
    const { kernel, register } = await harness();
    await register(withChannel('fx-trader', 'trader-1', 'blotter', 'resource'));
    expect((await register(withChannel('fx-trader', 'trader-1', 'blotter', 'resource'))).accepted).toBe(true);
    expect((await register(withChannel('fx-trader', 'trader-2', 'blotter', 'resource'))).accepted).toBe(true);
    expect(kernel.registry.channelOwner('blotter')).toBe('fx-trader');
  });

  it('a restarted owner re-registers once its old instance is gone', async () => {
    const { kernel, register } = await harness();
    await register(withChannel('fx-trader', 'trader-1', 'blotter', 'resource'));
    kernel.registry.unregister('fx-trader', 'trader-1');
    expect((await register(withChannel('fx-trader', 'trader-9', 'blotter', 'resource'))).accepted).toBe(true);
    expect(kernel.registry.channelOwner('blotter')).toBe('fx-trader');
  });
});
