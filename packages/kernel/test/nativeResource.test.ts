import { afterEach, describe, expect, it } from 'vitest';
import {
  MemoryHub,
  MemoryTransport,
  PlatformBus,
  RESOURCE_DATA_CONTEXT,
  RESOURCE_REQUEST_CONTEXT,
  Topics,
  resourceStreamIntent,
  setLogLevel,
  type Fdc3IntentResolution,
  type Fdc3Listener,
  type Fdc3PrivateChannel,
  type Fdc3Subset,
  type NativeFdc3,
} from '@platform/interop';
import { NativeResourceBridge } from '../src/nativeResourceBridge.js';
import { createKernelInteropOverride } from '../src/interopBroker.js';

setLogLevel('error');

function wait(ms: number): Promise<void> {
  return new Promise((r) => setTimeout(r, ms));
}

function bus(hub: MemoryHub, appId: string): PlatformBus {
  return new PlatformBus({
    appId,
    transport: new MemoryTransport(hub),
    requestTimeoutMs: 800,
    reconnectBaseMs: 1,
    reconnectCapMs: 5,
  });
}

/** Consumer-side PrivateChannel fake as the ROUTER uses it: it listens for data and disconnects. */
class FakeRouterPrivateChannel implements Fdc3PrivateChannel {
  dataHandler: ((context: Record<string, unknown>) => void) | undefined;
  unsubscribed = false;
  disconnected = false;

  addContextListener(
    _contextType: string | null,
    handler: (context: Record<string, unknown>) => void,
  ): Promise<Fdc3Listener> {
    this.dataHandler = handler;
    return Promise.resolve({
      unsubscribe: () => {
        this.unsubscribed = true;
        this.dataHandler = undefined;
      },
    });
  }
  broadcast(): void {
    /* provider side; unused here */
  }
  disconnect(): void {
    this.disconnected = true;
  }
}

class FakeRouterNative implements NativeFdc3 {
  readonly brokerUuid = 'platform-kernel';
  readonly raises: Array<{ intent: string; context: Record<string, unknown>; target?: { appId: string } }> = [];
  pc = new FakeRouterPrivateChannel();
  failNext = false;

  readonly fdc3: Fdc3Subset = {
    addIntentListener: () => Promise.resolve({ unsubscribe: () => undefined }),
    raiseIntent: (intent, context, target): Promise<Fdc3IntentResolution> => {
      this.raises.push({ intent, context, ...(target ? { target } : {}) });
      if (this.failNext) return Promise.reject(new Error('no owner for stream'));
      return Promise.resolve({ getResult: () => Promise.resolve(this.pc as unknown) });
    },
  };
}

