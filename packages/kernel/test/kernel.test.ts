import { afterEach, describe, expect, it } from 'vitest';
import {
  ErrorCodes,
  IGNORE_REQUEST,
  IntentRaiseSchema,
  KernelTopics,
  MemoryHub,
  MemoryTransport,
  PlatformBus,
  PlatformError,
  RegisterCapabilitiesSchema,
  Topics,
  contextFromTraceparent,
  setLogLevel,
  type AppRegistryEntry,
  type CapabilityRegistration,
  type Envelope,
  type Fdc3Subset,
  type NativeFdc3,
  type RegistrationAck,
} from '@platform/interop';
import { AppDirectory } from '../src/appDirectory.js';
import { InteropRouterCore } from '../src/router.js';
import { KernelControlPlane } from '../src/controlPlane.js';
import type { AppLauncher } from '../src/launcher.js';

setLogLevel('error');

function wait(ms: number): Promise<void> {
  return new Promise((r) => setTimeout(r, ms));
}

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

function registrationOf(appId: string, instanceId: string, intent = 'CreateFxOrder'): CapabilityRegistration {
  return {
    appId,
    instanceId,
    appTitle: appId,
    tools: [
      {
        name: 'create-fx-order',
        description: 'Populate the FX order ticket',
        inputSchema: { type: 'object' },
        binding: { type: 'intent', intent, contextType: 'demo.fx.order' },
      },
    ],
    resources: [],
  };
}

/** Stand-in for the .NET bridge's seat on the kernel link. */
class FakeBridge {
  readonly bus: PlatformBus;
  readonly forwarded: Array<{ registration: CapabilityRegistration; source: Envelope['source'] }> = [];
  readonly published: unknown[] = [];

  constructor(hub: MemoryHub) {
    this.bus = bus(hub, 'mcp-bridge');
  }

  async start(): Promise<void> {
    await this.bus.start();
    this.bus.handleRequests(KernelTopics.kernelBridge, (payload, env) => {
      const reg = RegisterCapabilitiesSchema.safeParse(payload);
      if (!reg.success) return IGNORE_REQUEST;
      this.forwarded.push({ registration: reg.data.registration, source: env.source });
      return { accepted: true, bridgeSessionId: 'bridge-session-1', tools: [], resources: [] };
    });
    this.bus.subscribe(KernelTopics.kernelBridge, (env) => {
      if (env.kind === 'publish') this.published.push(env.payload);
    });
  }

  hello(sessionId = 'bridge-session-1'): void {
    this.bus.publish(KernelTopics.kernelBridge, {
      type: 'bridge.hello',
      sessionId,
      heartbeatIntervalMs: 1_000,
    });
  }
}

