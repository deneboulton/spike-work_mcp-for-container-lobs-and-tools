import { afterEach, describe, expect, it } from 'vitest';
import { EnvelopeSchema, createEnvelope, stripAttestation, type Envelope } from '../src/protocol/envelope.js';
import { OpenFinTransport } from '../src/transport/openfin.js';
import { MemoryHub, MemoryTransport } from '../src/transport/memory.js';
import type { TransportSession } from '../src/transport/transport.js';
import { BusChannelActions, encodeBusRefusal } from '../src/protocol/busChannel.js';
import { ErrorCodes, PlatformError } from '../src/errors.js';
import { setLogLevel } from '../src/logger.js';

setLogLevel('error');

/**
 * The container transport is a client of the platform provider's bus hub (`platform-bus`, an
 * OpenFin Channel). These tests drive it against a fake `fin.InterApplicationBus.Channel` and
 * lock three properties: what it puts on the channel, that the only attestation an inbound
 * envelope can carry is the hub's record of the sender, and that the hub's refusals reach the
 * caller as `UNAUTHORIZED`.
 */

type ActionHandler = (payload: unknown, identity?: unknown) => unknown;

class FakeChannelClient {
  readonly dispatched: Array<{ action: string; payload: unknown }> = [];
  readonly handlers = new Map<string, ActionHandler>();
  disconnectListener: ((identity: unknown) => void) | undefined;
  disconnected = false;
  /** Set to make the next dispatch of this action reject with this message. */
  refuse = new Map<string, string>();

  dispatch(action: string, payload: unknown): Promise<unknown> {
    this.dispatched.push({ action, payload });
    const refusal = this.refuse.get(action);
    if (refusal !== undefined) return Promise.reject(new Error(refusal));
    return Promise.resolve(undefined);
  }

  register(action: string, handler: ActionHandler): boolean {
    this.handlers.set(action, handler);
    return true;
  }

  onDisconnection(listener: (identity: unknown) => void): void {
    this.disconnectListener = listener;
  }

  disconnect(): Promise<void> {
    this.disconnected = true;
    return Promise.resolve();
  }

  /** The hub dispatching an `env` to this client. */
  deliver(payload: unknown): void {
    void this.handlers.get(BusChannelActions.env)?.(payload, { uuid: 'platform-kernel', name: 'platform-kernel' });
  }
}

class FakeChannelApi {
  readonly connects: Array<{ name: string; options: unknown }> = [];
  client = new FakeChannelClient();
  failNext: Error | undefined;

  connect(name: string, options: unknown): Promise<FakeChannelClient> {
    this.connects.push({ name, options });
    if (this.failNext) {
      const err = this.failNext;
      this.failNext = undefined;
      return Promise.reject(err);
    }
    return Promise.resolve(this.client);
  }
}

function envelopeFrom(appId: string, instanceId: string, topic = 'platform/control'): Envelope {
  return createEnvelope({
    kind: 'publish',
    topic,
    source: { appId, instanceId },
    payload: { type: 'heartbeat', appId, instanceId, seq: 1 },
  });
}