describe('NativeResourceBridge', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  async function harness() {
    const hub = new MemoryHub();
    const routerBus = bus(hub, 'interop-router');
    await routerBus.start();
    const native = new FakeRouterNative();
    const bridge = new NativeResourceBridge(routerBus, native, { handoverTimeoutMs: 400 });
    bridge.start();

    // Stand-in for the .NET bridge: it authors channel.listeners counts and consumes republished
    // channel.data — the same surface as the real MCP-side subscriber authority.
    const mcp = bus(hub, 'mcp-bridge');
    await mcp.start();
    const data: unknown[] = [];
    mcp.subscribe(Topics.channel('gallery.ticks'), (env) => {
      const p = env.payload as { type: string; data?: unknown };
      if (p.type === 'channel.data') data.push(p.data);
    });

    const emit = (count: number): void =>
      mcp.publish(Topics.channel('gallery.ticks'), { type: 'channel.listeners', channelId: 'gallery.ticks', count });

    cleanups.push(async () => {
      bridge.stop();
      await routerBus.close();
      await mcp.close();
    });
    return { hub, bridge, native, emit, data };
  }

  function registrationWithChannel(channelId: string) {
    return {
      appId: 'gallery',
      instanceId: 'gallery-1',
      appTitle: 'Gallery',
      tools: [],
      resources: [
        {
          uri: 'gallery://ticks',
          name: 'Gallery ticks',
          mimeType: 'application/json',
          binding: { type: 'channel' as const, channelId },
        },
      ],
    };
  }

  it('raises the suffixed intent untargeted on 0→1, republishes PC data, unwinds on →0', async () => {
    const { bridge, native, emit, data } = await harness();
    bridge.watch('gallery.ticks');

    emit(1);
    await wait(30);

    // Engaged the native plane with an UNTARGETED, channel-suffixed raise + request context.
    expect(native.raises).toHaveLength(1);
    expect(native.raises[0]).toEqual({
      intent: resourceStreamIntent('gallery.ticks'),
      context: { type: RESOURCE_REQUEST_CONTEXT, channelId: 'gallery.ticks' },
    });

    // Data broadcast on the PC is republished onto the bus channel (bridge cache path untouched).
    native.pc.dataHandler?.({ type: RESOURCE_DATA_CONTEXT, channelId: 'gallery.ticks', data: { tick: 7 } });
    await wait(20);
    expect(data).toContainEqual({ tick: 7 });

    // →0 removes the context listener and disconnects the PC (no pooling).
    emit(0);
    await wait(20);
    expect(native.pc.unsubscribed).toBe(true);
    expect(native.pc.disconnected).toBe(true);
  });

  it('degrades a failed handover without throwing, and re-engages when demand returns', async () => {
    const { bridge, native, emit } = await harness();
    bridge.watch('gallery.ticks');

    native.failNext = true;
    emit(1);
    await wait(30);
    // The raise was attempted and failed; no PC is engaged, and nothing threw to the count handler.
    expect(native.raises).toHaveLength(1);
    expect(native.pc.disconnected).toBe(false);

    // A later demand cycle (→0 then →1) re-attempts and now succeeds.
    native.failNext = false;
    emit(0);
    await wait(10);
    emit(1);
    await wait(30);
    expect(native.raises).toHaveLength(2);
    expect(native.pc.dataHandler).toBeTypeOf('function');
  });

  it('discovers a channel from a registration on platform/control and then serves its demand', async () => {
    const { hub, native, emit } = await harness();
    // A registering app announces its capability set on the app-facing control plane. The bridge
    // (started in the harness, subscribed to platform/control) learns the resource channelId from
    // it and begins watching — no wire-shape change, no shadow registry.
    const app = bus(hub, 'gallery');
    await app.start();
    cleanups.push(() => app.close());
    app.publish(Topics.control, {
      type: 'capabilities.register',
      registration: registrationWithChannel('gallery.ticks'),
    });
    await wait(20);

    // Demand on the discovered channel now engages the native plane.
    emit(1);
    await wait(30);
    expect(native.raises).toHaveLength(1);
    expect(native.raises[0]?.intent).toBe(resourceStreamIntent('gallery.ticks'));
  });

  it('unregistration unwatches the channel and disconnects any live stream', async () => {
    const { hub, native, emit } = await harness();
    const app = bus(hub, 'gallery');
    await app.start();
    cleanups.push(() => app.close());
    app.publish(Topics.control, {
      type: 'capabilities.register',
      registration: registrationWithChannel('gallery.ticks'),
    });
    await wait(20);
    emit(1);
    await wait(30);
    expect(native.raises).toHaveLength(1);

    // The app gracefully unregisters: the stream must unwind with it, and later demand
    // for the now-ownerless channel must not raise into the void.
    app.publish(Topics.control, { type: 'capabilities.unregister', appId: 'gallery', instanceId: 'gallery-1' });
    await wait(20);
    expect(native.pc.disconnected).toBe(true);
    emit(0);
    emit(1);
    await wait(30);
    expect(native.raises).toHaveLength(1);
  });

  it('heals a router that joined late: unseen heartbeat → bridge.resync → discovery', async () => {
    const { hub, native, emit } = await harness();
    const app = bus(hub, 'gallery');
    await app.start();
    cleanups.push(() => app.close());

    // The app registered BEFORE this router existed (harness bridge started fresh), so the
    // only signal it emits now is its heartbeat. The router must ask it to re-register —
    // the same resync pattern the .NET bridge uses for unknown heartbeats.
    const resyncs: string[] = [];
    app.subscribe(Topics.control, (env) => {
      const p = env.payload as { type?: string; instanceId?: string };
      if (p.type === 'bridge.resync' && p.instanceId === 'gallery-1') {
        resyncs.push(p.instanceId);
        // The app's client re-registers (bulk + idempotent) in response.
        app.publish(Topics.control, {
          type: 'capabilities.register',
          registration: registrationWithChannel('gallery.ticks'),
        });
      }
    });
    app.publish(Topics.control, { type: 'heartbeat', appId: 'gallery', instanceId: 'gallery-1', seq: 7 });
    await wait(30);
    expect(resyncs).toEqual(['gallery-1']);

    // Discovery caught up: demand engages the native plane; further heartbeats ask nothing.
    emit(1);
    await wait(30);
    expect(native.raises).toHaveLength(1);
    app.publish(Topics.control, { type: 'heartbeat', appId: 'gallery', instanceId: 'gallery-1', seq: 8 });
    await wait(20);
    expect(resyncs).toEqual(['gallery-1']);
  });

  it('reconciles a count flap that lands during an in-flight handover (no wedged channel)', async () => {
    const { bridge, native, emit } = await harness();
    bridge.watch('gallery.ticks');

    // Hold the handover open so count edges arrive mid-flight.
    let releaseResult: ((pc: unknown) => void) | undefined;
    native.fdc3.raiseIntent = (intent, context, target) => {
      native.raises.push({ intent, context, ...(target ? { target } : {}) });
      return Promise.resolve({ getResult: () => new Promise((res) => (releaseResult = res)) });
    };

    emit(1); // starts engaging; getResult now pending
    await wait(20);
    expect(native.raises).toHaveLength(1);
    emit(0); // flap down while in flight — deferred, not acted on
    emit(1); // …and back up
    await wait(10);
    releaseResult?.(native.pc); // handover lands with final level = 1
    await wait(30);

    // The channel is fully engaged (data listener live), not wedged half-torn-down.
    expect(native.pc.dataHandler).toBeDefined();
    expect(native.pc.disconnected).toBe(false);

    // And a flap that ENDS at zero tears the stream down after the flight lands.
    emit(0);
    await wait(20);
    expect(native.pc.disconnected).toBe(true);
  });
});

