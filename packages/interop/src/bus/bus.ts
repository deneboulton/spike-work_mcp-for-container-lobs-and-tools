import { createEnvelope, MessageKind, Topics, type Envelope, type Participant } from '../protocol/envelope.js';
import { ErrorCodes, PlatformError, type SerializedError } from '../errors.js';
import { createLogger, type Logger } from '../logger.js';
import { backoffDelay, sleep, withTimeout } from '../retry.js';
import { TypedEmitter, type Unsubscribe } from '../events.js';
import { newId } from '../ids.js';
import type { Transport, TransportSession } from '../transport/transport.js';

export type BusState = 'idle' | 'connecting' | 'connected' | 'reconnecting' | 'closed';

export interface BusEvents extends Record<string, unknown> {
  /** Fired on every state transition. `reconnected: true` distinguishes recovery from first connect. */
  stateChanged: { state: BusState; previous: BusState };
  /** Fired after a successful (re)connect once all subscriptions are re-established. */
  connected: { reconnected: boolean };
}

/**
 * Sentinel a request handler can return to decline a request without responding —
 * used for targeted intents on shared topics, where only the addressed participant
 * may reply and everyone else must stay silent.
 */
export const IGNORE_REQUEST: unique symbol = Symbol('ignore-request');

export interface PlatformBusOptions {
  appId: string;
  /** Provide to share identity with the transport (e.g. OpenFin loopback filtering). */
  instanceId?: string;
  transport: Transport;
  logger?: Logger;
  /** Default deadline for request(). */
  requestTimeoutMs?: number;
  /** Max fire-and-forget publishes buffered while reconnecting (oldest dropped). */
  outboundQueueLimit?: number;
  /** Reconnect backoff tuning. */
  reconnectBaseMs?: number;
  reconnectCapMs?: number;
}

export interface RequestOptions {
  timeoutMs?: number;
  signal?: AbortSignal;
  /**
   * Interim, non-terminal progress for this request. Invoked once per
   * {@link MessageKind.Progress} envelope the responder emits (see reportProgress),
   * and never after the request settles. Optional: omit it when you want no narration —
   * progress is advisory, so frames arriving for a request with no sink are dropped.
   */
  onProgress?: (payload: unknown) => void;
  /**
   * W3C `traceparent` to stamp on the outgoing envelope. The TS side starts no spans of its
   * own; a caller that passes this is almost always a RELAY (the kernel, the router) handing
   * on the context it received, so the bridge's dispatch span reaches the app as the parent
   * it can join. Carried verbatim — a hop that records nothing must change nothing.
   */
  traceparent?: string;
}

/** The subset of {@link RequestOptions} a fire-and-forget publish can carry. */
export type PublishOptions = Pick<RequestOptions, 'traceparent'>;

export type EnvelopeHandler = (env: Envelope) => void;
export type RequestHandler = (payload: unknown, env: Envelope) => Promise<unknown> | unknown;

interface Pending {
  resolve: (value: unknown) => void;
  reject: (err: PlatformError) => void;
  onProgress?: (payload: unknown) => void;
}

/**
 * The platform bus: one connection per app instance, multiplexing all platform
 * traffic over a Transport with uniform resilience semantics:
 *
 * - infinite reconnect with exponential backoff + full jitter
 * - subscriptions re-established after every reconnect
 * - request/response with correlation ids and per-request deadlines
 * - pending requests failed fast (DISCONNECTED) when the session drops — never leaked
 * - fire-and-forget publishes buffered (bounded) across reconnects
 *
 * Two patterns worth understanding before modifying this class:
 *
 * **Reply inbox.** Requests go out on shared topics (any number of handlers may be
 * listening), but responses come back on `platform/replies/<our instanceId>` — a
 * topic only we subscribe to. This keeps response traffic private (participants never
 * see each other's replies), makes correlation trivial (everything on the inbox is
 * for our pending map), and means responders don't need any routing table beyond the
 * requester's instanceId, which every envelope already carries.
 *
 * **Session epochs.** Every (re)connect increments an epoch and binds it into the
 * TransportSession callbacks handed to the transport. A late `onDown` from a session
 * that has already been replaced compares epochs and is discarded — without this, a
 * stale socket's death would tear down its healthy successor (see the matching
 * socket-scoped guards in WebSocketTransport for the transport-level half of the
 * same defence).
 */