describe('KernelControlPlane', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  async function harness(directoryEntries?: AppRegistryEntry[]) {
    const hub = new MemoryHub();
    const kernelBus = bus(hub, 'platform-kernel');
    await kernelBus.start();
    const kernel = new KernelControlPlane(kernelBus, {
      helloIntervalMs: 60_000,
      sweepIntervalMs: 50,
      appTtlMs: 200,
      forwardTimeoutMs: 300,
      ...(directoryEntries ? { directory: new AppDirectory(directoryEntries) } : {}),
    });
    kernel.start();
    const bridge = new FakeBridge(hub);
    await bridge.start();
    cleanups.push(async () => {
      kernel.stop();
      await kernelBus.close();
      await bridge.bus.close();
    });
    return { hub, kernel, kernelBus, bridge };
  }

  it('acks app registrations and forwards them to the bridge link with delegated identity', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    const ack = await app.request<RegistrationAck>(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });

    expect(ack.accepted).toBe(true);
    expect(ack.tools).toEqual([{ name: 'create-fx-order', accepted: true }]);
    await wait(50);
    expect(bridge.forwarded).toHaveLength(1);
    // The registration keeps the APP's identity; the envelope carries the KERNEL's.
    expect(bridge.forwarded[0]!.registration.appId).toBe('fx-trader');
    expect(bridge.forwarded[0]!.source.appId).toBe('platform-kernel');
  });

  it('rejects a registration whose identity does not match the envelope source', async () => {
    const { hub } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    await expect(
      app.request(Topics.control, {
        type: 'capabilities.register',
        registration: registrationOf('fx-sales', 'someone-else'),
      }),
    ).rejects.toMatchObject({ code: 'VALIDATION_FAILED' });
  });

  /**
   * Per-item acceptance, the bridge's rule (`CapabilityRegistry`) applied one hop earlier. One bad
   * tool must cost the app that tool, not its whole surface — and a whole-message refusal is worse
   * than it looks, because the client's sync loop re-sends the same bad set forever.
   */
  it('refuses one malformed tool alone, acks it per item and forwards only the good ones', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    const good = registrationOf('fx-trader', 'trader-1');
    const registration = {
      ...good,
      tools: [
        ...good.tools,
        // No description and no binding: fails ToolDefinitionSchema.
        { name: 'broken-tool', inputSchema: { type: 'object' } },
        // Not even a name to report it under.
        { description: 'nameless' },
      ],
      resources: [
        { uri: 'fx://blotter', name: 'Blotter', mimeType: 'application/json', binding: { type: 'channel', channelId: 'blotter' } },
        { name: 'no uri at all', binding: { type: 'channel', channelId: 'x' } },
      ],
    };

    const ack = await app.request<RegistrationAck>(Topics.control, { type: 'capabilities.register', registration });

    expect(ack.accepted).toBe(false);
    expect(ack.tools[0]).toEqual({ name: 'create-fx-order', accepted: true });
    expect(ack.tools[1]).toMatchObject({ name: 'broken-tool', accepted: false, error: expect.any(String) });
    expect(ack.tools[2]).toMatchObject({ name: '(unnamed)', accepted: false });
    expect(ack.resources[0]).toEqual({ name: 'fx://blotter', accepted: true });
    expect(ack.resources[1]).toMatchObject({ name: '(no uri)', accepted: false, error: expect.any(String) });

    await wait(50);
    expect(bridge.forwarded).toHaveLength(1);
    expect(bridge.forwarded[0]!.registration.tools.map((t) => t.name)).toEqual(['create-fx-order']);
    expect(bridge.forwarded[0]!.registration.resources.map((r) => r.uri)).toEqual(['fx://blotter']);
  });

  it('drops a malformed template or view without an ack row, clearing only `accepted`', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    const registration = {
      ...registrationOf('fx-trader', 'trader-1'),
      resourceTemplates: [
        { uriTemplate: 'fx://orders/{orderId}', name: 'FX order', mimeType: 'application/json', readTopic: 'platform/templates/fx-trader/orders/read' },
        { uriTemplate: 'fx://broken/{id}' },
      ],
      views: [{ name: 'ticket', readTopic: 'platform/views/fx-trader/ticket/read' }, { title: 'nameless view' }],
    };

    const ack = await app.request<RegistrationAck>(Topics.control, { type: 'capabilities.register', registration });

    expect(ack.accepted).toBe(false);
    expect(ack.tools).toEqual([{ name: 'create-fx-order', accepted: true }]);
    expect(ack.resources).toEqual([]);
    await wait(50);
    expect(bridge.forwarded[0]!.registration.resourceTemplates?.map((t) => t.name)).toEqual(['FX order']);
    expect(bridge.forwarded[0]!.registration.views?.map((v) => v.name)).toEqual(['ticket']);
  });

  it('still refuses the whole message when the registration header is malformed', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    // `tools` not an array: there is no item list to judge per item, so nothing can be acked.
    await expect(
      app.request(Topics.control, {
        type: 'capabilities.register',
        registration: { ...registrationOf('fx-trader', 'trader-1'), tools: { name: 'not-a-list' } },
      }),
    ).rejects.toMatchObject({ code: 'PROTOCOL_ERROR' });
    await expect(
      app.request(Topics.control, {
        type: 'capabilities.register',
        registration: { ...registrationOf('fx-trader', 'trader-1'), appId: '' },
      }),
    ).rejects.toMatchObject({ code: 'PROTOCOL_ERROR' });
    await wait(50);
    expect(bridge.forwarded).toHaveLength(0);
  });

  it('relays known heartbeats to the bridge and answers unknown ones with a resync', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());
    const resyncs: unknown[] = [];
    app.subscribe(Topics.control, (env) => {
      if ((env.payload as { type?: string }).type === 'bridge.resync') resyncs.push(env.payload);
    });

    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });
    app.publish(Topics.control, { type: 'heartbeat', appId: 'fx-trader', instanceId: 'trader-1', seq: 1 });
    app.publish(Topics.control, { type: 'heartbeat', appId: 'fx-ghost', instanceId: 'ghost-1', seq: 1 });
    await wait(80);

    expect(bridge.published).toContainEqual(
      expect.objectContaining({ type: 'heartbeat', instanceId: 'trader-1' }),
    );
    // The ghost's heartbeat is NOT relayed (the kernel could not honour a bridge
    // resync for it) — the ghost itself is asked to re-register instead.
    expect(bridge.published).not.toContainEqual(
      expect.objectContaining({ type: 'heartbeat', instanceId: 'ghost-1' }),
    );
    expect(resyncs).toContainEqual(expect.objectContaining({ instanceId: 'ghost-1' }));
  });

  it('forwards a task.complete frame verbatim to the bridge link', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    // The desk publishes the late terminal result on the app-facing control topic; the
    // kernel is a pure conduit and re-publishes it verbatim on the one bridge link (like
    // capabilities.unregister). It does NOT correlate deferrals — that is the bridge's job.
    const frame = {
      type: 'task.complete',
      appId: 'fx-trader',
      deferralId: 'ORD-1',
      result: { orderId: 'ORD-1', status: 'FILLED', deskMessage: 'filled', rate: 1.23 },
    };
    app.publish(Topics.control, frame);
    await wait(50);

    expect(bridge.published).toContainEqual(expect.objectContaining(frame));
  });

  it('rejects a task.complete claiming another app identity (anti-spoof)', async () => {
    const { hub, bridge } = await harness();
    const rogue = bus(hub, 'fx-sales', 'sales-1');
    await rogue.start();
    cleanups.push(() => rogue.close());

    // The resolved payload becomes the authoritative task result an MCP client trusts,
    // so the registration anti-spoof rule applies: an app may only complete its OWN
    // deferrals. The kernel is the only tier that still sees the true envelope source
    // in this topology, so the identity check lives here — the forged frame must not
    // reach the bridge link.
    rogue.publish(Topics.control, {
      type: 'task.complete',
      appId: 'fx-trader',
      deferralId: 'ORD-1',
      result: { orderId: 'ORD-1', status: 'FILLED', deskMessage: 'forged', rate: 0.0001 },
    });
    await wait(50);

    expect(bridge.published).not.toContainEqual(
      expect.objectContaining({ type: 'task.complete', appId: 'fx-trader' }),
    );
  });

  it('forwards a sampling request to the bridge and returns the answer along the correlation', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    // Stand-in for the bridge's SamplingCoordinator on the kernel link: it answers the
    // forwarded sampling.createMessage (the registration handler IGNOREs it, mirroring the
    // real bridge's shared-topic discipline).
    const forwarded: unknown[] = [];
    bridge.bus.handleRequests(KernelTopics.kernelBridge, (payload) => {
      if ((payload as { type?: string }).type !== 'sampling.createMessage') return IGNORE_REQUEST;
      forwarded.push(payload);
      return { text: 'Desk is net long EURUSD.', model: 'fake-model' };
    });
    await wait(20);

    // The app requests on platform/sampling exactly as it does in app-direct; the kernel
    // forwards to the bridge link and relays the answer back along this correlation.
    const request = {
      type: 'sampling.createMessage',
      appId: 'fx-trader',
      messages: [{ role: 'user', text: 'Summarise this blotter' }],
      maxTokens: 400,
    };
    const result = await app.request(Topics.sampling, request);

    expect(result).toEqual({ text: 'Desk is net long EURUSD.', model: 'fake-model' });
    // Forwarded verbatim — the payload already carries the originating appId.
    expect(forwarded).toEqual([request]);
  });

  it('unwinds the bridge sampling error (no capable client) back to the app', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    bridge.bus.handleRequests(KernelTopics.kernelBridge, (payload) => {
      if ((payload as { type?: string }).type !== 'sampling.createMessage') return IGNORE_REQUEST;
      throw new PlatformError(ErrorCodes.NoHandler, 'no connected agent client supports sampling');
    });
    await wait(20);

    // The honest capability error crosses BOTH correlations (bridge→kernel→app) intact.
    await expect(
      app.request(Topics.sampling, {
        type: 'sampling.createMessage',
        appId: 'fx-trader',
        messages: [{ role: 'user', text: 'Summarise' }],
      }),
    ).rejects.toMatchObject({ code: 'NO_HANDLER', message: expect.stringContaining('supports sampling') });
  });

  it('rejects a malformed sampling request at the kernel without touching the bridge', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    const forwarded: unknown[] = [];
    bridge.bus.handleRequests(KernelTopics.kernelBridge, (payload) => {
      if ((payload as { type?: string }).type !== 'sampling.createMessage') return IGNORE_REQUEST;
      forwarded.push(payload);
      return { text: 'should never be reached' };
    });
    await wait(20);

    await expect(
      app.request(Topics.sampling, { type: 'sampling.createMessage', appId: 'fx-trader', messages: [] }),
    ).rejects.toMatchObject({ code: 'PROTOCOL_ERROR' });
    expect(forwarded).toHaveLength(0);
  });

  it('replays all registrations and pushes launch metadata on a bridge hello', async () => {
    const { hub, bridge } = await harness([
      { appId: 'fx-sales', title: 'FX Sales', url: 'http://localhost:5174', intents: ['CreateFxOrder'] },
    ]);
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());
    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });
    await wait(50);
    bridge.forwarded.length = 0;

    // Bridge restarts: new session announces on the link.
    bridge.hello('bridge-session-2');
    await wait(80);

    expect(bridge.forwarded).toHaveLength(1);
    expect(bridge.forwarded[0]!.registration.instanceId).toBe('trader-1');
    expect(bridge.published).toContainEqual(
      expect.objectContaining({
        type: 'kernel.registry',
        apps: [{ appId: 'fx-sales', title: 'FX Sales', intents: ['CreateFxOrder'] }],
      }),
    );
  });

  it('forwards and replays resourceTemplates on a registration (schema must carry them)', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());

    // The kernel re-serializes the zod-PARSED registration on forward and replay, so a
    // field the schema doesn't carry is a field the bridge never sees. This locks the
    // resourceTemplates array against a future schema edit silently stripping it.
    const registration = {
      ...registrationOf('fx-trader', 'trader-1'),
      resourceTemplates: [
        {
          uriTemplate: 'fx://orders/{orderId}',
          name: 'FX order',
          mimeType: 'application/json',
          readTopic: 'platform/templates/fx-trader/orders/read',
          completions: [{ variable: 'orderId', topic: 'platform/templates/fx-trader/orders/complete' }],
        },
      ],
    };
    await app.request(Topics.control, { type: 'capabilities.register', registration });
    await wait(50);

    expect(bridge.forwarded).toHaveLength(1);
    expect(bridge.forwarded[0]!.registration.resourceTemplates).toEqual(registration.resourceTemplates);

    // And the replay on a new bridge session carries them too.
    bridge.forwarded.length = 0;
    bridge.hello('bridge-session-2');
    await wait(80);
    expect(bridge.forwarded).toHaveLength(1);
    expect(bridge.forwarded[0]!.registration.resourceTemplates).toEqual(registration.resourceTemplates);
  });

  it('serves a bridge resync from its own store without involving the app', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });
    await wait(50);
    // The app is gone — only the kernel's stored registration can answer now.
    await app.close();
    bridge.forwarded.length = 0;

    bridge.bus.publish(KernelTopics.kernelBridge, { type: 'bridge.resync', instanceId: 'trader-1' });
    await wait(80);

    expect(bridge.forwarded).toHaveLength(1);
    expect(bridge.forwarded[0]!.registration.appId).toBe('fx-trader');
  });

  it('evicts silent apps and tells the bridge immediately', async () => {
    const { hub, bridge } = await harness();
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());
    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });

    await wait(400); // > appTtlMs with no heartbeats

    expect(bridge.published).toContainEqual(
      expect.objectContaining({ type: 'capabilities.unregister', instanceId: 'trader-1' }),
    );
  });
});

