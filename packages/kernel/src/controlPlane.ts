import {
  ErrorCodes,
  KernelIngressSchema,
  KernelQuerySchema,
  KernelTopics,
  PlatformError,
  ResourceDefinitionSchema,
  ResourceTemplateDefinitionSchema,
  ToolDefinitionSchema,
  TraceAttributes,
  ViewDefinitionSchema,
  annotateSpan,
  SamplingCreateMessageSchema,
  Topics,
  TypedEmitter,
  createLogger,
  newId,
  type AttestedIdentity,
  type CapabilityRegistration,
  type ControlMessage,
  type Envelope,
  API_KEY_REVOKED_TYPE,
  type ApiKeyScope,
  type KernelQueryApiKeyCreateResponse,
  type KernelQueryApiKeyListResponse,
  type KernelQueryApiKeyRevokeResponse,
  type KernelQueryApiKeyVerifyResponse,
  type KernelQueryBusKeyResponse,
  type KernelQueryLaunchResponse,
  type KernelQueryHandlersResponse,
  type Logger,
  type PlatformBus,
  type RegistrationAck,
  type ResourceDefinition,
  type RouterRoute,
  type ToolDefinition,
  type Unsubscribe,
} from '@platform/interop';
import { z } from 'zod';
import type { Context } from '@opentelemetry/api';
import { AppDirectory } from './appDirectory.js';
import { AllowAllIngressGate, type IngressGate } from './ingressGate.js';
import { DEFAULT_HOSTING_UUIDS, LaunchLedger, attestedAppId } from './attestation.js';
import type { ApiKeyService } from './apiKeys.js';
import type { BusKey } from './busKey.js';
import { apiKeyQueryRole } from './busPolicy.js';
import type { ContainerEntityIdentity, LifecycleSource } from './lifecycleWatcher.js';
import { KernelRegistry, type LiveInstance } from './registry.js';

const ControlPayloadSchema = z.looseObject({ type: z.string() });

/**
 * The part of a `capabilities.register` that is judged as ONE thing: the message type, who is
 * registering, and that each item list is a list. Everything the kernel needs to bind and route
 * the registration lives here, so a fault in it leaves nothing to accept and refuses the whole
 * message. The items themselves are `unknown` at this stage on purpose — each is judged on its
 * own by {@link admitItems}, which is what keeps one bad tool from costing an app its surface.
 */
export const RegistrationHeaderSchema = z.object({
  type: z.literal('capabilities.register'),
  registration: z.object({
    appId: z.string().min(1),
    instanceId: z.string().min(1),
    appTitle: z.string().optional(),
    tools: z.array(z.unknown()),
    resources: z.array(z.unknown()),
    resourceTemplates: z.array(z.unknown()).optional(),
    views: z.array(z.unknown()).optional(),
  }),
});

/** One row of a registration ack. */
type RegistrationItemResult = RegistrationAck['tools'][number];

/** The ack row's name for an item that does not say what it is called — the bridge's spellings. */
const UNNAMED_TOOL = '(unnamed)';
const UNNAMED_RESOURCE = '(no uri)';

/** One item list after per-item judgement: what parsed, and the ack rows (if the list has any). */
interface Admitted<T> {
  items: T[];
  results: RegistrationItemResult[];
  allAccepted: boolean;
}

/**
 * Judge every item of one list with its own schema. A refused item becomes an ack row carrying
 * the first zod issue's message, named by whatever string the item offers under `nameKey` (or the
 * bridge's fallback), and is left out of `items` — so only what parsed is stored and forwarded.
 */
function admitItems<T>(list: readonly unknown[], schema: z.ZodType<T>, nameKey: string, fallbackName: string): Admitted<T> {
  const items: T[] = [];
  const results: RegistrationItemResult[] = [];
  let allAccepted = true;
  for (const raw of list) {
    const claimed = typeof raw === 'object' && raw !== null ? (raw as Record<string, unknown>)[nameKey] : undefined;
    const name = typeof claimed === 'string' ? claimed : fallbackName;
    const parsed = schema.safeParse(raw);
    if (parsed.success) {
      items.push(parsed.data);
      results.push({ name, accepted: true });
    } else {
      allAccepted = false;
      results.push({ name, accepted: false, error: parsed.error.issues[0]?.message ?? 'invalid' });
    }
  }
  return { items, results, allAccepted };
}

