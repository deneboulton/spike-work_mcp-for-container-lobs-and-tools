import { z } from 'zod';
import {
  BridgeHelloSchema,
  BridgeResyncSchema,
  connectInterop,
  createLogger,
  DEFERRED_RESULT_TYPE,
  ErrorCodes,
  PlatformError,
  RegistrationAckSchema,
  SAMPLING_CREATE_MESSAGE_TYPE,
  SamplingResultSchema,
  TOOL_RESULT_TYPE,
  Topics,
  backoffDelay,
  sleep,
  type CapabilityRegistration,
  type Context,
  type DeferredResultEnvelope,
  type Heartbeat,
  type Icon,
  type IntentHandler,
  NATIVE_DEADLINE_MEMBER,
  wrapNativeFault,
  wrapNativeResult,
  type Fdc3Listener,
  type Interop,
  type InteropOptions,
  type NativeFdc3,
  type Logger,
  type RegisterCapabilities,
  type RegistrationAck,
  type ResourceDefinition,
  type ResourceLink,
  type ResourceTemplateDefinition,
  type ToolVisibility,
  type ViewContent,
  type ViewCsp,
  type ViewDefinition,
  type ViewPermission,
  ViewDefinitionSchema,
  type SamplingCreateMessage,
  type SamplingMessage,
  type SamplingResult,
  type TaskComplete,
  type ToolAnnotations,
  type ToolDefinition,
  type ToolResultEnvelope,
  type Unsubscribe,
} from '@platform/interop';
import { toJsonSchema, toToolInputSchema } from './schema.js';
import { hostResource, type ResourceHostHandle, type ResourceHostSpec } from './resourceHost.js';
import { createNativeResourcePlane, type NativeResourcePlane } from './nativeResourcePlane.js';

// ---------------------------------------------------------------------------
// Specs accepted by the registration API (zod in, JSON Schema on the wire)
// ---------------------------------------------------------------------------

/**
 * The input schema a tool falls back to when it declares none: the empty object schema.
 * Sharing one runtime value with the {@link EmptyInput} type keeps the "omit `input`"
 * ergonomics honest — the wire inputSchema and the handler's argument type agree that a
 * no-argument tool takes an empty object, never `any`.
 */
const EMPTY_INPUT = z.object({});
type EmptyInput = typeof EMPTY_INPUT;

interface ToolSpecBase<In extends z.ZodType> {
  name: string;
  title?: string;
  description: string;
  /**
   * Zod schema for the tool arguments — must describe an object. OMIT it for a
   * zero-argument tool: the wire inputSchema defaults to the empty object schema and the
   * handler's argument is typed as an empty object (not `any`). A PROVIDED schema is still
   * required to be an object schema.
   */
  input?: In;
  output?: z.ZodType;
  /** Bridge-enforced invocation deadline (ms). */
  timeoutMs?: number;
  /** Optional MCP behaviour hints (readOnly/destructive/idempotent/openWorld); absence = no hint. */
  annotations?: ToolAnnotations;
  /** Optional branding icons (SEP-973); absence = no icon. */
  icons?: Icon[];
  /**
   * The `name` of a view this app registers with {@link PlatformClient.registerView}, through
   * which a front end that can render views (an MCP Apps host) presents this tool's results.
   * Omit for a plain-data tool, which every front end can show. The bridge refuses a tool whose
   * view this app did not register, and the refusal shows in the registration ack.
   */
  view?: string;
  /**
   * Who may call the tool: `'model'` (the agent) and/or `'app'` (an MCP Apps view). Omitted means
   * both, which is MCP Apps' default. `['app']` makes an iframe-only action, for example the
   * approve button inside a ticket view. A host keeps such a tool from its model, and the bridge
   * withholds it entirely from clients that cannot render views. Note what "app" does NOT mean:
   * the spec scopes it to "the same server connection", and the bridge is one server for every
   * desk, so another desk's view could call it too. If that matters, check in the handler. Every
   * call still passes the same input validation as everyone else's.
   */
  visibility?: ToolVisibility[];
}

/**
 * A renderable HTML view (MCP Apps, SEP-1865): one complete HTML5 document this app serves on
 * request, which a UI-capable front end shows in place of a tool's plain result. Register it once
 * and point tools at it with `view: name`. The bridge mints its address (`ui://mcp-bridge/{appId}/{name}` for
 * MCP) and reads the HTML from this app live on every read. Nothing is cached bridge-side, so the
 * document can reflect current state.
 */
export interface ViewSpec {
  /** Unique within this app; becomes the last segment of its URI, so it obeys the tool-name pattern. */
  name: string;
  title?: string;
  description?: string;
  /**
   * External origins the view needs, by CSP directive. Omit for none: the host then applies the
   * spec's restrictive default, which allows no network connections at all.
   */
  csp?: ViewCsp;
  /** Browser capabilities requested. Advisory: feature-detect in the page, because a host MAY refuse. */
  permissions?: ViewPermission[];
  /** Ask the host for a border and background; omit to let it decide. */
  prefersBorder?: boolean;
  /** Bridge-enforced deadline for one read. */
  timeoutMs?: number;
  /** The document. Must be valid HTML5. Called on every read. */
  html: () => Promise<string> | string;
}

/**
 * A tool backed by an intent: the bridge raises `intent` with the (validated) tool
 * arguments as an FDC3-style context of `contextType`, and a running app answers it.
 *
 * Supply `handler` and `registerIntentTool` wires the intent listener FOR you, keyed off
 * `spec.intent` — so the intent name is declared exactly once and a typo cannot yield a
 * silently unhandled call. This is the canonical form. `addIntentListener` stays public
 * for the decoupled case (a listener wired somewhere far from registration, or multiple
 * listeners), but when the listener is just "validate, then run this", let the spec own it.
 */
