import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  KernelTopics,
  MemoryHub,
  MemoryTransport,
  PlatformBus,
  Topics,
  setLogLevel,
  type CapabilityRegistration,
  type Envelope,
} from '@platform/interop';
import { KernelControlPlane } from '../src/controlPlane.js';
import { KernelRegistry } from '../src/registry.js';
import {
  ContainerLifecycleWatcher,
  type CrashedEntity,
  type LifecycleObservation,
  type LifecycleSource,
  type SystemEventSource,
} from '../src/lifecycleWatcher.js';

setLogLevel('error');

function wait(ms: number): Promise<void> {
  return new Promise((r) => setTimeout(r, ms));
}

function registrationOf(appId: string, instanceId: string): CapabilityRegistration {
  return { appId, instanceId, appTitle: appId, tools: [], resources: [] };
}

describe('KernelRegistry.evictByContainerIdentity', () => {
  it('evicts a single window/view when the event names one (uuid + name)', () => {
    const registry = new KernelRegistry();
    registry.register(registrationOf('fx-trader', 'trader-1'), { uuid: 'fx-trader', name: 'ticket' });
    registry.register(registrationOf('fx-trader', 'trader-2'), { uuid: 'fx-trader', name: 'blotter' });
    const changes: Array<{ reason: string; instanceId: string }> = [];
    registry.events.on('changed', (c) => changes.push(c));

    const evicted = registry.evictByContainerIdentity({ uuid: 'fx-trader', name: 'ticket' });

    expect(evicted.map((e) => e.registration.instanceId)).toEqual(['trader-1']);
    expect(registry.get('trader-2')).toBeDefined();
    // Same event shape the TTL sweep emits — downstream cannot tell the triggers apart.
    expect(changes).toEqual([{ reason: 'evict', appId: 'fx-trader', instanceId: 'trader-1' }]);
  });

  it('takes every window of an application when the event names no window (uuid only)', () => {
    const registry = new KernelRegistry();
    registry.register(registrationOf('fx-trader', 'trader-1'), { uuid: 'fx-trader', name: 'ticket' });
    registry.register(registrationOf('fx-trader', 'trader-2'), { uuid: 'fx-trader', name: 'blotter' });
    registry.register(registrationOf('fx-sales', 'sales-1'), { uuid: 'fx-sales', name: 'fx-sales' });

    const evicted = registry.evictByContainerIdentity({ uuid: 'fx-trader' });

    expect(evicted.map((e) => e.registration.instanceId).sort()).toEqual(['trader-1', 'trader-2']);
    expect(registry.get('sales-1')).toBeDefined();
  });

  it('never matches an unattested instance — it keeps the TTL backstop instead', () => {
    const registry = new KernelRegistry();
    registry.register(registrationOf('fx-trader', 'trader-1')); // dev-browser / WebSocket: no attestation

    expect(registry.evictByContainerIdentity({ uuid: 'fx-trader', name: 'fx-trader' })).toEqual([]);
    expect(registry.evictByContainerIdentity({ uuid: 'fx-trader' })).toEqual([]);
    expect(registry.get('trader-1')).toBeDefined();
    // The backstop still works on it.
    expect(registry.sweep(-1)).toHaveLength(1);
  });

  it('keeps the attestation across an idempotent re-registration that carries none', () => {
    const registry = new KernelRegistry();
    registry.register(registrationOf('fx-trader', 'trader-1'), { uuid: 'fx-trader', name: 'fx-trader' });
    registry.register(registrationOf('fx-trader', 'trader-1'));

    expect(registry.evictByContainerIdentity({ uuid: 'fx-trader' })).toHaveLength(1);
  });
});

/** Records subscriptions so tests can fire events and assert on detachment. */
class FakeSystem implements SystemEventSource {
  readonly listeners = new Map<string, (payload: unknown) => void>();
  /** Events this fake runtime refuses to know about (throws, like an unsupported event). */
  unknownEvents = new Set<string>();

