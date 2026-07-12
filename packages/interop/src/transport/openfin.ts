import { EnvelopeSchema, type Envelope } from '../protocol/envelope.js';
import { ErrorCodes, PlatformError } from '../errors.js';
import { createLogger, type Logger } from '../logger.js';
import type { Transport, TransportSession } from './transport.js';

/**
 * Minimal structural typing for the pieces of the OpenFin `fin` API we use.
 * We deliberately do not depend on @openfin/core types: this library encapsulates
 * OpenFin, and the surface we touch (InterApplicationBus pub/sub) is tiny & stable.
 */
interface OpenFinIab {
  subscribe(
    source: { uuid: string },
    topic: string,
    listener: (message: unknown, uuid: string, name: string) => void,
  ): Promise<void>;
  unsubscribe(
    source: { uuid: string },
    topic: string,
    listener: (message: unknown, uuid: string, name: string) => void,
  ): Promise<void>;
  publish(topic: string, message: unknown): Promise<void>;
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
  private readonly listeners = new Map<string, (message: unknown, uuid: string, name: string) => void>();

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
    const listener = (message: unknown): void => this.onIabMessage(topic, message);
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
      await this.iab.publish(env.topic, env);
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

  private onIabMessage(topic: string, message: unknown): void {
    const parsed = EnvelopeSchema.safeParse(message);
    if (!parsed.success) {
      this.log.warn('dropping malformed envelope from IAB', { topic });
      return;
    }
    const env = parsed.data as Envelope;
    if (env.source.instanceId === this.selfInstanceId) return; // no loopback
    if (env.topic !== topic) {
      this.log.warn('dropping envelope with mismatched topic', { topic, envelopeTopic: env.topic });
      return;
    }
    this.session?.onEnvelope(env);
  }
}