export interface IntentToolSpec<In extends z.ZodType = EmptyInput> extends ToolSpecBase<In> {
  intent: string;
  contextType: string;
  /**
   * The FDC3 result type this intent RETURNS — *"The type of output returned for any intent
   * specified during resolution"* (FDC3 `api.schema.json`). It surfaces on the app's
   * `AppMetadata` and is what a result-typed `findIntent` filters on, so declaring it is how
   * this desk becomes visible to `findIntent(intent, context, 'your.type')`.
   *
   * It is NOT derived from `output`, and deliberately so. `output` is a zod schema: it
   * describes the SHAPE of the answer, while a result type is a NAME from a shared context
   * vocabulary that two apps returning different shapes may still agree on (and that one app
   * may keep across a shape change). There is nothing in a `z.object({ orderId, status })` to
   * read that name off, so deriving it would mean inventing one — from the tool name, say —
   * and inventing is exactly what result-typed discovery must not do: the invented name would
   * change silently when a tool is renamed, and two desks answering the same merged tool would
   * advertise two different result types for one contract. Declare it, and declare the same
   * value everywhere a shared contract is answered.
   *
   * Omit it if the intent returns nothing, or nothing you can name. Omission is honest and has
   * a cost that is meant to be felt: an app that declares no result type is excluded from every
   * result-typed search, because "unknown" cannot be read as "matches".
   *
   * A CHANNEL result type (`channel`, `channel<demo.fx.quote>`) says the raise answers with a
   * live stream instead of a value, and must come with {@link resultChannel}. See it for what
   * the platform then guarantees.
   */
  resultType?: string;
  /**
   * Serve this intent's result as a **PrivateChannel** — a stream the caller subscribes to,
   * rather than a value it receives once. Present exactly when `resultType` names a channel.
   *
   * What you write is a producer, in the same shape a channel-backed resource uses: `start` is
   * called on the 0→1 subscriber edge with a `publish` function and returns a stop function
   * called at →0. What the platform does with it is mint one PrivateChannel per raise over this
   * channel and hand THAT back as the FDC3 `IntentResult` — so nothing your `handler` returns can
   * make the channel arm wrong, which is what makes declaring `channel<X>` an honest claim rather
   * than a promise about handler behaviour.
   *
   * The `handler` is still yours and still runs (start the instrument, log the request, update
   * the UI), and its return value is what the MCP `tools/call` projection of the same tool
   * answers with. One tool, two truthful answers: a value for an agent, a stream for a Desktop
   * Agent.
   *
   * Each published datum is delivered as an FDC3 context. Give it a `type` of its own or let the
   * bridge stamp the `X` from `channel<X>`, which is what makes a subscriber's typed
   * `addContextListener(X, …)` match.
   */
  resultChannel?: {
    /**
     * Bus channel id this stream lives on. Must not be a registered resource's channel: either
     * order of registering the two throws `VALIDATION_FAILED`.
     */
    channelId: string;
    /**
     * The producer. Called on the first subscriber, its returned function on the last leaving —
     * so nothing runs while nobody is listening, and a second subscriber does not start a second
     * producer.
     */
    start: (publish: (data: unknown) => void) => () => void;
  };
  /**
   * The intent's app-side logic. When present, the listener is wired here behind input
   * validation (identical to a request tool's handler) using `spec.intent` as the single
   * source of truth; `unregisterTool` unwires it. `meta` mirrors what `addIntentListener`
   * hands its callback (`intent` + `raisedBy`). Omit it to wire the listener yourself.
   */
  handler?: (input: z.infer<In>, meta: Parameters<IntentHandler>[1]) => Promise<unknown> | unknown;
}

/** A tool served by a plain request handler (no UI involvement needed). */
export interface RequestToolSpec<In extends z.ZodType = EmptyInput> extends ToolSpecBase<In> {
  handler: (input: z.infer<In>) => Promise<unknown> | unknown;
}

export interface ResourceSpec<T = unknown> extends Omit<ResourceHostSpec<T>, 'logger'> {
  uri: string;
  name: string;
  description?: string;
  mimeType?: string;
  /** Optional branding icons (SEP-973); absence = no icon. */
  icons?: Icon[];
}

/**
 * A resource TEMPLATE (`fx://orders/{orderId}`): a parameterised URI whose expansions are
 * read live from this app, with optional per-variable autocompletion. Unlike a channel
 * resource there is no subscribe/stream lifecycle — a read is a request the app answers
 * from its own state (the blotter is the demo's source of truth), and completions are
 * likewise served by a running frontend. The `read`/`complete` callbacks are wired under
 * the covers exactly like a request tool's handler, so both reads and completions travel
 * the standard invocation path and work whether the bridge is app-direct or behind a kernel.
 */
/**
 * Extract the `{var}` names from an RFC 6570 level-1 URI template as a string-literal
 * union: `ExtractPathVars<'fx://orders/{orderId}'>` → `'orderId'`,
 * `ExtractPathVars<'x://{a}/{b}'>` → `'a' | 'b'`, a template with no variables → `never`.
 * This is what links the `read`/`complete` callback keys to the URI at COMPILE time — a key
 * that isn't a variable in `uriTemplate` is a type error, not a silently-never-called
 * provider. Purely type-level; the runtime wiring is unchanged.
 */
type ExtractPathVars<T extends string> = T extends `${string}{${infer Var}}${infer Rest}`
  ? Var | ExtractPathVars<Rest>
  : never;

export interface ResourceTemplateSpec<T extends string = string> {
  /** RFC 6570 level-1 URI template, e.g. `fx://orders/{orderId}`. */
  uriTemplate: T;
  name: string;
  title?: string;
  description?: string;
  mimeType?: string;
  icons?: Icon[];
  /** Bridge-enforced deadline for a read/completion round-trip. */
  timeoutMs?: number;
  /**
   * Answer a read of a concrete expansion. Receives the variables extracted from the URI,
   * typed from `uriTemplate` itself (`fx://orders/{orderId}` → `{ orderId: string }`). Throw
   * for an unknown id — the caller gets a clean structured error, never a hang.
   */
  read: (variables: Record<ExtractPathVars<T>, string>) => Promise<unknown> | unknown;
  /**
   * Optional per-variable completion providers keyed by variable name — the keys are the
   * `{var}` names in `uriTemplate`, so a misspelling won't compile. `Partial` because a
   * variable with no provider simply offers no autocompletion. Each provider receives the
   * client's partial input and returns the candidate values (the bridge caps at 100).
   */
  complete?: Partial<Record<ExtractPathVars<T>, (value: string) => Promise<string[]> | string[]>>;
}

/**
 * Registration-time icon guard (DEFENSE-IN-DEPTH, not sanitization). SEP-973 icon `src`
 * is forwarded to the MCP client verbatim, so we reject at registration any scheme that
 * could execute or smuggle markup on render — only an `https:` URL or a `data:image/*`
 * URI are legitimate SEP-973 icon sources, which blocks `javascript:`, `data:text/html`,
 * `http:`, `file:`, and friends.
 *
 * This deliberately does NOT sanitize SVG: a `data:image/svg+xml` payload can still carry
 * hostile markup, and neutralising that (sandboxed/inert render, CSP) stays the RENDERING
 * client's responsibility. We only close the cheap, unambiguous holes at the boundary the
 * platform already owns — where schema validation lives — so a bad registration fails fast
 * with a clear, tool-named error instead of reaching a client.
 */
function assertIconsSafe(icons: Icon[] | undefined, label: string): void {
  if (icons === undefined) return;
  for (const icon of icons) {
    const src = icon.src.trim().toLowerCase();
    const allowed = src.startsWith('https:') || src.startsWith('data:image/');
    if (!allowed) {
      throw new PlatformError(
        ErrorCodes.ValidationFailed,
        `${label}: icon src must be an https: URL or a data:image/* URI (rejected "${icon.src.slice(0, 40)}")`,
      );
    }
  }
}

/**
 * Registration-time rule: a channel id is EITHER a resource's channel OR a result channel, never
 * both. Each of the two publishes an absolute `channel.listeners` count on its channel (the bridge
 * authors a resource's from MCP subscribers, a result channel's from FDC3 holders), so on a shared
 * id each would overwrite the other's demand and a producer would start or stop on the wrong
 * party's subscribers. The bridge refuses such a tool per item (`CapabilityRegistry`), which is
 * the authority; refusing here as well puts the error at the call that made the mistake, before
 * anything is hosted, rather than in an ack row the author may never read — the same placement
 * argument as {@link assertIconsSafe}.
 */