  on(event: string, listener: (payload: unknown) => void): Promise<void> {
    if (this.unknownEvents.has(event)) throw new Error(`unknown system event ${event}`);
    this.listeners.set(event, listener);
    return Promise.resolve();
  }

  removeListener(event: string, listener: (payload: unknown) => void): Promise<void> {
    if (this.listeners.get(event) === listener) this.listeners.delete(event);
    return Promise.resolve();
  }

  fire(event: string, payload: unknown): void {
    const listener = this.listeners.get(event);
    if (!listener) throw new Error(`nothing subscribed to ${event}`);
    listener(payload);
  }
}

describe('ContainerLifecycleWatcher', () => {
  function harness(options?: { graceMs?: number; destroyed?: CrashedEntity[] }) {
    const system = new FakeSystem();
    const destroyed = options?.destroyed ?? [];
    const watcher = new ContainerLifecycleWatcher({
      system,
      notRespondingGraceMs: options?.graceMs ?? 50,
      destroyEntity: (entity) => {
        destroyed.push(entity);
        return Promise.resolve();
      },
    });
    const evictions: Array<{ identity: { uuid: string; name?: string }; reason: string; gone: boolean }> = [];
    const observed: LifecycleObservation[] = [];
    watcher.events.on('evict', (e) => evictions.push(e));
    watcher.events.on('activity', (a) => observed.push(a));
    watcher.start();
    return { system, watcher, evictions, observed, destroyed };
  }

  it.each([
    ['view-crashed', { uuid: 'fx-trader', name: 'ticket' }, { uuid: 'fx-trader', name: 'ticket' }],
    ['window-crashed', { uuid: 'fx-trader', name: 'ticket' }, { uuid: 'fx-trader', name: 'ticket' }],
    ['view-destroyed', { uuid: 'fx-trader', name: 'ticket' }, { uuid: 'fx-trader', name: 'ticket' }],
    ['window-closed', { uuid: 'fx-trader', name: 'fx-trader' }, { uuid: 'fx-trader', name: 'fx-trader' }],
    // Application-scoped: the payload's `name` is dropped on purpose so the eviction covers
    // every window of the dead application, not one arbitrarily-named part of it.
    ['application-crashed', { uuid: 'fx-trader', name: 'fx-trader' }, { uuid: 'fx-trader' }],
    ['application-closed', { uuid: 'fx-trader' }, { uuid: 'fx-trader' }],
  ])('classifies %s as an immediate eviction', (event, payload, expected) => {
    const { system, evictions, watcher } = harness();
    system.fire(event, payload);
    expect(evictions).toHaveLength(1);
    expect(evictions[0]!.identity).toEqual(expected);
    // The runtime saw this entity end: a window name it held means nothing any more.
    expect(evictions[0]!.gone).toBe(true);
    watcher.stop();
  });

  it('destroys a crashed entity but never a closed one', async () => {
    const { system, destroyed, watcher } = harness();

    system.fire('view-crashed', { uuid: 'fx-trader', name: 'ticket' });
    system.fire('window-closed', { uuid: 'fx-sales', name: 'fx-sales' });
    // The destroy hook is dispatched through a resolved promise so a throwing hook cannot
    // escape into the runtime's event dispatch; that makes the call itself a microtask.
    await wait(0);

    // The spike's finding: only destroying the corpse releases the container's own
    // PrivateChannel/Channels demand. A graceful close has already done that.
    expect(destroyed).toEqual([{ event: 'view-crashed', uuid: 'fx-trader', name: 'ticket' }]);
    watcher.stop();
  });

  it('survives a destroy hook that rejects', async () => {
    const system = new FakeSystem();
    const watcher = new ContainerLifecycleWatcher({
      system,
      destroyEntity: () => Promise.reject(new Error('entity already gone')),
    });
    const evictions: unknown[] = [];
    watcher.events.on('evict', (e) => evictions.push(e));
    watcher.start();

    expect(() => system.fire('view-crashed', { uuid: 'fx-trader', name: 'ticket' })).not.toThrow();
    await wait(10);
    // The eviction — the part that matters for the MCP surface — happened regardless.
    expect(evictions).toHaveLength(1);
    watcher.stop();
  });

  it('survives a destroy hook that throws synchronously', async () => {
    const system = new FakeSystem();
    const watcher = new ContainerLifecycleWatcher({
      system,
      // Not a rejected promise — a hook that throws before returning one. This runs inside the
      // runtime's event dispatch, so an escape would silently kill the rest of the chain.
      destroyEntity: () => {
        throw new Error('runtime API missing');
      },
    });
    const evictions: unknown[] = [];
    watcher.events.on('evict', (e) => evictions.push(e));
    watcher.start();

    expect(() => system.fire('window-crashed', { uuid: 'fx-trader', name: 'fx-trader' })).not.toThrow();
    await wait(10);
    expect(evictions).toHaveLength(1);
    watcher.stop();
  });

  it('cancels a window-scoped grace timer on an application-scoped event (no stale eviction)', async () => {
    const { system, evictions, watcher } = harness({ graceMs: 30 });

    // The real cascade: a frozen window arms a timer keyed by uuid+name, then the user force-
    // quits the app, which arrives WITHOUT a name. If that miss left the timer armed it would
    // later fire against the relaunched app — same container identity, freshly registered —
    // and evict a healthy instance.
    system.fire('window-not-responding', { uuid: 'fx-trader', name: 'fx-trader' });
    system.fire('application-closed', { uuid: 'fx-trader' });
    const afterCascade = evictions.length;

    await wait(60);

    expect(evictions).toHaveLength(afterCascade);
    watcher.stop();
  });

  it('cancels a grace timer when the recovery event omits the name', async () => {
    const { system, evictions, watcher } = harness({ graceMs: 30 });

    // Payload-shape asymmetry between the stall and the recovery must not strand a timer;
    // the live run already proved this runtime's shapes are not what the docs describe.
    system.fire('window-not-responding', { uuid: 'fx-trader', name: 'fx-trader' });
    system.fire('window-responding', { uuid: 'fx-trader' });

    await wait(60);

    expect(evictions).toHaveLength(0);
    watcher.stop();
  });

  it('gives a non-responding window a grace period, then evicts it', async () => {
    const { system, evictions, watcher } = harness({ graceMs: 30 });

    system.fire('window-not-responding', { uuid: 'fx-trader', name: 'fx-trader' });
    expect(evictions).toHaveLength(0); // a frozen window is not a dead one

    await wait(60);
    expect(evictions).toHaveLength(1);
    expect(evictions[0]!.identity).toEqual({ uuid: 'fx-trader', name: 'fx-trader' });
    expect(evictions[0]!.reason).toContain('grace elapsed');
    // Evicted from the MCP surface, but the window may still be there and may recover: not gone.
    expect(evictions[0]!.gone).toBe(false);
    watcher.stop();
  });

  it('cancels the grace timer when the window responds again', async () => {
    const { system, evictions, observed, watcher } = harness({ graceMs: 30 });

    system.fire('window-not-responding', { uuid: 'fx-trader', name: 'fx-trader' });
    system.fire('window-responding', { uuid: 'fx-trader', name: 'fx-trader' });
    await wait(60);

    expect(evictions).toHaveLength(0);
    expect(observed.map((o) => o.disposition)).toEqual(['grace-armed', 'grace-cancelled']);
    watcher.stop();
  });

  it('narrates every event it sees, including ones it does not act on', () => {
    const { system, observed, watcher } = harness();

    system.fire('window-responding', { uuid: 'fx-trader', name: 'fx-trader' }); // nothing armed
    system.fire('application-closed', {}); // no uuid at all

    // Observability is the deliverable: a live run under a real runtime is how we learn which
    // events our entity mix actually emits, so unmapped shapes must still surface.
    expect(observed.map((o) => o.event)).toEqual(['window-responding', 'application-closed']);
    expect(observed.every((o) => o.disposition === 'observed')).toBe(true);
    watcher.stop();
  });

  it('wires the rest of the candidate list when the runtime rejects one event', () => {
    const system = new FakeSystem();
    system.unknownEvents.add('view-crashed');
    const watcher = new ContainerLifecycleWatcher({ system });
    const evictions: unknown[] = [];
    watcher.events.on('evict', (e) => evictions.push(e));

    expect(() => watcher.start()).not.toThrow();
    expect(system.listeners.has('view-crashed')).toBe(false);
    system.fire('window-closed', { uuid: 'fx-trader', name: 'fx-trader' });
    expect(evictions).toHaveLength(1);
    watcher.stop();
  });

  it('stop() removes every listener and clears every timer', async () => {
    const { system, watcher, evictions } = harness({ graceMs: 20 });
    system.fire('window-not-responding', { uuid: 'fx-trader', name: 'fx-trader' });
    expect(system.listeners.size).toBeGreaterThan(0);

    watcher.stop();

    expect(system.listeners.size).toBe(0);
    await wait(50);
    expect(evictions).toHaveLength(0); // the armed grace timer died with the watcher
  });

  it('refuses a second start()', () => {
    const { watcher } = harness();
    expect(() => watcher.start()).toThrow(/already started/);
    watcher.stop();
  });

  it('is inert without a fin.System surface (dev browser)', () => {
    // No `system` option and no ambient `fin` — the dev-browser shape exactly.
    const watcher = new ContainerLifecycleWatcher();
    expect(watcher.attached).toBe(false);
    expect(() => watcher.start()).not.toThrow();
    watcher.stop();
  });
});

