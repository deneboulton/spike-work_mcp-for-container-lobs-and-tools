import {
  ErrorCodes,
  KernelIngressSchema,
  KernelQueryHandlersSchema,
  KernelTopics,
  PlatformError,
  RegisterCapabilitiesSchema,
  SamplingCreateMessageSchema,
  Topics,
  TypedEmitter,
  createLogger,
  newId,
  type CapabilityRegistration,
  type ControlMessage,
  type Envelope,
  type KernelQueryHandlersResponse,
  type Logger,
  type PlatformBus,
  type RegistrationAck,
  type RouterRoute,
  type Unsubscribe,
} from '@platform/interop';
import { z } from 'zod';
import { AppDirectory } from './appDirectory.js';
import { AllowAllIngressGate, type IngressGate } from './ingressGate.js';
import type { ContainerEntityIdentity, LifecycleSource } from './lifecycleWatcher.js';
import { KernelRegistry, type LiveInstance } from './registry.js';

const ControlPayloadSchema = z.looseObject({ type: z.string() });

export interface KernelControlPlaneOptions {
  /** Interval apps are told to heartbeat at (via bridge.hello). */
  heartbeatIntervalMs?: number;
  /** How often the kernel re-announces itself on platform/control. */
  helloIntervalMs?: number;
  /**
   * Liveness TTL backstop for apps that die without unregistering.
   *
   * Demoted, not deleted: under OpenFin the container's own lifecycle events are the primary,
   * immediate eviction trigger (see `lifecycle` below), and this TTL covers what they cannot —
   * dev-browser/WebSocket mode, instances with no container attestation, and any death the
   * runtime never reports.
   */
  appTtlMs?: number;
  sweepIntervalMs?: number;
  /**
   * Container lifecycle events as the liveness authority (`ContainerLifecycleWatcher` at the
   * composition root). Optional because its absence is a normal mode — outside the container
   * there is nothing to listen to and everything falls through to the TTL backstop. The
   * control plane owns the source's start/stop once handed one.
   */
  lifecycle?: LifecycleSource;
  /** Deadline for a single forwarded registration to be acked by the bridge. */
  forwardTimeoutMs?: number;
  /**
   * Deadline for a forwarded sampling request to be answered by the bridge. Generous by
   * design — an LLM completion can take many seconds — and an OUTER bound only: the bridge's
   * own SamplingTimeoutMs is the authoritative deadline, so it should surface first.
   */
  samplingForwardTimeoutMs?: number;
  ingressGate?: IngressGate;
  /** Hosted app registry (launch metadata pushed to the bridge). Optional: the kernel works without one. */
  directory?: AppDirectory;
  logger?: Logger;
}

export interface KernelActivity {
  at: number;
  kind:
    | 'register'
    | 'unregister'
    | 'evict'
    | 'lifecycle'
    | 'resync'
    | 'bridge-hello'
    | 'forward'
    | 'ingress'
    | 'ingress-rejected'
    | 'warn';
  text: string;
}

export interface KernelEvents extends Record<string, unknown> {
  activity: KernelActivity;
  changed: undefined;
}

/**
 * The kernel: the container's registration authority and the validated entry
 * point for satellite ingress.
 *
 * Apps are none the wiser. They speak the exact platform/control protocol they
 * always did — bridge.hello, capabilities.register → ack, heartbeats, resync —
 * and the kernel simply IS the thing answering now. The app-facing contract is
 * the API boundary; which window implements it is a container concern. (That is
 * why the hello message keeps its `bridge.hello` name and `bridgeSessionId` ack
 * field: renaming them would leak the topology change into every app.)
 *
 * Behind that contract the kernel aggregates: every accepted registration is
 * forwarded — identity delegated, payload untouched — over the single
 * kernel↔bridge link (`platform/kernel/bridge`), where the .NET bridge applies
 * its own MCP-surface validation exactly as before. Sessions are layered on
 * purpose: a kernel restart makes apps re-register (they see a new hello
 * sessionId); a bridge restart makes the KERNEL re-forward everything (it sees a
 * new bridge hello on the link) while apps never notice.
 *
 * Healing model: forwards are also replayed, idempotently, on EVERY bridge hello
 * — not just session changes. A forward lost to a transient blip therefore heals
 * within one hello interval without any extra bookkeeping (dirty flags, retry
 * queues), and the bridge's structural comparison suppresses no-op listChanged
 * notifications on the replays. Aggregation is also why bridge.resync gets
 * cheaper here: the kernel re-sends from its own store instead of bothering the
 * app.
 */
