import { afterEach, describe, expect, it } from 'vitest';
import {
  type Logger,
  BUS_CHANNEL_NAME,
  KernelTopics,
  OpenFinTransport,
  PlatformBus,
  Topics,
  createEnvelope,
  setLogLevel,
  templateCompletionTopic,
  toolRequestTopic,
  viewReadTopic,
  type BusDelivery,
  type CapabilityRegistration,
  type Envelope,
} from '@platform/interop';
import { BusHub, startBusHub, type ChannelIdentity } from '../src/busHub.js';
import { LaunchLedger } from '../src/attestation.js';
import { BusKey } from '../src/busKey.js';
import { PlatformBusPolicy } from '../src/busPolicy.js';
import { KernelRegistry } from '../src/registry.js';
import { FakeFabric, tick, type FakeClient } from './busFabric.js';

setLogLevel('error');

/**
 * The bus hub: delivery per recipient. Every row of the policy table is exercised through the
 * hub as a client sees it — connect, `sub`, `env`, and what arrives — because the properties that
 * matter are end-to-end ones: a refusal the actor hears as UNAUTHORIZED, a withheld delivery a
 * bystander never hears about at all.
 */

const KEY = 'the-platform-key';

// What the core puts on a renderer's messages (`browser-process.js`, the IPC `onMessage`:
// `{ entityType, name, uuid, parentFrame, url, … }`), and so what a provider is handed.
const DESK = { uuid: 'fx-trader', name: 'fx-trader', entityType: 'window' };
const LAUNCHED_DESK = { uuid: 'interop-router', name: 'fx-sales', entityType: 'window' };
const ROUTER = { uuid: 'interop-router', name: 'interop-router', entityType: 'window' };
const BRIDGE = { uuid: 'mcp-bridge-1', name: 'mcp-bridge-1', entityType: 'external connection' };

function registration(appId: string, instanceId: string, extra: Partial<CapabilityRegistration> = {}): CapabilityRegistration {
  return {
    appId,
    instanceId,
    tools: [
      {
        name: 'create-fx-order',
        description: 'ticket',
        inputSchema: { type: 'object' },
        binding: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order' },
      },
    ],
    resources: [{ uri: 'fx://blotter', name: 'blotter', binding: { type: 'channel', channelId: 'blotter' } }],
    ...extra,
  };
}

interface Participant {
  client: FakeClient;
  identity: ChannelIdentity;
  received: BusDelivery[];
  sub(topic: string): Promise<unknown>;
  unsub(topic: string): Promise<unknown>;
  send(topic: string, source: { appId: string; instanceId: string }, kind?: 'publish' | 'request'): Promise<unknown>;
}