export class PlatformBus {
  readonly identity: Participant;
  readonly events = new TypedEmitter<BusEvents>();

  private readonly transport: Transport;
  private readonly log: Logger;
  private readonly requestTimeoutMs: number;
  private readonly outboundQueueLimit: number;
  private readonly reconnectBaseMs: number;
  private readonly reconnectCapMs: number;

  private state: BusState = 'idle';
  private sessionEpoch = 0;
  private everConnected = false;
  private readonly pending = new Map<string, Pending>();
  private readonly handlers = new Map<string, Set<EnvelopeHandler>>();
  private readonly outboundQueue: Envelope[] = [];
  private closeRequested = false;
  private reconnectAbort: AbortController | undefined;

  constructor(options: PlatformBusOptions) {
    this.identity = { appId: options.appId, instanceId: options.instanceId ?? newId() };
    this.transport = options.transport;
    this.log = (options.logger ?? createLogger('bus')).child({
      appId: this.identity.appId,
      instanceId: this.identity.instanceId,
      transport: options.transport.name,
    });
    this.requestTimeoutMs = options.requestTimeoutMs ?? 10_000;
    this.outboundQueueLimit = options.outboundQueueLimit ?? 200;
    this.reconnectBaseMs = options.reconnectBaseMs ?? 250;
    this.reconnectCapMs = options.reconnectCapMs ?? 15_000;
  }

  get currentState(): BusState {
    return this.state;
  }

  /** Connects (retrying forever) and resolves once the first session is up. */
  async start(): Promise<void> {
    if (this.state !== 'idle') {
      throw new PlatformError(ErrorCodes.Internal, `start() called in state ${this.state}`);
    }
    this.setState('connecting');
    await this.connectLoop();
  }

  async close(): Promise<void> {
    this.closeRequested = true;
    this.reconnectAbort?.abort();
    this.failAllPending(new PlatformError(ErrorCodes.Disconnected, 'bus closed'));
    this.setState('closed');
    await this.transport.close();
    this.events.removeAll();
  }

  /**
   * Subscribe a handler to a topic. Refcounted: the transport subscription is
   * created on first handler and torn down when the last handler unsubscribes.
   */
  subscribe(topic: string, handler: EnvelopeHandler): Unsubscribe {
    let set = this.handlers.get(topic);
    const isNewTopic = !set;
    if (!set) {
      set = new Set();
      this.handlers.set(topic, set);
    }
    set.add(handler);

    if (isNewTopic && this.state === 'connected') {
      void this.transport.subscribe(topic).catch((err) => {
        this.log.warn('subscribe failed; will retry on reconnect', { topic, err: String(err) });
      });
    }

    return () => {
      const current = this.handlers.get(topic);
      if (!current) return;
      current.delete(handler);
      if (current.size === 0) {
        this.handlers.delete(topic);
        if (this.state === 'connected') {
          void this.transport.unsubscribe(topic).catch(() => undefined);
        }
      }
    };
  }

  /** Fire-and-forget publish. Buffered (bounded) while reconnecting. */
  publish(topic: string, payload: unknown, options?: PublishOptions): void {
    const env = createEnvelope({
      kind: MessageKind.Publish,
      topic,
      source: this.identity,
      payload,
      ...(options?.traceparent !== undefined ? { traceparent: options.traceparent } : {}),
    });
    this.dispatchOrQueue(env);
  }

