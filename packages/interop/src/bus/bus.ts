import { createEnvelope, MessageKind, Topics, type Envelope, type Participant } from '../protocol/envelope.js';
import { ErrorCodes, PlatformError, type SerializedError } from '../errors.js';
import { createLogger, type Logger } from '../logger.js';
import { backoffDelay, sleep, withTimeout } from '../retry.js';
import { TypedEmitter, type Unsubscribe } from '../events.js';
import { newId } from '../ids.js';
import type { Transport, TransportSession } from '../transport/transport.js';
import { context as otelContext, type Context } from '@opentelemetry/api';
import {
  TraceAttributes,
  contextFromTraceparent,
  endSpan,
  startClientSpan,
  startServerSpan,
  traceparentOf,
} from '../tracing.js';

export type BusState = 'idle' | 'connecting' | 'connected' | 'reconnecting' | 'closed';

export interface BusEvents extends Record<string, unknown> {
  /** Fired on every state transition. `reconnected: true` distinguishes recovery from first connect. */
  stateChanged: { state: BusState; previous: BusState };
  /** Fired after a successful (re)connect once all subscriptions are re-established. */
  connected: { reconnected: boolean };
  /**
   * A topic subscription failed and will not be retried this session: the container's bus hub
   * refused it (`UNAUTHORIZED`, permanent for this connection), or it failed in any other way
   * while the session was opening (reported and skipped rather than failing the session; see
   * `openSession`). The handler stays registered but receives nothing until a later session
   * subscribes it again.
   */
  subscribeRefused: { topic: string; error: PlatformError };
  /**
   * The fabric gave a final answer to a fire-and-forget publish (see {@link isFinalAnswer}); it is
   * dropped, never queued.
   */
  sendRefused: { topic: string; error: PlatformError };
}

/** The codes with which a fabric answers ONE message, as opposed to failing as a fabric. */
const FINAL_CODES: ReadonlySet<string> = new Set([ErrorCodes.Unauthorized, ErrorCodes.ProtocolError, ErrorCodes.Internal]);

/**
 * A fabric's final answer about one message, as distinct from the fabric failing. Only the
 * container's bus hub gives these: `UNAUTHORIZED` (its policy refused), `PROTOCOL_ERROR` (the
 * payload was malformed) or `INTERNAL` (the hub faulted on it), each non-retryable. None is worth
 * re-queueing — the session is still up, so no reconnect is coming to flush the queue, and the
 * same message would get the same answer if one did. A retryable error (the transport's
 * `DISCONNECTED`) is the fabric failing, and keeps the queue-and-reconnect path.
 */
function isFinalAnswer(err: unknown): err is PlatformError {
  return err instanceof PlatformError && !err.retryable && FINAL_CODES.has(err.code);
}

function isRefusal(err: unknown): err is PlatformError {
  return err instanceof PlatformError && err.code === ErrorCodes.Unauthorized;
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
  /**
   * The bound on each subscribe while a session opens (default 10 000). A dispatch to a provider
   * that died may never settle; unbounded, it would hold the single-flight connect slot and the bus
   * would never reconnect. Elapsing fails the open as a retryable DISCONNECTED.
   */
  sessionOpenStepTimeoutMs?: number;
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
   * The trace context to parent this request's span under and to carry on the envelope as
   * `traceparent`. Explicit rather than ambient on purpose: a browser page has no reliable
   * ambient context across `await` without a zone-patching context manager, which a bus
   * library must not impose, so a relay (the kernel, the router) passes on the context its
   * handler was given — the third argument of {@link RequestHandler} — exactly as the .NET
   * side threads an `ActivityContext` at its seams. Omitted, the active context is used,
   * which is the right thing for a synchronous caller and harmless for everyone else.
   */
  context?: Context;
}

/** The subset of {@link RequestOptions} a fire-and-forget publish can carry. */
export type PublishOptions = Pick<RequestOptions, 'context'>;

export type EnvelopeHandler = (env: Envelope) => void;
/**
 * `ctx` is the context the request is being served under: the SERVER span the bus opened for
 * it, parented to whatever the envelope carried. A handler that makes bus requests of its own
 * passes it on (`{ context: ctx }`) so its work nests under this one; a handler that does not
 * can ignore it, and every existing handler does.
 */