describe('ingress → router → app', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  class FakeApp {
    readonly bus: PlatformBus;
    handled: unknown[] = [];

    constructor(
      hub: MemoryHub,
      readonly appId: string,
      readonly instanceId: string,
    ) {
      this.bus = bus(hub, appId, instanceId);
    }

    async start(intent = 'CreateFxOrder', result: unknown = { status: 'QUOTED' }): Promise<void> {
      await this.bus.start();
      this.bus.handleRequests(Topics.intent(intent), (payload) => {
        const raise = IntentRaiseSchema.parse(payload);
        if (raise.target && raise.target.appId !== this.appId) return IGNORE_REQUEST;
        this.handled.push(raise.context);
        return result;
      });
      await this.bus.request(Topics.control, {
        type: 'capabilities.register',
        registration: registrationOf(this.appId, this.instanceId, intent),
      });
    }
  }

  async function harness(entries: AppRegistryEntry[], launcher: AppLauncher) {
    const hub = new MemoryHub();
    const kernelBus = bus(hub, 'platform-kernel');
    await kernelBus.start();
    const directory = new AppDirectory(entries);
    const kernel = new KernelControlPlane(kernelBus, {
      helloIntervalMs: 60_000,
      sweepIntervalMs: 60_000,
      directory,
    });
    kernel.start();

    const routerBus = bus(hub, 'interop-router');
    await routerBus.start();
    const router = new InteropRouterCore(routerBus, launcher, directory, {
      defaultTimeoutMs: 900,
      hopMarginMs: 50,
      launchPollIntervalMs: 25,
      // These fast tests emit distinct stages within milliseconds; disable the
      // advisory throttle so each stage is observable (the demo keeps the default).
      progressThrottleMs: 0,
    });
    router.start();

    const satellite = bus(hub, 'mcp-bridge');
    await satellite.start();

    cleanups.push(async () => {
      router.stop();
      kernel.stop();
      await routerBus.close();
      await kernelBus.close();
      await satellite.close();
    });
    return { hub, satellite, router };
  }

  const noLauncher: AppLauncher = {
    name: 'fail',
    launch: () => Promise.reject(new Error('launcher should not be used in this test')),
  };

  it('delivers a targeted intent invocation end-to-end and unwinds the result', async () => {
    const { hub, satellite } = await harness([], noLauncher);
    const app = new FakeApp(hub, 'fx-sales', 'sales-1');
    await app.start();
    cleanups.push(() => app.bus.close());

    const result = await satellite.request(KernelTopics.kernelIngress, {
      type: 'kernel.ingress',
      invocation: {
        type: 'intent',
        intent: 'CreateFxOrder',
        contextType: 'demo.fx.order',
        payload: { pair: 'EURUSD', side: 'BUY', notional: 1_000_000 },
        target: { appId: 'fx-sales' },
        timeoutMs: 900,
      },
    });

    expect(result).toEqual({ status: 'QUOTED' });
    // The router stamped the FDC3 context type onto the tool arguments.
    expect(app.handled[0]).toMatchObject({ pair: 'EURUSD', type: 'demo.fx.order' });
  });

  it('reports a launch to the kernel BEFORE creating the window, and withdraws it when the launch fails', async () => {
    // The kernel's launch ledger is what makes a window under the router's uuid an app, so the
    // report must precede the window (a desk that connects before its report would get no app id).
    const order: string[] = [];
    const launcher: AppLauncher = {
      name: 'fake-window',
      windowName: (entry) => entry.appId,
      launch: async () => {
        order.push('launch');
        throw new Error('window creation failed');
      },
    };
    const { hub, satellite } = await harness(
      [{ appId: 'fx-sales', url: 'http://localhost:5174', intents: ['CreateFxOrder'] }],
      launcher,
    );
    const spy = bus(hub, 'spy');
    await spy.start();
    cleanups.push(() => spy.close());
    spy.subscribe(KernelTopics.kernelQuery, (env) => {
      const type = (env.payload as { type?: string }).type;
      if (type !== 'kernel.query.handlers') order.push(`${type} ${JSON.stringify(env.payload)}`);
    });

    await expect(
      satellite.request(KernelTopics.kernelIngress, {
        type: 'kernel.ingress',
        invocation: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order', payload: {}, timeoutMs: 900 },
      }),
    ).rejects.toBeDefined();

    // One launch id threads the report and its withdrawal, so the withdrawal can only remove the
    // entry this launch created.
    const launchId = /"launchId":"([^"]+)"/.exec(order[0]!)?.[1];
    expect(launchId).toBeTruthy();
    expect(order).toEqual([
      `kernel.query.launch {"type":"kernel.query.launch","name":"fx-sales","appId":"fx-sales","launchId":"${launchId}"}`,
      'launch',
      `kernel.query.launchAborted {"type":"kernel.query.launchAborted","name":"fx-sales","launchId":"${launchId}"}`,
    ]);
  });

  it('fails a launch whose report the kernel refuses, with an activity line, and never creates the window', async () => {
    const launched: string[] = [];
    const launcher: AppLauncher = {
      name: 'fake-window',
      windowName: (entry) => entry.appId,
      launch: async (entry) => {
        launched.push(entry.appId);
      },
    };
    const { hub, satellite, router } = await harness(
      [{ appId: 'fx-sales', url: 'http://localhost:5174', intents: ['CreateFxOrder'] }],
      launcher,
    );
    // Stand in for the kernel's refusal: a second answerer on the query topic refusing launch reports.
    const refuser = bus(hub, 'refuser');
    await refuser.start();
    cleanups.push(() => refuser.close());
    refuser.handleRequests(KernelTopics.kernelQuery, (payload) => {
      if ((payload as { type?: string }).type === 'kernel.query.launch') {
        throw new PlatformError(ErrorCodes.Unauthorized, 'interop-router/fx-sales is already held by a live connection');
      }
      return IGNORE_REQUEST;
    });
    const lines: string[] = [];
    router.events.on('activity', (a) => lines.push(a.text));

    await expect(
      satellite.request(KernelTopics.kernelIngress, {
        type: 'kernel.ingress',
        invocation: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order', payload: {}, timeoutMs: 900 },
      }),
    ).rejects.toBeDefined();
    expect(launched).toEqual([]);
    expect(lines.some((l) => /refused/.test(l) && /fx-sales/.test(l))).toBe(true);
  });

  it('withdraws a launch whose report failed, since its acknowledgement may just have been lost', async () => {
    const seen: string[] = [];
    const launched: string[] = [];
    const launcher: AppLauncher = {
      name: 'fake-window',
      windowName: (entry) => entry.appId,
      launch: async (entry) => {
        launched.push(entry.appId);
      },
    };
    const { hub, satellite } = await harness(
      [{ appId: 'fx-sales', url: 'http://localhost:5174', intents: ['CreateFxOrder'] }],
      launcher,
    );
    const lossy = bus(hub, 'lossy');
    await lossy.start();
    cleanups.push(() => lossy.close());
    lossy.handleRequests(KernelTopics.kernelQuery, (payload) => {
      const p = payload as { type?: string; launchId?: string };
      if (p.type === 'kernel.query.launch') {
        seen.push(`launch ${p.launchId}`);
        // The report may have been recorded; the answer is what got lost.
        throw new PlatformError(ErrorCodes.Internal, 'reply lost');
      }
      if (p.type === 'kernel.query.launchAborted') {
        seen.push(`aborted ${p.launchId}`);
        return { recorded: false };
      }
      return IGNORE_REQUEST;
    });

    await expect(
      satellite.request(KernelTopics.kernelIngress, {
        type: 'kernel.ingress',
        invocation: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order', payload: {}, timeoutMs: 900 },
      }),
    ).rejects.toBeDefined();
    await wait(50);
    expect(launched).toEqual([]);
    const id = seen[0]!.split(' ')[1];
    expect(seen).toEqual([`launch ${id}`, `aborted ${id}`]);
  });

  it('retries a failed launch-aborted report, up to three attempts', async () => {
    let aborts = 0;
    const launcher: AppLauncher = {
      name: 'fake-window',
      windowName: (entry) => entry.appId,
      launch: async () => {
        throw new Error('window creation failed');
      },
    };
    const { hub, satellite } = await harness(
      [{ appId: 'fx-sales', url: 'http://localhost:5174', intents: ['CreateFxOrder'] }],
      launcher,
    );
    const failer = bus(hub, 'failer');
    await failer.start();
    cleanups.push(() => failer.close());
    failer.handleRequests(KernelTopics.kernelQuery, (payload) => {
      if ((payload as { type?: string }).type === 'kernel.query.launchAborted') {
        aborts++;
        throw new PlatformError(ErrorCodes.Internal, 'not now');
      }
      return IGNORE_REQUEST;
    });

    await expect(
      satellite.request(KernelTopics.kernelIngress, {
        type: 'kernel.ingress',
        invocation: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order', payload: {}, timeoutMs: 900 },
      }),
    ).rejects.toBeDefined();
    await wait(600);
    expect(aborts).toBe(3);
  });

  it('launches a registered-but-not-running app on intent, waits for its live registration, then raises', async () => {
    const hub = new MemoryHub();
    let launches = 0;
    const app = new FakeApp(hub, 'fx-sales', 'sales-1');
    const launcher: AppLauncher = {
      name: 'fake',
      launch: async () => {
        launches += 1;
        // Simulate app boot: it registers with the kernel shortly after launch.
        void wait(120).then(() => app.start());
      },
    };
    const { satellite } = await (async () => {
      const kernelBus = bus(hub, 'platform-kernel');
      await kernelBus.start();
      const directory = new AppDirectory([
        { appId: 'fx-sales', url: 'http://localhost:5174', intents: ['CreateFxOrder'] },
      ]);
      const kernel = new KernelControlPlane(kernelBus, {
        helloIntervalMs: 60_000,
        sweepIntervalMs: 60_000,
        directory,
      });
      kernel.start();
      const routerBus = bus(hub, 'interop-router');
      await routerBus.start();
      const router = new InteropRouterCore(routerBus, launcher, directory, {
        defaultTimeoutMs: 2_000,
        hopMarginMs: 50,
        launchPollIntervalMs: 25,
      });
      router.start();
      const satellite = bus(hub, 'mcp-bridge');
      await satellite.start();
      cleanups.push(async () => {
        router.stop();
        kernel.stop();
        await routerBus.close();
        await kernelBus.close();
        await satellite.close();
        await app.bus.close();
      });
      return { satellite };
    })();

    const result = await satellite.request(
      KernelTopics.kernelIngress,
      {
        type: 'kernel.ingress',
        invocation: {
          type: 'intent',
          intent: 'CreateFxOrder',
          contextType: 'demo.fx.order',
          payload: { pair: 'GBPUSD', side: 'SELL', notional: 5_000_000 },
          target: { appId: 'fx-sales' },
          timeoutMs: 2_000,
        },
      },
      { timeoutMs: 2_500 },
    );

    expect(result).toEqual({ status: 'QUOTED' });
    expect(launches).toBe(1);
  });

  it('fails fast when nothing live handles the intent and the registry declares no launchable app', async () => {
    const { satellite } = await harness([], noLauncher);

    await expect(
      satellite.request(KernelTopics.kernelIngress, {
        type: 'kernel.ingress',
        invocation: {
          type: 'intent',
          intent: 'CreateFxOrder',
          contextType: 'demo.fx.order',
          payload: { pair: 'EURUSD' },
          timeoutMs: 900,
        },
      }),
    ).rejects.toMatchObject({ code: 'NO_HANDLER' });
  });

  it('refuses an unaddressed intent with multiple live handlers', async () => {
    const { hub, satellite } = await harness([], noLauncher);
    const a = new FakeApp(hub, 'fx-trader', 'trader-1');
    const b = new FakeApp(hub, 'fx-sales', 'sales-1');
    await a.start();
    await b.start();
    cleanups.push(() => a.bus.close());
    cleanups.push(() => b.bus.close());

    await expect(
      satellite.request(KernelTopics.kernelIngress, {
        type: 'kernel.ingress',
        invocation: {
          type: 'intent',
          intent: 'CreateFxOrder',
          contextType: 'demo.fx.order',
          payload: { pair: 'EURUSD' },
          timeoutMs: 900,
        },
      }),
    ).rejects.toMatchObject({ code: 'AMBIGUOUS_HANDLER' });
  });

  it('narrates routing stages back to the caller as progress, without settling the request', async () => {
    const { hub, satellite } = await harness([], noLauncher);
    const app = new FakeApp(hub, 'fx-sales', 'sales-1');
    await app.start();
    cleanups.push(() => app.bus.close());

    const progress: Array<{ progress: number; message?: string }> = [];
    const result = await satellite.request(
      KernelTopics.kernelIngress,
      {
        type: 'kernel.ingress',
        invocation: {
          type: 'intent',
          intent: 'CreateFxOrder',
          contextType: 'demo.fx.order',
          payload: { pair: 'EURUSD', side: 'BUY', notional: 1_000_000 },
          target: { appId: 'fx-sales' },
          timeoutMs: 900,
        },
      },
      { onProgress: (p) => progress.push(p as { progress: number; message?: string }) },
    );

    // The response — not a progress frame — is what settled the request.
    expect(result).toEqual({ status: 'QUOTED' });
    // Stages flowed router → kernel → satellite along the ingress correlation.
    const messages = progress.map((p) => p.message ?? '');
    expect(messages.some((m) => m.includes('received'))).toBe(true);
    expect(messages.some((m) => m.includes('raising') && m.includes('fx-sales'))).toBe(true);
    // Monotonic progress counter, as MCP requires.
    expect(progress.map((p) => p.progress)).toEqual([...progress.map((_, i) => i + 1)]);
  });

  it('narrates the launch-on-intent stages and does not spam a "waiting" frame per poll tick', async () => {
    const hub = new MemoryHub();
    const app = new FakeApp(hub, 'fx-sales', 'sales-1');
    const launcher: AppLauncher = {
      name: 'fake',
      launch: async () => {
        // Register a little after launch, forcing a few poll ticks in between.
        void wait(120).then(() => app.start());
      },
    };
    const kernelBus = bus(hub, 'platform-kernel');
    await kernelBus.start();
    const directory = new AppDirectory([
      { appId: 'fx-sales', url: 'http://localhost:5174', intents: ['CreateFxOrder'] },
    ]);
    const kernel = new KernelControlPlane(kernelBus, {
      helloIntervalMs: 60_000,
      sweepIntervalMs: 60_000,
      directory,
    });
    kernel.start();
    const routerBus = bus(hub, 'interop-router');
    await routerBus.start();
    const router = new InteropRouterCore(routerBus, launcher, directory, {
      defaultTimeoutMs: 2_000,
      hopMarginMs: 50,
      launchPollIntervalMs: 25, // several ticks during the 120ms boot
      progressThrottleMs: 0, // see every distinct stage in this fast test
    });
    router.start();
    const satellite = bus(hub, 'mcp-bridge');
    await satellite.start();
    cleanups.push(async () => {
      router.stop();
      kernel.stop();
      await routerBus.close();
      await kernelBus.close();
      await satellite.close();
      await app.bus.close();
    });

    const progress: Array<{ message?: string }> = [];
    const result = await satellite.request(
      KernelTopics.kernelIngress,
      {
        type: 'kernel.ingress',
        invocation: {
          type: 'intent',
          intent: 'CreateFxOrder',
          contextType: 'demo.fx.order',
          payload: { pair: 'GBPUSD', side: 'SELL', notional: 5_000_000 },
          target: { appId: 'fx-sales' },
          timeoutMs: 2_000,
        },
      },
      { timeoutMs: 2_500, onProgress: (p) => progress.push(p as { message?: string }) },
    );

    expect(result).toEqual({ status: 'QUOTED' });
    const messages = progress.map((p) => p.message ?? '');
    expect(messages.some((m) => m.includes('launching fx-sales'))).toBe(true);
    expect(messages.some((m) => m.includes('waiting'))).toBe(true);
    expect(messages.some((m) => m.includes('raising'))).toBe(true);
    // Throttled polling: the "waiting" narration is emitted sparingly (once up front,
    // then only every ~1s) — NOT once per 25ms poll tick over the 120ms boot.
    const waiting = messages.filter((m) => m.includes('waiting'));
    expect(waiting.length).toBeLessThanOrEqual(2);
  });

  it('routes request-binding invocations straight to the topic', async () => {
    const { hub, satellite } = await harness([], noLauncher);
    const app = bus(hub, 'fx-trader', 'trader-1');
    await app.start();
    cleanups.push(() => app.close());
    app.handleRequests('tools/fx-trader/get-fx-quote', (payload) => ({
      echoed: payload,
    }));

    const result = await satellite.request(KernelTopics.kernelIngress, {
      type: 'kernel.ingress',
      invocation: {
        type: 'request',
        topic: 'tools/fx-trader/get-fx-quote',
        payload: { pair: 'EURUSD' },
        timeoutMs: 900,
      },
    });

    expect(result).toEqual({ echoed: { pair: 'EURUSD' } });
  });

  /**
   * The kernel and the router record no spans of their own yet, so the W3C rule for an
   * uninstrumented hop applies: pass the inbound context through UNCHANGED. The bridge's
   * dispatch span is then the parent the app sees, on both binding kinds — an intent raise
   * and a direct request — so the container legs join the bridge's trace instead of arriving
   * with no context at all.
   */
  it('with no SDK registered, relays the satellite traceparent through the kernel and the router to the app unchanged', async () => {
    const { hub, satellite } = await harness([], noLauncher);
    const traceparent = '00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7-01';

    const desk = bus(hub, 'fx-sales', 'sales-1');
    await desk.start();
    cleanups.push(() => desk.close());
    const arrived: Array<string | undefined> = [];
    desk.handleRequests(Topics.intent('CreateFxOrder'), (payload, env) => {
      const raise = IntentRaiseSchema.parse(payload);
      if (raise.target && raise.target.appId !== 'fx-sales') return IGNORE_REQUEST;
      arrived.push(env.traceparent);
      return { status: 'QUOTED' };
    });
    desk.handleRequests('tools/fx-sales/get-fx-quote', (_payload, env) => {
      arrived.push(env.traceparent);
      return { rate: 1.1 };
    });
    await desk.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-sales', 'sales-1'),
    });

    await satellite.request(
      KernelTopics.kernelIngress,
      {
        type: 'kernel.ingress',
        invocation: {
          type: 'intent',
          intent: 'CreateFxOrder',
          contextType: 'demo.fx.order',
          payload: { pair: 'EURUSD' },
          target: { appId: 'fx-sales' },
          timeoutMs: 900,
        },
      },
      { context: contextFromTraceparent(traceparent) },
    );
    await satellite.request(
      KernelTopics.kernelIngress,
      {
        type: 'kernel.ingress',
        invocation: { type: 'request', topic: 'tools/fx-sales/get-fx-quote', payload: {}, timeoutMs: 900 },
      },
      { context: contextFromTraceparent(traceparent) },
    );

    expect(arrived).toEqual([traceparent, traceparent]);
  });
});