function channelCollision(label: string, channelId: string, holder: string): PlatformError {
  return new PlatformError(
    ErrorCodes.ValidationFailed,
    `${label}: channel "${channelId}" is already ${holder}; a result channel and a resource cannot share a channel id`,
  );
}

/** A tool spec's presentation fields, copied onto the wire only when declared (absence carries meaning). */
function presentationOf(spec: { view?: string; visibility?: ToolVisibility[] }): Pick<ToolDefinition, 'view' | 'visibility'> {
  return {
    ...(spec.view !== undefined ? { view: spec.view } : {}),
    ...(spec.visibility !== undefined ? { visibility: spec.visibility } : {}),
  };
}

/**
 * Build a tool result that carries MCP resource_link content blocks alongside the
 * structured result. Return this from an intent listener or request-tool handler when
 * the caller should be pointed at a resource to read/subscribe next (e.g. an order
 * handler returning the desk's blotter URI). A handler with nothing to link just returns
 * a plain value — the wrapper exists only because links cannot ride inside an
 * outputSchema-validated result.
 */
export function toolResult(structured: unknown, options: { resourceLinks?: ResourceLink[] } = {}): ToolResultEnvelope {
  return {
    type: TOOL_RESULT_TYPE,
    structured,
    ...(options.resourceLinks !== undefined ? { resourceLinks: options.resourceLinks } : {}),
  };
}

/**
 * Build a DEFERRED tool result: an `immediate` value the caller sees now, plus a
 * promise that the real terminal result arrives later via {@link PlatformClient.resolveDeferred},
 * correlated by `deferralId`. Return this from an intent listener whose outcome depends
 * on a later human decision — the trader-desk order that is `PENDING_APPROVAL` now and
 * `FILLED`/`REJECTED` once a person acts.
 *
 * A non-task-augmented caller (today's clients) transparently receives only `immediate`
 * (and any `resourceLinks`) — identical to returning {@link toolResult}. A task-augmented
 * caller gets an MCP task whose result is settled by the matching `resolveDeferred`.
 * Apps may return this unconditionally: if nobody is awaiting the deferral (a manual,
 * non-agent draft) the later `resolveDeferred` is simply dropped at the bridge.
 */
export function deferredResult(
  deferralId: string,
  immediate: unknown,
  options: { resourceLinks?: ResourceLink[] } = {},
): DeferredResultEnvelope {
  return {
    type: DEFERRED_RESULT_TYPE,
    deferralId,
    immediate,
    ...(options.resourceLinks !== undefined ? { resourceLinks: options.resourceLinks } : {}),
  };
}

/**
 * Input to {@link PlatformClient.requestSampling}: the messages to complete plus optional
 * knobs. Deliberately text-only (the summary use case needs no tool-calling); see
 * ARCHITECTURE "Sampling: the inverted arrow" for the SEP-1577 tools gap.
 */
export interface SamplingRequestInput {
  messages: SamplingMessage[];
  systemPrompt?: string;
  maxTokens?: number;
  /**
   * The app-side request deadline (ms). Only an OUTER bound — the bridge's own
   * SamplingTimeoutMs is the authoritative one — so keep it comfortably above that. Default 65s.
   */
  timeoutMs?: number;
}

export interface PlatformClientOptions extends Omit<InteropOptions, 'logger'> {
  appTitle?: string;
  logger?: Logger;
  /**
   * Send a best-effort capabilities.unregister when the page is being torn down
   * (pagehide). Without it the bridge still notices via the heartbeat TTL, but
   * the MCP surface would show dead tools for up to AppTtlMs. Default true.
   */
  autoUnregisterOnPageHide?: boolean;
  /** Heartbeat cadence before the bridge announces its own (ms). */
  initialHeartbeatIntervalMs?: number;
  /** Registration retry backoff tuning. */
  registrationBaseMs?: number;
  registrationCapMs?: number;
  /** Deadline for a single capabilities.register request. */
  registrationTimeoutMs?: number;
}

export interface PlatformClient {
  readonly interop: Interop;
  readonly appId: string;

  /**
   * Register an intent-backed tool. If the spec carries a `handler`, the intent listener is
   * wired here (keyed off `spec.intent`, behind input validation); otherwise wire it
   * yourself via `addIntentListener`. Triggers a (debounced, retried) sync to the bridge.
   */
  registerIntentTool<In extends z.ZodType = EmptyInput>(spec: IntentToolSpec<In>): void;
  /** Register a request-backed tool; the handler is wired immediately. */
  registerRequestTool<In extends z.ZodType = EmptyInput>(spec: RequestToolSpec<In>): void;
  /** Register + host a channel-backed resource. */
  registerResource<T>(spec: ResourceSpec<T>): ResourceHostHandle<T>;
  /**
   * Register a resource template (`fx://orders/{orderId}`): surfaces via
   * `resources/templates/list`, with reads and per-variable completions served live by
   * this app over the standard invocation path.
   */
  registerResourceTemplate<T extends string>(spec: ResourceTemplateSpec<T>): void;
  /**
   * Register a renderable HTML view (MCP Apps). Its reads are served live by this app over the
   * standard invocation path; tools present through it by naming it in `view`.
   */
  registerView(spec: ViewSpec): void;
  /** Ad-hoc deregistration of a view. Tools still naming it are refused by the bridge until they change. */
  unregisterView(name: string): void;

  /**
   * Ad-hoc deregistration: removes the tool from the capability set and re-syncs.
   * Registration is a full-set idempotent upsert, so "deregister one tool" is just
   * "register everything except it" — the bridge diffs by replacement and emits
   * listChanged. Request-tool handlers are unwired; a later re-register is allowed.
   */
  unregisterTool(name: string): void;
  /** Ad-hoc deregistration of a resource; disposes its host (producer stops). */
  unregisterResource(uri: string): void;

  /** Await the current capability set being acknowledged by the bridge. */
  whenRegistered(): Promise<RegistrationAck>;

  /**
   * Settle a deferred invocation (see {@link deferredResult}) with its terminal result,
   * keyed by the same `deferralId`. Publishes a best-effort `task.complete` control frame;
   * the bridge routes it to the still-awaiting task, or drops it if none is waiting (an
   * unregistered deferralId — e.g. a manual draft — is harmless). Keyed by id rather than a
   * closure on purpose: the intent listener that created the draft and the UI button that
   * approves it are different call stacks.
   */
  resolveDeferred(deferralId: string, result: unknown): void;