  /** Request/response with correlation and a hard deadline. Fails fast when disconnected. */
  async request<T = unknown>(topic: string, payload: unknown, options?: RequestOptions): Promise<T> {
    if (this.state !== 'connected') {
      throw new PlatformError(ErrorCodes.Disconnected, `cannot send request while ${this.state}`, {
        retryable: true,
      });
    }
    const env = createEnvelope({
      kind: MessageKind.Request,
      topic,
      source: this.identity,
      payload,
      ...(options?.traceparent !== undefined ? { traceparent: options.traceparent } : {}),
    });
    const timeoutMs = options?.timeoutMs ?? this.requestTimeoutMs;

    const promise = new Promise<unknown>((resolve, reject) => {
      this.pending.set(env.id, {
        resolve,
        reject,
        ...(options?.onProgress ? { onProgress: options.onProgress } : {}),
      });
    });

    try {
      await this.transport.send(env);
    } catch (err) {
      this.pending.delete(env.id);
      throw PlatformError.from(err, ErrorCodes.Disconnected);
    }

    return (await withTimeout(promise, timeoutMs, `request ${topic}`, {
      ...(options?.signal ? { signal: options.signal } : {}),
      onTimeout: () => this.pending.delete(env.id),
    })) as T;
  }

  /**
   * Serve requests on a topic. The handler's return value becomes the response;
   * thrown errors travel back as structured `error` envelopes. Responses are sent
   * to the requester's private reply inbox.
   */
  handleRequests(topic: string, handler: RequestHandler): Unsubscribe {
    return this.subscribe(topic, (env) => {
      if (env.kind !== MessageKind.Request) return;
      void this.serveRequest(env, handler);
    });
  }

  /**
   * Emit an interim, non-terminal progress update for a request currently being
   * served. `request` is the request envelope the handler received; the update is
   * addressed to that requester's private reply inbox and correlated to its id, so it
   * unwinds along the exact same path the eventual response will — the requester's
   * pending `onProgress` fires, its pending map is untouched.
   *
   * Deliberately NOT queued: if the bus is mid-reconnect the frame is dropped, never
   * buffered. Progress is advisory; a stale narration frame delivered after a hop
   * recovers would be worse than a missing one.
   */
  reportProgress(request: Envelope, payload: unknown): void {
    if (this.state !== 'connected') return;
    const env = createEnvelope({
      kind: MessageKind.Progress,
      topic: Topics.replies(request.source.instanceId),
      source: this.identity,
      payload,
      correlationId: request.id,
    });
    void this.transport.send(env).catch((err) => {
      this.log.debug('progress frame dropped', { err: String(err) });
    });
  }

  private async serveRequest(env: Envelope, handler: RequestHandler): Promise<void> {
    const replyTopic = Topics.replies(env.source.instanceId);
    let reply: Envelope;
    try {
      const result = await handler(env.payload, env);
      if (result === IGNORE_REQUEST) return; // declined: someone else will answer
      reply = createEnvelope({
        kind: MessageKind.Response,
        topic: replyTopic,
        source: this.identity,
        payload: result,
        correlationId: env.id,
      });
    } catch (err) {
      const perr = PlatformError.from(err, ErrorCodes.HandlerError);
      this.log.warn('request handler failed', { topic: env.topic, code: perr.code, msg: perr.message });
      reply = createEnvelope({
        kind: MessageKind.Error,
        topic: replyTopic,
        source: this.identity,
        payload: perr.toJSON(),
        correlationId: env.id,
      });
    }
    try {
      await this.transport.send(reply);
    } catch (err) {
      this.log.warn('failed to send reply', { topic: env.topic, err: String(err) });
    }
  }

  // ---- connection management -------------------------------------------------

  private async connectLoop(): Promise<void> {
    this.reconnectAbort = new AbortController();
    const signal = this.reconnectAbort.signal;

    for (let attempt = 0; ; attempt++) {
      if (this.closeRequested) return;
      try {
        await this.openSession();
        return;
      } catch (err) {
        if (this.closeRequested) return;
        const delay = backoffDelay(attempt, { baseMs: this.reconnectBaseMs, capMs: this.reconnectCapMs });
        this.log.warn('connect attempt failed', { attempt, retryInMs: delay, err: String(err) });
        try {
          await sleep(delay, signal);
        } catch {
          return; // aborted by close()
        }
      }
    }
  }

