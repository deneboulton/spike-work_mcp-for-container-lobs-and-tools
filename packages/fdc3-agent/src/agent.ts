import {
  AppIdentifierSchema,
  AuthenticationFailedMessageSchema,
  BridgeErrorResponseMessageSchema,
  BridgeResponseMessageSchema,
  ConnectedAgentsUpdateMessageSchema,
  FindIntentRequestPayloadSchema,
  FindIntentSuccessResponsePayloadSchema,
  FindIntentsByContextRequestPayloadSchema,
  FindIntentsByContextSuccessResponsePayloadSchema,
  HelloMessageSchema,
  IntentMessageTypes,
  PrivateChannelBroadcastPayloadSchema,
  PrivateChannelDisconnectPayloadSchema,
  PrivateChannelListenerPayloadSchema,
  PrivateChannelMessageTypes,
  RaiseIntentRequestPayloadSchema,
  ResolveError,
  ResultError,
  type AppMetadata,
  type ResponseErrorDetail,
  RaiseIntentSuccessResponsePayloadSchema,
  RaiseIntentResultSuccessResponsePayloadSchema,
  type AppIdentifier,
  type AppIntent,
  type Channel,
  type Context,
  type IntentResolution,
  type IntentResult,
} from './wire.js';

/**
 * A minimal FDC3 Desktop Agent Bridging CLIENT — the reference agent.
 *
 * It exists for two reasons the plan names: it is the INDEPENDENT second implementation that
 * proves the bridge's wire is genuinely FDC3-shaped rather than accidentally C#-shaped, and it
 * is a demo asset (an external process raising intents into the container over /fdc3). It
 * speaks only the intent subset this repo implements — connect, findIntent,
 * findIntentsByContext, raiseIntent — and validates every response against the vendored-schema
 * mirror in wire.ts, so a drift on either side is a test failure, not a silent acceptance.
 *
 * Uses the global WebSocket (Node 22+), so it needs no dependency of its own.
 */

export interface Fdc3AgentOptions {
  /** Bridge endpoint, e.g. ws://localhost:7346/fdc3. */
  url: string;
  /** The name to PROPOSE; the bridge assigns the final name and may override it. */
  requestedName: string;
  /** Per-request deadline. The bridge spec recommends a 3000ms client wait; default matches. */
  requestTimeoutMs?: number;
  authToken?: string;
  /**
   * What this agent FRONTS. Supplying it turns the agent into a provider: it answers the
   * `findIntent` / `raiseIntent` requests the bridge forwards to it, which is what makes it a
   * peer other agents (and the container) can discover and raise at.
   *
   * Note this is a purely LOCAL declaration — the agent tells nobody. FDC3 bridging has no
   * `addIntentListener` message: an agent never declares its apps to the bridge, so a peer's
   * apps are only ever learned by the bridge fanning a `findIntent` out and this handler
   * answering it.
   */
  provides?: ProviderSpec;
}

/** One app this agent fronts, and the intents it handles. */
export interface ProvidedApp {
  appId: string;
  instanceId?: string;
  title?: string;
  /** `intent` + *context type* pairs — how an FDC3 app declares itself (`interop.intents.listensFor`). */
  intents: { intent: string; contextType?: string; resultType?: string }[];
}

export interface ProviderSpec {
  apps: ProvidedApp[];
  /**
   * Handle a forwarded raise at one of our apps. Return a context object for a Context result,
   * or undefined/void for the void arm. Throw to answer `ResultError.IntentHandlerRejected`.
   */
  onRaise?: (req: { intent: string; context: Context; app: AppIdentifier }) =>
    | Promise<Record<string, unknown> | undefined>
    | Record<string, unknown>
    | undefined;