  /**
   * Ask the connected MCP client's LLM to complete a set of messages — MCP sampling, the
   * arrow INVERTED: this app is the one consuming the agent, not the other way round. The
   * request travels to the bridge (directly in app-direct, via the kernel in kernel topology),
   * which picks a connected client that declared the `sampling` capability, calls its LLM, and
   * returns the completion.
   *
   * Rejects with a {@link PlatformError} of code `NO_HANDLER` when NO connected client supports
   * sampling — the honest, expected case for headless/minimal clients — which the caller should
   * render in-UI rather than treat as a crash. Also rejects `TIMEOUT` if the model is too slow.
   */
  requestSampling(request: SamplingRequestInput): Promise<SamplingResult>;

  /** Convenience passthroughs for the common interop verbs. */
  addIntentListener: Interop['intents']['addIntentListener'];
  broadcast(context: Context): void;

  close(): Promise<void>;
}

/** Topic a request-backed tool is served on. */
export function toolRequestTopic(appId: string, toolName: string): string {
  return `platform/tools/${appId}/${toolName}`;
}

/** Topic an app answers resource-template expansion reads on (request/response). */
export function templateReadTopic(appId: string, templateName: string): string {
  return `platform/templates/${appId}/${templateName}/read`;
}

/** Topic an app answers a view read on (request/response, answered with `{ html }`). */
export function viewReadTopic(appId: string, viewName: string): string {
  return `platform/views/${appId}/${viewName}/read`;
}

/** Topic an app answers `completion/complete` for one template variable on. */
export function templateCompletionTopic(appId: string, templateName: string, variable: string): string {
  return `platform/templates/${appId}/${templateName}/complete/${variable}`;
}

/**
 * Connect to the platform and return the registration surface.
 *
 * Registration behaviour (all automatic):
 * - calls accumulate; syncs are debounced so startup bulk registration is one message;
 * - the full capability set is (re)sent idempotently with retry + backoff until acked;
 * - a new bridge session (`bridge.hello` with a fresh sessionId) or a bus reconnect
 *   marks the state dirty and re-registers;
 * - heartbeats run at the cadence the bridge advertises; the bridge evicts on lapse.
 */
export async function connectPlatform(options: PlatformClientOptions): Promise<PlatformClient> {
  const log = options.logger ?? createLogger('platform', { appId: options.appId });
  const interop = await connectInterop({ ...options, logger: log });
  const client = new PlatformClientImpl(interop, options, log);
  client.startBackground();
  return client;
}

class PlatformClientImpl implements PlatformClient {
  readonly appId: string;

  private readonly tools = new Map<string, ToolDefinition>();
  private readonly resources = new Map<string, ResourceDefinition>();
  private readonly resourceTemplates = new Map<string, ResourceTemplateDefinition>();
  private readonly views = new Map<string, ViewDefinition>();
  private readonly viewDisposers = new Map<string, Unsubscribe>();
  /** Keyed so ad-hoc deregistration can unwind exactly one capability's wiring. */
  private readonly toolDisposers = new Map<string, Unsubscribe>();
  private readonly resourceHandles = new Map<string, ResourceHostHandle<never>>();
  /**
   * Result-channel producers, keyed by TOOL name rather than by channel id: the tool is what gets
   * unregistered, and the stream's life is the tool's. Kept apart from `resourceHandles` because a
   * result channel has no URI and never appears on `resources/list` — same primitive, different
   * protocol surface.
   */
  private readonly resultChannelHosts = new Map<string, ResourceHostHandle<unknown>>();
  private readonly disposers: Unsubscribe[] = [];
  /**
   * Native wiring, kept as RECIPES rather than as results, because the container's broker can
   * be reinstalled under us and every listener registered against the previous installation
   * dies silently with it (see `Interop.native`). Holding the recipe is what lets
   * {@link rewireNative} replay the whole native surface onto a replacement fabric — and, as a
   * free consequence, lets a tool registered while the fabric was absent gain its native leg
   * the moment one appears.
   */
  private readonly nativeIntentWirings = new Map<string, (native: NativeFdc3) => void>();
  private readonly nativeIntentListeners = new Map<string, Promise<Fdc3Listener>>();
  private readonly resourcePlanes = new Map<string, NativeResourcePlane<never>>();

  private version = 0;
  private ackedVersion = -1;
  private ackedSessionId = '';
  private syncRunning = false;
  private syncSoonTimer: ReturnType<typeof setTimeout> | undefined;
  private heartbeatTimer: ReturnType<typeof setInterval> | undefined;
  private heartbeatIntervalMs: number;
  private heartbeatSeq = 0;
  private closed = false;
  private suspended = false;

  private ackWaiters: { resolve: (ack: RegistrationAck) => void; reject: (err: unknown) => void }[] = [];
  private lastAck: RegistrationAck | undefined;

  constructor(
    readonly interop: Interop,
    private readonly options: PlatformClientOptions,
    private readonly log: Logger,
  ) {
    this.appId = options.appId;
    this.heartbeatIntervalMs = options.initialHeartbeatIntervalMs ?? 5_000;
  }

  startBackground(): void {
    // React to bridge session changes (bridge restarts, or bridge came up after us).
    this.disposers.push(
      this.interop.bus.subscribe(Topics.control, (env) => {
        const hello = BridgeHelloSchema.safeParse(env.payload);
        if (hello.success) {
          if (hello.data.heartbeatIntervalMs !== this.heartbeatIntervalMs) {
            this.heartbeatIntervalMs = hello.data.heartbeatIntervalMs;
            this.startHeartbeat(); // restart at the advertised cadence
          }
          if (hello.data.sessionId !== this.ackedSessionId) {
            this.log.info('new bridge session; re-registering', { sessionId: hello.data.sessionId });
            this.markDirty();
          }
          return;
        }
        // The bridge forgot us (TTL eviction while we were frozen/partitioned) and
        // is asking this instance specifically to register again.
        const resync = BridgeResyncSchema.safeParse(env.payload);
        if (resync.success && resync.data.instanceId === this.interop.bus.identity.instanceId) {
          this.log.warn('bridge requested resync (we were evicted); re-registering', {});
          this.markDirty();
        }
      }),
    );

    // A transport reconnect may mean we missed a bridge restart — re-register.
    this.disposers.push(
      this.interop.bus.events.on('connected', ({ reconnected }) => {
        if (reconnected) this.markDirty();
      }),
    );

    // The same problem one layer down: the container's interop broker can be reinstalled (its
    // provider window reloaded, or the runtime restarted it), and every native listener wired
    // against the previous installation is then bound to a channel nobody serves. It fails by
    // going quiet — no error, no handler, a `getResult()` that never settles — so the repair
    // has to be driven by the event, not by noticing. Nothing on the BUS plane is affected,
    // which is why registration state is untouched here: only the native leg is replayed.
    this.disposers.push(this.interop.nativeEvents.on('rebound', ({ native }) => this.rewireNative(native)));

    // Graceful teardown for browser apps: pagehide is the last reliable moment to
    // get a frame out. Best-effort only — the heartbeat TTL remains the backstop
    // for crashes, kill -9, and power cords.
    //
    // Crucially we also SUSPEND after unregistering: a hidden page often survives in
    // the back/forward cache with its timers merely frozen. Without suspension, one
    // stray timer tick from that ghost emits a heartbeat, the bridge (correctly)
    // requests a resync, and the ghost re-registers a surface nobody can see —
    // zombie resurrection. If the page is restored (pageshow persisted=true) we
    // resume and re-register deliberately.
    if (this.options.autoUnregisterOnPageHide !== false && typeof window !== 'undefined') {
      const onPageHide = (): void => {
        this.sendUnregisterBestEffort();
        this.suspend();
      };
      const onPageShow = (ev: PageTransitionEvent): void => {
        if (ev.persisted) this.resume();
      };
      window.addEventListener('pagehide', onPageHide);
      window.addEventListener('pageshow', onPageShow);
      this.disposers.push(() => {
        window.removeEventListener('pagehide', onPageHide);
        window.removeEventListener('pageshow', onPageShow);
      });
    }

    this.startHeartbeat();
  }