describe('kernel interop broker resolver (Stage 4B)', () => {
  /** Minimal stand-in for the runtime's InteropBroker base class. */
  class FakeInteropBroker {
    readonly targets: Array<Record<string, unknown>> = [];
    async setIntentTarget(_intent: unknown, target: Record<string, unknown>): Promise<void> {
      this.targets.push(target);
    }
  }

  it('resolves a targetless resource-stream raise to the registry owner', async () => {
    const factory = createKernelInteropOverride({
      resolveIntentTarget: (intent) =>
        intent === resourceStreamIntent('gallery.ticks') ? { appId: 'gallery' } : undefined,
    });
    const broker = await factory(FakeInteropBroker);

    const result = await broker.handleFiredIntent({ name: resourceStreamIntent('gallery.ticks') }, { name: 'interop-router' });
    expect(result).toEqual({ source: { appId: 'gallery' } });
    expect(broker.targets).toContainEqual({ uuid: 'gallery', name: 'gallery' });
  });

  it('throws when there is no explicit target and the resolver has no hit', async () => {
    const factory = createKernelInteropOverride({ resolveIntentTarget: () => undefined });
    const broker = await factory(FakeInteropBroker);

    await expect(broker.handleFiredIntent({ name: 'SomethingElse' }, {})).rejects.toThrow(/no target/);
  });

  it('lets an explicit target win over the resolver', async () => {
    let resolverCalled = false;
    const factory = createKernelInteropOverride({
      resolveIntentTarget: () => {
        resolverCalled = true;
        return { appId: 'gallery' };
      },
    });
    const broker = await factory(FakeInteropBroker);

    const result = await broker.handleFiredIntent(
      { name: resourceStreamIntent('gallery.ticks'), metadata: { target: { appId: 'fx-trader' } } },
      { name: 'interop-router' },
    );
    expect(result).toEqual({ source: { appId: 'fx-trader' } });
    expect(resolverCalled).toBe(false);
  });
});