  /**
   * Answer a forwarded raise with the **Channel** arm instead of a value — the `QuoteStream` shape
   * of the spec's own `PrivateChannel` example. Consulted BEFORE {@link onRaise}, and returning
   * `undefined` falls through to it, so an agent can offer both kinds of intent.
   *
   * This is the CREATOR half of `PrivateChannel`, which the consumer half
   * ({@link Fdc3BridgeAgent.subscribeResultChannel}) is the mirror of. It exists so a container desk
   * has something real to raise at across a live bridge: the fourth direction of a result channel
   * (remote creator → container holder) cannot be exercised without a remote creator.
   */
  onRaiseChannel?: (req: { intent: string; context: Context; app: AppIdentifier }) => ChannelProduction | undefined;
}

/**
 * A channel this agent creates and produces onto. The demand contract is the spec's: nothing is
 * produced until a holder listens, and production stops when the last one stops.
 */
export interface ChannelProduction {
  /**
   * The channel's id. FDC3 asks a Desktop Agent to *"Provide an ID for each `PrivateChannel`
   * created via `createPrivateChannel`"* (`api/spec.md`), so it must be unique among the channels
   * THIS agent creates — the bridge, and every holder, treat it as the whole handle.
   */
  channelId: string;
  /** A holder added a context listener. `broadcast` pushes one context out to the holders. */
  onListen?: (broadcast: (context: Context) => void, contextType: string | null) => void;
  /** A holder unsubscribed or disconnected: stop producing. */
  onStop?: () => void;
}

/**
 * An FDC3 error returned by the bridge.
 *
 * BOTH members are closed-vocabulary literals, and neither is an explanation: `payload.error` is
 * the overall verdict, and `meta.errorDetails` is the per-agent verdict positionally paired with
 * `meta.errorSources` ("Should be the same length as the `errorSources` array and ordered the
 * same"). A bridge that put prose in the second would fail this agent's parse — which is the
 * point of it validating rather than accepting strings.
 */
export class Fdc3BridgeError extends Error {
  constructor(
    readonly fdc3Error: ResponseErrorDetail,
    readonly errorDetails: readonly ResponseErrorDetail[],
  ) {
    // The parenthetical earns its place only when the details say something the literal does not.
    // A bridgeErrorResponse has exactly one error source, so its errorDetails is `[fdc3Error]` and
    // the naive form reads `TargetAppUnavailable (TargetAppUnavailable)` for every error the
    // bridge sends — noise that trains a reader to skip the part that would matter on a collated
    // multi-source failure.
    const extra = errorDetails.filter((d) => d !== fdc3Error);
    super(extra.length > 0 ? `${fdc3Error} (${extra.join(', ')})` : fdc3Error);
    this.name = 'Fdc3BridgeError';
  }
}

interface Pending {
  onResponse: (type: string, payload: unknown) => void;
  onError: (fdc3Error: ResponseErrorDetail, errorDetails: readonly ResponseErrorDetail[]) => void;
}

export class Fdc3Agent {
  private socket?: WebSocket;
  private readonly pending = new Map<string, Pending>();
  /** Options with only the genuinely defaulted field made required. */
  private readonly opts: Fdc3AgentOptions & { requestTimeoutMs: number };
  /** The name the bridge ASSIGNED (never the one we proposed — those can differ). */
  assignedName?: string;

  constructor(options: Fdc3AgentOptions) {
    this.opts = { requestTimeoutMs: 3000, ...options };
  }