export class KernelControlPlane {
  readonly sessionId = newId();
  readonly events = new TypedEmitter<KernelEvents>();
  readonly registry: KernelRegistry;

  private readonly bus: PlatformBus;
  private readonly gate: IngressGate;
  private readonly directory: AppDirectory | undefined;
  private readonly lifecycle: LifecycleSource | undefined;
  private readonly log: Logger;
  private readonly heartbeatIntervalMs: number;
  private readonly helloIntervalMs: number;
  private readonly appTtlMs: number;
  private readonly sweepIntervalMs: number;
  private readonly forwardTimeoutMs: number;
  private readonly samplingForwardTimeoutMs: number;

  private bridgeSessionId: string | undefined;
  private readonly subscriptions: Unsubscribe[] = [];
  private readonly timers: ReturnType<typeof setInterval>[] = [];
  private started = false;

  constructor(bus: PlatformBus, options?: KernelControlPlaneOptions) {
    this.bus = bus;
    this.registry = new KernelRegistry();
    this.gate = options?.ingressGate ?? new AllowAllIngressGate();
    this.directory = options?.directory;
    this.lifecycle = options?.lifecycle;
    this.log = options?.logger ?? createLogger('kernel');
    this.heartbeatIntervalMs = options?.heartbeatIntervalMs ?? 5_000;
    this.helloIntervalMs = options?.helloIntervalMs ?? 10_000;
    this.appTtlMs = options?.appTtlMs ?? 15_000;
    this.sweepIntervalMs = options?.sweepIntervalMs ?? 5_000;
    this.forwardTimeoutMs = options?.forwardTimeoutMs ?? 3_000;
    this.samplingForwardTimeoutMs = options?.samplingForwardTimeoutMs ?? 65_000;
    this.registry.events.on('changed', () => this.events.emit('changed', undefined));
  }

  get currentBridgeSessionId(): string | undefined {
    return this.bridgeSessionId;
  }

  start(): void {
    if (this.started) throw new PlatformError(ErrorCodes.Internal, 'kernel already started');
    this.started = true;

    // App-facing: the kernel now owns platform/control.
    this.subscriptions.push(
      this.bus.handleRequests(Topics.control, (payload, env) => this.handleControlRequest(payload, env)),
      this.bus.subscribe(Topics.control, (env) => this.handleControlPublish(env)),
      // Bridge-facing: the single aggregation link.
      this.bus.subscribe(KernelTopics.kernelBridge, (env) => this.handleBridgeLink(env)),
      // Satellite ingress and liveness queries.
      this.bus.handleRequests(KernelTopics.kernelIngress, (payload, env) => this.handleIngress(payload, env)),
      this.bus.handleRequests(KernelTopics.kernelQuery, (payload) => this.handleQuery(payload)),
      // The inverted arrow: an app asks the connected MCP client's LLM to complete some
      // messages. The bridge owns the LLM, so the kernel forwards the request to the bridge
      // link and relays the answer back along this same correlation (see handleSampling).
      this.bus.handleRequests(Topics.sampling, (payload) => this.handleSampling(payload)),
    );

    // Container lifecycle beats heartbeats when it is available: an `evict` here is a fact the
    // runtime observed, not an inference from silence. Subscribed before the source starts so
    // no event fires into a dead seam, and tracked with the topic subscriptions so stop()
    // detaches both.
    if (this.lifecycle) {
      this.subscriptions.push(
        this.lifecycle.events.on('evict', ({ identity, reason }) =>
          this.evictByContainerIdentity(identity, reason),
        ),
        this.lifecycle.events.on('activity', (observation) =>
          this.activity('lifecycle', observation.text),
        ),
      );
      this.lifecycle.start();
    }

    this.publishHello();
    // Tracked with the topic subscriptions so stop() detaches it — a listener on
    // the bus's emitter would otherwise outlive this control plane.
    this.subscriptions.push(this.bus.events.on('connected', () => this.publishHello()));

    this.timers.push(
      setInterval(() => this.publishHello(), this.helloIntervalMs),
      setInterval(() => this.sweepExpired(), this.sweepIntervalMs),
    );
  }

