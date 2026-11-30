import { stripAttestation, type Envelope } from '../protocol/envelope.js';
import {
  BUS_CHANNEL_NAME,
  BusChannelActions,
  BusDeliverySchema,
  decodeBusRefusal,
  type BusConnectPayload,
} from '../protocol/busChannel.js';
import { ErrorCodes, PlatformError } from '../errors.js';
import { createLogger, type Logger } from '../logger.js';
import type { Transport, TransportSession } from './transport.js';

/**
 * Minimal structural typing for the pieces of the OpenFin `fin` API this transport uses. We
 * deliberately do not depend on @openfin/core types: this library encapsulates OpenFin, and the
 * surface touched (`fin.InterApplicationBus.Channel.connect` and the client it returns) is small.
 *
 * Client semantics this file relies on, as the renderer implements them
 * (`renderer-injectables/out/main.js`):
 * - `connect(name, options)` merges `{ wait: true, ...options }`, so it RETRIES until a provider
 *   with that name exists rather than failing (`safeConnect` loops on `internal-nack`), and it
 *   rejects only for a real refusal — the provider's `onConnection` throwing.
 * - `dispatch(action, payload)` rejects with the provider handler's error MESSAGE (the nack
 *   carries `reason = error.message`), or with "…disconnected from the target provider" once the
 *   provider is gone.
 * - `onDisconnection(listener)` fires when the provider goes away, and the client resets its
 *   listener after one call.
 */
export interface OpenFinChannelClient {
  dispatch(action: string, payload?: unknown): Promise<unknown>;
  register(action: string, handler: (payload: unknown, identity: unknown) => unknown): unknown;
  onDisconnection(listener: (identity: unknown) => void): void;
  disconnect(): Promise<void>;
}

export interface OpenFinChannelApi {
  connect(channelName: string, options: { wait?: boolean; payload?: unknown }): Promise<OpenFinChannelClient>;
}

export interface OpenFinGlobal {
  InterApplicationBus: { Channel: OpenFinChannelApi };
}

export function getOpenFin(): OpenFinGlobal | undefined {
  return (globalThis as { fin?: OpenFinGlobal }).fin;
}

export function isOpenFin(): boolean {
  return getOpenFin() !== undefined;
}

/**
 * Map a channel failure onto the platform taxonomy. A hub refusal keeps its own code (the hub
 * encodes it into the message because a message is all the runtime carries — see
 * `busChannel.ts`); anything else is the fabric failing and is reported as a retryable
 * DISCONNECTED, the same class the bus already backs off and retries on.
 */
function toBusError(err: unknown, what: string): PlatformError {
  const text = err instanceof Error ? err.message : String(err);
  const refusal = decodeBusRefusal(text);
  if (refusal) return new PlatformError(refusal.code, refusal.message, { cause: err });
  return new PlatformError(ErrorCodes.Disconnected, `${what} failed: ${text}`, { retryable: true, cause: err });
}

/**
 * Container-mode transport: a client of the bus hub the platform provider window hosts as the
 * OpenFin Channel `platform-bus`. The .NET bridge is another client of the same channel, through
 * OpenFin.Net.Adapter's Channel API.
 *
 * Every operation is a dispatch to the hub — `sub`/`unsub` with the topic, `env` with the
 * envelope — and inbound envelopes arrive as the hub's `env` dispatch to this client. The hub
 * decides per recipient, so a topic subscription here is a REQUEST the hub may refuse (a reply
 * inbox another connection holds, a role-only topic) and a refusal rejects the call with
 * `UNAUTHORIZED`.
 *
 * The connect payload is empty: a window or view is identified by the runtime, and the bus key is
 * for outside processes only (a view presenting one is ignored by the hub).
 *
 * The hub never delivers to the sending connection, so loopback cannot occur; the
 * `source.instanceId` filter is kept anyway because it costs nothing and keeps every transport on
 * one no-loopback contract.
 */
export class OpenFinTransport implements Transport {
  readonly name = 'openfin';
  private readonly log: Logger;
  private client: OpenFinChannelClient | undefined;
  /**
   * Bumped by every `close`. A connect captures it before its first await and compares after: a
   * close that happened while the channel connect was in flight would otherwise be undone when the
   * connect resolved and stored a fresh client nobody will ever close.
   */
  private closeGeneration = 0;
  private session: TransportSession | undefined;
  private readonly topics = new Set<string>();

  /**
   * @param channel the Channel API to connect through. Omitted, it is read from the `fin` global
   *        at connect time; given, it lets a test stand a fabric up per client, because the
   *        identity a hub sees belongs to the fabric connection and one global cannot be two
   *        clients.
   */
  constructor(
    private readonly selfInstanceId: string,
    logger?: Logger,
    private readonly channel?: OpenFinChannelApi,
  ) {
    this.log = logger ?? createLogger('openfin-transport');
  }

  private get channelApi(): OpenFinChannelApi {
    if (this.channel) return this.channel;
    const fin = getOpenFin();
    if (!fin) {
      throw new PlatformError(ErrorCodes.Disconnected, 'OpenFin runtime (fin) is not available', {
        retryable: false,
      });
    }
    return fin.InterApplicationBus.Channel;
  }