  /**
   * Open the socket and complete the connection protocol: the bridge speaks first (`hello`),
   * we reply `handshake` with our proposed name, and the bridge answers with a
   * `connectedAgentsUpdate` whose `addAgent` is the name it assigned us (correlated back to our
   * handshake by requestUuid). Resolves with the assigned name.
   */
  connect(): Promise<string> {
    return new Promise<string>((resolve, reject) => {
      const socket = new WebSocket(this.opts.url);
      this.socket = socket;
      const handshakeUuid = crypto.randomUUID();
      const timer = setTimeout(() => reject(new Error('timed out connecting to the fdc3 bridge')), this.opts.requestTimeoutMs);

      socket.addEventListener('message', (ev) => {
        let frame: unknown;
        try {
          frame = JSON.parse(typeof ev.data === 'string' ? ev.data : String(ev.data));
        } catch {
          return;
        }
        const type = (frame as { type?: string }).type;

        // Connection phase: hello → handshake, then wait for our join broadcast.
        const hello = HelloMessageSchema.safeParse(frame);
        if (hello.success) {
          socket.send(JSON.stringify(this.handshake(handshakeUuid, hello.data.payload.authRequired)));
          return;
        }
        const authFailed = AuthenticationFailedMessageSchema.safeParse(frame);
        if (authFailed.success) {
          clearTimeout(timer);
          reject(new Error(`authentication failed: ${authFailed.data.payload.message}`));
          return;
        }
        const update = ConnectedAgentsUpdateMessageSchema.safeParse(frame);
        if (update.success && update.data.meta.requestUuid === handshakeUuid && update.data.payload.addAgent) {
          this.assignedName = update.data.payload.addAgent;
          clearTimeout(timer);
          resolve(this.assignedName);
          return;
        }

        // Request/response phase.
        if (type && this.isResponse(type)) {
          // A reply to something WE asked the bridge.
          this.dispatchResponse(frame);
        } else if (type && PrivateChannelMessageTypes.broadcast === type) {
          // Data on a result channel we hold. Handled BEFORE the `provides` branch and outside it:
          // holding a channel is a consumer role, and an agent that provides nothing at all can
          // still have raised an intent and been handed a stream.
          this.deliverChannelBroadcast(frame);
        } else if (
          type === PrivateChannelMessageTypes.onAddContextListener ||
          type === PrivateChannelMessageTypes.onUnsubscribe
        ) {
          // A holder's demand edge on a channel WE created — the creator role.
          this.onHolderDemand(type, frame);
        } else if (type === PrivateChannelMessageTypes.onDisconnect) {
          // Both roles read this one, and they read different maps: as a holder we forget an ended
          // channel, as a creator we stop producing for a departing holder.
          this.endChannel(frame);
          this.onHolderDemand(type, frame);
        } else if (type && this.opts.provides) {
          // A request the BRIDGE forwarded to us (another agent, or the container, asking).
          void this.serveRequest(type, frame);
        }
      });

      socket.addEventListener('error', () => {
        clearTimeout(timer);
        reject(new Error('fdc3 bridge socket error'));
      });
      socket.addEventListener('close', () => {
        // Fail every in-flight request: a closed socket is a stronger signal than any timeout.
        for (const [, p] of this.pending) p.onError('AgentDisconnected', ['AgentDisconnected']);
        this.pending.clear();
      });
    });
  }

  /**
   * findIntent: the apps that can resolve one intent (optionally narrowed by a context).
   *
   * `desktopAgent` asks ONE agent instead of every connected one. Discovery has no `payload.app`, so
   * `meta.destination` is the only place a target can be expressed — which makes this the exchange
   * where the spec's single-destination branch (:887) is the whole difference between "who has this
   * intent?" and "does THAT agent have it?". A bridge that fans a targeted request out answers a
   * question the caller did not ask, and spends the caller's budget on agents it excluded.
   */
  async findIntent(intent: string, context?: Context, resultType?: string, desktopAgent?: string): Promise<AppIntent> {
    const payload = await this.request(
      IntentMessageTypes.findIntentRequest,
      { intent, context, resultType },
      desktopAgent ? { desktopAgent } : undefined,
    );
    return FindIntentSuccessResponsePayloadSchema.parse(payload).appIntent;
  }

  /** findIntentsByContext: every intent some app can resolve for the given context. `desktopAgent` narrows it to one agent, as in {@link findIntent}. */
  async findIntentsByContext(context: Context, resultType?: string, desktopAgent?: string): Promise<AppIntent[]> {
    const payload = await this.request(
      IntentMessageTypes.findIntentsByContextRequest,
      { context, resultType },
      desktopAgent ? { desktopAgent } : undefined,
    );
    return FindIntentsByContextSuccessResponsePayloadSchema.parse(payload).appIntents;
  }