describe('bus hub', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  async function setup() {
    const fabric = new FakeFabric();
    const registry = new KernelRegistry();
    let clock = 1_000_000;
    // The router launched fx-sales (that is what makes LAUNCHED_DESK an fx-sales window).
    const ledger = new LaunchLedger(() => clock);
    ledger.record('interop-router', 'fx-sales', { appId: 'fx-sales', launchId: 'L0', entityType: 'window' });
    const hub = new BusHub({
      key: new BusKey(KEY),
      policy: new PlatformBusPolicy(registry),
      self: { uuid: 'platform-kernel', name: 'platform-kernel' },
      launchLedger: ledger,
      now: () => clock,
    });
    hub.attach(fabric.provider);

    async function connect(identity: Omit<ChannelIdentity, 'endpointId'>, payload: unknown = {}): Promise<Participant> {
      const api = fabric.channelFor(identity);
      const client = (await api.connect(BUS_CHANNEL_NAME, { wait: true, payload })) as FakeClient;
      const received: BusDelivery[] = [];
      client.register('env', (p) => {
        received.push(p as BusDelivery);
      });
      return {
        client,
        identity: client.identity,
        received,
        sub: (topic) => client.dispatch('sub', { topics: [topic] }),
        unsub: (topic) => client.dispatch('unsub', { topics: [topic] }),
        send: (topic, source, kind = 'publish') =>
          client.dispatch('env', { envelope: createEnvelope({ kind, topic, source, payload: { hello: true } }) }),
      };
    }

    /** A connected participant that has claimed its inbox, as every PlatformBus does first. */
    async function seat(identity: Omit<ChannelIdentity, 'endpointId'>, instanceId: string, payload: unknown = {}) {
      const p = await connect(identity, payload);
      await p.sub(Topics.replies(instanceId));
      return p;
    }

    /** The provider's own in-process seat. */
    async function providerBus(): Promise<{ bus: PlatformBus; received: Envelope[] }> {
      const bus = new PlatformBus({ appId: 'platform-kernel', instanceId: 'kernel-1', transport: hub.memberTransport() });
      await bus.start();
      cleanups.push(() => bus.close());
      return { bus, received: [] };
    }

    return { fabric, registry, hub, ledger, connect, seat, providerBus, advance: (ms: number) => (clock += ms) };
  }

  // ---------------------------------------------------------------- admission

  describe('admission', () => {
    it('gives a view the app id its attestation names (the uuid, or the name under a hosting uuid)', async () => {
      const { hub, connect } = await setup();
      const desk = await connect(DESK);
      const launched = await connect(LAUNCHED_DESK);
      expect(hub.member(desk.identity.endpointId!)).toMatchObject({ appId: 'fx-trader', role: undefined });
      expect(hub.member(launched.identity.endpointId!)).toMatchObject({ appId: 'fx-sales', role: undefined });
    });

    it('gives the router role only to uuid AND name, never to a desk the router launched', async () => {
      const { hub, connect } = await setup();
      const router = await connect(ROUTER);
      const launched = await connect(LAUNCHED_DESK);
      expect(hub.member(router.identity.endpointId!)).toMatchObject({ role: 'router', appId: undefined });
      expect(hub.member(launched.identity.endpointId!)?.role).toBeUndefined();
    });

    it('gives an outside connection no app id and no role, whatever uuid and name it presents (either marker)', async () => {
      const { hub, connect } = await setup();
      const byEntityType = await connect({ ...DESK, entityType: 'external connection' });
      const byRuntimeUuid = await connect({ ...ROUTER, runtimeUuid: 'some-runtime' });
      expect(hub.member(byEntityType.identity.endpointId!)).toMatchObject({ appId: undefined, role: undefined });
      expect(hub.member(byRuntimeUuid.identity.endpointId!)).toMatchObject({ appId: undefined, role: undefined });
    });

    it('gives an outside connection presenting the valid key the bridge role', async () => {
      const { hub, connect } = await setup();
      const bridge = await connect(BRIDGE, { key: KEY });
      expect(hub.member(bridge.identity.endpointId!)).toMatchObject({ role: 'bridge', appId: undefined });
    });

    it('refuses a connect presenting a key that does not match', async () => {
      const { connect } = await setup();
      await expect(connect(BRIDGE, { key: 'wrong' })).rejects.toThrow(/UNAUTHORIZED: /);
    });

    it('admits an outside connection with no key, without a role', async () => {
      const { hub, connect } = await setup();
      const outsider = await connect(BRIDGE);
      expect(hub.member(outsider.identity.endpointId!)).toMatchObject({ role: undefined, appId: undefined });
    });

    it('ignores a valid key presented by a view: no bridge role for a view, ever', async () => {
      const { hub, connect } = await setup();
      const desk = await connect(DESK, { key: KEY });
      expect(hub.member(desk.identity.endpointId!)).toMatchObject({ role: undefined, appId: 'fx-trader' });
    });

    it('gives a window under a hosting uuid an app id only if the router reported launching it', async () => {
      const { hub, connect, ledger } = await setup();
      // A router-launched desk can create a view or window under the router's uuid with a name
      // it chooses (`fin.View.create` uses the caller's own uuid and any name).
      const minted = await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'window' });
      expect(hub.member(minted.identity.endpointId!)).toMatchObject({ appId: undefined, role: undefined });
      // Once the router reports the launch, the same name is that app.
      ledger.record('interop-router', 'fx-trader', { appId: 'fx-trader', launchId: 'L1', entityType: 'window' });
      expect(hub.member(minted.identity.endpointId!)?.appId).toBe('fx-trader');
      ledger.forgetWindow('interop-router', 'fx-trader');
      expect(hub.member(minted.identity.endpointId!)?.appId).toBeUndefined();
    });

    it('believes a launched name only for the entity type the router created', async () => {
      const { hub, connect, ledger } = await setup();
      ledger.record('interop-router', 'fx-trader', { appId: 'fx-trader', launchId: 'L1', entityType: 'window' });
      const view = await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'view' });
      expect(hub.member(view.identity.endpointId!)?.appId).toBeUndefined();
    });

    it('marks a pending launch connected when its window arrives, so the pending expiry spares it', async () => {
      const { connect, ledger, advance } = await setup();
      ledger.record('interop-router', 'fx-trader', { appId: 'fx-trader', launchId: 'L1', entityType: 'window' });
      ledger.record('interop-router', 'gallery', { appId: 'gallery', launchId: 'L2', entityType: 'window' });
      await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'window' });
      advance(121_000);
      expect(ledger.appIdOf('interop-router', 'fx-trader', 'window')).toBe('fx-trader');
      expect(ledger.appIdOf('interop-router', 'gallery', 'window')).toBeUndefined();
    });

    it('counts only a vouched-for window or view as holding a name', async () => {
      const { hub, connect } = await setup();
      // An iframe, and an outside process presenting the name through `requestingIdentity`: neither
      // occupies the runtime's name namespace, so neither may block a launch.
      await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'iframe' });
      await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'window', runtimeUuid: 'some-runtime' });
      expect(hub.hasConnection('interop-router', 'fx-trader')).toBe(false);
      await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'window' });
      expect(hub.hasConnection('interop-router', 'fx-trader')).toBe(true);
      expect(hub.hasConnection('interop-router', 'fx-sales')).toBe(false);
    });

    it('lets only a connection of the launched entity type, not outside, clear a pending launch', async () => {
      const { connect, ledger, advance } = await setup();
      ledger.record('interop-router', 'fx-trader', { appId: 'fx-trader', launchId: 'L1', entityType: 'window' });
      await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'iframe' });
      await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'window', runtimeUuid: 'x' });
      await connect({ uuid: 'interop-router', name: 'fx-trader', entityType: 'view' });
      expect(ledger.entryOf('interop-router', 'fx-trader')?.pending).toBe(true);
      advance(121_000);
      expect(ledger.entryOf('interop-router', 'fx-trader')).toBeUndefined();
    });

    it('gives an iframe (or any entity that is not a window or view) no app id and no role', async () => {
      const { hub, connect } = await setup();
      const frame = await connect({ uuid: 'fx-trader', name: 'fx-trader', entityType: 'iframe' });
      const routerFrame = await connect({ uuid: 'interop-router', name: 'interop-router', entityType: 'iframe' });
      const unknown = await connect({ uuid: 'fx-trader', name: 'fx-trader' });
      for (const p of [frame, routerFrame, unknown]) {
        expect(hub.member(p.identity.endpointId!)).toMatchObject({ appId: undefined, role: undefined });
      }
    });

    it('never makes an identity with no name the router, nor an app under a hosting uuid', async () => {
      const { hub, connect } = await setup();
      const nameless = await connect({ uuid: 'interop-router', entityType: 'window' });
      expect(hub.member(nameless.identity.endpointId!)).toMatchObject({ appId: undefined, role: undefined });
      const namelessDesk = await connect({ uuid: 'fx-trader', entityType: 'window' });
      expect(hub.member(namelessDesk.identity.endpointId!)?.appId).toBe('fx-trader');
    });

    it('refuses a malformed connect payload', async () => {
      const { connect } = await setup();
      await expect(connect(DESK, { key: 42 })).rejects.toThrow(/PROTOCOL_ERROR: /);
    });
  });

  // ---------------------------------------------------------------- reply inbox

  describe('platform/replies/<id>', () => {
    it('the first subscriber claims the id; another connection is refused while it is held', async () => {
      const { seat, connect } = await setup();
      await seat(DESK, 'trader-1');
      const rogue = await connect(LAUNCHED_DESK);
      await expect(rogue.sub(Topics.replies('trader-1'))).rejects.toThrow(/UNAUTHORIZED: .*platform\/replies\/trader-1/);
    });

    it('a claim is released when its connection disconnects', async () => {
      const { seat, connect } = await setup();
      const desk = await seat(DESK, 'trader-1');
      await desk.client.disconnect();
      const next = await connect(DESK);
      await expect(next.sub(Topics.replies('trader-1'))).resolves.toBeUndefined();
    });

    it('stays bound to its claimant across a disconnect: another identity cannot take it, the same one can', async () => {
      const { seat, connect } = await setup();
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      await bridge.client.disconnect();

      const desk = await connect(DESK);
      await expect(desk.sub(Topics.replies('bridge-1'))).rejects.toThrow(/UNAUTHORIZED: .*bound to another participant/);
      // The bridge reconnects: a new endpoint, the same role, so the same identity key.
      const back = await connect({ ...BRIDGE, uuid: 'mcp-bridge-2', name: 'mcp-bridge-2' }, { key: KEY });
      await expect(back.sub(Topics.replies('bridge-1'))).resolves.toBeUndefined();
    });

    it('a view binding is its uuid and name: the same window may reclaim, another may not', async () => {
      const { seat, connect } = await setup();
      const desk = await seat(DESK, 'trader-1');
      await desk.client.disconnect();
      await expect((await connect(LAUNCHED_DESK)).sub(Topics.replies('trader-1'))).rejects.toThrow(/UNAUTHORIZED/);
      await expect((await connect(DESK)).sub(Topics.replies('trader-1'))).resolves.toBeUndefined();
    });

    it('drops a binding nobody has held for ten minutes', async () => {
      const { seat, connect, advance } = await setup();
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      await bridge.client.disconnect();
      advance(9 * 60_000);
      await expect((await connect(DESK)).sub(Topics.replies('bridge-1'))).rejects.toThrow(/UNAUTHORIZED/);
      advance(60_001);
      await expect((await connect(DESK)).sub(Topics.replies('bridge-1'))).resolves.toBeUndefined();
    });

    it('an instance that registers again keeps its binding after all', async () => {
      const { seat, connect, hub } = await setup();
      const desk = await seat(DESK, 'trader-1');
      hub.forgetInstance('trader-1');
      hub.rememberInstance('trader-1'); // re-registered before the connection went
      await desk.client.disconnect();
      await expect((await connect(LAUNCHED_DESK)).sub(Topics.replies('trader-1'))).rejects.toThrow(/bound to another participant/);
    });

    it('drops a binding when its instance unregisters', async () => {
      const { seat, connect, hub } = await setup();
      const desk = await seat(DESK, 'trader-1');
      hub.forgetInstance('trader-1'); // still held: dropped when released
      await desk.client.disconnect();
      await expect((await connect(LAUNCHED_DESK)).sub(Topics.replies('trader-1'))).resolves.toBeUndefined();
    });

    it('is delivered to the claimant only, from anyone', async () => {
      const { seat } = await setup();
      const desk = await seat(DESK, 'trader-1');
      const sales = await seat(LAUNCHED_DESK, 'sales-1');
      await sales.send(Topics.replies('trader-1'), { appId: 'fx-sales', instanceId: 'sales-1' });
      await tick();
      expect(desk.received).toHaveLength(1);
      expect(desk.received[0]!.sender).toEqual({ uuid: 'interop-router', name: 'fx-sales', entityType: 'window' });
    });
  });

  // ---------------------------------------------------------------- open topics

  describe.each([Topics.control, Topics.broadcast('fdc3.instrument')])('%s (open)', (topic) => {
    it('anyone subscribes and sends; every subscriber but the sender receives', async () => {
      const { seat, connect } = await setup();
      const desk = await seat(DESK, 'trader-1');
      const sales = await seat(LAUNCHED_DESK, 'sales-1');
      const outsider = await connect(BRIDGE);
      await desk.sub(topic);
      await sales.sub(topic);
      await outsider.sub(topic);
      await desk.send(topic, { appId: 'fx-trader', instanceId: 'trader-1' });
      await tick();
      expect(desk.received).toHaveLength(0);
      expect(sales.received).toHaveLength(1);
      expect(outsider.received).toHaveLength(1);
    });
  });

  // ---------------------------------------------------------------- app-scoped topics

  describe.each([
    toolRequestTopic('fx-trader', 'get-quote'),
    templateCompletionTopic('fx-trader', 'FX order', 'orderId'),
    viewReadTopic('fx-trader', 'ticket'),
  ])('%s (app-scoped)', (topic) => {
    it('only connections attested as the owning app subscribe', async () => {
      const { connect } = await setup();
      const desk = await connect(DESK);
      const sales = await connect(LAUNCHED_DESK);
      const router = await connect(ROUTER);
      await expect(desk.sub(topic)).resolves.toBeUndefined();
      await expect(sales.sub(topic)).rejects.toThrow(/UNAUTHORIZED/);
      await expect(router.sub(topic)).rejects.toThrow(/UNAUTHORIZED/);
    });

    it('only platform roles send, and the owning app receives', async () => {
      const { seat } = await setup();
      const desk = await seat(DESK, 'trader-1');
      const router = await seat(ROUTER, 'router-1');
      const sales = await seat(LAUNCHED_DESK, 'sales-1');
      await desk.sub(topic);
      await expect(sales.send(topic, { appId: 'fx-sales', instanceId: 'sales-1' }, 'request')).rejects.toThrow(/UNAUTHORIZED/);
      await router.send(topic, { appId: 'interop-router', instanceId: 'router-1' }, 'request');
      await tick();
      expect(desk.received).toHaveLength(1);
    });
  });

  // ---------------------------------------------------------------- intents

  describe('platform/intents/<intent>', () => {
    const topic = Topics.intent('CreateFxOrder');

    it('app connections subscribe; roles and outsiders do not', async () => {
      const { connect } = await setup();
      await expect((await connect(DESK)).sub(topic)).resolves.toBeUndefined();
      await expect((await connect(ROUTER)).sub(topic)).rejects.toThrow(/UNAUTHORIZED/);
      await expect((await connect(BRIDGE)).sub(topic)).rejects.toThrow(/UNAUTHORIZED/);
    });

    it('only platform roles send', async () => {
      const { seat } = await setup();
      const desk = await seat(DESK, 'trader-1');
      await expect(desk.send(topic, { appId: 'fx-trader', instanceId: 'trader-1' }, 'request')).rejects.toThrow(/UNAUTHORIZED/);
    });

    it('is delivered only to an app whose live registration binds the intent: after a late registration, and not after unregistration', async () => {
      const { seat, registry, hub } = await setup();
      const desk = await seat(DESK, 'trader-1');
      const router = await seat(ROUTER, 'router-1');
      // Subscribed BEFORE registering: the policy is asked at delivery time, so this is allowed.
      await desk.sub(topic);

      await router.send(topic, { appId: 'interop-router', instanceId: 'router-1' }, 'request');
      await tick();
      expect(desk.received).toHaveLength(0);
      expect(hub.withheldCount).toBe(1);

      registry.register(registration('fx-trader', 'trader-1'));
      await router.send(topic, { appId: 'interop-router', instanceId: 'router-1' }, 'request');
      await tick();
      expect(desk.received).toHaveLength(1);

      registry.unregister('fx-trader', 'trader-1');
      await router.send(topic, { appId: 'interop-router', instanceId: 'router-1' }, 'request');
      await tick();
      expect(desk.received).toHaveLength(1);
    });
  });

  // ---------------------------------------------------------------- channels

  describe('platform/channels/<id>', () => {
    const topic = Topics.channel('blotter');

    it('app connections and roles subscribe; an outsider without a role does not', async () => {
      const { connect } = await setup();
      await expect((await connect(DESK)).sub(topic)).resolves.toBeUndefined();
      await expect((await connect(ROUTER)).sub(topic)).resolves.toBeUndefined();
      await expect((await connect(BRIDGE, { key: KEY })).sub(topic)).resolves.toBeUndefined();
      await expect((await connect(BRIDGE)).sub(topic)).rejects.toThrow(/UNAUTHORIZED/);
    });

    it('reaches roles and the app that declares the channel, and is withheld from another app', async () => {
      const { seat, registry } = await setup();
      registry.register(registration('fx-trader', 'trader-1'));
      const owner = await seat(DESK, 'trader-1');
      const snooper = await seat(LAUNCHED_DESK, 'sales-1');
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      const router = await seat(ROUTER, 'router-1');
      await owner.sub(topic);
      await snooper.sub(topic);
      await bridge.sub(topic);

      await router.send(topic, { appId: 'interop-router', instanceId: 'router-1' });
      await tick();
      expect(owner.received).toHaveLength(1);
      expect(bridge.received).toHaveLength(1);
      expect(snooper.received).toHaveLength(0);
    });

    it('counts a result channel as a declared channel', async () => {
      const { seat, registry } = await setup();
      registry.register(
        registration('fx-trader', 'trader-1', {
          resources: [],
          tools: [
            {
              name: 'stream-quotes',
              description: 'quotes',
              inputSchema: { type: 'object' },
              binding: {
                type: 'intent',
                intent: 'StreamQuotes',
                contextType: 'fdc3.instrument',
                resultType: 'channel<fdc3.instrument>',
                resultChannelId: 'quotes',
              },
            },
          ],
        }),
      );
      const owner = await seat(DESK, 'trader-1');
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      await owner.sub(Topics.channel('quotes'));
      await bridge.send(Topics.channel('quotes'), { appId: 'mcp-bridge', instanceId: 'bridge-1' });
      await tick();
      expect(owner.received).toHaveLength(1);
    });

    it('belongs to ONE app: a second app that declares it too neither receives nor sends on it', async () => {
      const { seat, registry } = await setup();
      registry.register(registration('fx-trader', 'trader-1'));
      // Inserted straight into the registry, past the control plane's ownership refusal, to show the
      // policy itself asks "who OWNS it", not "who declares it".
      registry.register(registration('fx-sales', 'sales-1'));
      expect(registry.channelOwner('blotter')).toBe('fx-trader');
      const owner = await seat(DESK, 'trader-1');
      const rival = await seat(LAUNCHED_DESK, 'sales-1');
      const router = await seat(ROUTER, 'router-1');
      await owner.sub(topic);
      await rival.sub(topic);
      await expect(rival.send(topic, { appId: 'fx-sales', instanceId: 'sales-1' })).rejects.toThrow(/UNAUTHORIZED/);
      await router.send(topic, { appId: 'interop-router', instanceId: 'router-1' });
      await tick();
      expect(owner.received).toHaveLength(1);
      expect(rival.received).toHaveLength(0);
    });

    it('only roles and the app that declares the channel send on it: a foreign snapshot request and forged data are refused', async () => {
      const { seat, registry } = await setup();
      registry.register(registration('fx-trader', 'trader-1'));
      const owner = await seat(DESK, 'trader-1');
      const foreign = await seat(LAUNCHED_DESK, 'sales-1');
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      await owner.sub(topic);
      await bridge.sub(topic);

      await expect(foreign.send(topic, { appId: 'fx-sales', instanceId: 'sales-1' }, 'request')).rejects.toThrow(
        /UNAUTHORIZED: send to platform\/channels\/blotter refused/,
      );
      await expect(foreign.send(topic, { appId: 'fx-sales', instanceId: 'sales-1' })).rejects.toThrow(/UNAUTHORIZED/);

      await owner.send(topic, { appId: 'fx-trader', instanceId: 'trader-1' });
      await bridge.send(topic, { appId: 'mcp-bridge', instanceId: 'bridge-1' }, 'request');
      await tick();
      expect(bridge.received).toHaveLength(1); // the owner's data
      expect(owner.received).toHaveLength(1); // the bridge's snapshot request
    });

    it('judges the owner at send time: no send before the registration lands', async () => {
      const { seat, registry } = await setup();
      const owner = await seat(DESK, 'trader-1');
      await expect(owner.send(topic, { appId: 'fx-trader', instanceId: 'trader-1' })).rejects.toThrow(/UNAUTHORIZED/);
      registry.register(registration('fx-trader', 'trader-1'));
      await expect(owner.send(topic, { appId: 'fx-trader', instanceId: 'trader-1' })).resolves.toBeUndefined();
    });

    it('an outsider without a role cannot send on it', async () => {
      const { seat } = await setup();
      const outsider = await seat(BRIDGE, 'x-1');
      await expect(outsider.send(topic, { appId: 'x', instanceId: 'x-1' })).rejects.toThrow(/UNAUTHORIZED/);
    });
  });

  // ---------------------------------------------------------------- sampling

  describe('platform/sampling', () => {
    it('only the provider subscribes, app connections send, and the provider receives', async () => {
      const { seat, connect, providerBus } = await setup();
      const { bus } = await providerBus();
      const asked: unknown[] = [];
      bus.handleRequests(Topics.sampling, (payload) => {
        asked.push(payload);
        return { ok: true };
      });
      await tick();
      await expect((await connect(DESK)).sub(Topics.sampling)).rejects.toThrow(/UNAUTHORIZED/);
      await expect((await connect(ROUTER)).sub(Topics.sampling)).rejects.toThrow(/UNAUTHORIZED/);

      const router = await seat(ROUTER, 'router-1');
      await expect(router.send(Topics.sampling, { appId: 'interop-router', instanceId: 'router-1' }, 'request')).rejects.toThrow(
        /UNAUTHORIZED/,
      );
      const desk = await seat(DESK, 'trader-1');
      await desk.send(Topics.sampling, { appId: 'fx-trader', instanceId: 'trader-1' }, 'request');
      await tick(5);
      expect(asked).toHaveLength(1);
      expect(desk.received).toHaveLength(1); // the provider's reply, on the desk's inbox
    });
  });

  // ---------------------------------------------------------------- role-only

  describe.each([
    KernelTopics.kernelBridge,
    KernelTopics.kernelIngress,
    KernelTopics.kernelQuery,
    KernelTopics.routerRoute,
    'platform/fdc3/remote',
    'platform/fdc3/remote/channel',
  ])('%s (platform roles only)', (topic) => {
    it('roles subscribe and send; apps and outsiders do neither', async () => {
      const { seat, connect } = await setup();
      const router = await seat(ROUTER, 'router-1');
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      const desk = await seat(DESK, 'trader-1');
      await expect(router.sub(topic)).resolves.toBeUndefined();
      await expect(desk.sub(topic)).rejects.toThrow(/UNAUTHORIZED/);
      await expect((await connect(BRIDGE)).sub(topic)).rejects.toThrow(/UNAUTHORIZED/);
      await expect(desk.send(topic, { appId: 'fx-trader', instanceId: 'trader-1' })).rejects.toThrow(/UNAUTHORIZED/);
      await bridge.send(topic, { appId: 'mcp-bridge', instanceId: 'bridge-1' });
      await tick();
      expect(router.received).toHaveLength(1);
    });
  });

  describe('API-key queries on platform/kernel/query (narrower than the topic)', () => {
    const query = (client: Participant, source: { appId: string; instanceId: string }, payload: unknown) =>
      client.client.dispatch('env', {
        envelope: createEnvelope({ kind: 'request', topic: KernelTopics.kernelQuery, source, payload }),
      });
    const verify = { type: 'kernel.query.apiKeyVerify', sha256: 'a'.repeat(64) };
    const managing = [
      { type: 'kernel.query.apiKeyCreate', label: 'cli', scope: 'read' },
      { type: 'kernel.query.apiKeyList' },
      { type: 'kernel.query.apiKeyRevoke', keyId: '0a1b2c3d' },
    ];

    it('admits verify only from the bridge role', async () => {
      const { seat } = await setup();
      const router = await seat(ROUTER, 'router-1');
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      await router.sub(KernelTopics.kernelQuery);
      await expect(query(router, { appId: 'interop-router', instanceId: 'router-1' }, verify)).rejects.toThrow(
        /UNAUTHORIZED: .*apiKeyVerify.*bridge/,
      );
      await query(bridge, { appId: 'mcp-bridge', instanceId: 'bridge-1' }, verify);
      await tick();
      expect(router.received).toHaveLength(1);
    });

    it.each(managing)('admits $type only from the router role', async (payload) => {
      const { seat } = await setup();
      const router = await seat(ROUTER, 'router-1');
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      await bridge.sub(KernelTopics.kernelQuery);
      await expect(query(bridge, { appId: 'mcp-bridge', instanceId: 'bridge-1' }, payload)).rejects.toThrow(
        /UNAUTHORIZED: .*router/,
      );
      await query(router, { appId: 'interop-router', instanceId: 'router-1' }, payload);
      await tick();
      expect(bridge.received).toHaveLength(1);
    });

    it('leaves the topic’s other questions to every platform role, as before', async () => {
      const { seat } = await setup();
      const router = await seat(ROUTER, 'router-1');
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      await router.sub(KernelTopics.kernelQuery);
      await query(bridge, { appId: 'mcp-bridge', instanceId: 'bridge-1' }, { type: 'kernel.query.handlers', intent: 'X' });
      await tick();
      expect(router.received).toHaveLength(1);
    });
  });

  describe('a topic outside every family', () => {
    it('is refused to subscribe and to send', async () => {
      const { seat } = await setup();
      const router = await seat(ROUTER, 'router-1');
      await expect(router.sub('fx/quotes')).rejects.toThrow(/UNAUTHORIZED: .*fx\/quotes/);
      await expect(router.send('fx/quotes', { appId: 'interop-router', instanceId: 'router-1' })).rejects.toThrow(/UNAUTHORIZED/);
      await expect(router.sub('platform/tools/fx-trader')).rejects.toThrow(/UNAUTHORIZED/);
    });
  });

  // ---------------------------------------------------------------- sender binding

  describe('sender binding', () => {
    it('refuses an app envelope whose instanceId this connection has not claimed', async () => {
      const { seat } = await setup();
      const desk = await seat(DESK, 'trader-1');
      await expect(desk.send(Topics.control, { appId: 'fx-trader', instanceId: 'trader-2' })).rejects.toThrow(
        /UNAUTHORIZED: .*trader-2/,
      );
    });

    it('refuses an app envelope whose appId is not the connection’s attested app', async () => {
      const { seat } = await setup();
      const desk = await seat(DESK, 'trader-1');
      await expect(desk.send(Topics.control, { appId: 'fx-sales', instanceId: 'trader-1' })).rejects.toThrow(/UNAUTHORIZED/);
    });

    it('holds a role to the inbox rule but not to the app id', async () => {
      const { seat } = await setup();
      const bridge = await seat(BRIDGE, 'bridge-1', { key: KEY });
      await expect(bridge.send(Topics.control, { appId: 'mcp-bridge', instanceId: 'bridge-1' })).resolves.toBeUndefined();
      await expect(bridge.send(Topics.control, { appId: 'mcp-bridge', instanceId: 'bridge-2' })).rejects.toThrow(/UNAUTHORIZED/);
    });

    it('refuses every send from an outsider without a role', async () => {
      const { seat } = await setup();
      const outsider = await seat(BRIDGE, 'x-1');
      await expect(outsider.send(Topics.control, { appId: 'x', instanceId: 'x-1' })).rejects.toThrow(/UNAUTHORIZED/);
    });
  });

  // ---------------------------------------------------------------- lifecycle and bookkeeping

  describe('lifecycle', () => {
    it('drops a connection’s subscriptions when it disconnects', async () => {
      const { seat, fabric } = await setup();
      const desk = await seat(DESK, 'trader-1');
      const sales = await seat(LAUNCHED_DESK, 'sales-1');
      await desk.sub(Topics.control);
      fabric.provider.drop(desk.client);
      await sales.send(Topics.control, { appId: 'fx-sales', instanceId: 'sales-1' });
      await tick();
      expect(desk.received).toHaveLength(0);
    });

    it('a disconnect that names no endpoint drops every connection of that uuid and name', async () => {
      const { seat, connect, fabric, hub } = await setup();
      const desk = await seat(DESK, 'trader-1');
      fabric.provider.disconnectListener?.({ uuid: DESK.uuid, name: DESK.name });
      expect(hub.member(desk.identity.endpointId!)).toBeUndefined();
      // Released (the binding stays: the same window reclaims it).
      await expect((await connect(DESK)).sub(Topics.replies('trader-1'))).resolves.toBeUndefined();
    });

    it('logs a withheld delivery at most once per connection and topic per minute, and counts every one', async () => {
      const { seat, hub, advance } = await setup();
      const activity: string[] = [];
      hub.events.on('activity', (a) => activity.push(a.kind));
      const snooper = await seat(LAUNCHED_DESK, 'sales-1');
      const router = await seat(ROUTER, 'router-1');
      await snooper.sub(Topics.channel('blotter'));
      for (let i = 0; i < 3; i++) await router.send(Topics.channel('blotter'), { appId: 'interop-router', instanceId: 'router-1' });
      await tick();
      expect(hub.withheldCount).toBe(3);
      expect(activity.filter((k) => k === 'withheld')).toHaveLength(1);

      advance(60_001);
      await router.send(Topics.channel('blotter'), { appId: 'interop-router', instanceId: 'router-1' });
      await tick();
      expect(activity.filter((k) => k === 'withheld')).toHaveLength(2);
      expect(snooper.received).toHaveLength(0);
    });
  });

  // ---------------------------------------------------------------- the provider's seat and real transports

  describe('end to end with PlatformBus on both sides', () => {
    it('a desk on the OpenFin transport and the provider on its in-process seat exchange a request, attested by the hub', async () => {
      const { fabric, providerBus } = await setup();
      const { bus: kernel } = await providerBus();
      const seen: Envelope[] = [];
      kernel.handleRequests(Topics.control, (_payload, env) => {
        seen.push(env);
        return { accepted: true };
      });
      await tick();

      const desk = new PlatformBus({
        appId: 'fx-trader',
        instanceId: 'trader-1',
        transport: new OpenFinTransport('trader-1', undefined, fabric.channelFor(DESK)),
      });
      await desk.start();
      cleanups.push(() => desk.close());

      await expect(desk.request(Topics.control, { type: 'hello' })).resolves.toEqual({ accepted: true });
      expect(seen[0]!.attested).toEqual({ uuid: DESK.uuid, name: DESK.name, entityType: 'window' });
    });

    it("stamps the sender's entity type and platform role on what the provider receives", async () => {
      const { seat, providerBus } = await setup();
      const { bus: kernel } = await providerBus();
      const seen: Envelope[] = [];
      kernel.subscribe(Topics.control, (env) => seen.push(env));
      await tick();
      const router = await seat(ROUTER, 'router-1');
      await router.send(Topics.control, { appId: 'interop-router', instanceId: 'router-1' });
      await tick(5);
      expect(seen[0]!.attested).toEqual({ uuid: 'interop-router', name: 'interop-router', entityType: 'window', role: 'router' });
    });

    it('a desk subscribed to another desk’s inbox is refused, and its bus reports it', async () => {
      const { fabric } = await setup();
      const owner = new PlatformBus({
        appId: 'fx-trader',
        instanceId: 'trader-1',
        transport: new OpenFinTransport('trader-1', undefined, fabric.channelFor(DESK)),
      });
      await owner.start();
      const rogue = new PlatformBus({
        appId: 'fx-sales',
        instanceId: 'sales-1',
        transport: new OpenFinTransport('sales-1', undefined, fabric.channelFor(LAUNCHED_DESK)),
      });
      await rogue.start();
      cleanups.push(() => owner.close(), () => rogue.close());
      const refused: string[] = [];
      rogue.events.on('subscribeRefused', ({ topic, error }) => refused.push(`${topic} ${error.code}`));

      rogue.subscribe(Topics.replies('trader-1'), () => undefined);
      await tick(5);

      expect(refused).toEqual(['platform/replies/trader-1 UNAUTHORIZED']);
    });

    it('the provider never receives its own envelopes back', async () => {
      const { providerBus, hub } = await setup();
      const { bus } = await providerBus();
      const seen: Envelope[] = [];
      bus.subscribe(Topics.control, (env) => seen.push(env));
      await tick();
      bus.publish(Topics.control, { type: 'bridge.hello' });
      await tick(5);
      expect(seen).toHaveLength(0);
      expect(hub.withheldCount).toBe(0);
    });
  });
});

