import { afterEach, describe, expect, it } from 'vitest';
import {
  KernelTopics,
  MemoryHub,
  MemoryTransport,
  PlatformBus,
  Topics,
  setLogLevel,
  type AttestedIdentity,
  type CapabilityRegistration,
  type Envelope,
  type Transport,
  type TransportSession,
} from '@platform/interop';
import { KernelControlPlane, type KernelActivity } from '../src/controlPlane.js';

setLogLevel('error');

/**
 * Attested registration: the kernel checks the appId an app CLAIMS against the identity the
 * container stamped on the message, instead of against the sender's own `envelope.source`.
 *
 * The accept/reject matrix below is the whole feature. It is exercised through the real
 * control plane rather than against the helper, because the properties that matter are
 * end-to-end ones — the caller gets an UNAUTHORIZED error on its own correlation, and the
 * refused instance is absent from the registry (a rejection that still registered would be
 * worse than no check at all).
 */

/**
 * Stands in for the container bus hub's sender stamp: the memory hub cannot attest anything, so
 * this transport applies the identity the runtime WOULD have supplied for each sender. It
 * stamps on delivery only — exactly where `OpenFinTransport` does — so the property under test
 * stays "a fact about the plane the message arrived on", not something a test wrote into a
 * payload.
 */
class AttestingMemoryTransport implements Transport {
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

function registrationOf(appId: string, instanceId: string): CapabilityRegistration {
  return {
    appId,
    instanceId,
    appTitle: appId,
    tools: [
      {
        name: 'create-fx-order',
        description: 'Populate the FX order ticket',
        inputSchema: { type: 'object' },
        binding: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order' },
      },
    ],
    resources: [],
  };
}

function wait(ms: number): Promise<void> {
  return new Promise((r) => setTimeout(r, ms));
}

describe('attested registration at the kernel', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  /**
   * @param attestations appId → the identity the container reports for that sender. An appId
   *        absent from the map arrives unattested (the dev-WebSocket shape).
   */
  async function harness(
    attestations: Record<string, AttestedIdentity> = {},
    hostingUuids?: readonly string[],
  ) {
    const hub = new MemoryHub();
    const map = new Map(Object.entries(attestations));
    const kernelBus = new PlatformBus({
      appId: 'platform-kernel',
      transport: new AttestingMemoryTransport(hub, map),
      requestTimeoutMs: 800,
      reconnectBaseMs: 1,
      reconnectCapMs: 5,
    });
    await kernelBus.start();
    const kernel = new KernelControlPlane(kernelBus, {
      helloIntervalMs: 60_000,
      sweepIntervalMs: 60_000,
      forwardTimeoutMs: 200,
      ...(hostingUuids !== undefined ? { hostingUuids } : {}),
    });
    kernel.start();
    const feed: KernelActivity[] = [];
    kernel.events.on('activity', (a) => feed.push(a));

    // Watches the one link the bridge listens on, so a rejected task.complete can be shown
    // never to reach the MCP surface.
    const onLink: unknown[] = [];
    const observer = new PlatformBus({
      appId: 'observer',
      transport: new MemoryTransport(hub),
      requestTimeoutMs: 800,
    });
    await observer.start();
    observer.subscribe(KernelTopics.kernelBridge, (env: Envelope) => {
      if (env.kind === 'publish') onLink.push(env.payload);
    });

    cleanups.push(async () => {
      kernel.stop();
      await kernelBus.close();
      await observer.close();
    });

    async function appBus(appId: string, instanceId: string): Promise<PlatformBus> {
      const b = new PlatformBus({
        appId,
        instanceId,
        transport: new MemoryTransport(hub),
        requestTimeoutMs: 800,
      });
      await b.start();
      cleanups.push(() => b.close());
      return b;
    }

    return { hub, kernel, feed, onLink, appBus };
  }

  it('accepts an unattested registration — the dev WebSocket plane stays open', async () => {
    // Nothing in the map: the transport attests nothing, exactly like the dev hub. The check
    // is only ever as strong as the plane, and refusing here would outlaw dev-browser mode
    // rather than harden the container.
    const { kernel, appBus } = await harness();
    const app = await appBus('fx-trader', 'trader-1');

    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });

    expect(kernel.registry.get('trader-1')?.registration.appId).toBe('fx-trader');
  });

  it('accepts a manifest-launched app whose attested uuid IS its appId', async () => {
    const { kernel, appBus } = await harness({
      'fx-trader': { uuid: 'fx-trader', name: 'fx-trader' },
    });
    const app = await appBus('fx-trader', 'trader-1');

    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });

    expect(kernel.registry.get('trader-1')?.attested).toEqual({ uuid: 'fx-trader', name: 'fx-trader' });
  });

  it('accepts a launch-on-intent child window of the Interop Router the router reported launching', async () => {
    // OpenFinWindowLauncher runs `fin.Window.create({ name: appId })` inside the ROUTER's
    // application, so a launched desk attests as interop-router/<appId>. Rejecting this would
    // break launch-on-intent outright; the router's launch report is what vouches for the name.
    const { kernel, appBus } = await harness({
      'fx-trader': { uuid: 'interop-router', name: 'fx-trader', entityType: 'window' },
    });
    kernel.launchLedger.record('interop-router', 'fx-trader', { appId: 'fx-trader', launchId: 'L1', entityType: 'window' });
    const app = await appBus('fx-trader', 'trader-1');

    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });

    expect(kernel.registry.get('trader-1')?.attested).toEqual({ uuid: 'interop-router', name: 'fx-trader', entityType: 'window' });
  });

  it('refuses a registration whose appId the container contradicts, and registers nothing', async () => {
    const { kernel, feed, appBus } = await harness({
      'fx-trader': { uuid: 'fx-sales', name: 'fx-sales' },
    });
    const app = await appBus('fx-trader', 'trader-1');

    await expect(
      app.request(Topics.control, {
        type: 'capabilities.register',
        registration: registrationOf('fx-trader', 'trader-1'),
      }),
    ).rejects.toMatchObject({ code: 'UNAUTHORIZED', message: expect.stringContaining('fx-sales') });

    // The half-failure to fear: an error on the wire but a live registration behind it.
    expect(kernel.registry.get('trader-1')).toBeUndefined();
    expect(kernel.registry.size).toBe(0);
    // Loud, because a reviewer wants to see this one.
    expect(feed.filter((f) => f.kind === 'unauthorized')).toHaveLength(1);
    expect(feed[feed.length - 1]!.text).toContain('fx-trader');
  });

  it('refuses a window under the router uuid whose name the router never reported launching', async () => {
    // Any window of the router's application — a launched desk included — can create another
    // window or view under that uuid with a name of its choosing (`fin.View.create` takes the
    // caller's own uuid and any name), so a hosted name is believed only from the launch ledger.
    const { kernel, appBus } = await harness({
      'fx-sales': { uuid: 'interop-router', name: 'fx-sales' },
    });
    const app = await appBus('fx-sales', 'sales-1');
    await expect(
      app.request(Topics.control, {
        type: 'capabilities.register',
        registration: registrationOf('fx-sales', 'sales-1'),
      }),
    ).rejects.toMatchObject({ code: 'UNAUTHORIZED' });
    expect(kernel.registry.size).toBe(0);
  });

  it('records a launch the router reports on platform/kernel/query, and withdraws it on abort', async () => {
    const { kernel, appBus } = await harness({
      'interop-router': { uuid: 'interop-router', name: 'interop-router', entityType: 'window', role: 'router' },
    });
    const router = await appBus('interop-router', 'router-1');
    await expect(
      router.request(KernelTopics.kernelQuery, { type: 'kernel.query.launch', name: 'fx-sales', appId: 'fx-sales', launchId: 'L1' }),
    ).resolves.toEqual({ recorded: true });
    expect(kernel.launchLedger.appIdOf('interop-router', 'fx-sales', 'window')).toBe('fx-sales');

    await expect(
      router.request(KernelTopics.kernelQuery, { type: 'kernel.query.launchAborted', name: 'fx-sales', launchId: 'L1' }),
    ).resolves.toEqual({ recorded: false });
    expect(kernel.launchLedger.entryOf('interop-router', 'fx-sales')).toBeUndefined();
  });

  it('refuses a launch report from a sender that is not the router', async () => {
    const { kernel, appBus } = await harness({ 'fx-trader': { uuid: 'fx-trader', name: 'fx-trader', entityType: 'window' } });
    const desk = await appBus('fx-trader', 'trader-1');
    await expect(
      desk.request(KernelTopics.kernelQuery, { type: 'kernel.query.launch', name: 'fx-sales', appId: 'fx-sales', launchId: 'L1' }),
    ).rejects.toMatchObject({ code: 'UNAUTHORIZED' });
    expect(kernel.launchLedger.entryOf('fx-trader', 'fx-sales')).toBeUndefined();
  });

  it('does not let a window NAME alone stand in for an identity', async () => {
    // The rule must not degrade to "any window called fx-trader is fx-trader". A rogue app
    // creating a child window named after its target is the whole reason the hosting set is an
    // allow-list of platform components rather than a wildcard.
    const { kernel, appBus } = await harness({
      'fx-trader': { uuid: 'rogue-app', name: 'fx-trader' },
    });
    const app = await appBus('fx-trader', 'trader-1');

    await expect(
      app.request(Topics.control, {
        type: 'capabilities.register',
        registration: registrationOf('fx-trader', 'trader-1'),
      }),
    ).rejects.toMatchObject({ code: 'UNAUTHORIZED' });
    expect(kernel.registry.size).toBe(0);
  });

  it('honours an empty hosting set — even the router loses the name rule', async () => {
    // An allow-list, so `[]` is a meaningful stricter value rather than "use the default".
    const { kernel, appBus } = await harness(
      { 'fx-trader': { uuid: 'interop-router', name: 'fx-trader' } },
      [],
    );
    const app = await appBus('fx-trader', 'trader-1');

    await expect(
      app.request(Topics.control, {
        type: 'capabilities.register',
        registration: registrationOf('fx-trader', 'trader-1'),
      }),
    ).rejects.toMatchObject({ code: 'UNAUTHORIZED' });
    expect(kernel.registry.size).toBe(0);
  });

  it('forwards a task.complete the container corroborates', async () => {
    const { onLink, appBus, kernel } = await harness({
      'fx-trader': { uuid: 'interop-router', name: 'fx-trader', entityType: 'window' },
    });
    kernel.launchLedger.record('interop-router', 'fx-trader', { appId: 'fx-trader', launchId: 'L1', entityType: 'window' });
    const app = await appBus('fx-trader', 'trader-1');

    const frame = {
      type: 'task.complete',
      appId: 'fx-trader',
      deferralId: 'ORD-1',
      result: { orderId: 'ORD-1', status: 'FILLED', deskMessage: 'filled', rate: 1.23 },
    };
    app.publish(Topics.control, frame);
    await wait(30);

    expect(onLink).toContainEqual(expect.objectContaining({ type: 'task.complete', appId: 'fx-trader' }));
  });

  it('forwards an unattested task.complete (app-direct and dev-browser unchanged)', async () => {
    const { onLink, appBus } = await harness();
    const app = await appBus('fx-trader', 'trader-1');

    app.publish(Topics.control, {
      type: 'task.complete',
      appId: 'fx-trader',
      deferralId: 'ORD-1',
      result: { orderId: 'ORD-1', status: 'FILLED', deskMessage: 'filled', rate: 1.23 },
    });
    await wait(30);

    expect(onLink).toContainEqual(expect.objectContaining({ type: 'task.complete', appId: 'fx-trader' }));
  });

  it('drops a task.complete the container contradicts, before it reaches the bridge link', async () => {
    // A task result is what an MCP client reports back as fact, so a forged one is worth as
    // much to an attacker as a forged registration. Publishes have no correlation to fail, so
    // the refusal is a drop plus a loud feed line.
    const { onLink, feed, appBus } = await harness({
      'fx-trader': { uuid: 'rogue-app', name: 'rogue-app' },
    });
    const app = await appBus('fx-trader', 'trader-1');

    app.publish(Topics.control, {
      type: 'task.complete',
      appId: 'fx-trader',
      deferralId: 'ORD-1',
      result: { orderId: 'ORD-1', status: 'FILLED', deskMessage: 'forged', rate: 0.0001 },
    });
    await wait(30);

    expect(onLink).not.toContainEqual(expect.objectContaining({ type: 'task.complete' }));
    expect(feed.filter((f) => f.kind === 'unauthorized')).toHaveLength(1);
  });

  it('refuses an unregister for another app, so a peer cannot delete your MCP surface', async () => {
    // Registrations ride the shared control plane, so every app can SEE a peer's instanceId.
    // Without this gate that knowledge alone would be enough to unregister the peer — dropping
    // its tools from the MCP surface and tearing down its native streams.
    const { kernel, onLink, feed, appBus } = await harness({
      'fx-trader': { uuid: 'fx-trader', name: 'fx-trader' },
      'fx-sales': { uuid: 'fx-sales', name: 'fx-sales' },
    });
    const victim = await appBus('fx-trader', 'trader-1');
    await victim.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });
    onLink.length = 0;

    const rogue = await appBus('fx-sales', 'sales-1');
    rogue.publish(Topics.control, { type: 'capabilities.unregister', appId: 'fx-trader', instanceId: 'trader-1' });
    await wait(30);

    expect(kernel.registry.get('trader-1')).toBeDefined();
    expect(onLink).not.toContainEqual(expect.objectContaining({ type: 'capabilities.unregister' }));
    expect(feed.filter((f) => f.kind === 'unauthorized')).toHaveLength(1);
  });

  it('refuses a registration that squats on another app instanceId', async () => {
    // The one claim attestation cannot catch on its own: the rogue tells the truth about
    // ITSELF (own appId, own container identity) and lies only about which instance it is.
    // Left unguarded the upsert would hand it the victim's registry slot AND the attestation
    // stored there, after which the victim's real crash event could evict nothing.
    const { kernel, feed, appBus } = await harness({
      'fx-trader': { uuid: 'fx-trader', name: 'fx-trader' },
      'fx-sales': { uuid: 'fx-sales', name: 'fx-sales' },
    });
    const victim = await appBus('fx-trader', 'trader-1');
    await victim.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });

    const rogue = await appBus('fx-sales', 'trader-1');
    await expect(
      rogue.request(Topics.control, {
        type: 'capabilities.register',
        registration: registrationOf('fx-sales', 'trader-1'),
      }),
    ).rejects.toThrow(/UNAUTHORIZED|already belongs/);

    expect(kernel.registry.get('trader-1')!.registration.appId).toBe('fx-trader');
    expect(feed.filter((f) => f.kind === 'unauthorized')).toHaveLength(1);
  });

  it('leaves heartbeats ungated — they carry no authority', async () => {
    // Registration is where the identity is bound; a heartbeat only refreshes lastSeenAt for an
    // instance that already passed. This registers over an unattested plane, then heartbeats
    // from a sender the container would contradict, and the relay must still happen.
    const { onLink, appBus } = await harness();
    const app = await appBus('fx-trader', 'trader-1');
    await app.request(Topics.control, {
      type: 'capabilities.register',
      registration: registrationOf('fx-trader', 'trader-1'),
    });

    app.publish(Topics.control, { type: 'heartbeat', appId: 'fx-trader', instanceId: 'trader-1', seq: 1 });
    await wait(30);

    expect(onLink).toContainEqual(expect.objectContaining({ type: 'heartbeat', instanceId: 'trader-1' }));
  });
});