  /**
   * raiseIntent at a pre-targeted app. FDC3's two-phase raise: the promise resolves once the
   * INTENT RESULT arrives (raiseIntentResultResponse), and the IntentResolution that preceded
   * it (raiseIntentResponse — who took it) is handed back alongside via `onResolution`.
   */
  raiseIntent(
    intent: string,
    context: Context,
    app: AppIdentifier,
    onResolution?: (resolution: IntentResolution) => void,
  ): Promise<{ resolution: IntentResolution; result: IntentResult }> {
    const requestUuid = crypto.randomUUID();
    return new Promise((resolve, reject) => {
      let resolution: IntentResolution | undefined;
      const timer = setTimeout(() => {
        this.pending.delete(requestUuid);
        reject(new Error(`raiseIntent '${intent}' timed out`));
      }, this.opts.requestTimeoutMs);

      this.pending.set(requestUuid, {
        onResponse: (type, payload) => {
          if (type === IntentMessageTypes.raiseIntentResponse) {
            // Phase 1: who took it. Keep the pending entry open for the result.
            resolution = RaiseIntentSuccessResponsePayloadSchema.parse(payload).intentResolution;
            onResolution?.(resolution);
            return;
          }
          if (type === IntentMessageTypes.raiseIntentResultResponse) {
            // Phase 2: the answer. Settle.
            clearTimeout(timer);
            this.pending.delete(requestUuid);
            const result = RaiseIntentResultSuccessResponsePayloadSchema.parse(payload).intentResult;
            resolve({ resolution: resolution!, result });
          }
        },
        onError: (fdc3Error, errorDetails) => {
          clearTimeout(timer);
          this.pending.delete(requestUuid);
          reject(new Fdc3BridgeError(fdc3Error, errorDetails));
        },
      });

      // `meta.destination` is REQUIRED on a raise — `bridging/raiseIntentAgentRequest.schema.json`
      // gives its meta `required: ["requestUuid", "timestamp", "destination", "source"]`, tightening
      // the generic envelope — so it is always sent, never conditionally. (`meta.source` is set for
      // every message in `send`.) A raise whose `app` names no `desktopAgent` still carries the
      // destination: the standard's advice at :531 is that such a call should not have been sent to
      // a bridge at all, and a client that sends one anyway is better served by a well-formed frame
      // the bridge can answer than by a malformed one it must refuse.
      this.send(IntentMessageTypes.raiseIntentRequest, { intent, context, app }, requestUuid, app);
    });
  }

  /**
   * Consume a **result channel** — the `channel` arm of an `IntentResult`. This is the whole
   * consumer half of `PrivateChannel` as bridging defines it, and it is deliberately the only half
   * this agent implements: an FDC3 client that raised an intent and was handed a stream needs to
   * listen to it, and nothing else.
   *
   * Three messages, all "Request only" (agent-bridging/spec.md), all addressed by the bridge to
   * the Desktop Agent that CREATED the channel:
   *
   * - `PrivateChannel.onAddContextListener` when this call is made. It is the demand signal, which
   *   is why nothing streams until you subscribe: a channel handed over and never listened on
   *   starts no producer.
   * - `PrivateChannel.onUnsubscribe` from the returned `unsubscribe()` — stop the data, keep the
   *   channel (you may listen again).
   * - `PrivateChannel.onDisconnect` from `disconnect()` — done with the channel entirely. The
   *   spec's retention rule ends here: the bridge "MUST" track the holder "until the receiving
   *   application sends a `disconnect` message, after which it can be discarded."
   *
   * `contextType` narrows delivery the way `Channel.addContextListener` does; pass `null` for an
   * untyped listener (which the wire spells as an explicit null, not an omitted member).
   */
  subscribeResultChannel(
    channel: Channel,
    contextType: string | null,
    handler: (context: Context) => void,
  ): { unsubscribe: () => void; disconnect: () => void } {
    const holders = this.channelListeners.get(channel.id) ?? new Set();
    holders.add(handler);
    this.channelListeners.set(channel.id, holders);
    this.sendChannelEvent(PrivateChannelMessageTypes.onAddContextListener, { channelId: channel.id, contextType });

    let live = true;
    const unsubscribe = (): void => {
      if (!live) return;
      live = false;
      holders.delete(handler);
      this.sendChannelEvent(PrivateChannelMessageTypes.onUnsubscribe, { channelId: channel.id, contextType });
    };
    return {
      unsubscribe,
      disconnect: () => {
        unsubscribe();
        this.channelListeners.delete(channel.id);
        this.sendChannelEvent(PrivateChannelMessageTypes.onDisconnect, { channelId: channel.id });
      },
    };
  }

