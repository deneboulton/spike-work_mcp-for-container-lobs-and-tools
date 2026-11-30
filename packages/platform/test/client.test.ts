import { afterEach, describe, expect, it } from 'vitest';
import { z } from 'zod';
import {
  ErrorCodes,
  MemoryHub,
  MemoryTransport,
  PlatformBus,
  PlatformError,
  Topics,
  RegisterCapabilitiesSchema,
  setLogLevel,
  type CapabilityRegistration,
  type RegistrationAck,
} from '@platform/interop';
import {
  RESOURCE_DATA_CONTEXT,
  RESOURCE_REQUEST_CONTEXT,
  resourceStreamIntent,
  type Fdc3Listener,
  type Fdc3PrivateChannel,
  type Fdc3Subset,
  type NativeFdc3,
} from '@platform/interop';
import {
  connectPlatform,
  templateCompletionTopic,
  templateReadTopic,
  viewReadTopic,
  toolRequestTopic,
  type PlatformClient,
} from '../src/index.js';

setLogLevel('error');

function wait(ms: number): Promise<void> {
  return new Promise((r) => setTimeout(r, ms));
}

/**
 * In-memory stand-in for the container's native FDC3 fabric. `addIntentListener` records
 * handlers so a test can fire an intent as the kernel broker would; `fire` mirrors the
 * FDC3 2.0 shape (context + `{ source: { appId } }` metadata). It is attached onto a live
 * client's `interop.native` — the least invasive honest seam, since that is exactly the
 * property `connectInterop` sets when a real broker is reachable.
 */
/**
 * Provider-side PrivateChannel fake: records the lifecycle callbacks the app wires, and lets a
 * test drive them as the container would when a consumer (the router) listens / unsubscribes /
 * disconnects. `broadcasts` captures the data fanned out to this channel.
 */
class FakePrivateChannel implements Fdc3PrivateChannel {
  readonly broadcasts: Record<string, unknown>[] = [];
  disconnected = false;
  private onAdd: ((contextType?: string) => void) | undefined;
  private onUnsub: ((contextType?: string) => void) | undefined;
  private onDisc: (() => void) | undefined;

  addContextListener(): Promise<Fdc3Listener> {
    // Consumer-side API; unused by the provider (app) leg, present only to satisfy the type.
    return Promise.resolve({ unsubscribe: () => undefined });
  }
  broadcast(context: Record<string, unknown>): void {
    this.broadcasts.push(context);
  }
  onAddContextListener(handler: (contextType?: string) => void): Fdc3Listener {
    this.onAdd = handler;
    return { unsubscribe: () => (this.onAdd = undefined) };
  }
  onUnsubscribe(handler: (contextType?: string) => void): Fdc3Listener {
    this.onUnsub = handler;
    return { unsubscribe: () => (this.onUnsub = undefined) };
  }
  onDisconnect(handler: () => void): Fdc3Listener {
    this.onDisc = handler;
    return { unsubscribe: () => (this.onDisc = undefined) };
  }
  disconnect(): void {
    this.disconnected = true;
  }

  // ---- test drivers (what the container would fire) ----
  simulateListen(): void {
    this.onAdd?.(RESOURCE_DATA_CONTEXT);
  }
  simulateUnsubscribe(): void {
    this.onUnsub?.(RESOURCE_DATA_CONTEXT);
  }
  simulateDisconnect(): void {
    this.onDisc?.();
  }
}

class FakeNativeFdc3 implements NativeFdc3 {
  readonly brokerUuid = 'platform-kernel';
  private readonly handlers = new Map<
    string,
    (context: Record<string, unknown>, metadata?: { source?: { appId: string } }) => Promise<unknown> | unknown
  >();
  readonly unsubscribed: string[] = [];
  readonly privateChannels: FakePrivateChannel[] = [];

  readonly fdc3: Fdc3Subset = {
    addIntentListener: (intent, handler): Promise<Fdc3Listener> => {
      this.handlers.set(intent, handler);
      return Promise.resolve({
        unsubscribe: () => {
          this.handlers.delete(intent);
          this.unsubscribed.push(intent);
        },
      });
    },
    raiseIntent: () => Promise.reject(new Error('raiseIntent is the router path, not exercised here')),
    createPrivateChannel: (): Promise<Fdc3PrivateChannel> => {
      const pc = new FakePrivateChannel();
      this.privateChannels.push(pc);
      return Promise.resolve(pc);
    },
  };

  has(intent: string): boolean {
    return this.handlers.has(intent);
  }

  /**
   * Deliver a context to the wired native handler, as the kernel broker would. Always returns a
   * promise (the real fabric awaits the handler), so a synchronous validation throw surfaces as
   * a rejection rather than a synchronous throw.
   */
  fire(intent: string, context: Record<string, unknown>, raisedByAppId = 'agent-app'): Promise<unknown> {
    const handler = this.handlers.get(intent);
    if (!handler) throw new Error(`no native handler wired for ${intent}`);
    return Promise.resolve().then(() => handler(context, { source: { appId: raisedByAppId } }));
  }
}

/** Minimal in-memory stand-in for the .NET bridge's control-plane behaviour. */
class FakeBridge {
  readonly bus: PlatformBus;
  readonly registrations: CapabilityRegistration[] = [];
  sessionId = 'session-1';
  acceptRegistrations = true;