  async connect(session: TransportSession): Promise<void> {
    // A reconnect replaces the session, and the previous client must not outlive it: the hub still
    // holds that connection's subscriptions and inbox claims until it hears the disconnect, and a
    // claim held by a dead-but-connected endpoint is exactly what refuses this connect's inbox. So
    // detach it (its late disconnection listener then sees it is no longer current and stays
    // quiet) and disconnect it first. The bus calls `connect` again after a failed session open, so
    // this is also what cleans up a connection the hub admitted but the bus could not use.
    const generation = this.closeGeneration;
    await this.disconnectCurrent();
    this.topics.clear();
    const payload: BusConnectPayload = {};
    let client: OpenFinChannelClient;
    try {
      // `wait: true` is the runtime's default, stated anyway because it is load-bearing: an app
      // that boots before the provider window waits for the hub instead of failing, and after a
      // provider reload the bus's reconnect lands on the new hub the same way.
      client = await this.channelApi.connect(BUS_CHANNEL_NAME, { wait: true, payload });
    } catch (err) {
      throw toBusError(err, 'bus hub connect');
    }
    if (generation !== this.closeGeneration) {
      await client.disconnect().catch((e: unknown) => this.log.warn('bus hub disconnect failed', { err: String(e) }));
      throw new PlatformError(ErrorCodes.Disconnected, 'the transport was closed while connecting', { retryable: false });
    }

    // The down signal belongs to THIS session: a client from a replaced session firing late must
    // not report its successor down, and the bus's epoch check drops it anyway.
    let down = false;
    try {
      client.onDisconnection(() => {
        if (down || this.client !== client) return;
        down = true;
        this.client = undefined;
        session.onDown('bus hub disconnected (platform provider gone)');
      });
      client.register(BusChannelActions.env, (delivery) => {
        if (this.client === client) this.onDelivery(delivery);
      });
    } catch (err) {
      // The hub admitted a connection this side cannot use; leave none behind.
      await client.disconnect().catch((e: unknown) => this.log.warn('bus hub disconnect failed', { err: String(e) }));
      throw toBusError(err, 'bus hub connect');
    }
    this.client = client;
    this.session = session;
  }

  async subscribe(topic: string): Promise<void> {
    if (this.topics.has(topic)) return;
    // Added before the dispatch settles: the hub starts delivering the moment it accepts, and its
    // first delivery can overtake the ack of the `sub` that enabled it.
    this.topics.add(topic);
    try {
      await this.dispatch(BusChannelActions.sub, { topics: [topic] }, `subscribe to ${topic}`);
    } catch (err) {
      this.topics.delete(topic);
      throw err;
    }
  }

  async unsubscribe(topic: string): Promise<void> {
    if (!this.topics.delete(topic)) return;
    try {
      await this.dispatch(BusChannelActions.unsub, { topics: [topic] }, `unsubscribe from ${topic}`);
    } catch (err) {
      this.log.warn('bus unsubscribe failed', { topic, err: String(err) });
    }
  }

  async send(env: Envelope): Promise<void> {
    await this.dispatch(BusChannelActions.env, { envelope: stripAttestation(env) }, `send to ${env.topic}`);
  }

  async close(): Promise<void> {
    this.closeGeneration++;
    this.session = undefined;
    this.topics.clear();
    await this.disconnectCurrent();
  }

  /** Detach the current client, then disconnect it; a failure is logged, never thrown. */
  private async disconnectCurrent(): Promise<void> {
    const client = this.client;
    this.client = undefined;
    if (!client) return;
    try {
      await client.disconnect();
    } catch (err) {
      this.log.warn('bus hub disconnect failed', { err: String(err) });
    }
  }

  private async dispatch(action: string, payload: unknown, what: string): Promise<void> {
    const client = this.client;
    if (!client) {
      throw new PlatformError(ErrorCodes.Disconnected, `${what}: not connected to the bus hub`, { retryable: true });
    }
    try {
      await client.dispatch(action, payload);
    } catch (err) {
      throw toBusError(err, what);
    }
  }

  private onDelivery(delivery: unknown): void {
    // Parse FIRST, attest SECOND. The schema returns fresh objects with only the declared keys,
    // so an `attested` a sender wrote into its own envelope is gone before the hub's record of
    // the sender is attached — that record is the only attestation that can survive.
    const parsed = BusDeliverySchema.safeParse(delivery);
    if (!parsed.success) {
      this.log.warn('dropping malformed delivery from the bus hub', {});
      return;
    }
    const env = parsed.data.envelope as Envelope;
    if (env.source.instanceId === this.selfInstanceId) return; // no loopback
    // The hub delivers only subscribed topics; this catches the one window where it cannot know
    // better — a delivery already in flight when this side unsubscribed.
    if (!this.topics.has(env.topic)) return;
    const sender = parsed.data.sender;
    env.attested = {
      uuid: sender.uuid,
      name: sender.name,
      ...(sender.entityType !== undefined ? { entityType: sender.entityType } : {}),
      ...(sender.role !== undefined ? { role: sender.role } : {}),
    };
    this.session?.onEnvelope(env);
  }
}