/**
 * Starting the hub is the provider's claim on the name `platform-bus`, and the only moment a
 * squatter can be detected: the core allows one channel per name, so a name already in use means
 * someone else is the hub every client would connect to. The provider fails closed — no hub, no
 * seat of its own, an `unauthorized` line naming the squat — rather than join that bus.
 */
describe('startBusHub', () => {
  function capturingLogger(): Logger & { errors: string[] } {
    const errors: string[] = [];
    const logger: Logger & { errors: string[] } = {
      errors,
      debug: () => undefined,
      info: () => undefined,
      warn: () => undefined,
      error: (msg) => errors.push(msg),
      child: () => logger,
    };
    return logger;
  }

  const options = (fabric: FakeFabric, logger: Logger) => ({
    key: new BusKey(KEY),
    policy: new PlatformBusPolicy(new KernelRegistry()),
    self: { uuid: 'platform-kernel', name: 'platform-kernel' },
    logger,
    createChannel: fabric.createChannel,
  });

  it('creates the channel and attaches a hub that admits clients', async () => {
    const fabric = new FakeFabric();
    const started = await startBusHub(options(fabric, capturingLogger()));
    expect(started.ok).toBe(true);
    if (!started.ok) return;
    const client = (await fabric.channelFor(DESK).connect(BUS_CHANNEL_NAME, { payload: {} })) as FakeClient;
    expect(started.hub.member(client.identity.endpointId!)).toMatchObject({ appId: 'fx-trader' });
  });

  it('fails closed when the name is already taken: no hub, an unauthorized entry and an error naming the squat', async () => {
    const fabric = new FakeFabric();
    fabric.channelTaken = true; // somebody created platform-bus first
    const logger = capturingLogger();

    const started = await startBusHub(options(fabric, logger));

    expect(started.ok).toBe(false);
    if (started.ok) return;
    expect(started.squatted).toBe(true);
    expect(started.activity.kind).toBe('unauthorized');
    expect(started.activity.text).toMatch(/platform-bus.*already in use/);
    expect(logger.errors.join('\n')).toMatch(/platform-bus/);
    // Nothing was attached to anything: there is no hub to admit, refuse or deliver.
    expect(fabric.provider.connectListener).toBeUndefined();
  });

  it('reports any other create failure the same way, with its message, and not as a squat', async () => {
    const fabric = new FakeFabric();
    fabric.createFailure = 'Socket connection is not open';
    const logger = capturingLogger();

    const started = await startBusHub(options(fabric, logger));

    expect(started.ok).toBe(false);
    if (started.ok) return;
    expect(started.squatted).toBe(false);
    expect(started.activity.kind).toBe('unauthorized');
    expect(started.activity.text).toContain('Socket connection is not open');
    expect(logger.errors).toHaveLength(1);
  });
});