  constructor(hub: MemoryHub) {
    this.bus = new PlatformBus({
      appId: 'mcp-bridge',
      transport: new MemoryTransport(hub),
      requestTimeoutMs: 500,
      reconnectBaseMs: 1,
      reconnectCapMs: 5,
    });
  }

  async start(): Promise<void> {
    await this.bus.start();
    this.bus.handleRequests(Topics.control, (payload) => {
      const reg = RegisterCapabilitiesSchema.safeParse(payload);
      if (!reg.success) throw new Error('unsupported control request');
      if (!this.acceptRegistrations) throw new Error('bridge rejecting registrations');
      this.registrations.push(reg.data.registration);
      const ack: RegistrationAck = {
        accepted: true,
        bridgeSessionId: this.sessionId,
        tools: reg.data.registration.tools.map((t) => ({ name: t.name, accepted: true })),
        resources: reg.data.registration.resources.map((r) => ({ name: r.uri, accepted: true })),
      };
      return ack;
    });
  }

  hello(): void {
    this.bus.publish(Topics.control, {
      type: 'bridge.hello',
      sessionId: this.sessionId,
      heartbeatIntervalMs: 1_000,
    });
  }

  emitListeners(channelId: string, count: number): void {
    this.bus.publish(Topics.channel(channelId), { type: 'channel.listeners', channelId, count });
  }
}