  /**
   * Replay this app's whole native surface onto a replacement fabric. Idempotent by
   * construction: each wiring is unwired before it is re-run, so a second `rebound` (a broker
   * that restarts twice) leaves exactly one listener per tool rather than a growing pile.
   */
  private rewireNative(native: NativeFdc3): void {
    if (this.closed) return;
    for (const [name, wire] of this.nativeIntentWirings) {
      this.unwireNativeIntent(name);
      wire(native);
    }
    for (const plane of this.resourcePlanes.values()) plane.rebind(native);
    this.log.info('native fabric rebound; intent listeners and resource planes rewired', {
      intents: this.nativeIntentWirings.size,
      resources: this.resourcePlanes.size,
    });
  }

  /**
   * Drop one tool's native listener. Unsubscribing is best-effort and deliberately swallowed:
   * a listener whose broker is gone faults on unsubscribe, and a wire that never resolved has
   * nothing to unsubscribe — neither may block teardown or a rewire.
   */
  private unwireNativeIntent(name: string): void {
    const listener = this.nativeIntentListeners.get(name);
    if (!listener) return;
    this.nativeIntentListeners.delete(name);
    void listener.then((l) => l.unsubscribe()).catch(() => undefined);
  }

  /** Stop heartbeats and registration syncs; the bridge should forget us. */
  private suspend(): void {
    if (this.suspended) return;
    this.suspended = true;
    if (this.heartbeatTimer) clearInterval(this.heartbeatTimer);
    this.heartbeatTimer = undefined;
    this.log.info('suspended (page hidden)', {});
  }

  /** Restored from the back/forward cache: rejoin the platform deliberately. */
  private resume(): void {
    if (!this.suspended || this.closed) return;
    this.suspended = false;
    this.startHeartbeat();
    this.markDirty(); // we unregistered on the way out; register again
    this.log.info('resumed (page restored); re-registering', {});
  }

  /** Tell the bridge we're going, so it drops us now instead of at the TTL sweep. */
  private sendUnregisterBestEffort(): void {
    try {
      this.interop.bus.publish(Topics.control, {
        type: 'capabilities.unregister',
        appId: this.appId,
        instanceId: this.interop.bus.identity.instanceId,
      });
    } catch {
      /* dying anyway; TTL will catch it */
    }
  }

  // ---- registration API ------------------------------------------------------

  registerIntentTool<In extends z.ZodType = EmptyInput>(spec: IntentToolSpec<In>): void {
    this.assertOpen();
    assertIconsSafe(spec.icons, `tool "${spec.name}"`);
    if (spec.resultChannel !== undefined) {
      const { channelId } = spec.resultChannel;
      const resource = [...this.resources.values()].find((r) => r.binding.channelId === channelId);
      if (resource) throw channelCollision(`tool "${spec.name}"`, channelId, `the channel of resource ${resource.uri}`);
    }
    // Omitting `input` means a zero-argument tool; fall back to the shared empty schema for
    // both the wire inputSchema and (below) handler parsing.
    const input = spec.input ?? EMPTY_INPUT;
    this.putTool({
      name: spec.name,
      ...(spec.title !== undefined ? { title: spec.title } : {}),
      description: spec.description,
      inputSchema: toToolInputSchema(input, spec.name),
      ...(spec.output ? { outputSchema: toJsonSchema(spec.output) } : {}),
      ...(spec.timeoutMs !== undefined ? { timeoutMs: spec.timeoutMs } : {}),
      ...(spec.annotations !== undefined ? { annotations: spec.annotations } : {}),
      ...(spec.icons !== undefined ? { icons: spec.icons } : {}),
      ...presentationOf(spec),
      binding: {
        type: 'intent',
        intent: spec.intent,
        contextType: spec.contextType,
        ...(spec.resultType !== undefined ? { resultType: spec.resultType } : {}),
        ...(spec.resultChannel !== undefined ? { resultChannelId: spec.resultChannel.channelId } : {}),
      },
    });

    // Host the result channel BEFORE the registration can be acknowledged, so the producer exists
    // by the time the bridge can hand anyone a PrivateChannel over it. `hostResource` is reused
    // verbatim rather than reimplemented: a result channel and a channel-backed resource are the
    // same primitive seen from two protocols, and the demand contract they need is identical
    // (start on 0→1, stop at →0, one producer however many subscribers). The demand source is the
    // bus `channel.listeners` count, which for a result channel the BRIDGE authors from the count
    // of holders that have added a context listener — so an FDC3 subscriber and an MCP subscriber
    // move the same needle.
    if (spec.resultChannel !== undefined) {
      const { channelId, start } = spec.resultChannel;
      if (this.resultChannelHosts.has(spec.name)) {
        throw new PlatformError(ErrorCodes.ValidationFailed, `result channel already hosted for tool: ${spec.name}`);
      }
      this.resultChannelHosts.set(
        spec.name,
        hostResource<unknown>(this.interop.channels, {
          channelId,
          // A result channel is a stream, not a readable resource — there is no `resources/read`
          // that could reach it — but the host serves snapshots unconditionally, so answer null
          // rather than leave a request topic unhandled and time out anything that finds it.
          snapshot: () => null,
          start,
          logger: this.log,
        }),
      );
    }
    // Canonical form: the spec owns the intent listener too, so `spec.intent` is the ONE
    // place the intent name appears — no `addIntentListener('X', …)` to keep in sync. The
    // listener is wired exactly like a request-tool handler (validate → PlatformError on a
    // bad context → run), and its disposer joins `toolDisposers` so `unregisterTool` unwires
    // BOTH the surface and the listener. Omit `handler` to wire the listener yourself.
    if (spec.handler !== undefined) {
      const handler = spec.handler;
      // The one validation-then-run body, shared byte-for-byte by both delivery planes so an
      // intent served over the container's native FDC3 fabric behaves identically to one served
      // over the bus — same schema check, same PlatformError on a bad context, same handler.
      const runValidated = (context: unknown, meta: Parameters<IntentHandler>[1]): Promise<unknown> | unknown => {
        const parsed = input.safeParse(context);
        if (!parsed.success) {
          throw new PlatformError(ErrorCodes.ValidationFailed, `invalid input for tool ${spec.name}`, {
            details: { issues: parsed.error.issues.slice(0, 5).map((i) => `${i.path.join('.')}: ${i.message}`) },
          });
        }
        return handler(parsed.data as z.infer<In>, meta);
      };

      const disposeBus = this.interop.intents.addIntentListener(spec.intent, runValidated);

      // Dual-wire: under the container (native fabric attached) the SAME handler is also reachable
      // over a real fdc3.raiseIntent — no app code change, which is the point. The wire is
      // fire-and-forget so a slow/failed native attach never delays or breaks the bus registration;
      // the fdc3 Listener promise is held so the composite disposer can await + unsubscribe it.
      //
      // The native listener NEVER throws. Every outcome is RETURNED as the context-shaped
      // `platform.nativeResult` envelope (FDC3 drops a result with no `type`; the router unwraps):
      // the value arm for a result, the `fault` arm for anything that failed — validation, the
      // handler, or a delivery past its deadline. A throw would cost twice under the OpenFin
      // runtime: its listener wrapper reduces it to a bare `IntentHandlerRejected` at the raiser
      // (code and message lost), and the broker marks this listener NOT READY, so every later raise
      // of the intent at this app parks until the listener registers again. See `wrapNativeFault`
      // for why the arm is called `fault`.
      const wireNative = (native: NativeFdc3): void => {
        const listener = native.fdc3.addIntentListener(spec.intent, async (context, metadata) => {
          try {
            // The router stamps the raise's absolute deadline on the context. The runtime cannot
            // cancel a raise — it parks one at a listener that is not ready and delivers it when the
            // listener registers — so a delivery can arrive after its caller has already been told
            // TIMEOUT. Refuse it without running the handler: running it would act (fill an order,
            // open a ticket) for nobody. Strip the member first either way, so neither the schema nor
            // the handler ever sees platform plumbing.
            const { [NATIVE_DEADLINE_MEMBER]: deadline, ...appContext } = context;
            if (typeof deadline === 'number' && Date.now() > deadline) {
              return wrapNativeFault(
                new PlatformError(
                  ErrorCodes.Timeout,
                  `${spec.intent} delivered ${Date.now() - deadline}ms past its deadline; the caller had given up, so the handler was not run`,
                ),
              );
            }
            return wrapNativeResult(
              await runValidated(appContext, { intent: spec.intent, raisedBy: metadata?.source?.appId ?? 'native' }),
            );
          } catch (err) {
            return wrapNativeFault(err);
          }
        });
        listener.catch((err) =>
          this.log.warn('native intent listener wiring failed; bus path unaffected', {
            tool: spec.name,
            err: String(err),
          }),
        );
        this.nativeIntentListeners.set(spec.name, listener);
      };
      this.nativeIntentWirings.set(spec.name, wireNative);
      if (this.interop.native) wireNative(this.interop.native);

      this.toolDisposers.set(spec.name, () => {
        disposeBus();
        this.nativeIntentWirings.delete(spec.name);
        this.unwireNativeIntent(spec.name);
        this.disposeResultChannel(spec.name);
      });
    }
    // A handler-less spec (the app wires its own listener) still owns its result channel, so the
    // disposer must exist either way — otherwise unregistering that tool would leave a producer
    // running for a stream the bridge will never hand out again.
    if (spec.resultChannel !== undefined && !this.toolDisposers.has(spec.name)) {
      this.toolDisposers.set(spec.name, () => this.disposeResultChannel(spec.name));
    }
  }

