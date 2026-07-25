import { EnvelopeSchema, stripAttestation, type AttestedIdentity, type Envelope } from '../protocol/envelope.js';
import { ErrorCodes, PlatformError } from '../errors.js';
import { createLogger, type Logger } from '../logger.js';
import type { Transport, TransportSession } from './transport.js';

/**
 * Minimal structural typing for the pieces of the OpenFin `fin` API we use.
 * We deliberately do not depend on @openfin/core types: this library encapsulates
 * OpenFin, and the surface we touch (InterApplicationBus pub/sub) is tiny & stable.
 */
/**
 * How the runtime announces the sender of an IAB message. Live-verified against OpenFin
 * `stable` (2026-07-25): the listener is invoked as `(message, { uuid, name })` — ONE identity
 * object, not the two positional `uuid, name` strings the older documentation describes. Both
 * forms are accepted below because this is the container's fact about who published, and a
 * shape difference across runtime versions must degrade to "unattested", never to a bogus
 * identity string like `[object Object]`.
 */
type IabSender = { uuid?: unknown; name?: unknown };
type IabListener = (message: unknown, sender?: IabSender | string, name?: unknown) => void;

interface OpenFinIab {
  subscribe(source: { uuid: string }, topic: string, listener: IabListener): Promise<void>;
  unsubscribe(source: { uuid: string }, topic: string, listener: IabListener): Promise<void>;
  publish(topic: string, message: unknown): Promise<void>;
}

/**
 * Normalise whichever sender form the runtime used into an attestation, or `undefined` when it
 * is not a pair of strings. Undefined is a safe answer — the instance simply keeps the
 * heartbeat/TTL liveness backstop — whereas a malformed one would be recorded as a container
 * fact and could never be matched by a lifecycle event.
 */
function readSender(sender: IabSender | string | undefined, positionalName: unknown): AttestedIdentity | undefined {
  const uuid = typeof sender === 'string' ? sender : sender?.uuid;
  const name = typeof sender === 'string' ? positionalName : sender?.name;
  if (typeof uuid !== 'string' || uuid.length === 0) return undefined;
  // A classic app's primary window carries name === uuid (live-verified), so falling back to
  // the uuid names that primary window — not the application as a whole. Application-scoped
  // eviction is expressed by the LIFECYCLE event dropping its name, never by an attestation.
  return { uuid, name: typeof name === 'string' && name.length > 0 ? name : uuid };
}

export interface OpenFinGlobal {
  InterApplicationBus: OpenFinIab;
}

export function getOpenFin(): OpenFinGlobal | undefined {
  return (globalThis as { fin?: OpenFinGlobal }).fin;
}

export function isOpenFin(): boolean {
  return getOpenFin() !== undefined;
}

/**
 * Container-mode transport: envelopes ride the OpenFin InterApplicationBus, one IAB
 * topic per platform topic. The .NET bridge joins the same bus via OpenFin.Net.Adapter.
 *
 * The IAB delivers publishes to self-subscribers; we filter those out by
 * `source.instanceId` so all transports share the same no-loopback contract.
 */
export class OpenFinTransport implements Transport {
  readonly name = 'openfin';
  private readonly log: Logger;
  private session: TransportSession | undefined;
  private readonly listeners = new Map<string, IabListener>();

  constructor(
    private readonly selfInstanceId: string,
    logger?: Logger,
  ) {
    this.log = logger ?? createLogger('openfin-transport');
  }

  private get iab(): OpenFinIab {
    const fin = getOpenFin();
    if (!fin) {
      throw new PlatformError(ErrorCodes.Disconnected, 'OpenFin runtime (fin) is not available', {
        retryable: false,
      });
    }
    return fin.InterApplicationBus;
  }

  connect(session: TransportSession): Promise<void> {
    // Touch the API so a missing runtime fails the connect attempt, not a later send.
    void this.iab;
    this.session = session;
    return Promise.resolve();
  }

  async subscribe(topic: string): Promise<void> {
    if (this.listeners.has(topic)) return;
    // The IAB hands the listener the SENDER's container identity alongside the message — the
    // one identity in this system nobody can forge — so we carry it through instead of
    // discarding it (see onIabMessage and {@link readSender}).
    const listener: IabListener = (message, sender, name): void =>
      this.onIabMessage(topic, message, readSender(sender, name));
    this.listeners.set(topic, listener);
    await this.iab.subscribe({ uuid: '*' }, topic, listener);
  }

  async unsubscribe(topic: string): Promise<void> {
    const listener = this.listeners.get(topic);
    if (!listener) return;
    this.listeners.delete(topic);
    try {
      await this.iab.unsubscribe({ uuid: '*' }, topic, listener);
    } catch (err) {
      this.log.warn('iab unsubscribe failed', { topic, err: String(err) });
    }
  }

  async send(env: Envelope): Promise<void> {
    try {
      await this.iab.publish(env.topic, stripAttestation(env));
    } catch (err) {
      throw new PlatformError(ErrorCodes.Disconnected, `IAB publish failed: ${String(err)}`, {
        retryable: true,
        cause: err,
      });
    }
  }

  async close(): Promise<void> {
    for (const topic of [...this.listeners.keys()]) {
      await this.unsubscribe(topic);
    }
    this.session = undefined;
  }

  private onIabMessage(topic: string, message: unknown, attested: AttestedIdentity | undefined): void {
    const parsed = EnvelopeSchema.safeParse(message);
    if (!parsed.success) {
      this.log.warn('dropping malformed envelope from IAB', { topic });
      return;
    }
    // Parse FIRST, attest SECOND. The schema returns a fresh object with only the declared
    // keys, so an `attested` field a sender wrote into its own JSON is already gone by the
    // time we get here — the only attestation that survives is the one we attach from the
    // runtime's own arguments. Consumer today: the kernel's lifecycle eviction (it binds a
    // registration to a container entity so a crash can name it). Registration ENFORCEMENT —
    // rejecting a claimed appId that disagrees with the attested uuid — is Stage 4C batch 2.
    const env = parsed.data as Envelope;
    if (env.source.instanceId === this.selfInstanceId) return; // no loopback
    if (env.topic !== topic) {
      this.log.warn('dropping envelope with mismatched topic', { topic, envelopeTopic: env.topic });
      return;
    }
    // A runtime whose sender form we don't recognise simply yields an unattested envelope
    // (heartbeat/TTL liveness), never a half-formed one.
    if (attested) env.attested = attested;
    this.session?.onEnvelope(env);
  }
}