describe('PlatformClient registration', () => {
  const cleanups: (() => Promise<void>)[] = [];

  async function makeClient(hub: MemoryHub, appId = 'fx-trader'): Promise<PlatformClient> {
    const client = await connectPlatform({
      appId,
      appTitle: 'FX Trader',
      transport: new MemoryTransport(hub),
      registrationBaseMs: 5,
      registrationCapMs: 20,
      registrationTimeoutMs: 200,
      busOptions: { requestTimeoutMs: 500, reconnectBaseMs: 1, reconnectCapMs: 5 },
    });
    cleanups.push(() => client.close());
    return client;
  }

  afterEach(async () => {
    await Promise.all(cleanups.splice(0).map((fn) => fn().catch(() => undefined)));
  });

  it('bulk-registers accumulated tools and resources in one message', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    client.registerIntentTool({
      name: 'create-fx-order',
      description: 'Populate the order ticket',
      input: z.object({ symbol: z.string(), side: z.enum(['BUY', 'SELL']) }),
      intent: 'CreateFxOrder',
      contextType: 'demo.fx.order',
    });
    client.registerRequestTool({
      name: 'get-quote',
      description: 'Get an indicative quote',
      input: z.object({ symbol: z.string() }),
      handler: ({ symbol }) => ({ symbol, bid: 1.1, ask: 1.2 }),
    });
    client.registerResource({
      uri: 'fx://blotter',
      name: 'FX blotter',
      channelId: 'fx.blotter',
      snapshot: () => [],
    });

    const ack = await client.whenRegistered();
    expect(ack.accepted).toBe(true);
    // Debounce coalesced the three register calls into a single registration.
    expect(bridge.registrations).toHaveLength(1);
    const reg = bridge.registrations[0]!;
    expect(reg.appId).toBe('fx-trader');
    expect(reg.tools.map((t) => t.name).sort()).toEqual(['create-fx-order', 'get-quote']);
    expect(reg.tools.find((t) => t.name === 'create-fx-order')?.binding).toEqual({
      type: 'intent',
      intent: 'CreateFxOrder',
      contextType: 'demo.fx.order',
    });
    expect(reg.tools.find((t) => t.name === 'get-quote')?.inputSchema['type']).toBe('object');
    expect(reg.resources[0]?.binding.channelId).toBe('fx.blotter');
  });

  it('puts a declared result type on the intent binding, and omits it when undeclared', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    // Declared: what a raise gets BACK, which is not the input contextType beside it. This is
    // what makes the desk visible to findIntent(intent, context, 'demo.fx.orderAck').
    client.registerIntentTool({
      name: 'create-fx-order',
      description: 'Populate the order ticket',
      input: z.object({ symbol: z.string() }),
      output: z.object({ orderId: z.string() }),
      intent: 'CreateFxOrder',
      contextType: 'demo.fx.order',
      resultType: 'demo.fx.orderAck',
    });
    // Undeclared, with an `output` schema present — proof the field is NOT derived from the
    // output shape. A zod object describes a shape; a result type is a name from a shared
    // context vocabulary, and there is nothing in the shape to read the name off.
    client.registerIntentTool({
      name: 'set-banner',
      description: 'Show a banner',
      input: z.object({ text: z.string() }),
      output: z.object({ banner: z.string() }),
      intent: 'SetStatusBanner',
      contextType: 'demo.banner',
    });

    await client.whenRegistered();
    const reg = bridge.registrations.at(-1)!;
    expect(reg.tools.find((t) => t.name === 'create-fx-order')?.binding).toEqual({
      type: 'intent',
      intent: 'CreateFxOrder',
      contextType: 'demo.fx.order',
      resultType: 'demo.fx.orderAck',
    });
    expect(reg.tools.find((t) => t.name === 'set-banner')?.binding).toEqual({
      type: 'intent',
      intent: 'SetStatusBanner',
      contextType: 'demo.banner',
    });
  });

  it('keeps retrying registration until the bridge becomes available', async () => {
    const hub = new MemoryHub();
    const client = await makeClient(hub);

    client.registerRequestTool({
      name: 'late-tool',
      description: 'registered before the bridge exists',
      input: z.object({}),
      handler: () => 'ok',
    });
    const acked = client.whenRegistered();

    await wait(100); // several failed attempts happen here
    const bridge = new FakeBridge(hub);
    await bridge.start();

    const ack = await acked;
    expect(ack.accepted).toBe(true);
    expect(bridge.registrations.length).toBeGreaterThanOrEqual(1);
  });

  it('re-registers when the bridge requests a resync (evicted while alive)', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    client.registerRequestTool({
      name: 'a-tool',
      description: 'x',
      input: z.object({}),
      handler: () => 'ok',
    });
    await client.whenRegistered();
    expect(bridge.registrations).toHaveLength(1);
    const instanceId = bridge.registrations[0]!.instanceId;

    // The bridge evicted us (frozen tab) and now sees our heartbeat: it asks this
    // specific instance to register again. Same bridge session — hello wouldn't help.
    bridge.bus.publish(Topics.control, { type: 'bridge.resync', instanceId });
    await wait(150);
    expect(bridge.registrations.length).toBeGreaterThanOrEqual(2);

    // A resync addressed to some other instance must be ignored.
    const countBefore = bridge.registrations.length;
    bridge.bus.publish(Topics.control, { type: 'bridge.resync', instanceId: 'someone-else' });
    await wait(150);
    expect(bridge.registrations.length).toBe(countBefore);
  });

  it('re-registers when the bridge announces a new session', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    client.registerRequestTool({
      name: 'a-tool',
      description: 'x',
      input: z.object({}),
      handler: () => 'ok',
    });
    await client.whenRegistered();
    expect(bridge.registrations).toHaveLength(1);

    bridge.sessionId = 'session-2'; // simulated bridge restart
    bridge.hello();
    await wait(150);

    expect(bridge.registrations.length).toBeGreaterThanOrEqual(2);
  });

  it('serves request-bound tools with input validation', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    client.registerRequestTool({
      name: 'get-quote',
      description: 'quote',
      input: z.object({ symbol: z.string().min(6) }),
      handler: ({ symbol }) => ({ symbol, bid: 1.0847 }),
    });
    await client.whenRegistered();

    const topic = toolRequestTopic('fx-trader', 'get-quote');
    await expect(bridge.bus.request(topic, { symbol: 'EURUSD' })).resolves.toEqual({
      symbol: 'EURUSD',
      bid: 1.0847,
    });
    await expect(bridge.bus.request(topic, { symbol: 'no' })).rejects.toMatchObject({
      code: 'VALIDATION_FAILED',
    });
  });

  it('wires an intent listener from the spec handler, behind input validation', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    client.registerIntentTool({
      name: 'set-banner',
      description: 'banner',
      input: z.object({ text: z.string().min(1) }),
      intent: 'SetBanner',
      contextType: 'demo.banner',
      handler: ({ text }, meta) => ({ shown: text, raisedBy: meta.raisedBy }),
    });
    await client.whenRegistered();

    // The bridge raises the intent exactly as the router would; the spec-wired listener
    // answers with the handler's result, and meta carries the raiser's identity.
    const raise = { type: 'intent.raise', intent: 'SetBanner', context: { type: 'demo.banner', text: 'hi' } };
    await expect(bridge.bus.request(Topics.intent('SetBanner'), raise)).resolves.toEqual({
      shown: 'hi',
      raisedBy: 'mcp-bridge',
    });

    // A context that fails the input schema never reaches the handler.
    const bad = { type: 'intent.raise', intent: 'SetBanner', context: { type: 'demo.banner', text: '' } };
    await expect(bridge.bus.request(Topics.intent('SetBanner'), bad)).rejects.toMatchObject({
      code: 'VALIDATION_FAILED',
    });

    // unregisterTool unwires the listener along with the surface: the raise now times out.
    client.unregisterTool('set-banner');
    await client.whenRegistered();
    await expect(bridge.bus.request(Topics.intent('SetBanner'), raise, { timeoutMs: 100 })).rejects.toMatchObject({
      code: 'TIMEOUT',
    });
  });

  it('serves a spec intent handler over the native fabric with the SAME validation', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    // Attach the native fabric before registering, mirroring connectInterop wiring it at connect.
    const native = new FakeNativeFdc3();
    client.interop.native = native;

    let reached = 0;
    client.registerIntentTool({
      name: 'set-banner',
      description: 'banner',
      input: z.object({ text: z.string().min(1) }),
      intent: 'SetBanner',
      contextType: 'demo.banner',
      handler: ({ text }, meta) => {
        reached++;
        return { shown: text, raisedBy: meta.raisedBy };
      },
    });
    await client.whenRegistered();
    // addIntentListener resolves on a microtask; let the native wire settle.
    await wait(5);
    expect(native.has('SetBanner')).toBe(true);

    // A native fire lands on the same handler; raisedBy comes from the FDC3 source appId.
    // What the FABRIC sees is the context-shaped result envelope (FDC3 drops type-less
    // objects) — the router unwraps it, so callers still get the bare handler result.
    await expect(native.fire('SetBanner', { type: 'demo.banner', text: 'hi' }, 'mcp-agent')).resolves.toEqual({
      type: 'platform.nativeResult',
      value: { shown: 'hi', raisedBy: 'mcp-agent' },
    });
    expect(reached).toBe(1);

    // A bad context is rejected by the SAME schema check and never reaches the handler. On the
    // native plane the rejection is RETURNED as the fault arm rather than thrown: a throw would
    // reach the runtime as a bare `IntentHandlerRejected` and mark the listener not ready.
    await expect(native.fire('SetBanner', { type: 'demo.banner', text: '' })).resolves.toMatchObject({
      type: 'platform.nativeResult',
      fault: { code: 'VALIDATION_FAILED', message: 'invalid input for tool set-banner' },
    });
    expect(reached).toBe(1);
  });

  it('returns a throwing handler`s fault as the envelope, and the listener keeps serving', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);
    const native = new FakeNativeFdc3();
    client.interop.native = native;

    let calls = 0;
    client.registerIntentTool({
      name: 'place-order',
      description: 'order',
      input: z.object({ pair: z.string() }),
      intent: 'PlaceOrder',
      contextType: 'demo.fx.order',
      handler: ({ pair }) => {
        calls++;
        if (calls === 1) throw new PlatformError(ErrorCodes.HandlerError, `desk closed for ${pair}`);
        if (calls === 2) throw new Error('plain failure');
        return { filled: pair };
      },
    });
    await client.whenRegistered();
    await wait(5);

    const first = await native.fire('PlaceOrder', { type: 'demo.fx.order', pair: 'EURUSD' });
    expect(first).toEqual({
      type: 'platform.nativeResult',
      fault: { code: 'HANDLER_ERROR', message: 'desk closed for EURUSD', retryable: false },
    });
    // Never an `error` member: the runtime's getResult() rejects any truthy one.
    expect(first).not.toHaveProperty('error');
    await expect(native.fire('PlaceOrder', { type: 'demo.fx.order', pair: 'GBPUSD' })).resolves.toMatchObject({
      fault: { code: 'HANDLER_ERROR', message: 'plain failure' },
    });
    await expect(native.fire('PlaceOrder', { type: 'demo.fx.order', pair: 'USDJPY' })).resolves.toEqual({
      type: 'platform.nativeResult',
      value: { filled: 'USDJPY' },
    });
  });

  it('strips the router`s deadline member before validation and the handler', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);
    const native = new FakeNativeFdc3();
    client.interop.native = native;

    const seen: unknown[] = [];
    client.registerIntentTool({
      name: 'place-order',
      description: 'order',
      // Strict: an unknown member would fail validation, so passing proves the strip.
      input: z.strictObject({ type: z.string(), pair: z.string() }),
      intent: 'PlaceOrder',
      contextType: 'demo.fx.order',
      handler: (input) => {
        seen.push(input);
        return 'ok';
      },
    });
    await client.whenRegistered();
    await wait(5);

    await expect(
      native.fire('PlaceOrder', { type: 'demo.fx.order', pair: 'EURUSD', 'platform.deadline': Date.now() + 5_000 }),
    ).resolves.toEqual({ type: 'platform.nativeResult', value: 'ok' });
    expect(seen).toEqual([{ type: 'demo.fx.order', pair: 'EURUSD' }]);
  });

  it('drops a delivery that arrives past its deadline with TIMEOUT, without running the handler', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);
    const native = new FakeNativeFdc3();
    client.interop.native = native;

    let reached = 0;
    client.registerIntentTool({
      name: 'place-order',
      description: 'order',
      input: z.object({ pair: z.string() }),
      intent: 'PlaceOrder',
      contextType: 'demo.fx.order',
      handler: () => {
        reached++;
        return 'ran';
      },
    });
    await client.whenRegistered();
    await wait(5);

    // A raise the runtime parked until the listener appeared, delivered after the caller gave up.
    await expect(
      native.fire('PlaceOrder', { type: 'demo.fx.order', pair: 'EURUSD', 'platform.deadline': Date.now() - 1 }),
    ).resolves.toMatchObject({ type: 'platform.nativeResult', fault: { code: 'TIMEOUT' } });
    expect(reached).toBe(0);
  });

  it('unregisterTool unwires BOTH the bus and native intent listeners', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    const native = new FakeNativeFdc3();
    client.interop.native = native;

    client.registerIntentTool({
      name: 'set-banner',
      description: 'banner',
      input: z.object({ text: z.string().min(1) }),
      intent: 'SetBanner',
      contextType: 'demo.banner',
      handler: ({ text }) => ({ shown: text }),
    });
    await client.whenRegistered();
    await wait(5);

    // Both planes are live: the bus raise resolves and the native handler is wired.
    const raise = { type: 'intent.raise', intent: 'SetBanner', context: { type: 'demo.banner', text: 'hi' } };
    await expect(bridge.bus.request(Topics.intent('SetBanner'), raise)).resolves.toEqual({ shown: 'hi' });
    expect(native.has('SetBanner')).toBe(true);

    client.unregisterTool('set-banner');
    await client.whenRegistered();
    await wait(5);

    // Bus listener gone (raise times out) AND the native listener was unsubscribed.
    await expect(bridge.bus.request(Topics.intent('SetBanner'), raise, { timeoutMs: 100 })).rejects.toMatchObject({
      code: 'TIMEOUT',
    });
    expect(native.has('SetBanner')).toBe(false);
    expect(native.unsubscribed).toContain('SetBanner');
  });

  it('without a native fabric, an intent tool wires only the bus path (no change)', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    expect(client.interop.native).toBeUndefined();
    expect(() =>
      client.registerIntentTool({
        name: 'set-banner',
        description: 'banner',
        input: z.object({ text: z.string().min(1) }),
        intent: 'SetBanner',
        contextType: 'demo.banner',
        handler: ({ text }) => ({ shown: text }),
      }),
    ).not.toThrow();
    await client.whenRegistered();

    const raise = { type: 'intent.raise', intent: 'SetBanner', context: { type: 'demo.banner', text: 'hi' } };
    await expect(bridge.bus.request(Topics.intent('SetBanner'), raise)).resolves.toEqual({ shown: 'hi' });
  });

  it('defaults an omitted input to the empty object schema', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    client.registerRequestTool({
      name: 'desk-clock',
      description: 'time',
      handler: () => ({ iso: '2026-07-16T00:00:00Z' }),
    });
    await client.whenRegistered();

    // The wire inputSchema is the empty OBJECT schema, not a missing/any schema.
    const tool = bridge.registrations.at(-1)!.tools.find((t) => t.name === 'desk-clock');
    expect(tool?.inputSchema).toMatchObject({ type: 'object' });

    await expect(bridge.bus.request(toolRequestTopic('fx-trader', 'desk-clock'), {})).resolves.toEqual({
      iso: '2026-07-16T00:00:00Z',
    });
  });

  it('rejects icon src that is not https: or data:image/* at registration', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    for (const src of ['javascript:alert(1)', 'data:text/html,<script>1</script>', 'http://insecure/x.png', 'file:///c/x.png']) {
      expect(() =>
        client.registerRequestTool({
          name: 'bad-icon',
          description: 'x',
          icons: [{ src, mimeType: 'image/png' }],
          handler: () => 'ok',
        }),
      ).toThrow(PlatformError);
    }

    // The legitimate SEP-973 sources register fine.
    client.registerRequestTool({
      name: 'good-icons',
      description: 'x',
      icons: [
        { src: 'https://example.com/icon.png', mimeType: 'image/png' },
        { src: 'data:image/svg+xml;utf8,<svg xmlns="http://www.w3.org/2000/svg"/>', mimeType: 'image/svg+xml' },
      ],
      handler: () => 'ok',
    });
    await client.whenRegistered();
    expect(bridge.registrations.at(-1)!.tools.map((t) => t.name)).toContain('good-icons');
  });

  it('ad-hoc deregistration re-syncs a reduced capability set and unwires handlers', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    client.registerRequestTool({
      name: 'get-quote',
      description: 'quote',
      input: z.object({ symbol: z.string() }),
      handler: ({ symbol }) => ({ symbol }),
    });
    client.registerRequestTool({
      name: 'keep-me',
      description: 'stays registered',
      input: z.object({}),
      handler: () => 'ok',
    });
    await client.whenRegistered();
    const topic = toolRequestTopic('fx-trader', 'get-quote');
    await expect(bridge.bus.request(topic, { symbol: 'EURUSD' })).resolves.toEqual({ symbol: 'EURUSD' });

    client.unregisterTool('get-quote');
    await client.whenRegistered();

    // The bridge received a full-set re-registration without the removed tool…
    const last = bridge.registrations.at(-1)!;
    expect(last.tools.map((t) => t.name)).toEqual(['keep-me']);
    // …and the handler is unwired, so calls now time out instead of being served.
    await expect(bridge.bus.request(topic, { symbol: 'EURUSD' }, { timeoutMs: 100 })).rejects.toMatchObject({
      code: 'TIMEOUT',
    });

    // Re-registering the same name after deregistration is allowed.
    client.registerRequestTool({
      name: 'get-quote',
      description: 'quote v2',
      input: z.object({ symbol: z.string() }),
      handler: ({ symbol }) => ({ symbol, v: 2 }),
    });
    await client.whenRegistered();
    await expect(bridge.bus.request(topic, { symbol: 'EURUSD' })).resolves.toEqual({ symbol: 'EURUSD', v: 2 });
  });

  it('requestSampling sends the app-initiated request and resolves the bridge answer', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    // Stand-in for the bridge's SamplingCoordinator: answer on platform/sampling like the
    // .NET side does after the client's LLM completes.
    const received: unknown[] = [];
    bridge.bus.handleRequests(Topics.sampling, (payload) => {
      received.push(payload);
      return { text: 'Mostly EURUSD buying.', model: 'fake-model', stopReason: 'endTurn' };
    });
    await wait(20);

    const result = await client.requestSampling({
      messages: [{ role: 'user', text: 'Summarise this blotter' }],
      systemPrompt: 'Be concise.',
      maxTokens: 400,
    });

    expect(result).toEqual({ text: 'Mostly EURUSD buying.', model: 'fake-model', stopReason: 'endTurn' });
    // The wire request carried the discriminator, the explicit appId and the knobs.
    expect(received[0]).toEqual({
      type: 'sampling.createMessage',
      appId: 'fx-trader',
      messages: [{ role: 'user', text: 'Summarise this blotter' }],
      systemPrompt: 'Be concise.',
      maxTokens: 400,
    });
  });

  it('requestSampling surfaces the honest no-capability error as a NO_HANDLER rejection', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    // The bridge's honest path: no connected MCP session declared the sampling capability.
    bridge.bus.handleRequests(Topics.sampling, () => {
      throw new PlatformError(ErrorCodes.NoHandler, 'no connected agent client supports sampling');
    });
    await wait(20);

    await expect(
      client.requestSampling({ messages: [{ role: 'user', text: 'Summarise' }], timeoutMs: 500 }),
    ).rejects.toMatchObject({ code: 'NO_HANDLER', message: expect.stringContaining('supports sampling') });
  });

  it('resolveDeferred publishes a task.complete frame on the control topic', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    const frames: unknown[] = [];
    bridge.bus.subscribe(Topics.control, (env) => {
      if ((env.payload as { type?: string }).type === 'task.complete') frames.push(env.payload);
    });
    await wait(20); // let the subscription attach before publishing

    const result = { orderId: 'ORD-9', status: 'FILLED', deskMessage: 'filled', rate: 1.2345 };
    client.resolveDeferred('ORD-9', result);
    await wait(20);

    expect(frames).toContainEqual({
      type: 'task.complete',
      appId: 'fx-trader',
      deferralId: 'ORD-9',
      result,
    });
  });

  it('registers a resource template and serves its read + completion over the invocation path', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    const orders: Record<string, unknown> = {
      'ORD-1': { orderId: 'ORD-1', status: 'FILLED', rate: 1.2345 },
      'ORD-2': { orderId: 'ORD-2', status: 'REJECTED' },
    };
    client.registerResourceTemplate({
      uriTemplate: 'fx://orders/{orderId}',
      name: 'FX order',
      description: 'One order by id',
      read: ({ orderId = '' }) => {
        const order = orders[orderId];
        if (!order) throw new Error(`no order ${orderId}`);
        return order;
      },
      complete: {
        orderId: (value) => Object.keys(orders).filter((id) => id.startsWith(value)),
      },
    });
    await client.whenRegistered();

    // The registration carried the template with a readTopic and the orderId completion.
    const reg = bridge.registrations.at(-1)!;
    const template = reg.resourceTemplates?.[0];
    expect(template?.uriTemplate).toBe('fx://orders/{orderId}');
    expect(template?.readTopic).toBe(templateReadTopic('fx-trader', 'FX order'));
    expect(template?.completions?.[0]?.variable).toBe('orderId');

    // The bridge dispatches an expansion read as a request carrying the concrete uri + vars.
    const read = await bridge.bus.request(templateReadTopic('fx-trader', 'FX order'), {
      uri: 'fx://orders/ORD-1',
      variables: { orderId: 'ORD-1' },
    });
    expect(read).toMatchObject({ orderId: 'ORD-1', status: 'FILLED' });

    // A completion is likewise a request; the app answers { values } filtered by the prefix.
    const completion = await bridge.bus.request(templateCompletionTopic('fx-trader', 'FX order', 'orderId'), {
      variable: 'orderId',
      value: 'ORD-2',
    });
    expect(completion).toEqual({ values: ['ORD-2'] });

    // An unknown id surfaces as a structured error, never a hang.
    await expect(
      bridge.bus.request(templateReadTopic('fx-trader', 'FX order'), { uri: 'fx://orders/ORD-9', variables: { orderId: 'ORD-9' } }),
    ).rejects.toMatchObject({ code: 'HANDLER_ERROR' });
  });

  it('registers a view, serves its html on the read topic, and links the tools that present through it', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    client.registerView({
      name: 'ticket',
      title: 'FX order ticket',
      csp: { connectDomains: ['https://api.example.com'] },
      permissions: ['clipboardWrite'],
      prefersBorder: true,
      html: () => '<!DOCTYPE html><html><body>ticket</body></html>',
    });
    client.registerIntentTool({
      name: 'create-fx-order',
      description: 'Populate the order ticket',
      intent: 'CreateFxOrder',
      contextType: 'demo.fx.order',
      view: 'ticket',
    });
    client.registerRequestTool({
      name: 'approve-order',
      description: 'Approve from inside the ticket',
      input: z.object({ orderId: z.string() }),
      visibility: ['app'],
      handler: () => ({ approved: true }),
    });
    await client.whenRegistered();

    // The registration carries the view with the platform-owned read topic, and each tool's
    // presentation fields exactly as declared.
    const reg = bridge.registrations.at(-1)!;
    expect(reg.views).toEqual([
      {
        name: 'ticket',
        title: 'FX order ticket',
        readTopic: viewReadTopic('fx-trader', 'ticket'),
        csp: { connectDomains: ['https://api.example.com'] },
        permissions: ['clipboardWrite'],
        prefersBorder: true,
      },
    ]);
    expect(reg.tools.find((t) => t.name === 'create-fx-order')?.view).toBe('ticket');
    expect(reg.tools.find((t) => t.name === 'approve-order')?.visibility).toEqual(['app']);

    // The bridge reads a view as a request carrying only its neutral name; the app answers { html }.
    const read = await bridge.bus.request(viewReadTopic('fx-trader', 'ticket'), { name: 'ticket' });
    expect(read).toEqual({ html: '<!DOCTYPE html><html><body>ticket</body></html>' });

    // Unregistering removes it from the next registration and stops answering reads.
    client.unregisterView('ticket');
    client.unregisterTool('create-fx-order');
    await client.whenRegistered();
    expect(bridge.registrations.at(-1)!.views).toBeUndefined();
    await expect(bridge.bus.request(viewReadTopic('fx-trader', 'ticket'), { name: 'ticket' }, { timeoutMs: 100 })).rejects.toBeDefined();
  });

  it('wires nothing for a view it refuses, so a corrected retry under the same name starts clean', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    expect(() => client.registerView({ name: 'ticket', permissions: ['telepathy' as never], html: () => '<!DOCTYPE html><html>first</html>' })).toThrow();
    client.registerView({ name: 'ticket', html: () => '<!DOCTYPE html><html>second</html>' });
    await client.whenRegistered();

    // Exactly one handler answers the read, and it is the corrected one.
    expect(await bridge.bus.request(viewReadTopic('fx-trader', 'ticket'), { name: 'ticket' })).toEqual({
      html: '<!DOCTYPE html><html>second</html>',
    });
  });

  /**
   * A result channel and a resource's channel both publish an absolute `channel.listeners` count on
   * their channel id, so sharing one id makes each overwrite the other's demand. The bridge refuses
   * such a tool per item; the client refuses it at registration so the author hears it where the
   * mistake was made, before anything is hosted.
   */
  it('refuses a result channel on a registered resource channel, in either order', async () => {
    const hub = new MemoryHub();
    const client = await makeClient(hub);
    const quoteTool = (name: string, channelId: string) => ({
      name,
      description: 'stream quotes',
      intent: 'StreamQuotes',
      contextType: 'fdc3.instrument',
      resultType: 'channel<demo.fx.quote>',
      resultChannel: { channelId, start: () => () => undefined },
      handler: () => 'ok',
    });

    client.registerResource({ uri: 'fx://quotes', name: 'Quotes', channelId: 'fx.quotes', snapshot: () => null });
    let refused: unknown;
    try {
      client.registerIntentTool(quoteTool('stream-quotes', 'fx.quotes'));
    } catch (err) {
      refused = err;
    }
    expect(refused).toBeInstanceOf(PlatformError);
    expect((refused as PlatformError).code).toBe(ErrorCodes.ValidationFailed);
    // Refused BEFORE anything was put: the same name registers cleanly on a channel of its own.
    client.registerIntentTool(quoteTool('stream-quotes', 'fx.quotes.stream'));

    // And the other way round: a resource may not take a channel a result channel already hosts.
    expect(() =>
      client.registerResource({ uri: 'fx://quotes-2', name: 'Quotes 2', channelId: 'fx.quotes.stream', snapshot: () => null }),
    ).toThrow(expect.objectContaining({ code: ErrorCodes.ValidationFailed }));
    // Once the tool is gone, its channel is free for a resource.
    client.unregisterTool('stream-quotes');
    client.registerResource({ uri: 'fx://quotes-2', name: 'Quotes 2', channelId: 'fx.quotes.stream', snapshot: () => null });
  });

  it('refuses a second view under one name, since one name is one ui:// address', async () => {
    const hub = new MemoryHub();
    const client = await makeClient(hub);
    client.registerView({ name: 'ticket', html: () => '<!DOCTYPE html><html></html>' });
    expect(() => client.registerView({ name: 'ticket', html: () => '<!DOCTYPE html><html></html>' })).toThrow(/already registered/);
  });

  it('deregistering a resource disposes its host (producer stops)', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    let running = 0;
    client.registerResource({
      uri: 'fx://blotter',
      name: 'blotter',
      channelId: 'fx.blotter',
      snapshot: () => [],
      start: () => {
        running++;
        return () => {
          running--;
        };
      },
    });
    await client.whenRegistered();
    bridge.emitListeners('fx.blotter', 1);
    await wait(20);
    expect(running).toBe(1);

    client.unregisterResource('fx://blotter');
    await client.whenRegistered();
    expect(running).toBe(0); // dispose stopped the producer immediately
    expect(bridge.registrations.at(-1)!.resources).toHaveLength(0);
  });

  it('starts and stops resource producers with the subscriber count', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    let running = 0;
    client.registerResource({
      uri: 'fx://blotter',
      name: 'blotter',
      channelId: 'fx.blotter',
      snapshot: () => [{ id: 'snap' }],
      start: (publish) => {
        running++;
        publish([{ id: 'live' }]);
        return () => {
          running--;
        };
      },
    });
    await client.whenRegistered();

    const seen: unknown[] = [];
    bridge.bus.subscribe(Topics.channel('fx.blotter'), (env) => {
      const p = env.payload as { type: string; data?: unknown };
      if (p.type === 'channel.data') seen.push(p.data);
    });

    bridge.emitListeners('fx.blotter', 1);
    await wait(20);
    expect(running).toBe(1);
    expect(seen).toEqual([[{ id: 'live' }]]);

    bridge.emitListeners('fx.blotter', 2);
    await wait(20);
    expect(running).toBe(1); // already producing; no double start

    bridge.emitListeners('fx.blotter', 0);
    await wait(20);
    expect(running).toBe(0);

    // Snapshot requests are answered regardless of producer state.
    const snapshot = await bridge.bus.request(Topics.channel('fx.blotter'), {
      type: 'channel.snapshot',
      channelId: 'fx.blotter',
    });
    expect(snapshot).toMatchObject({ data: [{ id: 'snap' }] });
  });

  it('drives the resource producer from native PrivateChannel lifecycle, not the bus count', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    const native = new FakeNativeFdc3();
    client.interop.native = native;

    let running = 0;
    client.registerResource<{ tick: number }>({
      uri: 'gallery://ticks',
      name: 'ticks',
      channelId: 'gallery.ticks',
      snapshot: () => ({ tick: 0 }),
      start: () => {
        running++;
        return () => {
          running--;
        };
      },
    });
    await client.whenRegistered();
    await wait(5); // native intent wire settles

    const intent = resourceStreamIntent('gallery.ticks');
    expect(native.has(intent)).toBe(true);

    // A bus listener count MUST NOT drive the producer under the native plane (would double-count).
    bridge.emitListeners('gallery.ticks', 3);
    await wait(10);
    expect(running).toBe(0);

    // Handover mints a PC; handover ALONE is not demand — the +1 is on the context listener.
    const pc = (await native.fire(intent, { type: RESOURCE_REQUEST_CONTEXT, channelId: 'gallery.ticks' })) as FakePrivateChannel;
    expect(running).toBe(0);

    pc.simulateListen();
    await wait(5);
    expect(running).toBe(1); // 0→1 from the PC lifecycle

    pc.simulateUnsubscribe();
    await wait(5);
    expect(running).toBe(0); // →0 stops the producer

    // Re-listen works, and a disconnect also releases demand.
    pc.simulateListen();
    await wait(5);
    expect(running).toBe(1);
    pc.simulateDisconnect();
    await wait(5);
    expect(running).toBe(0);
  });

  it('publishes to the PrivateChannels ONLY under the native plane (the router owns the bus copy)', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    const native = new FakeNativeFdc3();
    client.interop.native = native;

    client.registerResource<{ tick: number }>({
      uri: 'gallery://ticks',
      name: 'ticks',
      channelId: 'gallery.ticks',
      snapshot: () => ({ tick: 0 }),
      start: (publish) => {
        publish({ tick: 1 }); // one datum on the 0→1 edge
        return () => undefined;
      },
    });
    await client.whenRegistered();
    await wait(5);

    const seen: unknown[] = [];
    bridge.bus.subscribe(Topics.channel('gallery.ticks'), (env) => {
      const p = env.payload as { type: string; data?: unknown };
      if (p.type === 'channel.data') seen.push(p.data);
    });

    const pc = (await native.fire(resourceStreamIntent('gallery.ticks'), {
      type: RESOURCE_REQUEST_CONTEXT,
      channelId: 'gallery.ticks',
    })) as FakePrivateChannel;
    pc.simulateListen(); // starts the producer, which publishes {tick:1}
    await wait(10);

    // The datum reaches the live PrivateChannel — and ONLY the PC. The router republishes
    // the single bus copy; the app publishing to the bus too would double every
    // resources/updated the MCP side sees (found live: 8 notifications for 4 ticks).
    expect(pc.broadcasts).toContainEqual({
      type: RESOURCE_DATA_CONTEXT,
      channelId: 'gallery.ticks',
      data: { tick: 1 },
    });
    expect(seen).toEqual([]);
  });

  it('disposing a native-backed resource disconnects live PCs and unwires the stream intent', async () => {
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);

    const native = new FakeNativeFdc3();
    client.interop.native = native;

    let running = 0;
    client.registerResource<{ tick: number }>({
      uri: 'gallery://ticks',
      name: 'ticks',
      channelId: 'gallery.ticks',
      snapshot: () => ({ tick: 0 }),
      start: () => {
        running++;
        return () => {
          running--;
        };
      },
    });
    await client.whenRegistered();
    await wait(5);

    const intent = resourceStreamIntent('gallery.ticks');
    const pc = (await native.fire(intent, { type: RESOURCE_REQUEST_CONTEXT, channelId: 'gallery.ticks' })) as FakePrivateChannel;
    pc.simulateListen();
    await wait(5);
    expect(running).toBe(1);

    client.unregisterResource('gallery://ticks');
    await wait(5);

    expect(running).toBe(0); // producer stopped
    expect(pc.disconnected).toBe(true); // live PC disconnected
    expect(native.has(intent)).toBe(false); // native intent listener unwired
    expect(native.unsubscribed).toContain(intent);
  });

  it('a stream handover whose PrivateChannel cannot be created answers no result, never a throw', async () => {
    // A throw from a native listener makes the runtime mark it NOT READY, and every later stream
    // raise would park forever; no result instead reads to the router as a failed handover, which
    // it retries.
    const hub = new MemoryHub();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    const client = await makeClient(hub);
    const native = new FakeNativeFdc3();
    native.fdc3.createPrivateChannel = () => Promise.reject(new Error('fabric refused'));
    client.interop.native = native;

    client.registerResource<{ tick: number }>({
      uri: 'gallery://ticks',
      name: 'ticks',
      channelId: 'gallery.ticks',
      snapshot: () => ({ tick: 0 }),
    });
    await client.whenRegistered();
    await wait(5);

    const intent = resourceStreamIntent('gallery.ticks');
    await expect(native.fire(intent, { type: RESOURCE_REQUEST_CONTEXT, channelId: 'gallery.ticks' })).resolves.toBeUndefined();
    expect(native.has(intent)).toBe(true);
  });
});