  /** Stop and forget a tool's result-channel producer (unregister, re-register, or close). */
  private disposeResultChannel(toolName: string): void {
    this.resultChannelHosts.get(toolName)?.dispose();
    this.resultChannelHosts.delete(toolName);
  }

  registerRequestTool<In extends z.ZodType = EmptyInput>(spec: RequestToolSpec<In>): void {
    this.assertOpen();
    assertIconsSafe(spec.icons, `tool "${spec.name}"`);
    const topic = toolRequestTopic(this.appId, spec.name);
    const input = spec.input ?? EMPTY_INPUT;
    this.putTool({
      name: spec.name,
      ...(spec.title !== undefined ? { title: spec.title } : {}),
      description: spec.description,
      inputSchema: toToolInputSchema(input, spec.name),
      ...(spec.output ? { outputSchema: toJsonSchema(spec.output) } : {}),
      ...(spec.timeoutMs !== undefined ? { timeoutMs: spec.timeoutMs } : {}),
      ...(spec.annotations !== undefined ? { annotations: spec.annotations } : {}),
      ...(spec.icons !== undefined ? { icons: spec.icons } : {}),
      ...presentationOf(spec),
      binding: { type: 'request', topic },
    });
    // Serve the handler behind local validation: bad payloads never reach app code.
    this.toolDisposers.set(
      spec.name,
      this.interop.bus.handleRequests(topic, async (payload) => {
        const parsed = input.safeParse(payload);
        if (!parsed.success) {
          throw new PlatformError(ErrorCodes.ValidationFailed, `invalid input for tool ${spec.name}`, {
            details: { issues: parsed.error.issues.slice(0, 5).map((i) => `${i.path.join('.')}: ${i.message}`) },
          });
        }
        return spec.handler(parsed.data as z.infer<In>);
      }),
    );
  }

  unregisterTool(name: string): void {
    this.assertOpen();
    if (!this.tools.delete(name)) return; // unknown name: no-op, not an error
    this.toolDisposers.get(name)?.();
    this.toolDisposers.delete(name);
    this.log.info('tool deregistered', { tool: name });
    this.markDirty();
  }

  unregisterResource(uri: string): void {
    this.assertOpen();
    if (!this.resources.delete(uri)) return;
    this.resourceHandles.get(uri)?.dispose(); // stops the producer if running (and its native plane)
    this.resourceHandles.delete(uri);
    this.resourcePlanes.delete(uri);
    this.log.info('resource deregistered', { uri });
    this.markDirty();
  }