  stop(): void {
    this.lifecycle?.stop();
    for (const t of this.timers) clearInterval(t);
    this.timers.length = 0;
    for (const unsub of this.subscriptions) unsub();
    this.subscriptions.length = 0;
    this.started = false;
  }

  private publishHello(): void {
    this.bus.publish(Topics.control, {
      type: 'bridge.hello',
      sessionId: this.sessionId,
      heartbeatIntervalMs: this.heartbeatIntervalMs,
    });
  }

  // ---------------------------------------------------------------- app-facing

  private handleControlRequest(payload: unknown, env: Envelope): RegistrationAck {
    const parsed = RegisterCapabilitiesSchema.safeParse(payload);
    if (!parsed.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed capabilities.register payload', {
        details: { issues: parsed.error.issues.slice(0, 3).map((i) => i.message) },
      });
    }
    const registration = parsed.data.registration;

    // Same anti-spoof rule the bridge applied in app-direct mode: an app may only
    // register itself. Delegation happens on the OTHER side of the kernel.
    if (registration.instanceId !== env.source.instanceId || registration.appId !== env.source.appId) {
      throw new PlatformError(
        ErrorCodes.ValidationFailed,
        `registration identity (${registration.appId}/${registration.instanceId}) must match envelope source (${env.source.appId}/${env.source.instanceId})`,
      );
    }

    // Bind the registration to the container entity it arrived FROM. `env.attested` is the
    // transport's post-parse stamp of the runtime's own `(uuid, name)` — unforgeable, and
    // absent outside the container, where liveness stays on heartbeat/TTL. Its consumer here
    // is eviction: when the runtime reports that entity crashed or closed, we can name which
    // registrations died with it. (Using it to CHECK the claimed appId against the attested
    // uuid — attested registration — is Stage 4C batch 2, deliberately not this change.)
    this.registry.register(registration, env.attested);
    this.activity(
      'register',
      `${registration.appId} registered ${registration.tools.length} tool(s), ${registration.resources.length} resource(s)` +
        (env.attested ? ` [container ${env.attested.uuid}/${env.attested.name}]` : ''),
    );

    // The app's ack reflects KERNEL acceptance; syncing the bridge is the
    // kernel's own job (fire-and-forget here, healed by hello replay).
    void this.forwardRegistration(registration);

    return {
      accepted: true,
      bridgeSessionId: this.sessionId,
      tools: registration.tools.map((t) => ({ name: t.name, accepted: true })),
      resources: registration.resources.map((r) => ({ name: r.uri, accepted: true })),
    };
  }

  private handleControlPublish(env: Envelope): void {
    const parsed = ControlPayloadSchema.safeParse(env.payload);
    if (!parsed.success) return;
    const message = env.payload as ControlMessage;
    switch (message.type) {
      case 'heartbeat': {
        if (this.registry.heartbeat(message.instanceId)) {
          // Only relay liveness for instances we know — otherwise a bridge-side
          // resync would name an instance the kernel could not re-forward.
          this.bus.publish(KernelTopics.kernelBridge, message);
        } else {
          this.activity('resync', `heartbeat from unknown ${message.appId}/${message.instanceId.slice(0, 8)} — requesting re-registration`);
          this.bus.publish(Topics.control, { type: 'bridge.resync', instanceId: message.instanceId });
        }
        break;
      }
      case 'capabilities.unregister': {
        if (this.registry.unregister(message.appId, message.instanceId)) {
          this.activity('unregister', `${message.appId} unregistered`);
          this.bus.publish(KernelTopics.kernelBridge, message);
        }
        break;
      }
      case 'task.complete': {
        // Late completion of a deferred invocation — forwarded to the bridge link
        // (like capabilities.unregister), but NOT blindly: the resolved payload
        // becomes the authoritative task result an MCP client trusts, so the same
        // anti-spoof rule as registration applies — an app may only complete its
        // own deferrals. The kernel is the only tier that still sees the true
        // envelope source in this topology (the bridge sees the kernel), so the
        // identity check lives here.
        if (message.appId !== env.source.appId) {
          this.activity(
            'warn',
            `task.complete for ${message.appId} from ${env.source.appId} rejected — apps may only complete their own deferrals`,
          );
          break;
        }
        this.bus.publish(KernelTopics.kernelBridge, message);
        break;
      }
      case 'bridge.hello': {
        // Someone else is claiming control-plane authority — almost certainly a
        // bridge left running in app-direct mode alongside the kernel.
        this.activity('warn', `foreign bridge.hello on platform/control from ${env.source.appId} — is an app-direct bridge running?`);
        break;
      }
      default:
        break;
    }
  }

  /**
   * Evict every instance bound to a container entity the runtime has declared gone.
   *
   * The immediate path, and under OpenFin the primary one: a `view-crashed` naming the entity
   * arrives in milliseconds, where the TTL sweep below needs a whole `appTtlMs` of silence and
   * cannot see a frozen renderer at all. Both paths converge on {@link announceEviction}, so a
   * lifecycle eviction and a TTL eviction are indistinguishable downstream.
   *
   * Returns how many instances it took, so a caller can tell "the container reported an entity
   * we had no registration for" from "we evicted something".
   */
  evictByContainerIdentity(identity: ContainerEntityIdentity, reason = 'container lifecycle'): number {
    const evicted = this.registry.evictByContainerIdentity(identity);
    for (const live of evicted) this.announceEviction(live, reason);
    return evicted.length;
  }

  private sweepExpired(): void {
    for (const expired of this.registry.sweep(this.appTtlMs)) {
      this.announceEviction(expired, `no heartbeat in ${this.appTtlMs}ms`);
    }
  }

  /**
   * The one place an eviction becomes visible to the rest of the system — every trigger
   * (TTL lapse, container lifecycle) routes through here so they cannot drift apart.
   *
   * Two destinations, one message, no new wire shape. The kernel↔bridge link drops the
   * capabilities from the MCP surface immediately instead of waiting out the bridge's own TTL.
   * `platform/control` is the leg that closes the crash-translation hole: the router's
   * NativeResourceBridge learns about unregistration by snooping the app-facing control plane
   * (that is where apps publish their graceful unregister), so without this a kernel-side
   * eviction would leave a dead app's native PrivateChannel engaged and its stream half-alive.
   * Publishing the SAME `capabilities.unregister` an app sends means the router needs no new
   * handling for it.
   *
   * It cannot echo or recurse: every transport drops a participant's own publishes (the
   * no-loopback rule), so this kernel's `handleControlPublish` never sees this frame — and even
   * if it did, the instance is already out of the registry, so `unregister` returns false and
   * nothing is republished.
   */
  private announceEviction(live: LiveInstance, reason: string): void {
    const { appId, instanceId } = live.registration;
    this.activity('evict', `${appId} evicted (${reason})`);
    const message = { type: 'capabilities.unregister', appId, instanceId } as const;
    this.bus.publish(KernelTopics.kernelBridge, message);
    this.bus.publish(Topics.control, message);
  }

  // -------------------------------------------------------------- bridge-facing

  private handleBridgeLink(env: Envelope): void {
    const parsed = ControlPayloadSchema.safeParse(env.payload);
    if (!parsed.success) return;
    switch (parsed.data.type) {
      case 'bridge.hello': {
        const hello = env.payload as { sessionId: string };
        const changed = hello.sessionId !== this.bridgeSessionId;
        this.bridgeSessionId = hello.sessionId;
        if (changed) {
          this.activity('bridge-hello', `bridge session ${hello.sessionId.slice(0, 8)} — forwarding ${this.registry.size} registration(s)`);
          this.events.emit('changed', undefined);
        }
        // Replay on EVERY hello (idempotent) — this is the healing path for any
        // forward lost to a transient blip. See class doc.
        void this.forwardAll();
        this.pushRegistry();
        break;
      }
      case 'bridge.resync': {
        const resync = env.payload as { instanceId: string };
        const live = this.registry.get(resync.instanceId);
        if (live) {
          this.activity('resync', `bridge asked to resync ${live.registration.appId} — served from kernel store`);
          void this.forwardRegistration(live.registration);
        }
        break;
      }
      default:
        break;
    }
  }

  private async forwardRegistration(registration: CapabilityRegistration): Promise<void> {
    try {
      await this.bus.request(
        KernelTopics.kernelBridge,
        { type: 'capabilities.register', registration },
        { timeoutMs: this.forwardTimeoutMs },
      );
      this.activity('forward', `forwarded ${registration.appId} to the bridge`);
    } catch (err) {
      // Not an error state for the app (it is registered with the kernel); the
      // hello replay heals the bridge side within one interval.
      this.log.warn('registration forward failed; will heal on next bridge hello', {
        appId: registration.appId,
        err: String(err),
      });
    }
  }

  private async forwardAll(): Promise<void> {
    for (const registration of this.registry.all()) {
      await this.forwardRegistration(registration);
    }
  }

  private pushRegistry(): void {
    if (!this.directory) return;
    this.bus.publish(KernelTopics.kernelBridge, this.directory.toKernelRegistryMessage());
  }

  // ------------------------------------------------------------------- ingress

  private async handleIngress(payload: unknown, env: Envelope): Promise<unknown> {
    const parsed = KernelIngressSchema.safeParse(payload);
    if (!parsed.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed kernel.ingress payload', {
        details: { issues: parsed.error.issues.slice(0, 3).map((i) => i.message) },
      });
    }

    const verdict = this.gate.validate(env);
    if (!verdict.ok) {
      this.activity('ingress-rejected', `ingress from ${env.source.appId} rejected: ${verdict.reason}`);
      // The taxonomy has no UNAUTHORIZED code (nothing needed one until now);
      // production would add one rather than overload VALIDATION_FAILED's meaning.
      throw new PlatformError(ErrorCodes.ValidationFailed, `ingress rejected: ${verdict.reason}`);
    }

    const invocation = parsed.data.invocation;
    const what = invocation.type === 'intent' ? invocation.intent : invocation.topic;
    this.activity('ingress', `${env.source.appId} → ${invocation.type} ${what}${invocation.target ? ` (target ${invocation.target.appId})` : ''}`);

    // Hand delivery to the Interop Router. The hop margin keeps the deadline
    // hierarchy strict (caller > kernel > router > app) so the most specific
    // timeout error is the one that surfaces.
    //
    // Progress relay: the router narrates delivery stages back to us as interim
    // frames on this request's correlation; we forward each one up the SAME ingress
    // correlation to the satellite (the bridge), correlated to ITS request id. The
    // kernel is a pure conduit here — it adds no frames of its own and re-uses the
    // router's throttling/bounding. Progress is advisory: a call that emits none leaves
    // the relay idle, and the −250ms hop margin is unaffected (progress never extends a
    // deadline).
    const routeRequest: RouterRoute = { type: 'router.route', invocation };
    const budget = (invocation.timeoutMs ?? 10_000) - 250;
    return this.bus.request(KernelTopics.routerRoute, routeRequest, {
      timeoutMs: Math.max(budget, 500),
      onProgress: (frame) => this.bus.reportProgress(env, frame),
    });
  }

  /**
   * Forward an app-initiated sampling request to the bridge and return its answer.
   *
   * This is the reverse of {@link handleIngress}: there the bridge (a satellite) submits an
   * invocation and the kernel routes it INTO the container; here a container app submits a
   * sampling request and the kernel routes it OUT to the bridge, because only the bridge holds
   * the MCP client whose LLM answers. The correlation is honest and composes for free: the
   * app→kernel leg is an ordinary correlated request (this handler), and awaiting
   * `bus.request(kernelBridge, …)` makes the kernel→bridge leg another; returning the bridge's
   * result lets the outer handler reply on the app's private inbox, so the answer unwinds back
   * along both correlations with no new machinery. The kernel is a pure conduit — it forwards
   * the payload verbatim (it already carries the originating appId) and adds nothing.
   */
  private async handleSampling(payload: unknown): Promise<unknown> {
    const parsed = SamplingCreateMessageSchema.safeParse(payload);
    if (!parsed.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed sampling.createMessage payload', {
        details: { issues: parsed.error.issues.slice(0, 3).map((i) => i.message) },
      });
    }
    this.activity('forward', `sampling request from ${parsed.data.appId} → bridge`);
    // The bridge's own SamplingTimeoutMs is the authoritative deadline; this forward timeout
    // is only the outer bound, so the bridge's more specific error surfaces first.
    return this.bus.request(KernelTopics.kernelBridge, parsed.data, {
      timeoutMs: this.samplingForwardTimeoutMs,
    });
  }

  private handleQuery(payload: unknown): KernelQueryHandlersResponse {
    const parsed = KernelQueryHandlersSchema.safeParse(payload);
    if (!parsed.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed kernel.query payload');
    }
    return { handlers: this.registry.liveHandlersOf(parsed.data.intent) };
  }

  private activity(kind: KernelActivity['kind'], text: string): void {
    this.log.info(text);
    this.events.emit('activity', { at: Date.now(), kind, text });
  }
}