describe('router native FDC3 delivery', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  /**
   * In-memory stand-in for the container's native FDC3 fabric as the ROUTER uses it:
   * `raiseIntent` records the call and returns a resolution whose `getResult()` yields a
   * configurable result after an optional delay (the delay lets us exercise the deadline).
   */
  class FakeNativeFdc3 implements NativeFdc3 {
    readonly brokerUuid = 'platform-kernel';
    readonly raises: Array<{ intent: string; context: Record<string, unknown>; target?: { appId: string } }> = [];
    result: unknown = { status: 'QUOTED' };
    resultDelayMs = 0;

    readonly fdc3: Fdc3Subset = {
      addIntentListener: () => Promise.resolve({ unsubscribe: () => undefined }),
      raiseIntent: (intent, context, target) => {
        this.raises.push({ intent, context, ...(target ? { target } : {}) });
        return Promise.resolve({
          getResult: async () => {
            if (this.resultDelayMs) await wait(this.resultDelayMs);
            return this.result;
          },
        });
      },
    };
  }

  const noLauncher: AppLauncher = {
    name: 'fail',
    launch: () => Promise.reject(new Error('launcher should not be used in this test')),
  };

  async function harness(native?: NativeFdc3, defaultTimeoutMs = 900) {
    const hub = new MemoryHub();
    const kernelBus = bus(hub, 'platform-kernel');
    await kernelBus.start();
    const kernel = new KernelControlPlane(kernelBus, { helloIntervalMs: 60_000, sweepIntervalMs: 60_000 });
    kernel.start();

    const routerBus = bus(hub, 'interop-router');
    await routerBus.start();
    const router = new InteropRouterCore(routerBus, noLauncher, undefined, {
      defaultTimeoutMs,
      hopMarginMs: 50,
      progressThrottleMs: 0,
      ...(native ? { native } : {}),
    });
    router.start();

    const satellite = bus(hub, 'mcp-bridge');
    await satellite.start();

    // A live app so the kernel reports it as a handler. It also serves the intent over the BUS:
    // under native delivery that listener is never consulted (the fabric carries the call), but
    // it lets the no-native case prove the bus plane still works unchanged.
    const app = bus(hub, 'fx-sales', 'sales-1');
    await app.start();
    app.handleRequests(Topics.intent('CreateFxOrder'), (payload) => {
      const raise = IntentRaiseSchema.parse(payload);
      if (raise.target && raise.target.appId !== 'fx-sales') return IGNORE_REQUEST;
      return { status: 'QUOTED' };
    });
    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-sales', 'sales-1'),
    });

    cleanups.push(async () => {
      router.stop();
      kernel.stop();
      await routerBus.close();
      await kernelBus.close();
      await satellite.close();
      await app.close();
    });
    return { satellite };
  }

  it('delivers a targeted intent over native raiseIntent and unwinds getResult()', async () => {
    const native = new FakeNativeFdc3();
    native.result = { status: 'QUOTED', rate: 1.234 };
    const { satellite } = await harness(native);

    const result = await satellite.request(KernelTopics.kernelIngress, {
      type: 'kernel.ingress',
      invocation: {
        type: 'intent',
        intent: 'CreateFxOrder',
        contextType: 'demo.fx.order',
        payload: { pair: 'EURUSD', side: 'BUY', notional: 1_000_000 },
        target: { appId: 'fx-sales' },
        timeoutMs: 900,
      },
    });

    // The result came back from the native resolution, not a bus handler.
    expect(result).toEqual({ status: 'QUOTED', rate: 1.234 });
    expect(native.raises).toHaveLength(1);
    // Targeted by appId only; the FDC3 context type was stamped onto the tool arguments, and so was
    // the raise's absolute deadline, which the app's native listener strips before the handler.
    expect(native.raises[0]).toEqual({
      intent: 'CreateFxOrder',
      context: {
        pair: 'EURUSD',
        side: 'BUY',
        notional: 1_000_000,
        type: 'demo.fx.order',
        'platform.deadline': expect.any(Number),
      },
      target: { appId: 'fx-sales' },
    });
  });

  it('stamps the invocation absolute deadline on the context of a native raise', async () => {
    const native = new FakeNativeFdc3();
    const { satellite } = await harness(native);
    const before = Date.now();
    await satellite.request(KernelTopics.kernelIngress, {
      type: 'kernel.ingress',
      invocation: {
        type: 'intent',
        intent: 'CreateFxOrder',
        contextType: 'demo.fx.order',
        payload: { pair: 'EURUSD' },
        target: { appId: 'fx-sales' },
        timeoutMs: 900,
      },
    });
    const deadline = native.raises[0]!.context['platform.deadline'] as number;
    // The router's own deadline: inside the caller's budget (the kernel and router each take a
    // hop margin off it), and in the future when the raise was made.
    expect(deadline).toBeGreaterThan(before);
    expect(deadline).toBeLessThanOrEqual(Date.now() + 900);
  });

  it('turns the fault arm into the handler PlatformError, code and message intact', async () => {
    const native = new FakeNativeFdc3();
    const { satellite } = await harness(native);
    const invocation = {
      type: 'intent',
      intent: 'CreateFxOrder',
      contextType: 'demo.fx.order',
      payload: { pair: 'EURUSD' },
      target: { appId: 'fx-sales' },
      timeoutMs: 900,
    };

    native.result = { type: 'platform.nativeResult', fault: { code: 'HANDLER_ERROR', message: 'desk closed', retryable: false } };
    await expect(satellite.request(KernelTopics.kernelIngress, { type: 'kernel.ingress', invocation })).rejects.toMatchObject({
      code: ErrorCodes.HandlerError,
      message: 'desk closed',
    });

    native.result = { type: 'platform.nativeResult', fault: { code: 'VALIDATION_FAILED', message: 'invalid input for tool x' } };
    await expect(satellite.request(KernelTopics.kernelIngress, { type: 'kernel.ingress', invocation })).rejects.toMatchObject({
      code: ErrorCodes.ValidationFailed,
      message: 'invalid input for tool x',
    });

    // And the value arm still unwraps to the bare handler result.
    native.result = { type: 'platform.nativeResult', value: { status: 'FILLED' } };
    await expect(satellite.request(KernelTopics.kernelIngress, { type: 'kernel.ingress', invocation })).resolves.toEqual({
      status: 'FILLED',
    });
  });

  it('without native, the router uses the bus plane (native fabric untouched)', async () => {
    const native = new FakeNativeFdc3();
    // Pass NO native to the router; the fake is only here to prove it is never called.
    const { satellite } = await harness(undefined);

    const result = await satellite.request(KernelTopics.kernelIngress, {
      type: 'kernel.ingress',
      invocation: {
        type: 'intent',
        intent: 'CreateFxOrder',
        contextType: 'demo.fx.order',
        payload: { pair: 'EURUSD', side: 'BUY', notional: 1_000_000 },
        target: { appId: 'fx-sales' },
        timeoutMs: 900,
      },
    });

    // The registered app's bus intent listener answered; the native fabric saw nothing.
    expect(result).toEqual({ status: 'QUOTED' });
    expect(native.raises).toHaveLength(0);
  });

  it('maps a native raise that overruns the deadline to a Timeout PlatformError', async () => {
    const native = new FakeNativeFdc3();
    native.resultDelayMs = 5_000; // never resolves within the invocation budget
    const { satellite } = await harness(native, 400);

    await expect(
      satellite.request(
        KernelTopics.kernelIngress,
        {
          type: 'kernel.ingress',
          invocation: {
            type: 'intent',
            intent: 'CreateFxOrder',
            contextType: 'demo.fx.order',
            payload: { pair: 'EURUSD', side: 'BUY', notional: 1_000_000 },
            target: { appId: 'fx-sales' },
            timeoutMs: 400,
          },
        },
        { timeoutMs: 2_000 },
      ),
    ).rejects.toMatchObject({ code: ErrorCodes.Timeout });
  });
});