describe('the OpenFin transport is a client of the provider bus hub', () => {
  const originalFin = (globalThis as { fin?: unknown }).fin;
  afterEach(() => {
    if (originalFin === undefined) delete (globalThis as { fin?: unknown }).fin;
    else (globalThis as { fin?: unknown }).fin = originalFin;
  });

  async function attach(): Promise<{
    api: FakeChannelApi;
    received: Envelope[];
    downs: string[];
    transport: OpenFinTransport;
  }> {
    const api = new FakeChannelApi();
    (globalThis as { fin?: unknown }).fin = { InterApplicationBus: { Channel: api } };
    const transport = new OpenFinTransport('self-instance');
    const received: Envelope[] = [];
    const downs: string[] = [];
    const session: TransportSession = { onEnvelope: (env) => received.push(env), onDown: (r) => downs.push(r) };
    await transport.connect(session);
    await transport.subscribe('platform/control');
    return { api, received, downs, transport };
  }

  it('connects to platform-bus, waiting for the provider, with an empty connect payload', async () => {
    const { api } = await attach();
    expect(api.connects).toEqual([{ name: 'platform-bus', options: { wait: true, payload: {} } }]);
  });

  it('subscribes, unsubscribes and sends by dispatching to the hub', async () => {
    const { api, transport } = await attach();
    await transport.unsubscribe('platform/control');
    const env = envelopeFrom('fx-trader', 'self-instance');
    await transport.send(env);
    expect(api.client.dispatched).toEqual([
      { action: 'sub', payload: { topics: ['platform/control'] } },
      { action: 'unsub', payload: { topics: ['platform/control'] } },
      { action: 'env', payload: { envelope: env } },
    ]);
  });

  it("stamps the hub's record of the sender onto an inbound envelope", async () => {
    const { api, received } = await attach();
    api.client.deliver({ envelope: envelopeFrom('fx-trader', 'trader-1'), sender: { uuid: 'interop-router', name: 'fx-trader' } });
    expect(received).toHaveLength(1);
    expect(received[0]!.attested).toEqual({ uuid: 'interop-router', name: 'fx-trader' });
  });

  it('strips an attested field a sender wrote into its own JSON (unforgeable)', async () => {
    const { api, received } = await attach();
    const forged = { ...envelopeFrom('fx-sales', 'sales-1'), attested: { uuid: 'fx-trader', name: 'fx-trader' } };
    api.client.deliver({ envelope: forged, sender: { uuid: 'fx-sales', name: 'fx-sales' } });
    expect(received).toHaveLength(1);
    expect(received[0]!.attested).toEqual({ uuid: 'fx-sales', name: 'fx-sales' });
    expect(EnvelopeSchema.parse(forged)).not.toHaveProperty('attested');
  });

  it('drops a delivery without a sender, its own loopback, and a topic it never subscribed', async () => {
    const { api, received } = await attach();
    api.client.deliver({ envelope: envelopeFrom('fx-trader', 'trader-1') });
    api.client.deliver({ envelope: envelopeFrom('fx-trader', 'self-instance'), sender: { uuid: 'a', name: 'a' } });
    api.client.deliver({
      envelope: envelopeFrom('fx-trader', 'trader-1', 'platform/broadcast/fdc3.instrument'),
      sender: { uuid: 'a', name: 'a' },
    });
    expect(received).toHaveLength(0);
  });

  it('never sends an attested field back onto the wire', async () => {
    const { api, received, transport } = await attach();
    api.client.deliver({ envelope: envelopeFrom('fx-trader', 'trader-1'), sender: { uuid: 'fx-trader', name: 'fx-trader' } });
    const inbound = received[0]!;
    await transport.send(inbound);
    const sent = (api.client.dispatched.at(-1)!.payload as { envelope: Record<string, unknown> }).envelope;
    expect(sent).not.toHaveProperty('attested');
    expect(inbound.attested).toEqual({ uuid: 'fx-trader', name: 'fx-trader' });
  });

  it("surfaces the hub's refusal of a subscribe or a send as UNAUTHORIZED naming the topic", async () => {
    const { api, transport } = await attach();
    api.client.refuse.set('sub', encodeBusRefusal(ErrorCodes.Unauthorized, 'subscribe to platform/replies/x refused'));
    const sub = transport.subscribe('platform/replies/x');
    await expect(sub).rejects.toBeInstanceOf(PlatformError);
    await expect(sub).rejects.toMatchObject({ code: 'UNAUTHORIZED', message: 'subscribe to platform/replies/x refused' });

    api.client.refuse.set('env', `Error: ${encodeBusRefusal(ErrorCodes.Unauthorized, 'send to platform/kernel/ingress refused')}`);
    await expect(transport.send(envelopeFrom('fx-trader', 'self-instance', 'platform/kernel/ingress'))).rejects.toMatchObject({
      code: 'UNAUTHORIZED',
    });
  });

  it('reports a hub INTERNAL or PROTOCOL_ERROR as itself, not retryable', async () => {
    const { api, transport } = await attach();
    api.client.refuse.set('env', encodeBusRefusal(ErrorCodes.Internal, 'hub fault'));
    await expect(transport.send(envelopeFrom('fx-trader', 'self-instance'))).rejects.toMatchObject({
      code: 'INTERNAL',
      retryable: false,
    });
  });

  it("carries the hub's entity type and role through to the attestation", async () => {
    const { api, received } = await attach();
    api.client.deliver({
      envelope: envelopeFrom('interop-router', 'router-1'),
      sender: { uuid: 'interop-router', name: 'interop-router', entityType: 'window', role: 'router' },
    });
    expect(received[0]!.attested).toEqual({ uuid: 'interop-router', name: 'interop-router', entityType: 'window', role: 'router' });
  });

  it('a close that happens while connect is in flight disconnects the new client instead of keeping it', async () => {
    const api = new FakeChannelApi();
    let release!: () => void;
    const gate = new Promise<void>((r) => (release = r));
    const original = api.connect.bind(api);
    api.connect = async (name: string, options: unknown) => {
      await gate;
      return original(name, options);
    };
    (globalThis as { fin?: unknown }).fin = { InterApplicationBus: { Channel: api } };
    const transport = new OpenFinTransport('self-instance');
    const connecting = transport.connect({ onEnvelope: () => undefined, onDown: () => undefined });
    await transport.close();
    release();
    await expect(connecting).rejects.toMatchObject({ code: 'DISCONNECTED' });
    expect(api.client.disconnected).toBe(true);
    await expect(transport.send(envelopeFrom('fx-trader', 'self-instance'))).rejects.toMatchObject({ code: 'DISCONNECTED' });
  });

  it('a second connect disconnects the client of the first, whose late disconnection is ignored', async () => {
    const { api, transport, downs } = await attach();
    const first = api.client;
    api.client = new FakeChannelClient();
    await transport.connect({ onEnvelope: () => undefined, onDown: (r) => downs.push(r) });
    expect(first.disconnected).toBe(true);
    first.disconnectListener?.({});
    expect(downs).toHaveLength(0);
    expect(api.client.disconnected).toBe(false);
  });

  it('reports any other dispatch failure as a retryable DISCONNECTED', async () => {
    const { api, transport } = await attach();
    api.client.refuse.set('env', 'The client you are trying to dispatch from is disconnected from the target provider.');
    await expect(transport.send(envelopeFrom('fx-trader', 'self-instance'))).rejects.toMatchObject({
      code: 'DISCONNECTED',
      retryable: true,
    });
  });

  it('a refused connect fails the connect attempt, so the bus backs off and retries', async () => {
    const api = new FakeChannelApi();
    (globalThis as { fin?: unknown }).fin = { InterApplicationBus: { Channel: api } };
    api.failNext = new Error(encodeBusRefusal(ErrorCodes.Unauthorized, 'the bus key presented does not match'));
    const transport = new OpenFinTransport('self-instance');
    await expect(transport.connect({ onEnvelope: () => undefined, onDown: () => undefined })).rejects.toMatchObject({
      code: 'UNAUTHORIZED',
    });
  });

  it('reports the hub going away once, as session down', async () => {
    const { api, downs } = await attach();
    api.client.disconnectListener?.({ uuid: 'platform-kernel', name: 'platform-kernel' });
    api.client.disconnectListener?.({ uuid: 'platform-kernel', name: 'platform-kernel' });
    expect(downs).toHaveLength(1);
  });

  it('close disconnects from the hub and does not report itself down', async () => {
    const { api, downs, transport } = await attach();
    await transport.close();
    expect(api.client.disconnected).toBe(true);
    api.client.disconnectListener?.({});
    expect(downs).toHaveLength(0);
  });
});

describe('attestation on transports that cannot attest', () => {
  it('the memory transport neither attaches nor relays an attestation', async () => {
    const hub = new MemoryHub();
    const sender = new MemoryTransport(hub);
    const receiver = new MemoryTransport(hub);
    const received: Envelope[] = [];
    await sender.connect({ onEnvelope: () => undefined, onDown: () => undefined });
    await receiver.connect({ onEnvelope: (env) => received.push(env), onDown: () => undefined });
    await receiver.subscribe('platform/control');

    const env = envelopeFrom('fx-trader', 'trader-1');
    env.attested = { uuid: 'fx-trader', name: 'fx-trader' };
    await sender.send(env);
    await new Promise((r) => setTimeout(r, 0));

    expect(received).toHaveLength(1);
    expect(received[0]!.attested).toBeUndefined();
  });

  it('stripAttestation returns the same object when there is nothing to strip', () => {
    const env = envelopeFrom('fx-trader', 'trader-1');
    expect(stripAttestation(env)).toBe(env);
  });
});