  private async openSession(): Promise<void> {
    const epoch = ++this.sessionEpoch;
    const session: TransportSession = {
      onEnvelope: (env) => this.onEnvelope(env),
      onDown: (reason) => this.onSessionDown(epoch, reason),
    };
    await this.transport.connect(session);

    // Re-establish the reply inbox and every desired topic before declaring connected.
    await this.transport.subscribe(Topics.replies(this.identity.instanceId));
    for (const topic of this.handlers.keys()) {
      await this.transport.subscribe(topic);
    }

    const reconnected = this.everConnected;
    this.everConnected = true;
    this.setState('connected');
    this.flushQueue();
    this.events.emit('connected', { reconnected });
    this.log.info(reconnected ? 'reconnected' : 'connected', {});
  }

  private onSessionDown(epoch: number, reason: string): void {
    if (epoch !== this.sessionEpoch) return; // stale session callback
    if (this.closeRequested || this.state === 'closed') return;
    this.log.warn('session down; reconnecting', { reason });
    this.failAllPending(
      new PlatformError(ErrorCodes.Disconnected, `session down: ${reason}`, { retryable: true }),
    );
    this.setState('reconnecting');
    void this.connectLoop();
  }

  private failAllPending(err: PlatformError): void {
    for (const [, pending] of this.pending) pending.reject(err);
    this.pending.clear();
  }

  private dispatchOrQueue(env: Envelope): void {
    if (this.state === 'connected') {
      void this.transport.send(env).catch((err) => {
        this.log.warn('send failed; queueing for retry after reconnect', {
          topic: env.topic,
          err: String(err),
        });
        this.enqueue(env);
      });
    } else if (this.state === 'closed') {
      this.log.warn('dropping publish on closed bus', { topic: env.topic });
    } else {
      this.enqueue(env);
    }
  }

  private enqueue(env: Envelope): void {
    this.outboundQueue.push(env);
    if (this.outboundQueue.length > this.outboundQueueLimit) {
      const dropped = this.outboundQueue.shift();
      this.log.warn('outbound queue full; dropped oldest publish', { topic: dropped?.topic });
    }
  }

  private flushQueue(): void {
    const queued = this.outboundQueue.splice(0, this.outboundQueue.length);
    for (const env of queued) {
      void this.transport.send(env).catch((err) => {
        this.log.warn('flush send failed', { topic: env.topic, err: String(err) });
      });
    }
  }

  // ---- inbound ----------------------------------------------------------------

  private onEnvelope(env: Envelope): void {
    if (env.kind === MessageKind.Response || env.kind === MessageKind.Error) {
      this.settleResponse(env);
      return;
    }
    if (env.kind === MessageKind.Progress) {
      this.deliverProgress(env);
      return;
    }
    const set = this.handlers.get(env.topic);
    if (!set) return;
    for (const handler of [...set]) {
      try {
        handler(env);
      } catch (err) {
        this.log.error('topic handler threw', { topic: env.topic, err: String(err) });
      }
    }
  }

  private deliverProgress(env: Envelope): void {
    const correlationId = env.correlationId;
    if (!correlationId) return;
    const pending = this.pending.get(correlationId);
    // Unknown or late (arriving after the request already settled and was removed) —
    // drop harmlessly. Progress for a request we no longer track, or never tracked, is a
    // no-op, not an error: it is advisory, never load-bearing. Crucially we do NOT touch
    // the pending map here — progress must never settle the request.
    if (!pending?.onProgress) return;
    try {
      pending.onProgress(env.payload);
    } catch (err) {
      this.log.warn('onProgress handler threw', { correlationId, err: String(err) });
    }
  }

  private settleResponse(env: Envelope): void {
    const correlationId = env.correlationId;
    if (!correlationId) {
      this.log.warn('response without correlationId dropped', { topic: env.topic });
      return;
    }
    const pending = this.pending.get(correlationId);
    if (!pending) {
      // Late response after timeout, or a duplicate — both are expected under churn.
      this.log.debug('uncorrelated response dropped', { correlationId });
      return;
    }
    this.pending.delete(correlationId);
    if (env.kind === MessageKind.Error) {
      pending.reject(PlatformError.fromSerialized(env.payload as SerializedError));
    } else {
      pending.resolve(env.payload);
    }
  }

  private setState(state: BusState): void {
    if (this.state === state) return;
    const previous = this.state;
    this.state = state;
    this.events.emit('stateChanged', { state, previous });
  }
}