  close(): void {
    this.socket?.close();
  }

  // --- internals -------------------------------------------------------------

  /** Handlers listening on each result channel this agent holds, keyed by channel id. */
  private readonly channelListeners = new Map<string, Set<(context: Context) => void>>();

  private sendChannelEvent(type: string, payload: Record<string, unknown>): void {
    // A fresh requestUuid per event and no pending entry: these exchanges have no response, so
    // registering a waiter would leak one per subscribe.
    this.send(type, payload, crypto.randomUUID());
  }

  private deliverChannelBroadcast(frame: unknown): void {
    const parsed = PrivateChannelBroadcastPayloadSchema.safeParse((frame as { payload?: unknown }).payload);
    if (!parsed.success) return;
    for (const handler of this.channelListeners.get(parsed.data.channelId) ?? []) handler(parsed.data.context);
  }

  /** Channels this agent CREATED, with a count of the holders currently listening on each. */
  private readonly created = new Map<string, { production: ChannelProduction; listeners: number }>();

  /**
   * A holder's demand edge on a channel we created. Counting listeners rather than treating each
   * edge as a toggle is what makes two holders one producer: the stream starts on 0→1 and stops on
   * →0, which is the same rule the bridge applies to a container app's bus channel.
   *
   * A broadcast goes out with no `destination`: the spec allows a creator to expand per listener
   * itself, but the bridge repeats an unaddressed one to every listening holder, which is the same
   * outcome with less bookkeeping here.
   */
  private onHolderDemand(type: string, frame: unknown): void {
    const payload = (frame as { payload?: unknown }).payload;
    const channelId =
      type === PrivateChannelMessageTypes.onDisconnect
        ? PrivateChannelDisconnectPayloadSchema.safeParse(payload).data?.channelId
        : PrivateChannelListenerPayloadSchema.safeParse(payload).data?.channelId;
    if (channelId === undefined) return;
    const entry = this.created.get(channelId);
    if (!entry) return;

    if (type === PrivateChannelMessageTypes.onAddContextListener) {
      const contextType = PrivateChannelListenerPayloadSchema.safeParse(payload).data?.contextType ?? null;
      entry.listeners += 1;
      if (entry.listeners === 1) {
        entry.production.onListen?.(
          (context) => this.sendChannelEvent(PrivateChannelMessageTypes.broadcast, { channelId, context }),
          contextType,
        );
      }
      return;
    }
    entry.listeners = Math.max(0, entry.listeners - 1);
    if (entry.listeners === 0) entry.production.onStop?.();
    // A disconnect ends this holder for good; with nobody left the channel cannot produce again, so
    // the entry goes rather than lingering for an id the bridge has already discarded.
    if (type === PrivateChannelMessageTypes.onDisconnect && entry.listeners === 0) this.created.delete(channelId);
  }

  private endChannel(frame: unknown): void {
    // The creator (or the bridge, on its behalf) ended the channel. Forget the listeners rather
    // than leaving them attached to an id that can never produce again.
    const parsed = PrivateChannelDisconnectPayloadSchema.safeParse((frame as { payload?: unknown }).payload);
    if (parsed.success) this.channelListeners.delete(parsed.data.channelId);
  }

