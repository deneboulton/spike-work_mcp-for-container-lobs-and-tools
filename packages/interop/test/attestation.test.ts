import { afterEach, describe, expect, it } from 'vitest';
import { EnvelopeSchema, createEnvelope, stripAttestation, type Envelope } from '../src/protocol/envelope.js';
import { OpenFinTransport } from '../src/transport/openfin.js';
import { MemoryHub, MemoryTransport } from '../src/transport/memory.js';
import type { TransportSession } from '../src/transport/transport.js';
import { setLogLevel } from '../src/logger.js';

setLogLevel('error');

/**
 * Container-attested identity: the runtime stamps the sender's `(uuid, name)` on every IAB
 * message, and the transport is the only thing allowed to put it on an envelope. These tests
 * lock the two halves of that property — it is captured where the runtime provides it, and it
 * is unforgeable everywhere else.
 */

type IabListener = (message: unknown, sender?: unknown, name?: unknown) => void;

/** Minimal stand-in for `fin.InterApplicationBus`, driven directly by the tests. */
class FakeIab {
  readonly listeners = new Map<string, IabListener>();
  readonly published: Array<{ topic: string; message: unknown }> = [];

  subscribe(_source: { uuid: string }, topic: string, listener: IabListener): Promise<void> {
    this.listeners.set(topic, listener);
    return Promise.resolve();
  }

  unsubscribe(_source: { uuid: string }, topic: string): Promise<void> {
    this.listeners.delete(topic);
    return Promise.resolve();
  }

  publish(topic: string, message: unknown): Promise<void> {
    this.published.push({ topic, message });
    return Promise.resolve();
  }

  /**
   * Deliver as the real runtime does — live-verified against OpenFin `stable` (2026-07-25):
   * the listener gets the message plus ONE identity object, not two positional strings.
   */
  deliver(topic: string, message: unknown, uuid: string, name = uuid): void {
    this.listeners.get(topic)?.(message, { uuid, name });
  }

  /** The positional `(message, uuid, name)` form the older OpenFin docs describe. */
  deliverPositional(topic: string, message: unknown, uuid: string, name: string): void {
    this.listeners.get(topic)?.(message, uuid, name);
  }
}

function envelopeFrom(appId: string, instanceId: string): Envelope {
  return createEnvelope({
    kind: 'publish',
    topic: 'platform/control',
    source: { appId, instanceId },
    payload: { type: 'heartbeat', appId, instanceId, seq: 1 },
  });
}

describe('attestation on the OpenFin transport', () => {
  const originalFin = (globalThis as { fin?: unknown }).fin;
  afterEach(() => {
    if (originalFin === undefined) delete (globalThis as { fin?: unknown }).fin;
    else (globalThis as { fin?: unknown }).fin = originalFin;
  });

  async function attach(): Promise<{ iab: FakeIab; received: Envelope[]; transport: OpenFinTransport }> {
    const iab = new FakeIab();
    (globalThis as { fin?: unknown }).fin = { InterApplicationBus: iab };
    const transport = new OpenFinTransport('self-instance');
    const received: Envelope[] = [];
    const session: TransportSession = { onEnvelope: (env) => received.push(env), onDown: () => undefined };
    await transport.connect(session);
    await transport.subscribe('platform/control');
    return { iab, received, transport };
  }

  it('stamps the runtime-supplied identity object onto an inbound envelope', async () => {
    const { iab, received } = await attach();

    iab.deliver('platform/control', envelopeFrom('fx-trader', 'trader-1'), 'fx-trader', 'fx-trader');

    expect(received).toHaveLength(1);
    expect(received[0]!.attested).toEqual({ uuid: 'fx-trader', name: 'fx-trader' });
  });

  it('also accepts the positional (uuid, name) form the older docs describe', async () => {
    const { iab, received } = await attach();

    iab.deliverPositional('platform/control', envelopeFrom('fx-trader', 'trader-1'), 'fx-trader', 'main-window');

    expect(received).toHaveLength(1);
    expect(received[0]!.attested).toEqual({ uuid: 'fx-trader', name: 'main-window' });
  });

  it('refuses a sender shape it cannot read rather than recording a bogus identity', async () => {
    const { iab, received } = await attach();

    // Regression: a sender whose uuid is not a string once stringified into the registry as
    // "[object Object]" — an attestation no lifecycle event could ever match, which is worse
    // than none at all because it silently disables the TTL backstop's reason to exist.
    iab.listeners.get('platform/control')?.(envelopeFrom('fx-trader', 'trader-1'), { uuid: { deep: 'object' } });

    expect(received).toHaveLength(1);
    expect(received[0]!.attested).toBeUndefined();
  });

  it('strips an attested field a sender wrote into its own JSON (unforgeable)', async () => {
    const { iab, received } = await attach();

    // The rogue claims to be the trader's window. EnvelopeSchema does not declare `attested`,
    // so zod drops it at the boundary and only the runtime's own stamp survives.
    const forged = {
      ...envelopeFrom('fx-sales', 'sales-1'),
      attested: { uuid: 'fx-trader', name: 'fx-trader' },
    };
    iab.deliver('platform/control', forged, 'fx-sales', 'fx-sales');

    expect(received).toHaveLength(1);
    expect(received[0]!.attested).toEqual({ uuid: 'fx-sales', name: 'fx-sales' });
    // And the schema itself is the guarantee, independent of the transport.
    expect(EnvelopeSchema.parse(forged)).not.toHaveProperty('attested');
  });

  it('leaves an envelope unattested when the runtime supplies no identity', async () => {
    const { iab, received } = await attach();

    iab.listeners.get('platform/control')?.(envelopeFrom('fx-trader', 'trader-1'));

    expect(received).toHaveLength(1);
    expect(received[0]!.attested).toBeUndefined();
  });

  it('never publishes an attested field back onto the wire', async () => {
    const { iab, received, transport } = await attach();
    iab.deliver('platform/control', envelopeFrom('fx-trader', 'trader-1'), 'fx-trader', 'fx-trader');
    const inbound = received[0]!;
    expect(inbound.attested).toBeDefined();

    // Re-publish the very envelope we attested (the pathological relay case).
    await transport.send(inbound);

    const sent = iab.published[0]!.message as Record<string, unknown>;
    expect(sent).not.toHaveProperty('attested');
    expect(JSON.parse(JSON.stringify(sent))).not.toHaveProperty('attested');
    // The caller's own object is untouched — stripping is a wire view, not a mutation.
    expect(inbound.attested).toEqual({ uuid: 'fx-trader', name: 'fx-trader' });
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