describe('lifecycle eviction through the control plane', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  function bus(hub: MemoryHub, appId: string, instanceId?: string): PlatformBus {
    return new PlatformBus({
      appId,
      ...(instanceId !== undefined ? { instanceId } : {}),
      transport: new MemoryTransport(hub),
      requestTimeoutMs: 800,
      reconnectBaseMs: 1,
      reconnectCapMs: 5,
    });
  }

  // The control plane only ever sees the LifecycleSource seam — which is what keeps
  // `@platform/kernel` testable without an OpenFin runtime: a real watcher over a FakeSystem.
  async function harness(lifecycle?: LifecycleSource) {
    const hub = new MemoryHub();
    const kernelBus = bus(hub, 'platform-kernel');
    await kernelBus.start();
    const kernel = new KernelControlPlane(kernelBus, {
      helloIntervalMs: 60_000,
      sweepIntervalMs: 30,
      appTtlMs: 100,
      forwardTimeoutMs: 300,
      ...(lifecycle ? { lifecycle } : {}),
    });
    kernel.start();

    // Two independent observers: the bridge on the kernel link, the router on the app-facing
    // control plane (that is exactly how NativeResourceBridge learns about unregistration).
    const onLink: unknown[] = [];
    const onControl: unknown[] = [];
    const observer = bus(hub, 'observer');
    await observer.start();
    observer.subscribe(KernelTopics.kernelBridge, (env: Envelope) => {
      if (env.kind === 'publish') onLink.push(env.payload);
    });
    observer.subscribe(Topics.control, (env: Envelope) => {
      if (env.kind === 'publish') onControl.push(env.payload);
    });

    cleanups.push(async () => {
      kernel.stop();
      await kernelBus.close();
      await observer.close();
    });
    return { hub, kernel, onLink, onControl };
  }

  async function registerAttestedApp(hub: MemoryHub, kernel: KernelControlPlane): Promise<void> {
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());
    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });
    // The memory transport cannot attest, so stamp the binding the OpenFin transport would
    // have supplied. What is under test here is the eviction fan-out, not the capture.
    kernel.registry.register(registrationOf('fx-trader', 'trader-1'), {
      uuid: 'fx-trader',
      name: 'fx-trader',
    });
  }

  it('fans a lifecycle eviction out to BOTH the bridge link and platform/control', async () => {
    const { hub, kernel, onLink, onControl } = await harness();
    await registerAttestedApp(hub, kernel);

    const evicted = kernel.evictByContainerIdentity({ uuid: 'fx-trader', name: 'fx-trader' }, 'view-crashed');
    await wait(30);

    expect(evicted).toBe(1);
    const expected = { type: 'capabilities.unregister', appId: 'fx-trader', instanceId: 'trader-1' };
    // The bridge leg drops the MCP surface immediately...
    expect(onLink).toContainEqual(expect.objectContaining(expected));
    // ...and the control leg is what tears down the router's native PrivateChannel for the
    // dead app's stream. Same frame an app publishes on graceful unregister — no new shape.
    expect(onControl).toContainEqual(expect.objectContaining(expected));
  });

  it('takes the same path as a TTL eviction', async () => {
    const { hub, kernel, onLink, onControl } = await harness();
    await registerAttestedApp(hub, kernel);

    await wait(250); // > appTtlMs with no heartbeats

    const expected = { type: 'capabilities.unregister', appId: 'fx-trader', instanceId: 'trader-1' };
    expect(onLink).toContainEqual(expect.objectContaining(expected));
    expect(onControl).toContainEqual(expect.objectContaining(expected));
  });

  it('evicting an entity with no registrations announces nothing', async () => {
    const { hub, kernel, onLink, onControl } = await harness();
    await registerAttestedApp(hub, kernel);
    onLink.length = 0;
    onControl.length = 0;

    expect(kernel.evictByContainerIdentity({ uuid: 'some-other-app' })).toBe(0);
    await wait(30);

    expect(onLink).not.toContainEqual(expect.objectContaining({ type: 'capabilities.unregister' }));
    expect(onControl).not.toContainEqual(expect.objectContaining({ type: 'capabilities.unregister' }));
  });

  it('starts and stops an injected lifecycle source and evicts on its signal', async () => {
    const watcher = new ContainerLifecycleWatcher({ system: new FakeSystem(), notRespondingGraceMs: 50 });
    const startSpy = vi.spyOn(watcher, 'start');
    const stopSpy = vi.spyOn(watcher, 'stop');
    const { hub, kernel, onLink, onControl } = await harness(watcher);
    await registerAttestedApp(hub, kernel);

    expect(startSpy).toHaveBeenCalledOnce();
    watcher.events.emit('evict', { identity: { uuid: 'fx-trader', name: 'fx-trader' }, reason: 'view-crashed', gone: true });
    await wait(30);

    const expected = { type: 'capabilities.unregister', appId: 'fx-trader', instanceId: 'trader-1' };
    expect(onLink).toContainEqual(expect.objectContaining(expected));
    expect(onControl).toContainEqual(expect.objectContaining(expected));

    kernel.stop();
    expect(stopSpy).toHaveBeenCalledOnce();
  });

  it('surfaces the watcher narration on the kernel activity feed', async () => {
    const system = new FakeSystem();
    const watcher = new ContainerLifecycleWatcher({ system, notRespondingGraceMs: 50 });
    const { kernel } = await harness(watcher);
    const feed: Array<{ kind: string; text: string }> = [];
    kernel.events.on('activity', (a) => feed.push(a));

    system.fire('window-not-responding', { uuid: 'fx-trader', name: 'fx-trader' });

    expect(feed.filter((f) => f.kind === 'lifecycle')).toHaveLength(1);
    expect(feed[0]!.text).toContain('not responding');
  });
});