export type RequestHandler = (payload: unknown, env: Envelope, ctx: Context) => Promise<unknown> | unknown;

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
  private readonly sessionOpenStepTimeoutMs: number;

  private state: BusState = 'idle';
  private sessionEpoch = 0;
  private everConnected = false;
  private readonly pending = new Map<string, Pending>();
  private readonly handlers = new Map<string, Set<EnvelopeHandler>>();
  private readonly outboundQueue: Envelope[] = [];
  private closeRequested = false;
  private reconnectAbort: AbortController | undefined;
  /** The loop currently connecting, if any; see {@link connectLoop}. */
  private connecting: Promise<void> | undefined;
  /** The epoch of the last session that reported itself down; see {@link openSession}. */
  private downEpoch = 0;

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
    this.sessionOpenStepTimeoutMs = options.sessionOpenStepTimeoutMs ?? 10_000;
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
      void this.transport.subscribe(topic).catch((err: unknown) => {
        if (isRefusal(err)) {
          this.reportSubscribeRefused(topic, err);
          return;
        }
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
    // The context rides; no span is opened. A span per publish would bury a trace under
    // heartbeats and channel ticks, and a publish awaits nothing, so there is no duration to
    // record — the receiver's handler is where the interesting time is spent.
    const traceparent = traceparentOf(options?.context ?? otelContext.active());
    const env = createEnvelope({
      kind: MessageKind.Publish,
      topic,
      source: this.identity,
      payload,
      ...(traceparent !== undefined ? { traceparent } : {}),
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
    // One CLIENT span per request, and its context is what the envelope carries — so the far
    // side's SERVER span becomes this span's child. With no SDK registered the span is a
    // no-op that still hands the parent context through, which is how a hop on a page with
    // nothing installed relays a `traceparent` unchanged (see tracing.ts).
    const { span, context: spanContext } = startClientSpan(topic, options?.context);
    const traceparent = traceparentOf(spanContext);
    const env = createEnvelope({
      kind: MessageKind.Request,
      topic,
      source: this.identity,
      payload,
      ...(traceparent !== undefined ? { traceparent } : {}),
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
      const perr = PlatformError.from(err, ErrorCodes.Disconnected);
      endSpan(span, perr);
      throw perr;
    }

    try {
      const result = (await withTimeout(promise, timeoutMs, `request ${topic}`, {
        ...(options?.signal ? { signal: options.signal } : {}),
        onTimeout: () => this.pending.delete(env.id),
      })) as T;
      endSpan(span);
      return result;
    } catch (err) {
      endSpan(span, PlatformError.from(err));
      throw err;
    }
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
    // One SERVER span per request served, parented to the context the envelope carried — the
    // requester's CLIENT span, wherever it lives (the .NET bridge's dispatch span, another
    // page's bus). The handler runs with that context active AND receives it as an argument:
    // the former covers synchronous callers for free, the latter is what survives an `await`
    // (see RequestHandler). The reply carries no context: W3C has no response-side
    // propagation, and the requester already holds the span the answer belongs to.
    //
    // The span covers the SEND of the reply, not just the handler: a reply that fails to
    // leave (the bus mid-blip) is the case an operator opens the trace for, and a `bus.serve`
    // that read OK beneath a `bus.request` that timed out would have the tree contradicting
    // itself with the only evidence in a console line that has scrolled away.
    const { span, context: ctx } = startServerSpan(env.topic, env.source.appId, contextFromTraceparent(env.traceparent));
    let failure: PlatformError | undefined;
    let reply: Envelope;
    try {
      const result = await otelContext.with(ctx, () => handler(env.payload, env, ctx));
      if (result === IGNORE_REQUEST) {
        // Declined: someone else will answer. The span is still real work the bus did — the
        // request was delivered here — so it ends normally, marked as not ours.
        span.setAttribute(TraceAttributes.ignored, true);
        endSpan(span);
        return;
      }
      reply = createEnvelope({
        kind: MessageKind.Response,
        topic: replyTopic,
        source: this.identity,
        payload: result,
        correlationId: env.id,
      });
    } catch (err) {
      failure = PlatformError.from(err, ErrorCodes.HandlerError);
      this.log.warn('request handler failed', { topic: env.topic, code: failure.code, msg: failure.message });
      reply = createEnvelope({
        kind: MessageKind.Error,
        topic: replyTopic,
        source: this.identity,
        payload: failure.toJSON(),
        correlationId: env.id,
      });
    }
    try {
      await this.transport.send(reply);
    } catch (err) {
      this.log.warn('failed to send reply', { topic: env.topic, err: String(err) });
      // A handler failure is the more specific fact when both happen; the send failure only
      // fills in when the handler had succeeded.
      failure ??= PlatformError.from(err, ErrorCodes.Disconnected);
    } finally {
      endSpan(span, failure);
    }
  }

  // ---- connection management -------------------------------------------------

  /**
   * Single-flight: every caller of a reconnect gets the loop already running. Two down signals
   * for one session (a transport can report the same death twice, e.g. a socket close and a
   * failed ping) must not start two loops racing to open two sessions, the loser of which would
   * leave a connection open behind the winner's back.
   */
  private connectLoop(): Promise<void> {
    if (this.connecting) return this.connecting;
    const loop = this.runConnectLoop();
    this.connecting = loop;
    void loop.finally(() => {
      if (this.connecting === loop) this.connecting = undefined;
    });
    return loop;
  }

  private async runConnectLoop(): Promise<void> {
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
    //
    // The inbox is the one subscription whose failure FAILS the session: without it no reply can
    // reach this participant. The container's hub refuses an inbox in two cases. (1) Another live
    // connection holds it — after a reconnect, the hub not yet having processed this
    // participant's old connection leaving (the transport disconnects it first, so this resolves
    // within a backoff step or two). (2) The id is BOUND to a different identity: the hub binds an
    // inbox id to its first claimant's identity and keeps the binding across disconnects, so a
    // participant cannot take over another's inbox during a drop. That refusal persists until the
    // binding expires; the connect loop keeps backing off and logging it, which is the right
    // signal, because it means two participants are using one instance id.
    //
    // Any other topic that gets a FINAL answer (see isFinalAnswer) is reported and skipped: that
    // answer is permanent for this topic, and failing the session over it would throw away the inbox
    // and every topic that did succeed. A RETRYABLE failure is different — it is the fabric failing
    // under this session — so it fails the open, and the loop tries a fresh session.
    await this.subscribeWithinOpen(Topics.replies(this.identity.instanceId));
    for (const topic of this.handlers.keys()) {
      try {
        await this.subscribeWithinOpen(topic);
      } catch (err) {
        if (!isFinalAnswer(err)) throw err;
        this.reportSubscribeRefused(topic, err);
      }
    }

    // The last check before declaring connected, synchronous with it: did this session report
    // itself down while its subscriptions were being re-established? Then it is dead and the loop
    // must try again — declaring it connected would send every queued publish into nothing.
    if (this.downEpoch === epoch || epoch !== this.sessionEpoch) {
      throw new PlatformError(ErrorCodes.Disconnected, 'the session went down while opening', { retryable: true });
    }
    // This loop has succeeded: a down signal from here on must start a NEW loop, so the
    // single-flight slot is released now, in the same synchronous step as the state change.
    this.connecting = undefined;
    const reconnected = this.everConnected;
    this.everConnected = true;
    this.setState('connected');
    this.flushQueue();
    this.events.emit('connected', { reconnected });
    this.log.info(reconnected ? 'reconnected' : 'connected', {});
  }

  /** One session-open subscribe, bounded by `sessionOpenStepTimeoutMs`; see the option. */
  private subscribeWithinOpen(topic: string): Promise<void> {
    return new Promise<void>((resolve, reject) => {
      const timer = setTimeout(
        () =>
          reject(
            new PlatformError(ErrorCodes.Disconnected, `subscribe to ${topic} did not settle within ${this.sessionOpenStepTimeoutMs}ms`, {
              retryable: true,
            }),
          ),
        this.sessionOpenStepTimeoutMs,
      );
      this.transport.subscribe(topic).then(
        () => {
          clearTimeout(timer);
          resolve();
        },
        (err: unknown) => {
          clearTimeout(timer);
          reject(err);
        },
      );
    });
  }

  private onSessionDown(epoch: number, reason: string): void {
    if (epoch !== this.sessionEpoch) return; // stale session callback
    if (this.closeRequested || this.state === 'closed') return;
    // Recorded for an open still in progress, which checks it before declaring connected: a
    // session that died while opening must fail its open rather than be reported up.
    this.downEpoch = epoch;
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

  private reportSubscribeRefused(topic: string, error: PlatformError): void {
    this.log.error('subscribe refused by the bus', { topic, msg: error.message });
    this.events.emit('subscribeRefused', { topic, error });
  }

  private dispatchOrQueue(env: Envelope): void {
    if (this.state === 'connected') {
      void this.transport.send(env).catch((err: unknown) => {
        if (isFinalAnswer(err)) {
          this.log.error('publish refused by the bus; dropped', { topic: env.topic, code: err.code, msg: err.message });
          this.events.emit('sendRefused', { topic: env.topic, error: err });
          return;
        }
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