  registerResource<T>(spec: ResourceSpec<T>): ResourceHostHandle<T> {
    this.assertOpen();
    assertIconsSafe(spec.icons, `resource "${spec.uri}"`);
    const def: ResourceDefinition = {
      uri: spec.uri,
      name: spec.name,
      ...(spec.description !== undefined ? { description: spec.description } : {}),
      mimeType: spec.mimeType ?? 'application/json',
      ...(spec.icons !== undefined ? { icons: spec.icons } : {}),
      binding: { type: 'channel', channelId: spec.channelId },
    };
    if (this.resources.has(spec.uri)) {
      throw new PlatformError(ErrorCodes.ValidationFailed, `resource already registered: ${spec.uri}`);
    }
    const resultTool = [...this.tools.values()].find(
      (t) => t.binding.type === 'intent' && t.binding.resultChannelId === spec.channelId,
    );
    if (resultTool) {
      throw channelCollision(`resource "${spec.uri}"`, spec.channelId, `the result channel of tool ${resultTool.name}`);
    }
    this.resources.set(spec.uri, def);

    // Native delivery plane: under the container (native fabric attached) the SAME producer
    // contract is driven by the container's own PrivateChannel lifecycle instead of the bus
    // listener count — no app code change, which is the point. Absent (dev/browser, app-direct)
    // this is undefined and the host stays byte-identical to the bus-only path.
    const plane = this.interop.native
      ? createNativeResourcePlane<T>(this.interop.native, spec.channelId, this.log)
      : undefined;

    const handle = hostResource(this.interop.channels, {
      channelId: spec.channelId,
      snapshot: spec.snapshot,
      ...(spec.start ? { start: spec.start } : {}),
      // Injecting the native demand source makes the host arbitrate on PC lifecycle ONLY; the
      // bus count is then logged and ignored (it would double-count — the router is itself a bus
      // subscriber under the native plane). The publish tap fans each datum out to the live PCs.
      ...(plane ? { demand: plane.demand, onPublish: (data: T) => plane.broadcast(data) } : {}),
      logger: this.log,
    });

    // Compose the plane's teardown (intent listener + live PCs) into the handle's dispose so
    // both `unregisterResource` and `close()` unwind the native leg with the bus host.
    const composed: ResourceHostHandle<T> = plane
      ? {
          publish: handle.publish,
          get producing() {
            return handle.producing;
          },
          dispose: () => {
            handle.dispose();
            plane.dispose();
          },
        }
      : handle;

    this.resourceHandles.set(spec.uri, composed as ResourceHostHandle<never>);
    if (plane) this.resourcePlanes.set(spec.uri, plane as NativeResourcePlane<never>);
    this.markDirty();
    return composed;
  }

  registerView(spec: ViewSpec): void {
    this.assertOpen();
    if (this.views.has(spec.name)) {
      throw new PlatformError(ErrorCodes.ValidationFailed, `view already registered: ${spec.name}`);
    }
    const readTopic = viewReadTopic(this.appId, spec.name);
    // Parse rather than assemble: the wire schema is the single statement of what a view may say
    // (the name pattern, the four permissions, no repeats), so a bad spec fails HERE with a
    // field-level message instead of reaching the bridge and coming back as a refused tool. It
    // is parsed BEFORE anything is wired, so a refused spec leaves no handler behind and a
    // corrected retry under the same name starts clean.
    const def = ViewDefinitionSchema.parse({
      name: spec.name,
      ...(spec.title !== undefined ? { title: spec.title } : {}),
      ...(spec.description !== undefined ? { description: spec.description } : {}),
      readTopic,
      ...(spec.timeoutMs !== undefined ? { timeoutMs: spec.timeoutMs } : {}),
      ...(spec.csp !== undefined ? { csp: spec.csp } : {}),
      ...(spec.permissions !== undefined ? { permissions: spec.permissions } : {}),
      ...(spec.prefersBorder !== undefined ? { prefersBorder: spec.prefersBorder } : {}),
    });
    // Served exactly like a template read: a request handler the bridge dispatches to through the
    // ordinary invocation path, so it works in both topologies and the bridge never holds the HTML.
    this.viewDisposers.set(
      spec.name,
      this.interop.bus.handleRequests(readTopic, async (): Promise<ViewContent> => ({ html: await spec.html() })),
    );
    this.views.set(spec.name, def);
    this.markDirty();
  }

  unregisterView(name: string): void {
    this.assertOpen();
    if (!this.views.delete(name)) return;
    this.viewDisposers.get(name)?.();
    this.viewDisposers.delete(name);
    this.log.info('view deregistered', { name });
    this.markDirty();
  }

  registerResourceTemplate<T extends string>(spec: ResourceTemplateSpec<T>): void {
    this.assertOpen();
    assertIconsSafe(spec.icons, `resource template "${spec.uriTemplate}"`);
    if (this.resourceTemplates.has(spec.uriTemplate)) {
      throw new PlatformError(ErrorCodes.ValidationFailed, `resource template already registered: ${spec.uriTemplate}`);
    }

    // Serve the read as a request handler — the bridge dispatches an expansion read here
    // through the ordinary invocation path (a request binding). The app answers from its own
    // state (the blotter), which is why a read of an offline app fails fast: it never registered.
    const readTopic = templateReadTopic(this.appId, spec.name);
    this.disposers.push(
      this.interop.bus.handleRequests(readTopic, async (payload) => {
        const variables = (payload as { variables?: Record<string, string> })?.variables ?? {};
        return spec.read(variables);
      }),
    );

    // Each completable variable gets its own request handler. Completions are INVOCATIONS,
    // not control traffic — the bridge routes completion/complete through the same seam a
    // read (or a request tool) uses, so autocompletion is served by a running frontend app.
    const completions: ResourceTemplateDefinition['completions'] = [];
    // Object.entries over a Partial<Record<generic, …>> loses the value type (TS infers
    // `{}` while ExtractPathVars<T> is unresolved), so restate the provider signature here.
    const providers = Object.entries(spec.complete ?? {}) as [
      string,
      ((value: string) => Promise<string[]> | string[]) | undefined,
    ][];
    for (const [variable, provider] of providers) {
      // `complete` is Partial: a variable may be listed with no provider (skip it). At
      // runtime Object.entries never yields an undefined value, but the type is honest.
      if (provider === undefined) continue;
      const topic = templateCompletionTopic(this.appId, spec.name, variable);
      completions.push({ variable, topic });
      this.disposers.push(
        this.interop.bus.handleRequests(topic, async (payload) => {
          const value = typeof (payload as { value?: unknown })?.value === 'string' ? (payload as { value: string }).value : '';
          return { values: await provider(value) };
        }),
      );
    }

    const def: ResourceTemplateDefinition = {
      uriTemplate: spec.uriTemplate,
      name: spec.name,
      ...(spec.title !== undefined ? { title: spec.title } : {}),
      ...(spec.description !== undefined ? { description: spec.description } : {}),
      mimeType: spec.mimeType ?? 'application/json',
      ...(spec.icons !== undefined ? { icons: spec.icons } : {}),
      ...(spec.timeoutMs !== undefined ? { timeoutMs: spec.timeoutMs } : {}),
      readTopic,
      ...(completions.length > 0 ? { completions } : {}),
    };
    this.resourceTemplates.set(spec.uriTemplate, def);
    this.markDirty();
  }

  whenRegistered(): Promise<RegistrationAck> {
    if (this.closed) return Promise.reject(new PlatformError(ErrorCodes.Disconnected, 'platform client closed'));
    if (this.ackedVersion === this.version && this.lastAck) return Promise.resolve(this.lastAck);
    return new Promise((resolve, reject) => {
      this.ackWaiters.push({ resolve, reject });
    });
  }

  resolveDeferred(deferralId: string, result: unknown): void {
    this.assertOpen();
    // Best-effort publish on the control topic (the same plane bridge.hello /
    // capabilities.* ride). In kernel topology the kernel forwards it verbatim to the
    // bridge link; app-direct reaches the bridge directly. appId is explicit so the
    // bridge keys the deferral independently of the (possibly kernel) envelope source.
    const message: TaskComplete = {
      type: 'task.complete',
      appId: this.appId,
      deferralId,
      result,
    };
    this.interop.bus.publish(Topics.control, message);
    this.log.info('deferred invocation resolved', { deferralId });
  }