/** Whether a claimed appId survives the identity the container stamped on the message. */
type AttestationVerdict = { ok: true } | { ok: false; reason: string };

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
  /**
   * Container uuids allowed to host other apps' windows, for the attested-registration check
   * (see {@link DEFAULT_HOSTING_UUIDS}). Configurable because the set is a property of the
   * DEPLOYMENT's platform components, not of the kernel — but it is an allow-list, so an
   * empty array is a meaningful (stricter) value and only `undefined` takes the default.
   */
  hostingUuids?: readonly string[];
  /**
   * The windows the router launched (see {@link LaunchLedger}): fed by `kernel.query.launch`,
   * pruned by container lifecycle, and read by the attested-registration check. Pass the SAME
   * instance the bus hub uses, so the two judge a hosted name identically. Defaults to a fresh,
   * empty ledger.
   */
  launchLedger?: LaunchLedger;
  /**
   * Whether a live bus connection the runtime vouches for — a window or view, not an outside process
   * and not an iframe — already holds this `(uuid, name)`: the bus hub's `hasConnection`. A launch
   * report for such a name is refused: report-before-create would otherwise vouch for whatever already
   * holds the name (a view a desk minted with it, say). Outsiders and iframes do not count, because an
   * outside process can present any name through `requestingIdentity` without occupying the runtime's
   * name namespace, and counting it would let it block every launch of that app.
   * Defaults to "never", which is right where there is no hub (the dev planes).
   */
  identityLive?: (uuid: string, name: string) => boolean;
  /**
   * The key the container's bus hub issued, answered to `kernel.query.busKey`. Present only when
   * this kernel hosts the hub (under OpenFin); absent, the query is refused.
   */
  busKey?: BusKey;
  /**
   * The user-issued API keys for the bridge's `/mcp` (see `apiKeys.ts`), answered to
   * `kernel.query.apiKey*`. Absent, those queries are refused with NO_HANDLER rather than answered
   * "invalid": a bridge told every key is invalid would send the user to mint keys that would not
   * help, while NO_HANDLER reads as "the provider cannot answer", which the bridge turns into 503.
   */
  apiKeys?: ApiKeyService;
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
    /** A claim the container contradicted (attested registration, task.complete). */
    | 'unauthorized'
    /** A delivery the bus hub's policy kept from a subscriber (rate-limited; see `busHub.ts`). */
    | 'withheld'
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
  private readonly hostingUuids: ReadonlySet<string>;
  private readonly busKey: BusKey | undefined;
  private readonly apiKeys: ApiKeyService | undefined;
  /** The router's launch reports; see {@link KernelControlPlaneOptions.launchLedger}. */
  readonly launchLedger: LaunchLedger;
  private readonly identityLive: (uuid: string, name: string) => boolean;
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
    this.hostingUuids = new Set(options?.hostingUuids ?? DEFAULT_HOSTING_UUIDS);
    this.busKey = options?.busKey;
    this.apiKeys = options?.apiKeys;
    this.launchLedger = options?.launchLedger ?? new LaunchLedger();
    this.identityLive = options?.identityLive ?? (() => false);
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
      this.bus.handleRequests(KernelTopics.kernelIngress, (payload, env, ctx) => this.handleIngress(payload, env, ctx)),
      this.bus.handleRequests(KernelTopics.kernelQuery, (payload, env) => this.handleQuery(payload, env)),
      // The inverted arrow: an app asks the connected MCP client's LLM to complete some
      // messages. The bridge owns the LLM, so the kernel forwards the request to the bridge
      // link and relays the answer back along this same correlation (see handleSampling).
      this.bus.handleRequests(Topics.sampling, (payload, _env, ctx) => this.handleSampling(payload, ctx)),
    );

    // Container lifecycle beats heartbeats when it is available: an `evict` here is a fact the
    // runtime observed, not an inference from silence. Subscribed before the source starts so
    // no event fires into a dead seam, and tracked with the topic subscriptions so stop()
    // detaches both.
    if (this.lifecycle) {
      this.subscriptions.push(
        this.lifecycle.events.on('evict', ({ identity, reason, gone }) => {
          // Only the container's word that the entity ENDED forgets a launched window's name. A
          // frozen window evicted after its grace period is off the MCP surface, but it may still
          // be there and recover — forgetting it would leave a live desk without its app id.
          if (gone) this.launchLedger.forgetWindow(identity.uuid, identity.name);
          this.evictByContainerIdentity(identity, reason);
        }),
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

  /**
   * Accept a registration item by item — the same granularity the bridge's `CapabilityRegistry`
   * uses, applied one hop earlier because the kernel is what answers the app in this topology.
   *
   * Two levels, and the line between them is "is there anything left to accept?". The header
   * (type, appId, instanceId, appTitle, and each item list being a list) is what the kernel binds,
   * attests and routes on; a fault there refuses the whole message with `PROTOCOL_ERROR`. Each
   * tool, resource, template and view is then judged on its own: a refused one is dropped, and
   * only what parsed is stored and forwarded. The alternative — one schema over the whole
   * payload — cost an app its entire surface for one bad tool, and worse, never converged: the
   * client's sync loop re-sends its full set until acked, so a whole-message refusal becomes a
   * retry storm of the same bad set.
   *
   * The ack mirrors the bridge's shape exactly: tools and resources each get a row (refused ones
   * with `accepted: false` and the first zod issue's message), templates and views get none and
   * only clear the top-level `accepted`, because `RegistrationAck` carries no list for them.
   */
  private handleControlRequest(payload: unknown, env: Envelope): RegistrationAck {
    const header = RegistrationHeaderSchema.safeParse(payload);
    if (!header.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed capabilities.register payload', {
        details: { issues: header.error.issues.slice(0, 3).map((i) => i.message) },
      });
    }
    const claimed = header.data.registration;
    const tools = admitItems(claimed.tools, ToolDefinitionSchema, 'name', UNNAMED_TOOL);
    const resources = admitItems(claimed.resources, ResourceDefinitionSchema, 'uri', UNNAMED_RESOURCE);
    const templates =
      claimed.resourceTemplates !== undefined
        ? admitItems(claimed.resourceTemplates, ResourceTemplateDefinitionSchema, 'name', '')
        : undefined;
    const views = claimed.views !== undefined ? admitItems(claimed.views, ViewDefinitionSchema, 'name', '') : undefined;
    // The registration the kernel stores and forwards holds only what parsed. Optional lists keep
    // their absence (a registration that sent none still sends none), so a clean registration is
    // forwarded byte-for-byte as it arrived.
    const registration: CapabilityRegistration = {
      appId: claimed.appId,
      instanceId: claimed.instanceId,
      ...(claimed.appTitle !== undefined ? { appTitle: claimed.appTitle } : {}),
      tools: tools.items,
      resources: resources.items,
      ...(templates ? { resourceTemplates: templates.items } : {}),
      ...(views ? { views: views.items } : {}),
    };
    let allAccepted =
      tools.allAccepted && resources.allAccepted && (templates?.allAccepted ?? true) && (views?.allAccepted ?? true);

    // Two gates, and the difference between them is the point. First: the same anti-spoof rule
    // the bridge applied in app-direct mode — an app may only register itself, and delegation
    // happens on the OTHER side of the kernel. It is honour-system, because the sender wrote
    // `env.source` too; all it really buys is internal consistency of the message.
    if (registration.instanceId !== env.source.instanceId || registration.appId !== env.source.appId) {
      throw new PlatformError(
        ErrorCodes.ValidationFailed,
        `registration identity (${registration.appId}/${registration.instanceId}) must match envelope source (${env.source.appId}/${env.source.instanceId})`,
      );
    }

    // ...and the rule the container can actually enforce. The check above compares a claim to
    // another claim; this one compares the claim to what the runtime saw. A registration mints
    // MCP surface an agent will trust, so it is exactly the message worth binding to a real
    // identity.
    const attestation = this.attestationVerdict(registration.appId, env.attested);
    if (!attestation.ok) {
      this.activity(
        'unauthorized',
        `registration of ${registration.appId} REFUSED — ${attestation.reason}`,
      );
      throw new PlatformError(
        ErrorCodes.Unauthorized,
        `registration of ${registration.appId} refused: ${attestation.reason}`,
      );
    }

    // One owner per channel id. A channel's traffic reaches, and may be sent by, only the app that
    // owns its id (the bus hub's policy), so letting a second app declare an id a live instance of
    // another app already declares would let it read and forge that app's stream just by naming
    // it. Refused per item — the resource, or the tool whose result channel it is — in the same
    // shape as a schema refusal, so the rest of the app's surface still registers.
    const refusedChannels = this.refuseForeignChannels(registration.appId, tools, resources);
    if (refusedChannels.length > 0) {
      registration.tools = tools.items;
      registration.resources = resources.items;
      allAccepted = false;
      this.activity(
        'unauthorized',
        `${registration.appId} may not declare ${refusedChannels.join(', ')} — owned by another app; those items refused`,
      );
    }

    // Bind the registration to the container entity it arrived FROM. Beyond the check above,
    // the stored attestation is what makes eviction precise: when the runtime reports that
    // entity crashed or closed, we can name which registrations died with it.
    // A refused upsert means the instanceId already belongs to another app — the one identity
    // claim attestation cannot catch, because everything the caller says about ITSELF is true.
    if (!this.registry.register(registration, env.attested)) {
      const holder = this.registry.get(registration.instanceId);
      this.activity(
        'unauthorized',
        `registration of ${registration.appId} REFUSED — instance ${registration.instanceId.slice(0, 8)} is held by ${holder?.registration.appId}`,
      );
      throw new PlatformError(
        ErrorCodes.Unauthorized,
        `registration of ${registration.appId} refused: instanceId already belongs to another app`,
      );
    }
    this.activity(
      'register',
      `${registration.appId} registered ${registration.tools.length} tool(s), ${registration.resources.length} resource(s)` +
        (allAccepted ? '' : ' — some items refused') +
        (env.attested ? ` [container ${env.attested.uuid}/${env.attested.name}]` : ''),
    );

    // The app's ack reflects KERNEL acceptance; syncing the bridge is the
    // kernel's own job (fire-and-forget here, healed by hello replay).
    void this.forwardRegistration(registration);

    return {
      accepted: allAccepted,
      bridgeSessionId: this.sessionId,
      tools: tools.results,
      resources: resources.results,
    };
  }

  /**
   * Refuse, in place, every admitted resource and tool that declares a channel id a live instance
   * of a DIFFERENT app already declares. Each refused item leaves `items` and turns its own ack row
   * to `{ accepted: false, error }`; rows and accepted items are matched in order, because
   * `admitItems` emits exactly one row per input and the accepted rows are the items, in order.
   * Returns the refused channel ids, for the activity line.
   */
  private refuseForeignChannels(
    appId: string,
    tools: Admitted<ToolDefinition>,
    resources: Admitted<ResourceDefinition>,
  ): string[] {
    const refused: string[] = [];
    const foreignOwner = (channelId: string): string | undefined => {
      for (const declarer of this.registry.appsDeclaringChannel(channelId)) if (declarer !== appId) return declarer;
      return undefined;
    };
    const sweep = <T>(admitted: Admitted<T>, channelOf: (item: T) => string | undefined): void => {
      const accepted = admitted.results.filter((r) => r.accepted);
      const kept: T[] = [];
      admitted.items.forEach((item, i) => {
        const channelId = channelOf(item);
        const owner = channelId !== undefined ? foreignOwner(channelId) : undefined;
        if (owner === undefined || channelId === undefined) {
          kept.push(item);
          return;
        }
        refused.push(channelId);
        const row = accepted[i];
        if (row) {
          row.accepted = false;
          row.error = `channel ${channelId} is owned by ${owner}; one app owns a channel id`;
        }
      });
      admitted.items = kept;
    };
    sweep(resources, (r) => (r.binding.type === 'channel' ? r.binding.channelId : undefined));
    sweep(tools, (t) => (t.binding.type === 'intent' ? t.binding.resultChannelId : undefined));
    return refused;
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
        // Gated like the other two, because saying "I am gone" is an authority-bearing claim
        // too — it destroys an app's MCP surface and, via the control-plane leg of eviction,
        // tears down its live native streams. Registrations ride `platform/control`, which
        // every app subscribes to, so any app in the container can SEE a peer's instanceId;
        // without these checks knowing it would be enough to unregister the peer.
        if (message.appId !== env.source.appId) {
          this.activity(
            'unauthorized',
            `capabilities.unregister for ${message.appId} from ${env.source.appId} REFUSED — apps may only unregister themselves`,
          );
          break;
        }
        const unregisterAttestation = this.attestationVerdict(message.appId, env.attested);
        if (!unregisterAttestation.ok) {
          this.activity(
            'unauthorized',
            `capabilities.unregister for ${message.appId} REFUSED — ${unregisterAttestation.reason}`,
          );
          break;
        }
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
            'unauthorized',
            `task.complete for ${message.appId} from ${env.source.appId} rejected — apps may only complete their own deferrals`,
          );
          break;
        }
        // And the same container-attested check registration gets — one helper, so the two
        // authority-bearing messages cannot drift into two different rules. Rejection can only
        // be a drop here: this is a publish, so there is no correlation to fail.
        const attestation = this.attestationVerdict(message.appId, env.attested);
        if (!attestation.ok) {
          this.activity(
            'unauthorized',
            `task.complete for ${message.appId} REFUSED — ${attestation.reason}`,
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
   * Does a claimed appId survive the identity the CONTAINER stamped on the message?
   *
   * Shared by the only two app→kernel messages that carry authority: registration (it mints
   * MCP surface) and task.complete (its payload becomes the authoritative result an MCP client
   * trusts). Both were honour-system, because `env.source` is written by the sender.
   * `env.attested` is not — it is the bus hub's record of the sending connection, which is the
   * runtime's own `(uuid, name)` for that window or view, attached post-parse by the transport
   * and stripped from every outbound frame — so where it exists the platform gets provenance it
   * did not have to build.
   *
   * Two outcomes, and the first is a deliberate trade:
   *
   * - **Unattested ⇒ accept.** The dev WebSocket hub and the in-memory transport cannot attest
   *   anything. Refusing here would not harden the container; it would outlaw dev-browser and
   *   app-direct mode. So the property is honestly scoped: enforcement is exactly as strong as
   *   the plane a message arrived on, and under OpenFin every app-facing frame is attested.
   * - **Attested ⇒ the claim must equal {@link attestedAppId}** — the uuid for a manifest-launched
   *   app; for a window under a hosting uuid, the app the launch ledger records for its name (the
   *   router reports each window it launches, `kernel.query.launch`), and nothing for a name it
   *   never reported (see {@link DEFAULT_HOSTING_UUIDS} and `LaunchLedger`). The bus hub assigns a
   *   connection's app id by the same function over the same ledger, so the app a registration
   *   may claim and the app the bus delivers to can never disagree.
   *
   * On the container bus this check is now the second line, not the first: the hub already
   * refuses an envelope whose `source.appId` is not its connection's app (sender binding), and an
   * outside connection, whose uuid and name are its own choice, gets no app id there at all.
   *
   * Heartbeats are pointedly NOT run through this. They carry no authority — they only refresh
   * `lastSeenAt` for an instance that already passed this check at registration — so gating
   * them would put a policy decision on the hottest path in exchange for nothing.
   */
  private attestationVerdict(claimedAppId: string, attested: AttestedIdentity | undefined): AttestationVerdict {
    if (!attested) return { ok: true };
    const attestedApp = attestedAppId(attested, this.hostingUuids, this.launchLedger);
    if (attestedApp !== undefined && attestedApp === claimedAppId) return { ok: true };
    if (attestedApp === undefined) {
      return {
        ok: false,
        reason: `claimed appId ${claimedAppId} but the container attests ${attested.uuid}/${attested.name}, a window no launcher reported`,
      };
    }
    return {
      ok: false,
      reason: `claimed appId ${claimedAppId} but the container attests ${attested.uuid}/${attested.name}`,
    };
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

  private async handleIngress(payload: unknown, env: Envelope, ctx: Context): Promise<unknown> {
    const parsed = KernelIngressSchema.safeParse(payload);
    if (!parsed.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed kernel.ingress payload', {
        details: { issues: parsed.error.issues.slice(0, 3).map((i) => i.message) },
      });
    }

    const verdict = this.gate.validate(env);
    if (!verdict.ok) {
      this.activity('ingress-rejected', `ingress from ${env.source.appId} rejected: ${verdict.reason}`);
      // A policy refusal, not a malformed message — the satellite cannot reshape its way past
      // this, and a client that branches on `code` should be able to tell the two apart.
      throw new PlatformError(ErrorCodes.Unauthorized, `ingress rejected: ${verdict.reason}`);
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
    //
    // Trace context: this handler runs under the SERVER span the bus opened for the ingress
    // request (parented to the bridge's dispatch span), and hands that context to the router
    // request so the next hop nests beneath it. With no SDK registered on this page the span is
    // a no-op that still passes the bridge's context through unchanged — the uninstrumented-hop
    // rule — and with one registered the value on the wire becomes the kernel's own span.
    annotateSpan(ctx, {
      [TraceAttributes.intent]: invocation.type === 'intent' ? invocation.intent : invocation.topic,
      ...(invocation.target ? { [TraceAttributes.targetAppId]: invocation.target.appId } : {}),
    });
    const routeRequest: RouterRoute = { type: 'router.route', invocation };
    const budget = (invocation.timeoutMs ?? 10_000) - 250;
    return this.bus.request(KernelTopics.routerRoute, routeRequest, {
      timeoutMs: Math.max(budget, 500),
      onProgress: (frame) => this.bus.reportProgress(env, frame),
      context: ctx,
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
  private async handleSampling(payload: unknown, ctx: Context): Promise<unknown> {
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
      context: ctx,
    });
  }

  /**
   * Answers `platform/kernel/query`. The bus-key arm is why this topic must stay role-only on
   * the container bus: the hub admits only platform roles to it, so the router can show the key
   * to an operator and no desk can read it. Off the container (dev WebSocket) no key exists, and
   * the answer says so rather than inventing one.
   */
  private handleQuery(
    payload: unknown,
    env: Envelope,
  ):
    | KernelQueryHandlersResponse
    | KernelQueryBusKeyResponse
    | KernelQueryLaunchResponse
    | KernelQueryApiKeyVerifyResponse
    | KernelQueryApiKeyListResponse
    | KernelQueryApiKeyRevokeResponse
    | Promise<KernelQueryApiKeyCreateResponse> {
    const parsed = KernelQuerySchema.safeParse(payload);
    if (!parsed.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed kernel.query payload');
    }
    if (parsed.data.type === 'kernel.query.launch' || parsed.data.type === 'kernel.query.launchAborted') {
      return this.handleLaunchReport(parsed.data, env);
    }
    switch (parsed.data.type) {
      case 'kernel.query.apiKeyVerify':
      case 'kernel.query.apiKeyCreate':
      case 'kernel.query.apiKeyList':
      case 'kernel.query.apiKeyRevoke':
        return this.handleApiKeyQuery(parsed.data, env);
    }
    if (parsed.data.type === 'kernel.query.busKey') {
      if (!this.busKey) {
        throw new PlatformError(ErrorCodes.NoHandler, 'this kernel issues no bus key (no container bus hub is running)');
      }
      return { key: this.busKey.value };
    }
    return { handlers: this.registry.liveHandlersOf(parsed.data.intent) };
  }

  /**
   * The API-key questions (see `apiKeys.ts` for the design). Two rules here, beyond the service:
   * - **The asker's role.** The container bus hub already refuses these from the wrong role
   *   (`apiKeyQueryRole` in `busPolicy.ts`); the same rule is checked again on the attested role
   *   the hub stamped, so it holds for any hub that stamps a role, whatever its policy. Unattested
   *   askers are the development planes (the dev WebSocket hub, the memory bus), where nothing is
   *   ever judged by identity, so they are answered — the same stance the launch ledger takes. The
   *   provider boot gives a kernel a key service only where it hosts the container bus hub, so in
   *   practice a dev-plane kernel has none and answers NO_HANDLER (the bridge refuses
   *   `Bridge:McpAuth=ApiKey` off the container for the same reason).
   * - **Revocation is pushed.** The bridge caches verdicts, so a revoke publishes
   *   `kernel.apiKeyRevoked` on the bridge link and the bridge drops that key's entry at once; the
   *   cache's own expiry is only the backstop for a push that is lost.
   */
  private handleApiKeyQuery(
    query:
      | { type: 'kernel.query.apiKeyVerify'; sha256: string }
      | { type: 'kernel.query.apiKeyCreate'; label: string; scope: ApiKeyScope }
      | { type: 'kernel.query.apiKeyList' }
      | { type: 'kernel.query.apiKeyRevoke'; keyId: string },
    env: Envelope,
  ):
    | KernelQueryApiKeyVerifyResponse
    | KernelQueryApiKeyListResponse
    | KernelQueryApiKeyRevokeResponse
    | Promise<KernelQueryApiKeyCreateResponse> {
    const required = apiKeyQueryRole(query);
    const asker = env.attested;
    if (asker && required !== undefined && asker.role !== required) {
      this.activity('unauthorized', `${query.type} from ${asker.uuid}/${asker.name} REFUSED — for the ${required} role only`);
      throw new PlatformError(ErrorCodes.Unauthorized, `${query.type} is for the ${required} role only`);
    }
    const keys = this.apiKeys;
    if (!keys) {
      throw new PlatformError(ErrorCodes.NoHandler, 'this kernel runs no API-key service');
    }
    switch (query.type) {
      case 'kernel.query.apiKeyVerify':
        return keys.verify(query.sha256);
      case 'kernel.query.apiKeyCreate':
        return keys.create(query.label, query.scope);
      case 'kernel.query.apiKeyList':
        return { keys: keys.list() };
      case 'kernel.query.apiKeyRevoke': {
        const revoked = keys.revoke(query.keyId);
        if (revoked) {
          this.bus.publish(KernelTopics.kernelBridge, { type: API_KEY_REVOKED_TYPE, keyId: query.keyId });
        }
        return { revoked };
      }
    }
  }

  /**
   * The Interop Router's report that it is about to create (or failed to create) a window for an
   * app under its own application. Rules, each closing a way to mint an app id:
   * - From the router ROLE only (the container bus hub's classification, carried on the
   *   attestation): any window of a hosting application — a desk the router launched included — and
   *   any other role could otherwise vouch for names.
   * - Recorded under the reporter's ATTESTED uuid, never a uuid the payload names, and only a
   *   hosting uuid can host other apps' windows.
   * - Refused if a live connection already holds the name: report-before-create would vouch for
   *   whatever holds it. The router fails that launch.
   * - First report wins (an existing entry is not replaced), and an abort removes the entry only
   *   if its `launchId` created it. See `LaunchLedger`.
   * Unattested reports (the dev planes, where no identity is ever judged by the ledger) are
   * acknowledged and recorded nowhere.
   */
  private handleLaunchReport(
    report:
      | { type: 'kernel.query.launch'; name: string; appId: string; launchId: string }
      | { type: 'kernel.query.launchAborted'; name: string; launchId: string },
    env: Envelope,
  ): KernelQueryLaunchResponse {
    const reporter = env.attested;
    if (!reporter) return { recorded: false };
    if (reporter.role !== 'router' || !this.hostingUuids.has(reporter.uuid)) {
      this.activity('unauthorized', `launch report from ${reporter.uuid}/${reporter.name} REFUSED — only the router reports launches`);
      throw new PlatformError(ErrorCodes.Unauthorized, `only the Interop Router reports launches; report from ${reporter.uuid}/${reporter.name} refused`);
    }
    if (report.type === 'kernel.query.launchAborted') {
      this.launchLedger.forgetLaunch(reporter.uuid, report.name, report.launchId);
      return { recorded: false };
    }
    if (this.identityLive(reporter.uuid, report.name)) {
      this.activity('unauthorized', `launch of ${report.appId} as ${reporter.uuid}/${report.name} REFUSED — a live connection already holds that name`);
      throw new PlatformError(
        ErrorCodes.Unauthorized,
        `${reporter.uuid}/${report.name} is already held by a live connection; launch report refused`,
      );
    }
    // The launcher creates windows (OpenFinWindowLauncher), so the entry vouches for a window only.
    const recorded = this.launchLedger.record(reporter.uuid, report.name, {
      appId: report.appId,
      launchId: report.launchId,
      entityType: 'window',
    });
    return { recorded };
  }

  private activity(kind: KernelActivity['kind'], text: string): void {
    this.log.info(text);
    this.events.emit('activity', { at: Date.now(), kind, text });
  }
}