  private request(
    type: string,
    payload: Record<string, unknown>,
    destination?: { desktopAgent: string },
  ): Promise<unknown> {
    const requestUuid = crypto.randomUUID();
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(requestUuid);
        reject(new Error(`${type} timed out`));
      }, this.opts.requestTimeoutMs);
      this.pending.set(requestUuid, {
        onResponse: (_type, p) => {
          clearTimeout(timer);
          this.pending.delete(requestUuid);
          resolve(p);
        },
        onError: (fdc3Error, errorDetails) => {
          clearTimeout(timer);
          this.pending.delete(requestUuid);
          reject(new Fdc3BridgeError(fdc3Error, errorDetails));
        },
      });
      this.send(type, payload, requestUuid, destination);
    });
  }

  private dispatchResponse(frame: unknown): void {
    const err = BridgeErrorResponseMessageSchema.safeParse(frame);
    if (err.success) {
      const p = this.pending.get(err.data.meta.requestUuid);
      p?.onError(err.data.payload.error, err.data.meta.errorDetails);
      return;
    }
    const ok = BridgeResponseMessageSchema.safeParse(frame);
    if (ok.success) {
      const p = this.pending.get(ok.data.meta.requestUuid);
      p?.onResponse(ok.data.type, ok.data.payload);
    }
  }

  // --- provider mode: answering what the bridge forwards to us ---------------

  /**
   * Answer a request the bridge forwarded (a fan-out `findIntent`, or a raise targeted at one of
   * our apps). Every reply quotes the BRIDGE's requestUuid — that correlation is what lets the
   * bridge match our answer to the fan-out or relay it to the originating agent.
   */
  private async serveRequest(type: string, frame: unknown): Promise<void> {
    const meta = (frame as { meta?: { requestUuid?: string } }).meta;
    const payload = (frame as { payload?: unknown }).payload;
    const requestUuid = meta?.requestUuid;
    if (!requestUuid) return;
    const provides = this.opts.provides!;

    if (type === IntentMessageTypes.findIntentRequest) {
      const req = FindIntentRequestPayloadSchema.safeParse(payload);
      if (!req.success) return;
      const apps = this.appsFor(req.data.intent, req.data.context?.type, req.data.resultType);
      if (apps.length === 0) {
        this.respondError(IntentMessageTypes.findIntentResponse, requestUuid, ResolveError.NoAppsFound, `no app handles '${req.data.intent}'`);
        return;
      }
      this.respond(IntentMessageTypes.findIntentResponse, requestUuid, {
        appIntent: { intent: { name: req.data.intent }, apps },
      });
      return;
    }

    if (type === IntentMessageTypes.findIntentsByContextRequest) {
      const req = FindIntentsByContextRequestPayloadSchema.safeParse(payload);
      if (!req.success) return;
      const byIntent = new Map<string, AppMetadata[]>();
      for (const app of provides.apps) {
        for (const decl of app.intents) {
          if (decl.contextType && decl.contextType !== req.data.context.type) continue;
          // The same MUST as findIntent's: the resultType filter applies to both discovery
          // exchanges, and applying it to only the one that was noticed is how a filter comes to be
          // half-implemented.
          if (!matchesResultType(decl.resultType, req.data.resultType)) continue;
          const list = byIntent.get(decl.intent) ?? [];
          list.push(this.metadataOf(app, decl.resultType));
          byIntent.set(decl.intent, list);
        }
      }
      this.respond(IntentMessageTypes.findIntentsByContextResponse, requestUuid, {
        appIntents: [...byIntent].map(([name, apps]) => ({ intent: { name }, apps })),
      });
      return;
    }

    if (type === IntentMessageTypes.raiseIntentRequest) {
      const req = RaiseIntentRequestPayloadSchema.safeParse(payload);
      if (!req.success) return;
      const app = provides.apps.find((a) => a.appId === req.data.app.appId);
      if (!app) {
        this.respondError(IntentMessageTypes.raiseIntentResponse, requestUuid, ResolveError.TargetAppUnavailable, `no app '${req.data.app.appId}'`);
        return;
      }
      // Phase 1: name the instance that took it (`source.instanceId` MUST be set).
      this.respond(IntentMessageTypes.raiseIntentResponse, requestUuid, {
        intentResolution: {
          intent: req.data.intent,
          source: { appId: app.appId, instanceId: app.instanceId ?? `${app.appId}-1`, desktopAgent: this.assignedName },
        },
      });
      // Phase 2: the answer.
      try {
        const raise = { intent: req.data.intent, context: req.data.context, app: req.data.app };
        const production = provides.onRaiseChannel?.(raise);
        if (production) {
          // The Channel arm. The arm is decided here rather than by inspecting a handler's return
          // value, so an intent declared as a stream cannot accidentally answer with a value.
          this.created.set(production.channelId, { production, listeners: 0 });
          this.respond(IntentMessageTypes.raiseIntentResultResponse, requestUuid, {
            intentResult: { channel: { id: production.channelId, type: 'private' } },
          });
          return;
        }
        const context = await provides.onRaise?.(raise);
        this.respond(IntentMessageTypes.raiseIntentResultResponse, requestUuid, {
          intentResult: context ? { context } : {},
        });
      } catch (err) {
        this.respondError(
          IntentMessageTypes.raiseIntentResultResponse,
          requestUuid,
          ResultError.IntentHandlerRejected,
          err instanceof Error ? err.message : 'handler rejected',
        );
      }
    }
  }

  /** Our apps that handle `intent`, optionally narrowed to a context type. */
  /**
   * The apps this agent fronts that can resolve one intent, narrowed the way the standard requires:
   * *"An optional input context object and/or `resultType` argument may be specified, which the
   * resolver MUST use to filter the returned applications such that each supports the specified
   * input and result types"* (`api/ref/DesktopAgent.md`).
   *
   * The `resultType` half was missing, which made this agent answer a result-typed `findIntent` with
   * apps that do not match it. That is the PEER's conformance rather than the bridge's — the bridge
   * relays what a peer sends and does not re-filter it, deliberately, since a peer knows its own
   * apps and the bridge does not — but it meant a two-agent run showed the remote half unfiltered,
   * and this package exists to be the honest second implementation.
   */
  private appsFor(intent: string, contextType?: string, resultType?: string): AppMetadata[] {
    const out: AppMetadata[] = [];
    for (const app of this.opts.provides!.apps) {
      const decl = app.intents.find((i) => i.intent === intent && (!contextType || !i.contextType || i.contextType === contextType));
      if (decl && matchesResultType(decl.resultType, resultType)) out.push(this.metadataOf(app, decl.resultType));
    }
    return out;
  }

  private metadataOf(app: ProvidedApp, resultType?: string): AppMetadata {
    return {
      appId: app.appId,
      instanceId: app.instanceId ?? `${app.appId}-1`,
      desktopAgent: this.assignedName,
      title: app.title,
      resultType,
    };
  }

  /** An agentResponse: `{ type, payload, meta{requestUuid, responseUuid, timestamp} }`. */
  private respond(type: string, requestUuid: string, payload: Record<string, unknown>): void {
    this.socket?.send(JSON.stringify({
      type,
      payload: JSON.parse(JSON.stringify(payload)),
      meta: { requestUuid, responseUuid: crypto.randomUUID(), timestamp: new Date().toISOString() },
    }));
  }

  /**
   * An agentErrorResponse: the FDC3 error literal in `payload.error`, and the SAME literal as
   * this agent's single-source verdict in `meta.errorDetails`.
   *
   * `detail` is the human account and it goes to the console, not onto the frame. Both wire
   * fields are `api/common.schema.json#/$defs/ErrorMessages`, so writing "no app handles 'X'"
   * into either produces a frame the bridge's own binder now rejects — this agent holds itself
   * to the standard it exists to check.
   */
  private respondError(type: string, requestUuid: string, error: ResponseErrorDetail, detail: string): void {
    console.warn(`[fdc3-agent] answering ${type} with \`${error}\`: ${detail}`);
    // No `meta.errorDetails` here, on purpose. That member belongs to the BRIDGE's error response
    // (`bridgeErrorResponse.schema.json`, where it is the per-source verdict paired with
    // `errorSources`); an AGENT's error response is `agentErrorResponse.schema.json`, whose meta
    // is `agentResponse.schema.json#/$defs/AgentResponseMeta` — requestUuid, responseUuid,
    // timestamp, `additionalProperties: false`. The bridge's warn-only schema check caught this
    // agent sending it on its first live outing; the literal lives in `payload.error` alone.
    this.socket?.send(JSON.stringify({
      type,
      payload: { error },
      meta: { requestUuid, responseUuid: crypto.randomUUID(), timestamp: new Date().toISOString() },
    }));
  }

  private isResponse(type: string): boolean {
    return (
      type === IntentMessageTypes.findIntentResponse ||
      type === IntentMessageTypes.findIntentsByContextResponse ||
      type === IntentMessageTypes.raiseIntentResponse ||
      type === IntentMessageTypes.raiseIntentResultResponse
    );
  }

  /**
   * `destination` is the bridge's ROUTING KEY, and setting it is the sending agent's job rather
   * than the bridge's inference: *"If the FDC3 API call underlying the request message includes a
   * target … it is the responsibility of the Desktop Agent to copy that argument into the
   * `meta.destination` field of the message and to ensure that it includes a
   * `meta.destination.desktopAgent` value"* (agent-bridging/spec.md:531).
   *
   * This agent used to omit it always, which is why it could not tell whether a bridge honoured it:
   * a raise's `payload.app.desktopAgent` happens to carry the same name, so a bridge routing off the
   * payload alone looked correct against us. An agent that only ever sends the redundant copy is not
   * evidence about the field that matters — the same reason this package's payload schemas are
   * `.strict()`.
   */
  private send(
    type: string,
    payload: Record<string, unknown>,
    requestUuid: string,
    destination?: AppIdentifier | { desktopAgent: string },
  ): void {
    this.socket!.send(
      JSON.stringify({
        type,
        // Strip undefined so an omitted optional never rides the wire as null.
        payload: JSON.parse(JSON.stringify(payload)),
        meta: {
          requestUuid,
          timestamp: new Date().toISOString(),
          source: AppIdentifierSchema.parse({ appId: this.opts.requestedName }),
          ...(destination ? { destination: JSON.parse(JSON.stringify(destination)) as unknown } : {}),
        },
      }),
    );
  }

  private handshake(requestUuid: string, authRequired: boolean): unknown {
    return {
      type: 'handshake',
      payload: {
        ...(authRequired && this.opts.authToken ? { authToken: this.opts.authToken } : {}),
        implementationMetadata: {
          fdc3Version: '2.2',
          provider: '@demo/fdc3-agent',
          providerVersion: '0.1.0',
          optionalFeatures: {
            OriginatingAppMetadata: false,
            UserChannelMembershipAPIs: false,
            DesktopAgentBridging: true,
          },
        },
        requestedName: this.opts.requestedName,
        channelsState: {},
      },
      meta: { requestUuid, timestamp: new Date().toISOString() },
    };
  }
}

/**
 * Does a declared result type satisfy a query's? The rule the bridge applies to container apps
 * (`IntentCatalog.MatchesResultType`), restated here rather than imported — this package shares no
 * code with the bridge on purpose, so that agreeing is evidence rather than a tautology.
 *
 * Three clauses, and each is sourced rather than assumed:
 *
 * - **No query type matches everything.** `resultType` is optional on the request.
 * - **Otherwise the match is exact, ordinal.** The prose never says "exact"; the rule comes from the
 *   standard's own conformance table (`api/conformance/Intents-Tests.md`), where a result-typed query
 *   returns only the app declaring that type — and, in the same table, an app that declares NO result
 *   type is never returned by one, so "undeclared is excluded" has a source too.
 * - **`channel` widens, one way.** A bare `channel` query matches both `channel` and `channel<X>`;
 *   `channel<X>` matches only itself. Also from the conformance table.
 */
function matchesResultType(declared: string | undefined, requested: string | undefined): boolean {
  if (!requested) return true;
  if (declared === requested) return true;
  return requested === 'channel' && (declared === 'channel' || (declared?.startsWith('channel<') ?? false));
}