  async requestSampling(request: SamplingRequestInput): Promise<SamplingResult> {
    this.assertOpen();
    // The request rides platform/sampling. In app-direct the bridge answers it; in kernel
    // topology the kernel owns that topic and forwards to the bridge link, relaying the answer
    // back along the same correlation. appId is explicit so the bridge can attribute the call
    // even when the kernel (not this app) is the envelope source it sees.
    const message: SamplingCreateMessage = {
      type: SAMPLING_CREATE_MESSAGE_TYPE,
      appId: this.appId,
      messages: request.messages,
      ...(request.systemPrompt !== undefined ? { systemPrompt: request.systemPrompt } : {}),
      ...(request.maxTokens !== undefined ? { maxTokens: request.maxTokens } : {}),
    };
    const raw = await this.interop.bus.request(Topics.sampling, message, {
      timeoutMs: request.timeoutMs ?? 65_000,
    });
    const parsed = SamplingResultSchema.safeParse(raw);
    if (!parsed.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed sampling result from bridge');
    }
    this.log.info('sampling completed', { model: parsed.data.model });
    return parsed.data;
  }

  addIntentListener: Interop['intents']['addIntentListener'] = (intent, handler) =>
    this.interop.intents.addIntentListener(intent, handler);

  broadcast(context: Context): void {
    this.interop.broadcast.broadcast(context);
  }

  async close(): Promise<void> {
    if (this.closed) return;
    this.closed = true;
    if (this.syncSoonTimer) clearTimeout(this.syncSoonTimer);
    if (this.heartbeatTimer) clearInterval(this.heartbeatTimer);
    for (const waiter of this.ackWaiters.splice(0)) {
      waiter.reject(new PlatformError(ErrorCodes.Disconnected, 'platform client closed'));
    }
    for (const handle of this.resourceHandles.values()) handle.dispose();
    this.resourceHandles.clear();
    this.resourcePlanes.clear();
    for (const off of this.toolDisposers.values()) off();
    this.toolDisposers.clear();
    for (const off of this.viewDisposers.values()) off();
    this.viewDisposers.clear();
    this.nativeIntentWirings.clear();
    for (const off of this.disposers.splice(0)) off();
    // Polite best-effort goodbye so the bridge drops us before the TTL sweep.
    this.sendUnregisterBestEffort();
    await this.interop.close();
  }

  // ---- sync machinery ----------------------------------------------------------
  //
  // Registration sync is a dirty-version reconciliation loop, not a queue of
  // messages. Every mutation bumps `version`; the single-flight `syncLoop` keeps
  // re-sending the FULL capability set until `ackedVersion` catches up. Why this
  // shape:
  //   - full-set + idempotent upsert means "the wire is stateless": a lost ack, a
  //     bridge restart, or three rapid mutations all collapse into "send the current
  //     truth again" — there is no partial-update ordering to get wrong;
  //   - external events (bridge.hello with a new session id, bridge.resync, transport
  //     reconnect) don't need special messages — they just invalidate `ackedVersion`
  //     and kick the same loop;
  //   - the 25ms debounce turns an app's burst of register* calls at startup into a
  //     single registration message.

  private putTool(def: ToolDefinition): void {
    if (this.tools.has(def.name)) {
      throw new PlatformError(ErrorCodes.ValidationFailed, `tool already registered: ${def.name}`);
    }
    this.tools.set(def.name, def);
    this.markDirty();
  }

  private markDirty(): void {
    this.version++;
    if (this.ackedVersion >= this.version) this.ackedVersion = -1;
    // Debounce so a burst of register* calls at startup becomes one message.
    if (this.syncSoonTimer) clearTimeout(this.syncSoonTimer);
    this.syncSoonTimer = setTimeout(() => this.kickSync(), 25);
  }

  private kickSync(): void {
    if (this.suspended) return; // dormant pages must not talk to the bridge
    if (!this.syncRunning) void this.syncLoop();
  }

  private async syncLoop(): Promise<void> {
    this.syncRunning = true;
    try {
      let attempt = 0;
      while (!this.closed && this.ackedVersion !== this.version) {
        const version = this.version;
        try {
          const ack = await this.sendRegistration();
          this.lastAck = ack;
          this.ackedVersion = version;
          this.ackedSessionId = ack.bridgeSessionId;
          attempt = 0;
          if (this.ackedVersion === this.version) {
            for (const waiter of this.ackWaiters.splice(0)) waiter.resolve(ack);
            this.log.info('capabilities registered', {
              tools: ack.tools.length,
              resources: ack.resources.length,
              accepted: ack.accepted,
            });
          }
        } catch (err) {
          attempt++;
          const delay = backoffDelay(attempt, {
            baseMs: this.options.registrationBaseMs ?? 500,
            capMs: this.options.registrationCapMs ?? 10_000,
          });
          this.log.warn('registration attempt failed; retrying', {
            attempt,
            retryInMs: delay,
            err: err instanceof Error ? err.message : String(err),
          });
          await sleep(delay);
        }
      }
    } finally {
      this.syncRunning = false;
    }
    // Config changed while we were finishing up — go again.
    if (!this.closed && this.ackedVersion !== this.version) this.kickSync();
  }

  private async sendRegistration(): Promise<RegistrationAck> {
    const registration: CapabilityRegistration = {
      appId: this.appId,
      instanceId: this.interop.bus.identity.instanceId,
      ...(this.options.appTitle !== undefined ? { appTitle: this.options.appTitle } : {}),
      tools: [...this.tools.values()],
      resources: [...this.resources.values()],
      // Optional on the wire: omit when empty so today's registrations are byte-unchanged.
      ...(this.resourceTemplates.size > 0 ? { resourceTemplates: [...this.resourceTemplates.values()] } : {}),
      ...(this.views.size > 0 ? { views: [...this.views.values()] } : {}),
    };
    const message: RegisterCapabilities = { type: 'capabilities.register', registration };
    const raw = await this.interop.bus.request(Topics.control, message, {
      timeoutMs: this.options.registrationTimeoutMs ?? 5_000,
    });
    const ack = RegistrationAckSchema.safeParse(raw);
    if (!ack.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed registration ack from bridge');
    }
    return ack.data;
  }

  private startHeartbeat(): void {
    if (this.heartbeatTimer) clearInterval(this.heartbeatTimer);
    if (this.closed) return;
    this.heartbeatTimer = setInterval(() => {
      const beat: Heartbeat = {
        type: 'heartbeat',
        appId: this.appId,
        instanceId: this.interop.bus.identity.instanceId,
        seq: this.heartbeatSeq++,
      };
      // publish() buffers while reconnecting; stale beats are harmless.
      this.interop.bus.publish(Topics.control, beat);
    }, this.heartbeatIntervalMs);
  }

  private assertOpen(): void {
    if (this.closed) throw new PlatformError(ErrorCodes.Disconnected, 'platform client closed');
  }
}
