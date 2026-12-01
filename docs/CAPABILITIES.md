# Capabilities: what each component owns

A component-by-component inventory, written to be **searched**. When you want to know who owns a
thing — the FDC3 error vocabulary, the readiness verdict, raise loop protection, agent naming,
quota admission, the interop router seat — search this file for the term and land on the component
that is authoritative for it.

It is deliberately not the other three:

- **ARCHITECTURE.md** says *why* the design is shaped this way. This file says *where a thing lives*.
- **docs/SPEC-COVERAGE.md** and **docs/FDC3-COVERAGE.md** say what of each external spec is
  implemented. This file says nothing about coverage.
- **docs/FDC3-WIRE-SPEC.md** is the `/fdc3` wire contract for a client *outside* this repo:
  every frame, every error literal, every limit. This file says which component decides each of
  those things; that one says what a consumer sees.
- **README.md** says how to run it.

## How to read an entry

Every component has the same five parts, and the last three are the point of the document:

- **Owns** — what this component is authoritative for. The search terms live here.
- **Refuses, and how it says so** — the condition, then *exactly* what the caller observes: the
  error literal, the status code, the exception, the log line, or nothing at all. **A refusal that
  is silent is marked silent**, because a silent drop is the single hardest behaviour to discover
  from the code and the most expensive to rediscover in an incident.
- **Does not own** — things a reader might reasonably expect to find here, and the component that
  actually has them. Most wrong guesses about this repo are boundary guesses, so these lines are
  load-bearing.
- **Gaps and deviations** — the honest limitations, in place rather than in a footnote.
- **Proven by** — where the claims are asserted, so "is this still true?" is answerable.

Two things worth knowing before you use it. Every wire shape exists **twice** — a TypeScript zod
schema and a C# record, with golden-JSON parity tests both ways — so "who owns this message shape"
has two correct answers, and the TypeScript entries name each shape's C# twin. And the `.NET`
entries are one per assembly, while the TypeScript entries go finer than one per package, because
that is the granularity at which each side actually has distinct owners.

**Keeping it true:** this is a description of code, so it goes stale the way code does. Update the
affected entry in the same commit as any change to a component's surface, refusals, or boundaries —
the same rule the audience docs already follow.

## Index: where a thing lives

| Thing | Owner |
|---|---|
| Bus envelope, topics, message kinds | `Platform.Core` / `@platform/interop` |
| Internal error taxonomy (`TIMEOUT`, `NO_HANDLER`, …) | `Platform.Core` / `@platform/interop` |
| Who is live and what they registered | `Platform.Core` (`CapabilityRegistry`) |
| Who *could* run but isn't (launch hints) | `Platform.Core` (`LaunchDirectory`) |
| Provider resolution verdicts (ambiguous, target not found) | `Platform.Core` (`ProviderResolver`) |
| Ambiguity *policy* and the `targetAppId` convention | `Mcp.Core` (`ToolCatalog`) |
| JSON Schema validation of arguments and results | `Platform.Core` (`SchemaCheck`) |
| The FDC3 standard context schemas, and validating a context against them | `Fdc3.Core` (`ContextSchemaCatalog`) |
| Invocation delivery, and the only thing topology changes | `Platform.Core` (`IInvocationDispatcher`) |
| MCP tasks, retention, deferred results | `Mcp.Core` (`TaskStore`) |
| Resource templates and the spec-fixed 100-value completion cap | `Mcp.Core` (`ResourceTemplateCatalog`) |
| Views (MCP Apps): the neutral declaration and what the registry admits | `Platform.Core` (`ViewDefinition`, `CapabilityRegistry`) |
| `ui://` addressing, view reads, which tools a client is shown | `Mcp.Core` (`ViewCatalog`, `McpAppsProtocol`, `ToolCatalog.List(clientRendersViews)`) |
| The `_meta.ui` wire shapes, the UI capability gate, caller-dependent cache scope | `Mcp.Server` (`McpSurfaceMap`) |
| Asking the client's LLM (sampling) | seam in `Platform.Core`, implementation in `Mcp.Server` |
| Asking a human (elicitation) | seam in `Platform.Core`, implementation in `Mcp.Server` |
| MCP sessions, `subscriptions/listen` streams, listChanged, the logging channel | `Mcp.Server` |
| The readiness *contract* | `Platform.Hosting` (`IProtocolSurface`, `SurfaceReadiness`) |
| The readiness *verdict*, `/readyz`, `/healthz` | `Platform.Server` |
| FDC3 error literals (the closed 24-member union) | `Fdc3.Core` (`ResponseErrorDetail`) |
| Agent naming, reserved names, duplicate-name policy | `Fdc3.Core` (`AgentNames`) |
| Agent connection state machine, degradation, drain | `Fdc3.Core` (`AgentSession`) |
| Per-agent quotas (in-flight, requests/sec) | `Fdc3.Core` (`AgentQuota`) |
| Raise loop protection | `Fdc3.Core` (`RaiseLoopGuard`, self-target refusal) |
| `Origin` admission rule | `Platform.Core` (`Admission.OriginPolicy`), applied by each surface |
| Discovery fan-out, collation, `errorSources` | `Fdc3.Core` (`PeerIntentBroker`) |
| The container as an asker (remote intents) | `Fdc3.Core` (`RemoteIntentCoordinator`, `RemoteIntentGateway`) |
| Defensive binding of untrusted frames | `Fdc3.Core` (`Fdc3Json.TryBind`) |
| The `/fdc3` endpoint, agent sweep | `Fdc3.Server` |
| Composition root, OpenFin transport, dev `/bus` hub, telemetry export | `Platform.Server` |
| Metrics and spans (the instruments themselves) | `Platform.Core` + `Fdc3.Core` diagnostics |
| Every message shape as zod | `@platform/interop` |
| Who may subscribe to, send on and receive each container-bus topic | `@platform/kernel` (`BusHub`, `PlatformBusPolicy`) |
| The bus key the bridge presents, and where an operator reads it | `@platform/kernel` (`BusKey`), shown in `apps/platform-services` (router window) |
| User-issued API keys for `/mcp`: minting, storage, verification, revocation | `@platform/kernel` (`ApiKeyService`), managed in `apps/platform-services` (router window) |
| Checking a key on `/mcp`, the read scope, task ownership | `Mcp.Server` (`McpApiKeyAuthentication`, `BusApiKeyVerifier`, `McpScopeGate`, `McpTaskStoreAdapter`) |
| Registration aggregation, satellite ingress | `@platform/kernel` |
| The proxy intent listener that settles `getResult()` | `@platform/kernel` |
| The interop router seat | `@platform/kernel` (`InteropRouterCore`) |
| Launch-on-intent | `@platform/kernel` |
| The app-facing registration API | `@platform/platform` (`PlatformClient`) |
| Demand-driven resource hosting | `@platform/platform` |
| The reference external Desktop Agent, and its provider mode | `@demo/fdc3-agent` |

## .NET components

### Platform.Core

`dotnet/src/Platform.Core` — the protocol-neutral platform machinery: bus, wire envelope, capability
registry, launch directory, provider resolution, invocation dispatch, resource/sampling coordination,
diagnostics and bridge options. It lives here because every type in it passes the placement test —
a second, non-MCP front end (`Fdc3.Core` is one) still needs it — and it references neither `Mcp.Core`
nor the MCP SDK, a boundary the project reference graph enforces rather than convention.

**Owns**

- `Envelope` / `Participant` / `MessageKind` (`publish|request|response|error|progress`) — the platform bus wire envelope, `v: 1`, including the optional `traceparent` (W3C header string, legal on every kind, never validated on the way in)
- `Topics` — `platform/control`, `platform/sampling`, `platform/kernel/bridge`, `platform/kernel/ingress`, `platform/kernel/query`, and the `Intent()`/`Channel()`/`Broadcast()`/`Replies()` builders
- `ErrorCodes` — the whole internal taxonomy: `TIMEOUT`, `VALIDATION_FAILED`, `NO_HANDLER`, `AMBIGUOUS_HANDLER`, `DISCONNECTED`, `HANDLER_ERROR`, `ABORTED`, `PROTOCOL_ERROR`, `UNAUTHORIZED`, `INTERNAL`; `PlatformBusException` is their carrier. A code a peer sends that is not in the list reads as `INTERNAL` with the message kept (the same rule as `fromSerialized` in `errors.ts`)
- `Admission.OriginPolicy` — the `Origin` admission rule as a pure function, shared by `/mcp` and `/fdc3` (neither may reference the other, so it lives here): an **absent or blank `Origin` admits unconditionally** (native clients send none), a **present** `Origin` is admitted only on a whole-origin match against the list (scheme, host and port, case-insensitive, trailing slash tolerated, **no wildcards**, no substring matching), and an **empty list admits no browser origin**. Deliberately **not** an authorisation boundary: a native process can simply omit the header
- `PlatformJson.NullIfAbsent` — a reply with no `payload` (a TypeScript handler that returned nothing) and a `task.complete` with no `result` both read as JSON `null`, so "returned nothing" is a value rather than a decode failure
- `BusConnection` (`IBusConnection`) — the bridge's bus seat: infinite jittered reconnect, re-subscribe on reconnect, correlated request/response with deadlines, bounded outbound publish queue (`OutboundQueueLimit`, default 500, oldest-dropped), non-terminal `onProgress` delivery, and the ambient span stamped as `traceparent` on every request and publish it mints (`TraceContext.Current()`; replies, errors and progress deliberately unstamped). A transport's final answer about one message — the container bus hub's `UNAUTHORIZED`, `PROTOCOL_ERROR` or `INTERNAL`, non-retryable — is never re-queued: a publish is dropped (Error log) and a request keeps its code. At session open only the reply inbox failing, or any RETRYABLE failure (the fabric failing under the session), fails the open; a non-inbox topic with a final answer is logged at Error and skipped for that session. A session that reports itself down while opening is never declared connected: the open checks for it under a lock shared with the down signal and fails, and the down signal starts no second loop while that open is in progress — nor while any connect loop is running (a session whose open already failed reporting its channel closed during the backoff queues nothing). Each session-open subscribe is bounded by `SessionOpenStepTimeout` (10 s): a dispatch to a dead provider that never settles fails the open as retryable `DISCONNECTED` instead of holding the connect gate
- `IBusTransport` / `BusHub` / `LocalHubTransport` — the dev in-process fabric and its routing by topic subscription, sender excluded
- The container bus wire, twinned with `busChannel.ts`: `BusChannelActions` (`platform-bus`, `sub`, `unsub`, `env`), `BusConnectPayload { Key }`, `BusTopics`, `BusSend`, `BusDelivery { Envelope, Sender }`, and `BusRefusal` — the `"<CODE>: <message>"` text a hub refusal travels as (`UNAUTHORIZED`, `PROTOCOL_ERROR`, `INTERNAL`), decoded wherever an adapter embedded it
- `IgnoreRequest.Instance` — the sentinel a request handler returns to decline without answering, so several handlers can share one topic
- `CapabilityRegistry` (`ICapabilityRegistry`) — live registrations keyed by `instanceId`; per-item validation, idempotent upsert, `Changed`/`Lifecycle` events, TTL `Sweep`, `LiveByApp()` (one instance per appId: the one that FIRST registered most recently, so a restarted app replaces its predecessor while heartbeats and hello re-registrations never flip two live windows of one app)
- `LaunchDirectory` (`ILaunchDirectory`) — launchable *hints* (`LaunchableApp`: appId, title, intents, icons) pushed by `kernel.registry`. Deliberately a separate store from the registry: hints, never contracts
- `ProviderResolver` (`IProviderResolver`) — the routing rules: `Groups()` (capability name → live providers ordered by appId + latents), and `Resolve(name, arguments, targetAppId)` returning the closed `ProviderResolution` hierarchy (`Resolved`, `Ambiguous`, `NotFound`, `TargetNotFound`, `ValidationFailed`)
- `SchemaCheck.Validate` — the single JSON Schema evaluator (JsonSchema.Net) for both arguments in and structured results out; caps the detail at five violations. Two overloads: a `JsonElement` schema (parsed per call, for a schema an app registered) and an already-built `JsonSchema` with optional `EvaluationOptions`, for a fixed schema set whose documents `$ref` each other — that second form is how a front end validates against a *standard* vocabulary without a second evaluator or a second style of violation message. It names no protocol either way
- `IInvocationDispatcher` + `ResolvedInvocation` — the delivery seam; `DirectInvocationDispatcher` (app-direct) and `KernelIngressDispatcher` (kernel, deadline + 500ms `OuterGrace`)
- `ControlPlane` (`IControlPlane`) — registration/heartbeat/unregister/`task.complete`/`kernel.registry` handling, `bridge.hello` announcement, `bridge.resync` for unknown heartbeats, and the app-direct↔kernel trust rule
- `ResourceCoordinator` (`IResourceCoordinator`) — MCP resource semantics over channels: subscriber sets per channel, `channel.listeners` publishing, `channel.data` caching, `channel.snapshot` reads with cache fallback, provider-loss reconciliation. Subscribers are keyed by an **opaque `subscriberKey`** — a front end's business what it names them, and `Mcp.Server` puts two kinds in the one set (a 2025-11-25 session id, a 2026-07-28 listen-stream key). `Subscribe`/`Unsubscribe`/`DropSubscriber` take that key and `SubscribersFor(uri)` hands it back, so one demand count and one `channel.listeners` 0→1/→0 lifecycle serve every audience: a producer's lifecycle is about whether anyone is listening, not how they said so
- `DeferredInvocationRegistry` (`IDeferredInvocationRegistry`) — the `appId:deferralId` correlation table between a task-augmented invocation and its out-of-band `task.complete`
- `SamplingCoordinator` (`ISamplingCoordinator`) — the app→bridge `sampling.createMessage` leg and its own deadline
- `ISamplingBroker` / `SamplingSessionSelector` / `NullSamplingBroker` — the neutral seam for "ask the connected client's LLM", plus the pure recency+capability selection rule
- `IInteractionGate` / `NullInteractionGate` — the neutral seam for "ask a human" (`PickCandidateAsync`, `ConfirmAsync`) with `Unsupported` as the degradation contract, plus the protocol-free `InteractionRequest` (key, prompt, optional candidates) and `InteractionRequiredException` — the third outcome, "not without another round trip", which the front end catches at its own handler boundary and converts into whatever its wire calls an input-required result. Core owns it because it unwinds through `ToolCatalog`, which must stay SDK-free
- `BridgeOptions` (section `Bridge`) — `Transport`, `Topology`, `KernelAppId`, `HeartbeatIntervalMs`, `AppTtlMs`, `SweepIntervalMs`, `HelloIntervalMs`, `DefaultToolTimeoutMs`, `SnapshotTimeoutMs`, `SamplingTimeoutMs`, `DefaultSamplingMaxTokens`, `HubMaxFrameBytes`, `WebSocketKeepAliveMs`, `TaskApprovalTimeoutMs`, `TaskRetentionMs`, `ProgressThrottleMs`, `McpLogLevel`, `McpAllowedOrigins` (browser origins permitted on `/mcp`; empty = none), `OpenFin*`, `BusKey` (required when `Transport=openfin`, by `IValidatableObject`; left out of the record's `ToString`), `McpAuth` (`ApiKey` | `None`; unset = `ApiKey` under `Transport=openfin`, `None` on the dev hub, read through `EffectiveMcpAuth`); `IValidatableObject` also refuses `Transport=openfin` with any `Topology` but `kernel`, `Transport=openfin` with `McpAuth=None`, and `McpAuth=ApiKey` with any transport but `openfin` (the dev hub has no bus policy, so a local process could mint a key or forge the verify answer)
- `BridgeDiagnostics` — the single `Meter`/`ActivitySource` named `OpenFin.McpBridge`, `DiagnosticTags`, `DiagnosticOutcomes`, `ResolutionOutcomes`, `DiagnosticBuckets` (`Unknown` = `(unknown)`, what the resolution count and the MCP tool-call streams record for a name that resolved to nothing), and the neutral instruments `mcpbridge.resolution.count`, `mcpbridge.dispatch.duration`, `mcpbridge.dispatch.active`, span `mcpbridge.dispatch`; `TraceContext` — the BCL-only render/parse of the W3C `traceparent` (`Current()`, `Parse()`, `Of(envelope)`; malformed = absent), shared by the MCP surface so the process has one parser
- Views on the registration wire (MCP Apps' neutral half): `ViewDefinition` (name, `ReadTopic`, `TimeoutMs`, `Csp` as `ViewCsp` with the spec's four origin lists, `Permissions` from `ViewPermissions`, `PrefersBorder`), the read request an app receives (`ViewReadRequest { Name }`) and its answer (`ViewContent { Html }`), and on `ToolDefinition` the `View` link (a view name in the same registration) and `Visibility` (`ToolVisibility.Model`/`App`). No mime type and no `domain`, deliberately (ARCHITECTURE "MCP Apps: views on the neutral wire")
- Wire records: `CapabilityRegistration`, `ToolDefinition`/`ToolBinding`/`ToolAnnotations`/`IconDefinition`, `ResourceDefinition`, `ResourceTemplateDefinition`, `RegistrationAck`, `ToolResultEnvelope` (`platform.toolResult`), `DeferredResultEnvelope` (`platform.deferredResult`), `InvocationProgress`, `KernelIngressMessage`, `KernelRegistryMessage`, `SamplingCreateMessage`/`SamplingResultMessage`, `WsFrame`

**Refuses, and how it says so**

- Per item, matching the shared zod schema: a `timeoutMs` that is not a positive integer ≤ 120 000 (tools, templates, views); an empty `title`; an icon with an empty `src`; a non-object `outputSchema`; an empty `resultChannelId`; a template completion without a `variable` or `topic`; a JSON `null` in a required member (refused for that item, never thrown); and a tool whose `resultChannelId` equals a resource's channel id in the same registration (both publish an absolute `channel.listeners` count on that channel, so they would overwrite each other). The bridge is deliberately **stricter** than the schema in three places: an absolute resource URI, a template with a `{variable}`, a non-whitespace description
- Tool name not matching `^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$`, blank description, non-object `inputSchema`, `inputSchema` whose `type` is not `"object"` → per-item `RegistrationItemResult { Accepted = false, Error }` in the ack; the item is stripped from the stored registration and a warning logged
- Intent binding without `intent` or without `contextType`; request binding without `topic`; any other binding type → `"unknown binding type '<x>'"` in the same per-item ack
- Intent binding whose optional `resultType` is blank → `"intent binding resultType must not be blank (omit it instead)"` in the same per-item ack. Empty is not absent: absence means "we do not know what this returns" and is honoured by excluding the app from result-typed discovery, so reading a blank as absence would hide the mistake
- Intent binding declaring a CHANNEL result type (`"channel"`, `"channel<type>"`) without `resultChannelId`, **or** `resultChannelId` without a channel result type → `"intent binding: a channel resultType requires resultChannelId, and resultChannelId requires a channel resultType"`. The pairing is what makes the declaration checkable: the bridge mints the PrivateChannel over the named channel, so a registered `channel<X>` cannot be dishonoured by a handler that returned something else. Either half alone is a registration that could not be honoured — a channel result with nowhere to stream from, or a stream nothing will ever be handed out for
- Resource without a valid absolute URI, without a name, or with a binding type other than `"channel"`/no `channelId` → per-item ack error
- Resource template without a `{variable}`, without a name, or without a `readTopic` → **stripped and logged only**; `RegistrationAck` has no per-template item list, so the client learns only that `Accepted` went false
- View whose name is null or misses the tool-name pattern, with a blank `readTopic`, a permissions list that is empty, repeats a member, or holds one outside `ViewPermissions` (null included), or a blank CSP origin, and a second view under a name already admitted → **stripped and logged** (`rejected view {View} from {AppId}: {Error}`); `Accepted` goes false, and there is no per-view ack item. Validation is shape-only: whether an origin is well-formed is the host's call
- Tool whose `view` names no view this registration admitted → per-item ack error `"view '<x>' is not declared by this registration (or was rejected)"`, so a tool that presented through a stripped view is refused rather than published plain. `visibility` empty, with a member other than `model`/`app` (null included), or repeated → per-item ack error (`"visibility must not be empty (omit it to mean model and app)"` / `"unknown visibility '<x>' …"` / `"visibility must not repeat"`)
- Registration whose identity ≠ envelope source (app-direct) → `PlatformBusException(VALIDATION_FAILED, "registration identity (…) must match envelope source (…)")` back as an `error` envelope
- Registration on the kernel link from any appId other than `Bridge:KernelAppId` (kernel topology) → `PlatformBusException(VALIDATION_FAILED, "only 'platform-kernel' may register on the kernel link (got '…')")`
- `task.complete` whose `AppId` ≠ envelope source appId (app-direct only) → **silently dropped**, with a warning log; kernel mode does not re-check (the kernel enforces it before forwarding)
- `task.complete` for a deferral key nobody registered → **silent no-op**, logged at Debug ("no awaiting task (dropped)")
- Heartbeat from an unknown instance → `Heartbeat()` returns false, the bridge publishes `bridge.resync` for that instanceId and raises `ResyncRequested`
- Malformed `capabilities.register` payload → `PlatformBusException(PROTOCOL_ERROR, "malformed capabilities.register payload")`
- Malformed `sampling.createMessage` / empty messages → `PlatformBusException(PROTOCOL_ERROR, "malformed sampling.createMessage payload")`
- Sampling with no capable client → `PlatformBusException(NO_HANDLER, "no connected agent client supports sampling — …")`; sampling past `SamplingTimeoutMs` → `TIMEOUT`
- Arguments failing the provider's registered `inputSchema` → `ProviderResolution.ValidationFailed(detail)`, detail capped at five violations (or the literal `"does not match the schema"` when the evaluator produced no per-node errors); an unusable registered schema → `"registered schema is unusable: …"`
- Several candidates and no `targetAppId` → `ProviderResolution.Ambiguous`; a named target that is neither live nor launchable → `TargetNotFound` **with** the candidate list
- Intent dispatch to a launch target under app-direct → `PlatformBusException(NO_HANDLER, "'<app>' is not running, and launching apps requires the kernel topology")`
- Any binding type other than `intent`/`request` at dispatch → `PlatformBusException(INTERNAL, "unsupported binding '<x>'")`
- `Subscribe`/`ReadAsync` for a URI with no live provider → `PlatformBusException(NO_HANDLER, …)`; the message differs when the channel is *remembered* — `"the app providing <uri> is currently offline; existing subscriptions stay armed and will resume if it returns"`
- Snapshot read that neither answers nor has a cached value → `PlatformBusException(TIMEOUT, "… did not answer the snapshot request and no cached data exists yet")`
- Request while the bus is disconnected → `PlatformBusException(DISCONNECTED, "bus is not connected", retryable: true)`; every pending request is failed on session-down rather than left hanging
- Response envelope with no `correlationId` → dropped with a warning; a response whose correlation is unknown (late after timeout) → **dropped silently**
- `progress` envelope for an unknown or already-settled request → **dropped silently**; a throwing `onProgress` sink is swallowed with a warning
- `ReportProgress` while disconnected → **dropped, never queued** (advisory by contract)
- Publish while the outbound queue is over `OutboundQueueLimit` → oldest publish dropped with a warning
- Bus hub frame of an unrecognised `WsFrameTypes` → dropped with a warning; a hub member whose delivery throws is detached

**Does not own**

- MCP vocabulary of any kind — `tools/*`, `resources/templates/*`, tasks, elicitation wire, `notifications/*` → `Mcp.Core` / `Mcp.Server`
- FDC3 vocabulary of any kind, including the error literals → `Fdc3.Core`
- Which client answers a sampling request, and how elicitation is phrased → `Mcp.Server` (`McpSamplingBroker`, `McpElicitationGate`) behind the two seams above
- The `targetAppId` argument convention, merged tool descriptions, ambiguity *policy* → `Mcp.Core.ToolCatalog`; the resolver returns a verdict and stops
- Any OpenTelemetry SDK dependency — instruments are BCL `Meter`/`ActivitySource`; subscription is `Platform.Server`'s
- The OpenFin transport implementation and the dev `/bus` endpoint → `Platform.Server` (`OpenFinTransport`, `WebSocketHubHandler`)
- ASP.NET types of any kind, including `IProtocolSurface` → `Platform.Hosting`

**Gaps and deviations**

- All state is in-process: a restart loses registrations, deferrals and cached channel data (apps re-register on the next hello)
- `RecordResolution` tags `mcpbridge.capability` with the caller-supplied name for every verdict that matched a registration, and with `DiagnosticBuckets.Unknown` (`(unknown)`) for `not_found` — so its values are bounded by registrations, not by callers. The resolver itself keeps no log and no span, so the verbatim unknown name survives only where a front end records it (MCP: the tool-call span and `ToolCatalog`'s warning). The FDC3 front end resolves names it took from the registered groups a moment earlier, so a `not_found` there can only be an unregister race in between
- The dispatch span reaches the container on the envelope's `traceparent` and the kernel, router and desk record their own spans beneath it (`@platform/interop` on `@opentelemetry/api`); a natively delivered intent (`raiseNative`) carries no context at all, and the FDC3 socket frames never do
- Duplicate resource URIs across apps resolve last-writer-wins deterministically by appId, which is a silent shadowing rather than an error
- `BusConnection._connectGate` and the hub's per-socket send semaphore are deliberately never disposed (documented in-place)
- A registered instance that stops heartbeating survives up to `AppTtlMs` on the MCP surface; the container lifecycle path that beats it is TypeScript-side (kernel topology only)

**Proven by** — `dotnet/tests/Platform.Core.Tests` (`CapabilityRegistryTests`, `ViewRegistrationTests`, `ProviderResolverTests`, `SchemaCheckTests`, `InvocationDispatcherTests`, `ControlPlaneTests`, `ResourceCoordinatorTests`, `SamplingCoordinatorTests`, `SamplingSessionSelectorTests`, `DeferredInvocationRegistryTests`, `BusConnectionTests`, `BusRefusalTests`, `BusChannelParityTests`, `BridgeOptionsTests`, `ProtocolJsonTests`, `DiagnosticsTests`) — a project with a single project reference, so its inability to see `Mcp.Core` is itself the proof the neutral half stands alone.

### Platform.Hosting

`dotnet/src/Platform.Hosting` — three hosting seams and nothing else: `IProtocolSurface`,
`SurfaceReadiness`, `IHostDrainSignal`. It is its own assembly rather than part of `Platform.Core`
because it takes an ASP.NET dependency (`IEndpointRouteBuilder`) which the neutral core must not, and
rather than part of either surface because `Mcp.Server` and `Fdc3.Server` must implement it without
referencing each other.

**Owns**

- `IProtocolSurface` — `Name`, `MapEndpoints(IEndpointRouteBuilder)`, `ContributeReadiness(IDictionary<string, object?>) → SurfaceReadiness`
- `SurfaceReadiness` — the readonly record struct verdict; `Ready` / `NotReady(reason)`, with the stated contract that **degraded-but-serving is ready** and a reason is required when it is not
- `IHostDrainSignal` — "has shutdown begun", as a substitutable fact; `HostLifetimeDrainSignal` reads `IHostApplicationLifetime.ApplicationStopping`

**Refuses, and how it says so**

- Nothing at runtime — it is three declarations. Its enforcement is structural: a surface cannot be mounted by the host without implementing all three members, and the host cannot read a surface's internals because the only channel is an untyped dictionary plus a verdict

**Does not own**

- Aggregating verdicts into an HTTP status, and the not-ready reason prefix `"<surface name>: "` → `Platform.Server`'s `/readyz`
- Any surface's readiness keys or their meaning → each surface (`mcpSessions`/`mcpListenStreams`/`mcpLimits`, `fdc3Agents`/`fdc3Limits`)
- The host's own neutral readiness inputs (draining, bus connectivity) → `Platform.Server`

**Gaps and deviations**

- `ContributeReadiness` is called on every `/readyz` request and is contractually required to be cheap and non-blocking, but nothing enforces that
- The dictionary is untyped `object?`, so a surface writing a non-serialisable value fails at response time rather than at compile time
- There is no ordering contract between surfaces beyond DI registration order

**Proven by** — `dotnet/tests/Platform.Server.Tests/ReadinessTests.cs` (the verdicts, including the draining one, which exists as a seam precisely so it can be substituted in a test host).

### Mcp.Core

`dotnet/src/Mcp.Core` — the MCP projection's SDK-free core: the tool catalog, the resource-template
catalog, the durable task store, and per-session log routing. It references `Platform.Core` and never
the reverse. Everything here fails the neutral placement test — a non-MCP front end would not want a
`targetAppId` argument convention, a `resources/templates/list` projection or MCP's eight log
severities — but none of it touches the MCP SDK either, which is what makes it unit-testable.

**Owns**

- `ToolCatalog` (`IToolCatalog`) — `List()` projecting `ProviderGroup`s into `CatalogTool`s (single-provider passthrough, or a merged tool with an injected `targetAppId` enum, merged description and merged icons), and `CallAsync` running peel-target → resolve → elicit → dispatch → unwrap, under the caller's trace context when the request carried one → validate-output
- `ToolCatalog.TargetAppIdArg` (`"targetAppId"`) — the constant that *is* MCP's way of naming a target
- The deferred-result / MCP-tasks decision: a `platform.deferredResult` reply returns its `Immediate` value synchronously unless `taskAugmented` is true, in which case the call is held open on the deferral
- Output-contract enforcement: a result violating the registered `outputSchema` becomes an error result, not a passthrough
- `ResourceTemplateCatalog` (`IResourceTemplateCatalog`) — `resources/templates/list`, level-1 RFC 6570 matching for concrete expansions, template reads and `completion/complete`, all routed through `IInvocationDispatcher` as `request`-binding invocations
- `ResourceTemplateCatalog.MaxCompletionValues = 100` — a `const`, deliberately not an option; MCP fixes it (`schema.ts` `CompleteResult`: *"Must not exceed 100 items"*)
- `ViewCatalog` (`IViewCatalog`) — live views as `ui://mcp-bridge/{appId}/{viewName}` resources: `List()` (ordinal by URI), `Handles(uri)`, and `ReadAsync`, which dispatches a `ViewReadRequest` to the app's `ReadTopic` through `IInvocationDispatcher` and checks the reply is `{ html: string }`
- `McpAppsProtocol` — `ExtensionId` (`io.modelcontextprotocol/ui`), `HtmlMimeType` (`text/html;profile=mcp-app`), `ViewUri(appId, name)` (app id escaped as the authority) and `TryParseViewUri` (exactly two non-empty segments, anything else refused)
- Which tools a client is shown: `ToolCatalog.List(clientRendersViews)` adds `ViewUri`/`Visibility` for a client that renders views, and drops app-only tools (no `model` in `visibility`) for one that does not. `CallAsync(…, clientRendersViews)` refuses an app-only tool to the latter, judged on the RESOLVED provider's declaration
- `InMemoryTaskStore` (`ITaskStore`) — `TaskState` (`Working`/`Completed`/`Failed`/`Cancelled`), `TaskRecord`, per-task cancellation tokens, and the retention sweep bounded by `Bridge:TaskRetentionMs`
- `SessionLogRouter` + `BridgeLogLevel` + `BridgeLogRecord` — the eight RFC 5424 severities as a neutral ascending enum, per-session minimum level, and the `Admits(level, minimum)` filter
- `McpDiagnostics` — `mcpbridge.mcp.sessions.active`, `mcpbridge.mcp.tool.calls`, `mcpbridge.mcp.tool.duration`, span `mcpbridge.mcp.tool_call` (parented to a caller's `traceparent` when one is passed), all created on `BridgeDiagnostics.Meter`

**Refuses, and how it says so**

- Unknown tool → error result: `"unknown tool '<name>' — it may have been unregistered (app closed?)"`
- Ambiguous call the gate could not resolve → `"multiple apps can handle '<name>': <candidates>. Call again with 'targetAppId' set to one of them."`
- Ambiguity pick refused → `"the choice of app for '<name>' was declined, so the call was not made. A client answers this way both when a person refuses and when it cannot put the question to them, and the two are indistinguishable on the wire. Call again with 'targetAppId' set to one of: <candidates>."` — never attributed to "the user", because a client that does not implement elicitation answers identically (measured: the Claude Code desktop app), and every refusal hands back a route that needs no human
- Launch consent refused → `"launching '<app>' was declined, so '<name>' was not run."` plus the same caveat and two ways forward (open it yourself, or target a running app); `AnsweredBy` set
- Named target that cannot handle the tool → `"no app '<target>' can handle tool '<name>'; candidates: …"`
- Arguments failing the schema → `"arguments failed the tool's registered schema: <detail>"`
- Result violating the registered `outputSchema` → `"the app '<app>' answered, but its response violates the tool's registered outputSchema: <detail>"` plus a warning log
- Dispatch `TIMEOUT` → `"the app '<app>' did not answer within <n>s — it may be busy or awaiting user input"`; `DISCONNECTED` → `"the platform bus is currently disconnected; try again shortly"`; anything else → `"<CODE>: <message>"`
- Task-augmented deferral with no decision inside `Bridge:TaskApprovalTimeoutMs` → error result `"… no decision arrived within <n>s, so the task did not complete."`; a genuine `tasks/cancel` trips the handler's own token and rethrows `OperationCanceledException`, so the SDK's tasks filter settles the task `Cancelled`, not `Failed`
- Template read matching no live template → `PlatformBusException(NO_HANDLER, "no live app provides a resource template matching <uri>")`
- Completion for an unknown template or a variable with no completion topic → `CompletionOutcome.Empty` (not an error — the spec-correct "no suggestions")
- Completion whose dispatch failed → logged warning, `CompletionOutcome.Empty` — a **silent** degradation by design, because completion is mid-typing UX
- More than 100 completion values → truncated to 100 with the true `Total` and `HasMore: true`
- `UpdateStatus` on an already-terminal task → returns the existing record unchanged (never revives); `StoreResult` never overwrites a settled task (Completed, Failed or Cancelled), so the first settlement wins — including a `StoreResult` racing a `Cancel`
- A log record below a session's minimum level → **not sent**, silently, per session

- An app-only tool (`visibility` without `model`) called by a client that does not render views → error result `"'<name>' is callable only from an MCP Apps view (visibility: app), and this client did not declare that it renders views (io.modelcontextprotocol/ui)."`. It is given at two points. Before resolution, when no live provider lets the model call the tool, so an ambiguity about a hidden tool is never put to anyone. After resolution, when the RESOLVED provider is app-only, which catches a group where only some desks are. Either way it comes before any consent dialog or dispatch, so the desk never sees the call
- A read of a `ui://` URI no live app declares → `PlatformBusException(NO_HANDLER, "no live app declares a view at <uri>")`; an app that answers a view read without an `html` string → `PlatformBusException(HANDLER_ERROR, "'<app>' answered the read of <uri> without an html string")` plus a warning log

**Does not own**

- Which app answers, targeting rules, ambiguity detection, argument validation → `Platform.Core.ProviderResolver`
- How a human is asked, and how a client's LLM is reached → `IInteractionGate` / `ISamplingBroker` implementations in `Mcp.Server`
- Any SDK type — `CallToolResult`, `Tool`, `McpTaskInfo`, `LoggingLevel` → `Mcp.Server` (`McpSurfaceMap`, `McpTaskStoreAdapter`, `McpLogForwarder`)
- Serving `tasks/get|update|cancel`, and the task lifecycle itself — both belong to the SDK's tasks extension, which reaches this store only through `Mcp.Server`'s `IMcpTaskStore` adapter
- Which protocol revision a client is speaking, and every consequence of it → `Mcp.Server` (`McpSurfaceMap`); this assembly's projection is identical for both eras
- Resolving `task.complete` frames into deferrals → `Platform.Core.ControlPlane`; the catalog only registers and awaits

**Gaps and deviations**

- A merged tool presents through its **primary** provider's view, the same rule as its schema and annotations. Visibility is judged on the resolved provider's declaration, so two desks declaring one tool name with different visibility would list one way and call another
- **`app` visibility is per server, not per app**: the spec scopes it to "the same server connection", and the bridge is one server for every desk, so any desk's view may call any desk's app-only tool. Nothing on the call says which iframe sent it; a desk that must accept only its own view's calls checks in its handler
- The task store is in-memory: a bridge restart loses every pending task, and a client polling `tasks/get` for one gets a not-found. `ITaskStore` is the seam a durable store would replace
- `TaskState` has **no `InputRequired` member**, deliberately: an outstanding question is an extension concept rather than a durable-result one, so the pending `inputRequests` set lives in `Mcp.Server.McpTaskStoreAdapter` and only the terminal states are Core's. A task with outstanding requests still reports `McpTaskStatus.InputRequired` to the client — the adapter decides that, not this assembly
- `ITaskStore.Create` still takes a `sessionId`, which the MCP surface now passes as the empty string: SEP-2663 addresses a task by id alone. Retiring the parameter is deferred with the rest of the session-keyed code
- `ITaskStore.List` is unused by the MCP surface — `tasks/list` does not exist in the tasks extension
- URI-template matching is RFC 6570 **level 1 only** — a single `{variable}` per path segment; query, fragment and exploded variables are out of scope
- The merged-tool surface advertises the *primary* provider's `outputSchema` while validating against the *answering* provider's, so same-named tools across desks must share an output contract or the advertised schema lies
- `mcpbridge.tool` on the two tool-call streams carries the name for a registered tool and `(unknown)` for one that resolved to nothing — decided from the not-found verdict `ToolCatalog` carries out of its single not-found exit (an internal `ToolCallOutcome.UnknownTool`), never from a second registry lookup. The verbatim unknown name stays on the `mcpbridge.mcp.tool_call` span and in a WARNING (`tools/call named {Tool}, which no app registers`) — one line per unknown call, so the metric counts how many unknown calls arrived and the log says which names they tried

**Proven by** — `dotnet/tests/Mcp.Core.Tests` (`ToolCatalogTests`, `ToolCatalogElicitationTests`, `ResourceTemplateCatalogTests`, `ViewCatalogTests`, `TaskStoreTests`, `SessionLogRouterTests`, `McpDiagnosticsTests`).

### Mcp.Server

`dotnet/src/Mcp.Server` — the MCP front end as a server library: `AddMcpSurface()`, the fully dynamic
MCP server, the `/mcp` streamable-HTTP endpoint, the per-session lifecycle, the `subscriptions/listen`
streams that stand in for a session in the modern era, and every place an official MCP SDK type is named. It sits above both cores because it is the only assembly allowed to see the
SDK; everything below states its needs through seams (`ISamplingBroker`, `IInteractionGate`,
`ITaskStore`) that this library implements or adapts. It is **dual-era**: `/mcp` serves 2025-11-25
clients as sessions and 2026-07-28 clients statelessly per request
(`HttpServerSessionMode.StatefulForInitializeClients`, SDK 2.3.0 + `ModelContextProtocol.Extensions.Tasks`),
from one handler set. Every surface that only one era can reach is labelled in the source — `[MCP 2025-11-25]` for the session-only survivors, `[MCP 2026-07-28]` for the listen stream.

**Owns**

- `AddMcpSurface()` — registers `McpDiagnostics`, `IToolCatalog`, `IResourceTemplateCatalog`, `ITaskStore`, `McpTaskStoreAdapter`, `ISamplingBroker`, `McpSessionRegistry`, `McpListenStreams`, `BridgeNotifier`, `McpLogForwarder`, the SDK server, `McpSurfaceWorker` and the `IProtocolSurface`
- **API keys on `/mcp`** (`[MCP 2026-07-28]`, a labelled deviation from the authorization page's OAuth SHOULD; `Bridge:McpAuth=ApiKey`, required with `Transport=openfin` and refused elsewhere; `None` on the dev hub): the `McpApiKey` authentication scheme (`McpApiKeyAuthentication.cs`: reads `Authorization: Bearer <key>`, sets `NameIdentifier` = key id plus `mcp.key.label`/`mcp.key.scope`, so the SDK binds a 2025-11-25 session to its key), the `IApiKeyVerifier` seam with the provider-backed `BusApiKeyVerifier` (`McpApiKeyVerifier.cs`: SHA-256 of the key → `kernel.query.apiKeyVerify` on `platform/kernel/query`; caches 30 s valid / 5 s invalid, never caches "unavailable"; drops a key's entries on the `kernel.apiKeyRevoked` push and everything on reconnect; an epoch keeps a verdict that was in flight during a revocation out of the cache), and the read-key scope gate (`McpScopeGate.cs`, applied again in the call handler, over `CatalogTool.ReadOnlyEverywhere`: every live provider annotates the name read-only and no latent could answer it). All of it runs inside the `/mcp` wrapper **after** the Origin check
- Revocation closes what is open: `BusApiKeyVerifier` also implements `IApiKeyRevocations` and raises `Revoked(keyId)` on each push; `McpSurfaceWorker` subscribes in `StartAsync` when keys are on (so before the bus connects and before any keyed request) and calls `McpSessionRegistry.CloseKey` (sessions record their key id; each leaves the registry at once, its run is cancelled through a linked token, its open GET streams are aborted, and the key is remembered so a session added after the revocation is closed on arrival) and `McpListenStreams.CloseKey` (streams record their key id and end with the tagged empty result). The sampling broker reads the registry, so it can never pick a revoked key's session
- Per-key narration: `McpLogForwarder` sends a caller's tool dispatch/completion, launch stages and resource (un)subscriptions only to sessions of the caller's key (`SessionsOf`); with keys off, to every session; registry lifecycle stays broadcast
- Task ownership (`McpTaskStoreAdapter` + `GuardTaskCancel`): a task records the creating key's id as its Core `Owner`, and `tasks/get`/`tasks/update`/`tasks/cancel` from any other key — or from no key while keys are on — are answered exactly as for an unknown id. The adapter is the one HTTP-aware piece (`IHttpContextAccessor`)
- `McpProtocolSurface` — maps `/mcp`; contributes `mcpAuth` (`ApiKey` or `None`, as running), `mcpSessions` (real sessions only — a stateless modern client is never counted), `mcpListenStreams` (the modern era's own long-lived thing, counted beside it; a 2026-07-28 client that only calls tools is in neither) and `mcpLimits` (`defaultToolTimeoutMs`, `snapshotTimeoutMs`, `samplingTimeoutMs`, `defaultSamplingMaxTokens`, `taskApprovalTimeoutMs`, `taskRetentionMs`, `taskPollIntervalMs`, `progressThrottleMs`, `logLevel`, `maxCompletionValues (spec-fixed)`); **always returns `SurfaceReadiness.Ready`**
- The dynamic handler set — `WithListToolsHandler`, `WithCallToolHandler`, `WithListResourcesHandler`, `WithListResourceTemplatesHandler`, `WithReadResourceHandler`, `WithCompleteHandler`, `WithSubscribeToResourcesHandler`, `WithUnsubscribeFromResourcesHandler`, `WithSetLoggingLevelHandler`, `WithSubscriptionsListenHandler` — every one reads the live registry rather than attribute-discovered static tools; `WithSubscribeToResourcesHandler`/`WithUnsubscribeFromResourcesHandler`/`WithSetLoggingLevelHandler` are `[MCP 2025-11-25]` and `WithSubscriptionsListenHandler` is `[MCP 2026-07-28]`
- `RunSessionHandler` — runs once per session for `initialize` clients and **once per request** for 2026-07-28 clients; a per-request run has no `SessionId` and returns early, so no phantom session enters `McpSessionRegistry`, `McpLogForwarder` or `IResourceCoordinator`
- Declared server capabilities: `Tools { ListChanged = true }`, `Resources { Subscribe = true, ListChanged = true }`, `Completions`, `Logging`, `Extensions["io.modelcontextprotocol/ui"] = {}` (MCP Apps, both eras), plus the tasks extension (advertised by the SDK's `WithTasks(store)` into the same map). A `PostConfigure` then strips the extension's `taskId` routing parameter from `tasks/get`, `tasks/update` and `tasks/cancel`, so they no longer demand an `Mcp-Name` header the 2026-07-28 transport page does not require for them (`AcceptTasksWithoutMcpName`)
- `McpSurfaceMap` — the only mapping of our wire records onto SDK types (`IconDefinition` → `Icon` with the single size descriptor promoted to a one-element list; `ToolAnnotations` → SDK `ToolAnnotations`) **and the only place "which era is this client?" is answered**: `IsModern` (over `McpServer.NegotiatedProtocolVersion`), `ToStructuredContent` (objects only for a session, any JSON value from 2026-07-28 per SEP-2106), `DeclaresTasksExtension` (per-request `_meta` opt-in), `TraceContextOf` (locates W3C `traceparent`/`tracestate` in `_meta` and parses them through `Platform.Core.Diagnostics.TraceContext`, malformed = absent, parenting the tool-call span), `LiveSurfaceTtl` (`ttlMs: 0` on every cacheable result)
- MCP Apps on the wire, all in `McpSurfaceMap`: `RendersViews` (the spec's `mimeTypes.includes("text/html;profile=mcp-app")` check over the **request-scoped** `ClientCapabilities`, which is one code path for a session's `initialize` and a modern request's `_meta`), `ToToolUiMeta` (`_meta.ui.resourceUri` / `visibility`, nested form only), `ToViewUiMeta` (`_meta.ui.csp` / `permissions` as an object of empty objects / `prefersBorder`, written on both the listing and the read content, absent members omitted), and `ScopeFor` (`private` for a list that differs by caller). Written by hand from the vendored spec: `ModelContextProtocol.Extensions.Apps` is **not referenced**, because 2.2.0 and 2.3.0 serialize `baseUris` and `allow: string[]` where the spec says `baseUriDomains` and an object
- `McpSessionRegistry` — live `McpServer`s with a monotonic connect sequence, so "most recently connected" is answerable, and the API key id each was opened under (`KeyOf`, `SessionsOf`, `CloseKey`, `TrackStream` for a session's open GET)
- `McpListenStreams` / `McpListenStream` / `McpListenHandler` (`McpListenStreams.cs`) — `[MCP 2026-07-28]` the open `subscriptions/listen` streams and the one way to send on them. Per stream: a minted subscriber key (never the request id, which two clients may both use as `1`), the request's `RequestId` as the subscription id, the per-request `McpServer` that is the address, the **granted** filter, and an acknowledgement gate every other send awaits. The handler grants `toolsListChanged`/`resourcesListChanged` when asked plus the `resourceSubscriptions` a live app actually provides, subscribes those in `IResourceCoordinator` under the stream key, writes `notifications/subscriptions/acknowledged` first, holds the request open until the client closes it or the host stops, and on the way out removes the stream and calls `DropSubscriber`. Every frame — the ack, each notification, and the shutdown response — carries `_meta[io.modelcontextprotocol/subscriptionId]`. `WithSubscriptionsListenHandler` is a **full replacement** for the SDK's built-in, deliberately: the SDK's resource subscriptions are an unimplemented TODO in 2.3.0, its list-change routing is keyed to a per-request server instance only a custom handler reaches, and it drops the `listChanged` capability flags for modern clients
- `McpSamplingBroker` (`ISamplingBroker`) — `[MCP 2025-11-25]`, file-scoped MCP9005 suppression: capability-gated session selection + `McpServer.SampleAsync`; the `maxTokens` fallback to `Bridge:DefaultSamplingMaxTokens`
- `McpElicitationGate` (`IInteractionGate`) — the MRTR mapping (SEP-2322) for one `tools/call`: answers from the retry's `inputResponses`, else throws Core's `InteractionRequiredException`, which the call handler converts with `InputRequest.ForElicitation(...)`. SEP-1330 `TitledSingleSelectEnumSchema` for the ambiguity pick, an empty schema for a confirmation. Gate condition is `IsMrtrSupported && ClientCanElicit`, the capability read from `McpServer.ClientCapabilities` for a session and from `_meta`'s `io.modelcontextprotocol/clientCapabilities` for a modern request. Carries prior rounds' answers as plain-JSON `requestState` and answers from the union
- `McpTaskStoreAdapter` (`IMcpTaskStore`) — the only place SDK task types meet the Core store: `CreateTaskAsync`/`GetTaskAsync`/`SetCompletedAsync`/`SetFailedAsync`/`SetCancelledAsync`/`SetInputRequestsAsync`/`ResolveInputRequestsAsync` + `InputResponseReceived`; `TaskRecord` → `McpTaskInfo`; advertises `Bridge:TaskRetentionMs` as the task's `ttlMs`; holds the extension's pending `inputRequests`, which Core's `TaskState` has no member for. The task **lifecycle** is not owned here — `WithTasks(store)` installs the SDK's alternate-result call-tool filter, which augments even this dynamic handler
- `BridgeNotifier` — one event, **two audiences**: registry/launch-directory changes → `tools/list_changed` + `resources/list_changed` unsolicited to every session, and to each listen stream only the kinds that stream was granted; channel data → `notifications/resources/updated` to whichever subscribers `IResourceCoordinator.SubscribersFor(uri)` names, resolved to a session or a stream by which registry holds the key (a key in neither is a subscriber that has already gone)
- `McpLogForwarder` — the SDK adapter over `SessionLogRouter`; logger names `bridge.registry`, `bridge.tools`, `bridge.resources`, `bridge.launch`, `bridge.session`
- `McpProgressRelay` — two independent lenses on `InvocationProgress`: `notifications/progress` (only with a client `progressToken`, throttled by `Bridge:ProgressThrottleMs`) and the log channel (always)
- `McpSurfaceWorker` — attaches the notifier and log forwarder in an overridden `StartAsync` (before the bus starts), then owns the task-retention sweep in `ExecuteAsync`. It must be `StartAsync`: since .NET 10 `BackgroundService.StartAsync` hands the whole of `ExecuteAsync` to `Task.Run` and returns at once, so only work done inside `StartAsync` is bound by hosted-service registration order (`StartOrderTests`)

**Refuses, and how it says so**

- A client that did not declare the elicitation capability, in either era → both gate methods return `Unsupported` **without touching the wire** (no round trip is spent), and the catalog silently takes its non-interactive path (fail-fast on ambiguity, automatic launch). `IsMrtrSupported` alone is not enough: it says the client will retry, not that it can ask a human
- Elicitation `accept` with a missing/blank/non-string pick field → treated as `Declined`; `decline` and `cancel` are both "do not proceed". A picked id is never trusted from `requestState` — it is re-resolved against live candidates, so a stale or invented target fails resolution rather than routing. A malformed `requestState` blob is read as "no prior answers" rather than failing the call
- `resources/subscribe` / `resources/unsubscribe` / `logging/setLevel` from a **2026-07-28 client** → refused by the SDK *before* the bridge's handler runs: HTTP 404 carrying JSON-RPC `-32601`, `"Method 'resources/subscribe' is not available on protocol version '2026-07-28'"`. The bridge never learns the client asked, so the providing desk is never told it has a listener. The modern route to the same thing is naming the URI in a `subscriptions/listen` filter
- A `subscriptions/listen` filter asking for `promptsListChanged` → the key is **omitted from the acknowledgement**, never granted and never sent: this server has no prompts to change. Same for any kind the bridge has no source for — the stream opens regardless, and the acknowledgement is where a client discovers the difference
- A `resourceSubscriptions` URI no live app provides → that URI alone is **left out of the acknowledgement**; the coordinator's `NO_HANDLER` is logged at Information and swallowed, the honoured URIs stay subscribed, and the stream opens. A client that asked for two and was granted one is subscribed to one, not to nothing
- A notification of a kind a stream did **not** ask for → never sent, in either direction: "The server **MUST NOT** send notification types the client has not explicitly requested". A stream that asked only for `resourceSubscriptions` receives no `*_list_changed` at all
- A frame that would race ahead of the acknowledgement → **parked, not dropped**: every send awaits the stream's `Acknowledged` gate, so an update landing between `Subscribe` and the ack still arrives, and arrives second
- A listen stream whose client vanishes → cancellation ends the hold, the stream is removed and `DropSubscriber` releases every resource it held (→0 stops the desk's producer). No unsubscribe is ever sent by a dying agent, so this is the normal end of a stream, not the exceptional one. The graceful-closure response has nobody to write to and is dropped by the SDK
- No connected **session** declared the `sampling` capability → `SamplingOutcome.NoCapableClient` (a result, never a throw), which the coordinator turns into `NO_HANDLER`. A modern client is never a candidate, so a desktop with only modern clients attached always gets this answer
- A `tools/call` from a client that did not declare the tasks extension on that request → the ordinary synchronous result; the bridge never returns an unsolicited task handle, though SEP-2663 permits it
- `resources/read` of a URI no live app serves (`NO_HANDLER`: nobody provides it, or its provider is offline) → JSON-RPC `-32602` (Invalid Params) to a 2026-07-28 client and `-32002` (Resource not found) to a 2025-11-25 session, chosen in `McpSurfaceMap.ReadFailure`; every other read failure → `-32603`. The message is `CODE: message`
- `resources/subscribe` failing in the core → re-thrown as `McpException($"{code}: {message}")`
- `/mcp` request with an `Origin` not in `Bridge:McpAllowedOrigins` → `403`, body `origin not allowed`, a warning log naming the origin; checked on every endpoint `MapMcp` produces (POST, and the GET and DELETE of an initialize session). An absent `Origin` is admitted. Checked **before** the API key, so a disallowed browser origin is a 403 even with no key
- With `Bridge:McpAuth=ApiKey`, on every `/mcp` endpoint: no Bearer credentials → `401`, `WWW-Authenticate: Bearer`; a key the provider does not know (or an empty Bearer token) → `401`, `WWW-Authenticate: Bearer error="invalid_token"`, a warning log with the remote address (never the key); the provider cannot be asked (bus down, no answer within 3 s, `NO_HANDLER`, a malformed answer) → **`503`, `Retry-After: 5`**, no challenge, never a 401. No challenge carries `resource_metadata`
- A `read` key's `tools/call` of anything but a name every live provider annotates `readOnlyHint: true` with no launchable candidate — a write tool, a name one provider of which writes (even with `targetAppId` naming a read-only one), a name a latent could answer, and a name nobody provides — → `403`, `WWW-Authenticate: Bearer error="insufficient_scope", scope="read-write"`, decided from the JSON-RPC body before the SDK reads it; the call handler re-applies the rule and throws JSON-RPC `-32600` `insufficient_scope: …` for anything that got past the body read. A `read` key's `tools/list` silently omits every other tool
- A 2025-11-25 session's request carrying a different key from the one that initialized it → the SDK's own `403` "the currently authenticated user does not match the user who initiated the session"
- `tasks/get` for another key's task → the extension's `-32602` `Unknown task: '<id>'`, identical to an id never issued; `tasks/update` and `tasks/cancel` for one → the empty acknowledgement an unknown id gets, with the owner's task untouched (the cancel's `taskId` is swapped for one that names no task before the extension's handler runs, because that handler trips the task's token whatever the store says)
- A `completion/complete` whose `ref` is not a `ResourceTemplateReference`, or that carries no argument → an empty `CompleteResult` (there are no promptable completions)
- Structured content that is not a JSON **object**, answering a **2025-11-25 session** → `StructuredContent` is left null and the value reaches the agent only through the text block; that revision types the field as an object and strict clients reject anything else. A 2026-07-28 request gets it through unchanged (SEP-2106)
- `tasks/get`/`tasks/cancel` for an unknown task → the SDK's own not-found answer against our store (`GetTaskAsync` returns null); `SetCancelledAsync` reports `false` for a task that does not exist or is already terminal, read **before** the transition rather than from the record it produces
- A notification to a dead or stalled session → **fire-and-forget, swallowed**: `BridgeNotifier` logs a warning, `McpLogForwarder` and `McpProgressRelay` log at Debug. Nothing is ever queued for a gone client
- A progress frame inside the throttle window → **dropped, never queued**; progress is advisory and monotonic because the upstream owns the counter
- A log record below the session's level → not sent (the filter is `SessionLogRouter`'s)

**Does not own**

- Per-envelope hot-path narration — the MCP logging channel covers **lifecycle only**, by design; a line per bus message would swamp both wire and client
- **The task lifecycle** — creating the task, returning the handle, running the call in the background under a cancellable token, settling the store → the SDK's tasks extension, installed by `WithTasks(store)`. This library owns only the store adapter and the per-request opt-in read
- **The SSE framing, cancellation signal and response-stream routing of a listen stream** → the SDK's HTTP transport. This library owns what the stream *carries* — the grant, the ordering, the tag, the demand — and holds the request open; the transport owns the socket and turns the client's close into the cancellation token the handler waits on
- **Protocol-version negotiation and era selection** → the SDK's transport. This library reads the outcome (`NegotiatedProtocolVersion`, `SessionId`, per-request `_meta`); it never decides it
- The `sampling.createMessage` bus leg and its deadline → `Platform.Core.SamplingCoordinator`
- Resolving deferrals from `task.complete` → `Platform.Core.ControlPlane`
- `IResourceCoordinator`, `IProviderResolver`, `IInvocationDispatcher`, `IControlPlane` instances → registered by the host; this library only resolves them
- The FDC3 surface, in any respect — the two server libraries never reference each other

**Gaps and deviations**

- **API keys are not OAuth.** The authorization page says an HTTP implementation "SHOULD conform" (OAuth 2.1); a key the user pastes in has no authorization server, no protected-resource metadata and no audience, so this is a labelled deviation, not conformance. A `read` key is only as strict as the apps' own `readOnlyHint` annotations, and nothing binds a key to the process that presents it yet (TASKS.md, Brief 6b). With one scheme registered, ASP.NET makes it the default, so the host's authentication middleware runs it on every request too; it does nothing without a Bearer header or under `McpAuth=None`. A tool call already in flight under a revoked key is left to finish; only standing channels are closed
- **No CORS on `/mcp`.** Listing a browser origin in `Bridge:McpAllowedOrigins` gets it past the `Origin` check, but the bridge sends no CORS headers, so an ordinary browser's preflight for a JSON POST fails and the call never reaches the endpoint. A browser-hosted client has to go through a proxy (MCP Inspector's own proxy is one).
- **MCP Apps is implemented, not demonstrated**: no rendering host (Claude Desktop, claude.ai, MCPJam) has been driven against it, and the demo desks register no view yet. Reads of a `ui://` URI are not capability-gated (only listings are), and the FDC3 surface ignores views and visibility
- Sampling is **text-only**: `CreateMessageRequestParams.Tools`/`ToolChoice` exist in the SDK and are deliberately never populated (SEP-1577 gap)
- **A 2026-07-28 client is told nothing it did not ask to be told.** There is no unsolicited channel to a stateless request, so list changes and resource updates reach a modern client only while it holds a `subscriptions/listen` stream, and only for the kinds in its filter. A client that opens no stream sees changes by refetching (`ttlMs: 0` says it may). This is the revision's design rather than a shortfall here, but it is the behavioural difference an operator is most likely to trip over
- **A 2026-07-28 client gets no log channel, by decision** — `logging/setLevel` is removed by that revision, and the per-request `io.modelcontextprotocol/logLevel` lens is deliberately not built because it belongs to the Deprecated Logging feature ("New implementations **SHOULD NOT** adopt it", `server/utilities/logging.mdx`); the bridge's metrics and spans are the migration path, and a `traceparent` in `_meta` joins the caller's trace. Decision note: ARCHITECTURE "Progress narration and the MCP logging channel"
- **`baggage` in `_meta` is not read** — `traceparent`/`tracestate` are (`McpSurfaceMap.TraceContextOf` parents the tool-call span, SEP-414); W3C Baggage has no consumer in the bridge, so it is passed over rather than parsed and dropped
- **`ITaskStore.Create` receives an empty session id.** SEP-2663 addresses a task by id alone and `IMcpTaskStore` has no session parameter, so the adapter writes `""` rather than inventing one. Retiring the Core parameter is a phase 3 tidy-up, deliberately deferred with the rest of the session-keyed code
- **A task-augmented call that also needs the human does not work, and the SDK is where it stops.** The extension surfaces `inputRequests` on `tasks/get` and takes answers via `tasks/update`, and `McpTaskStoreAdapter` implements that contract (`SetInputRequestsAsync`, `ResolveInputRequestsAsync`, `InputResponseReceived`, `McpTaskStatus.InputRequired` outranking `Working`) — but SDK 2.3.0 does not compose the two: the client gets a task handle that fails at once, before any desk is raised, with error `-32600`, `"MRTR and tasks cannot be composed via [McpServerTool] yet"` (measured in a live kernel-topology run on 2.2.0; on 2.3.0 the refusal is still in the extension's source, `McpTasksBuilderExtensions.cs`, and still pinned by `McpModernEraTests.A_task_augmented_call_that_would_need_the_human_is_refused_by_the_SDK_rather_than_hung`). The practical consequence is topology-shaped: in the **kernel** topology `create-fx-order` always has two candidates, so an unnamed target is an ambiguity and every task call there must pass `targetAppId`. Our half of the contract stays implemented-and-unproven until the SDK lifts the restriction
- Sampling has **no 2026-07-28 form at all**, and this is a bound rather than a backlog item: a desk-initiated ask has no client request to ride, and a stateless client is never a selectable session. It ends when the last session-holding client does
- The MCP surface can never report not-ready: zero connected sessions is its normal state, and an empty registry is an honest empty `tools/list`
- `McpProgressRelay` narrows our `double` progress to the SDK's `float` (lossless in practice, since the counter is a small monotonic integer)

**Proven by** — `dotnet/tests/Mcp.Core.Tests` for the projection behaviour behind it; `dotnet/tests/Platform.Server.Tests/Mcp*Tests.cs` for the SDK-facing classes, driven by the SDK's own `McpClient` over streamable HTTP against the assembled host with a fake app seated on the in-process bus (tools, validation, resources and subscriptions, templates and completions, MCP Apps views in both eras, logging, elicitation, tasks, sampling). **Both eras are gated:** `McpHarness.ConnectClientAsync` pins `ProtocolVersion = "2025-11-25"` for `McpToolTests`/`McpResourceTests`/`McpInteractionTests`, and `McpHarness.ConnectModernClientAsync` leaves it null for `McpModernEraTests`, which asserts every behaviour meant to be identical a second time against the same composition root (127 tests in the project, none skipped). The listen stream has no SDK client API, so its seven tests — acknowledgement contents, resource updates and the desk's demand, kinds never asked for, an unknown URI, sessions and streams sharing one count, the `listChanged` flags surviving for a modern client, and graceful closure on shutdown — drive the raw-wire `ListenStream` in `McpHarness.cs`. `dotnet/tests/Platform.Server.Tests/ReadinessTests.cs` for the `mcpSessions`/`mcpListenStreams`/`mcpLimits` contribution. API keys: `McpApiKeyTests` (every 401/403/503 with its header, Origin first, both eras, the session bound to its key, the read scope's list and 403 incl. disagreeing and latent providers, task ownership, revocation closing sessions, listen streams and sampling's choice, per-key log narration, the startup subscription, the startup refusal on the dev hub, the span tag and `mcpAuth`, and the shipped verifier against a fake provider on the dev bus, revocation push included) and `BusApiKeyVerifierTests` (the cache's lifetimes, the push, reconnect, the in-flight race, disposal).

### Fdc3.Core

`dotnet/src/Fdc3.Core` — the FDC3 Desktop Agent Bridging projection: the connection state machine,
agent naming, per-agent quotas, the spec-shaped records, the frame codec, the error vocabulary, the
standard context schemas, the intent catalog and router, the peer broker, the loop guard, and the
container-origin remote-intent path. It references `Platform.Core` and **only** `Platform.Core` — the sibling of `Mcp.Core`, never a
consumer of it. Bridging is `@experimental`, so every spec-shaped type lives inside this assembly and
nothing outside may depend on a bridging message shape.

**Owns**

- `AgentSession` — one connected agent: `AgentConnectionState` (`Connecting → Authenticating → Active ⇄ Degraded → Draining → Closed`, with `Rejected` reachable only pre-`Active`), one bounded outbound channel drained by one pump task, `TrySend` (which **draws the liveness verdict itself**), `MarkSeen`, `TryRecoverDrainedQueue`, `AwaitResponses`/`TryRouteResponse`/`FailAllPending`, `DrainAsync`
- `AgentSessionRegistry` (`IAgentSessionRegistry`, `IAgentPeers`) — the Bridge Connection Protocol: `hello` on accept (the bridge speaks first), handshake → auth → name → channel merge → `connectedAgentsUpdate`, all under one `_connectionGate` per the spec's atomicity requirement; the sweep; bulk teardown with a public departure broadcast; `ActivePeersExcept` / `ByAssignedName`
- `AgentNames` — `Sanitize` (ASCII alphanumeric + `-_.`, max 64, fallback `"agent"`), `Assign` (derive `-2`…`-99` or refuse), `QualifyRemoteAppId` / `IsRemote` / `RemotePrefix = "ext:"`
- `AgentQuota` + `QuotaRejection` (`None`/`InFlight`/`Rate`) — per-**session** admission control: a fixed one-second rate window tested first, then the in-flight ceiling; an `IDisposable` lease with a generation counter so a teardown-racing release cannot decrement past zero
- `AgentRequestLedger` — the request ids one session currently has in flight, so a repeat is not dispatched twice. The window is "in flight" because `spec.md:788` ends the bridge's retention obligation at *"until the request is fully resolved"*; needs no size bound of its own, since ids are recorded only after quota admission and so cannot outnumber the in-flight ceiling
- `UnsupportedExchanges` (`Protocol/`) — the three Request/Response exchanges refused rather than implemented (`open`, `findInstances`, `getAppMetadata`), their response types read from the schemas' own `const` values, and the `bridgeErrorResponse` that refuses them. The Request-only exchanges are deliberately absent from the map: with no response frame defined, answering would be the invention
- `IAgentAuthenticator` + `DevOpenAgentAuthenticator` — the auth seam, its `CanVerify` property, and the **fail-closed** default
- `IAgentChannel` + `AgentCloseReason` (`Normal`, `ProtocolError`, `FrameTooLarge`, `Unauthorized`, `Unresponsive`) — the transport seam, deliberately free of `System.Net.WebSockets`
- `scripts/capture-wire-examples.mjs` (`npm run capture:wire [-- --check]`) — drives a running bridge with two raw agents and the real fx-trader desk, writes every frame both directions to `docs/wire-capture.json`, and in `--check` mode fails if a JSON example in `docs/FDC3-WIRE-SPEC.md` shows a member the bridge never sent. **Owns the provenance of that document's examples**; does not validate values (uuids and timestamps vary) or `you → bridge` examples (inputs, covered by the suites). Needs the dev-hub bridge and a freshly loaded desk — it warns when a raise captured an error arm instead of a result
- `OriginPolicy` is **not** owned here: the rule is `Platform.Core.Admission.OriginPolicy` (shared with `/mcp`), and this library supplies its list, `Fdc3:AllowedOrigins`. **Empty (the default) admits no browser origin**; an absent `Origin` (a native agent) is always admitted, so the safe default never costs a local desk its connection
- `Fdc3BridgeOptions` (section `Fdc3`) — `Enabled`, `BridgeVersion`, `SupportedFdc3Versions` (`["2.2"]`, **configuration-only — the record carries no default, because `ConfigurationBinder` appends to a pre-populated collection instead of replacing it**), `AuthRequired`, `AllowedOrigins` (empty = no browser origin admitted; native agents send no `Origin` and are unaffected), `ContainerAgentName` (`openfin-container`), `DuplicateNamePolicy` (`derive`|`reject`), `InboundSchemaCheck` (`off`|`warn`|`refuse`, default `warn`), `HandshakeTimeoutMs` 10 000, `AgentTtlMs` 60 000, `DegradedGraceMs` 30 000, `SweepIntervalMs`, `OutboundQueueDepth` 256, `MaxFrameBytes` 1 MiB, `MaxInFlightRequestsPerAgent` 64, `MaxRequestsPerSecondPerAgent` 200, `DrainTimeoutMs` 2 000, `PeerRequestTimeoutMs` 1 500, `ForwardRaiseTimeoutMs` 60 000
- `BridgingFrameCodec` + `FrameRejection` (`TooLarge`, `NotJson`, `NotAnObject`, `MissingType`, `MissingPayload`, `MissingMeta`, `PayloadMismatch`) — envelope-shape validation with **no escaping exceptions** and no trailing content after the JSON value
- `Fdc3Json` — the FDC3 wire's own `JsonSerializerOptions` (separate from `PlatformJson` on purpose) and `TryBind<T>`, the only sanctioned way to bind an untrusted payload (a missing `required` member **throws** in System.Text.Json, so a `null` check is not coverage)
- `ResponseErrorDetail` — the closed 24-member FDC3 error vocabulary as a type with a private constructor, `From`/`TryFrom`/`FromPeer`, and a `JsonConverter` that refuses a non-member in **both** directions. It types both `payload.error` and every item of `meta.errorDetails`
- `ResolveError` / `ResultError` / `BridgingError` — the literal constants; `Fdc3ErrorMap` — the **phase-split** mapping from a `ProviderResolution` or a `PlatformBusException` to a literal
- Spec-shaped records: `ConnectionStepTypes` + `HelloMessage`/`HandshakeMessage`/`AuthenticationFailedMessage`/`ConnectedAgentsUpdateMessage`; `AgentRequestMessage`/`BridgeRequestMessage`/`AgentResponseMessage`/`BridgeResponseMessage`/`AgentErrorResponseMessage`/`BridgeErrorResponseMessage` and their metas; `AppIdentifier`, `DesktopAgentIdentifier`, `BridgeParticipantIdentifier`, `DesktopAgentImplementationMetadata`; `IntentMessageTypes`, `AppIntent`, `AppMetadata`, `IntentMetadata`, `IntentResolution`, `IntentResult`
- `ChannelsState.Snapshot` — step 5's merge ("existing state takes precedence"; unknown context types appended, never reordered) and step 7's discard when the last agent leaves
- `ContextSchemaCatalog` — the FDC3 **standard context schemas**, embedded from `spec/fdc3/v2.2.3/packages/fdc3-context/schemas/context/` (plus `api/api.schema.json`, which `action.schema.json` references) and evaluated through `Platform.Core`'s `SchemaCheck`. `Validate(context)` → null or a detail; `IsStandardType`; `StandardTypes`. Cross-file `$ref`s resolve out of a **private** registry whose `Fetch` refuses the network, and the constructor **throws** if the resources are absent, so `AddFdc3Surface`'s eager construction makes a schema-less deployment a startup failure rather than a silent no-op. Indexes the one embedded set, `Fdc3SpecSchemas.Embedded` (`context/`, `api/` and `bridging/` directories of the vendored tree, keyed `directory/file`), loaded through `SpecSchemaSet` after `Fdc3SchemaDialect` has rewritten the three draft-07 constructs a 2020-12 evaluator cannot honour
- `BridgingSchemaCatalog` — the **Desktop Agent Bridging message set** as a validator for both directions of the socket: `Validate(frame, FrameDirection)` holds a frame to the `*Agent*` or `*Bridge*` schema for its `type` (never the wrong twin), asserts `format: date-time`, and re-closes the identity nodes the dialect rewrite opens. Its `type` → schema maps are written by hand so that an unmapped `type` is a finding. Constructed eagerly and evaluates every mapped schema once, so no receive loop or send pump ever pays the build. Applied warn-only to every inbound frame (`Fdc3:InboundSchemaCheck`, counter `mcpbridge.fdc3.inbound.schema_violations`) through `InboundSchemaReporter` — a clone onto a bounded drop-oldest queue on the receive loop, one background consumer evaluating, dropped reports counted on the next warning — to every outbound frame in the test double, and on demand behind `POST /fdc3/validate`. Refuses only under `Fdc3:InboundSchemaCheck=refuse` (`SchemaRefusals`: `MalformedMessage` on the exchange's own response type, or on the generic `bridgeErrorResponse` typed as the request for a Request-only exchange, per spec.md's "Handling Malformed Messages"; a uuid-less request is dropped; a bad `handshake` closes; responses left to their waiter) — the default is `warn`, and `Fdc3BridgeOptions.InboundSchemaCheck` says why
- `IntentCatalog` (`IIntentCatalog`) — the FDC3 projection over the same `IProviderResolver` + `IInvocationDispatcher` the MCP surface uses: `FindIntent`, `FindIntentsByContext`, `RaiseAsync` returning `RaiseOutcome.Accepted`/`Failed`. The `type`-strip-then-restamp symmetry that makes an FDC3 raise byte-identical to an MCP `tools/call`, and the two ordered context gates (standard schema, then the target's `inputSchema`). A raise at a **launch target** reads the launched app's provider back only after its dispatch answers, matched by intent across every group that declares it (a launched app may register the intent under its own tool name) and waiting up to 2 s, on an injected clock, for the registry to catch up, because both the instance id the resolution names and the binding that decides the Channel arm exist only once the launch lands. If it never appears, the answer names the app id and is shaped without a binding, never with a channel minted for an instance no lookup would find
- `IntentRequestRouter` (`IIntentRequestRouter`) — the socket-origin wire face: quota admission, clone-then-background, destination routing (`meta.destination.desktopAgent` first, `payload.app.desktopAgent` as fallback; `RouteDiscovery` turns a destination into "the container alone", "one named peer alone" or a refusal), local raise vs. forward, `SocketRelay` writing both spec phases back down the origin socket, `SendCollated`/`SendRaw`/`SendError`
- `PeerIntentBroker` (`IPeerIntentBroker`) + `PeerAsk` + `IRaiseRelay` + `IntentCollation` — one fan-out and one forwarded-raise implementation shared by both origins; `Stamp` (the bridge, not the peer, adds `desktopAgent`)
- `RaiseLoopGuard` (`IRaiseLoopGuard`) — the in-process re-entrancy guard keyed on the **(agent, app) pair**, counted so concurrent raises of the same pair do not clear each other
- `RemoteIntentGateway` (`IRemoteIntentGateway`) + `RemoteIntentCoordinator` (`IRemoteIntentCoordinator`) — the container-origin direction over `platform/fdc3/remote`, answered in every topology and with bridging on or off (`Fdc3RemoteIntentWorker` attaches in its start call; the provider's broker waits on its own deadlines, so silence would stall container discovery); a request whose envelope source app id is not `Bridge:KernelAppId` is refused `UNAUTHORIZED` — a claim, where the transport does not attest, the same trust anchor and limit as delegated registration; `CollectingRelay` accumulating both phases into one bus response; the coordinator hands the gateway the envelope's trace context (`TraceContext.Of`) so the raise and fan-out spans continue the container's trace
- `Fdc3RemoteTopics.Remote` and `.RemoteChannel`, `RemoteIntentMessageTypes` (`fdc3.remote.findIntent` / `…findIntentsByContext` / `…raiseIntent` / `…channelEvent`), `RemoteRaisePhase` (`resolution`/`result`), and the request/response records including `route`, `source`, `errorDetail` and `errorPhase`
- `RemoteChannelEvents` (`addContextListener`/`unsubscribe`/`disconnect`), `RemoteChannelEventRequest` (the pair `channelId` + `desktopAgent`, plus a required-and-nullable `contextType`), `RemoteChannelEventAck` (`Ok`/`Refused`), `RemoteChannelInboundTypes` and `RemoteChannelBroadcastMessage` / `RemoteChannelClosedMessage` — the container-as-holder leg of a remote result channel. Three "Request only" spec exchanges collapsed into one message with an `event` member, **and answered**, because our own link has somewhere to put a refusal and the spec's frames do not
- `ResultChannelRegistry` (`IResultChannelRegistry`) — the **`Channel` arm of `IntentResult`** and the state the spec requires for it (*"the `AppIdentifier` with `desktopAgent` field MUST be tracked against the private channel's id"*), which must be bridge-side because `Channel` is `{ id, type }` and `additionalProperties: false`. `MintForContainerApp` (one `pc-<guid>` per raise, so two consumers of one stream are private to each other), `RecordAgentCreated`, `BindHolder`, `BindContainerHolder`, `Route`, `RouteFromContainer`, `DropSession`. For a **container** creator it translates the PrivateChannel lifecycle into `channel.listeners` demand on the app's bus channel and repeats each `channel.data` out as one `PrivateChannel.broadcast` per listening holder, stamping the `X` of `channel<X>` on a datum that carries no `type`; for an **agent** creator it relays the frames, with `meta.source` stamped by the bridge. A **holder** is symmetrically either a socket or the container: the container's events arrive as `fdc3.remote.channelEvent` and are re-expanded into the spec's exchanges, and repeats to it are published on `platform/fdc3/remote/channel` instead of sent down a socket. A creating agent's broadcast is repeated OUTWARD to its listening holders (honouring `meta.destination` when the creator did the per-listener expansion itself); a holder's broadcast still goes inward to the creator. Disposable: it holds one bus subscription per app channel and a named `ICapabilityRegistry.Changed` handler, and its `Dispose` tells every holder the channel is over
- `PrivateChannelMessageTypes` + `PrivateChannelBroadcastPayload` / `PrivateChannelListenerPayload` (whose `contextType` is required-and-nullable, hence `JsonIgnoreCondition.Never`) / `PrivateChannelDisconnectPayload`; `Fdc3Channel` (`private`/`app`/`user`) and `DisplayMetadata`
- `ResultTypes.IsChannel` / `.ContextTypeOf` live in `Platform.Core` beside the registration wire that carries the string; what the string MEANS to a query — the widening rule — is `IntentCatalog.MatchesResultType`, here
- `Fdc3Diagnostics` — `mcpbridge.fdc3.agents.connected`, `.connections`, `.disconnections`, `.requests.active`, `.requests.rejected`, `.raise.duration`, `.fanout.duration`, `.peer.answer.duration`, `.peer.failures`, `.outbound.drops`; spans `mcpbridge.fdc3.raise`, `.fanout`, `.raise.forward` (`StartActivity` takes an optional parent context for the container-origin paths); and the vocabularies `IntentDirections`, `IntentOperations`, `ConnectionRejectReasons`, `RequestRejectReasons`, `PeerFailureReasons`

**Refuses, and how it says so**

- Undecodable or oversized frame → the socket is **closed** with `AgentCloseReason.FrameTooLarge` / `ProtocolError` and the description `BridgingError.MalformedMessage`; no response frame, because before the handshake there is no correlation to answer on
- Any non-`handshake` frame while `Connecting` → closed, `ProtocolError`, `"expected handshake"`
- Handshake that does not bind the schema → closed with `MalformedMessage`
- Auth failure → `authenticationFailed` **queued first**, then the socket closed (`Unauthorized`); the failure message never distinguishes "unknown key" from "bad signature" — a precise failure on a loopback socket is a free oracle
- Requested name already taken, `DuplicateNamePolicy=reject` (or 99 derivations exhausted) → `authenticationFailed` `"the requested agent name is unavailable"` then close; `ContainerAgentName` is permanently taken
- Any frame in a terminal state → closed, `"frame received in a terminal state"`
- No handshake within `HandshakeTimeoutMs` → `Rejected` + closed, `"handshake timeout"`
- Socket closed (`!ChannelOpen`) → removed immediately, short-circuiting the grace entirely
- Silence past `AgentTtlMs` → `Degraded` (not closed); `Degraded` past `DegradedGraceMs` → closed, `Unresponsive`. **The sweep's grace is the single closer** — nothing tears an agent down out of band on a second refused enqueue
- A refused enqueue (queue at `OutboundQueueDepth`, or a `Closed`/`Rejected` session) → `TrySend` returns false, increments `mcpbridge.fdc3.outbound.drops`, and demotes an `Active` session to `Degraded`. The frame is **dropped**, never queued or retried
- A well-formed frame of an unimplemented **Request/Response** exchange (`open`, `findInstances`, `getAppMetadata`) → answered `ResolveError.ResolverUnavailable` on that exchange's own response type, with this bridge as the single `errorSource`. The caller is waiting for a frame, so silence would cost it a full timeout to learn something known instantly — see `UnsupportedExchanges` for why one literal is legal on all three
- A well-formed frame of an unimplemented **Request only** exchange (user/app channels, `broadcast`, `PrivateChannel.eventListenerAdded`/`Removed`) → **silently dropped** after `MarkSeen`, logged at Debug. An agent that broadcasts reaches nothing and is told nothing — conformant, because the spec defines no response frame to tell it with
- A repeated `requestUuid` while the first is still in flight → **not dispatched again, and nothing is sent back**: the original request answers on that id, so a second frame would put two responses on one correlation. Silent by design and counted as `requests.rejected{reason=duplicate_request_uuid}`. After the first resolves, the same id is an ordinary new request (`AgentRequestLedger`) `PrivateChannel.*` frames are the exception: they go to `ResultChannelRegistry`, **bypassing the per-agent quotas** — those exist to be answered with a retryable refusal, and a "Request only" exchange has no response frame to refuse on, so shedding would be silent data loss rather than back-pressure. The outbound queue depth bounds them instead
- A `PrivateChannel.*` frame naming an unknown channel id, or one the sending agent neither **created** nor **holds** → dropped, with a Debug (unknown) or WARNING (no standing) log, **before any effect and in particular without being relayed to the creator**. All four frame types are gated at one point in `Route`; the check formerly sat inside `SetDemand` only, which refused the demand and relayed the frame anyway. Knowing a per-raise channel id is not being given it — refusing here is the privacy property the per-raise id exists for, and it now matches the container leg, which has always refused an event naming an agent that did not create the channel
- The same three refusals on the CONTAINER leg are **answered** rather than dropped, because that leg has a response: `RemoteChannelEventAck.Refused` for an unknown channel, for a channel the container does not hold, for an `event` that is not one of the holder's three acts, and for one naming a `desktopAgent` that did not create the channel (the pair check the spec's own frames cannot make). The kernel treats a refusal as the end of the channel and retires its proxy
- A `PrivateChannel.broadcast` **into** a container-created result channel → dropped with a WARNING: result channels are one-way (creator → holder), and republishing it as `channel.data` would announce a consumer's message as producer output to everything else reading that channel
- A response frame with no `meta.requestUuid` → dropped with a warning; a response with no waiter (late, or duplicate) → dropped at Debug
- A peer's `meta.errorDetails[0]` that is not a JSON string → ignored rather than read (a `GetString()` on another kind would have escaped the receive loop)
- Quota exceeded → `bridgeErrorResponse` on the matching response type quoting the `requestUuid`, carrying `ResolveError.ResolverUnavailable`; the agent stays connected. **With no `requestUuid` there is nowhere to answer, so the request is silently dropped** (still counted)
- Malformed `findIntentRequest` / `findIntentsByContextRequest` / `raiseIntentRequest` (including a missing `app.appId`) → `BridgingError.MalformedMessage` on the matching response type
- A `meta.destination.desktopAgent` naming no connected agent → `ResolveError.DesktopAgentNotFound` on the matching response type, on **discovery as well as a raise**; the request is never widened back to a fan-out, so a stale agent name is an answer rather than a silently broader one. A destination naming an app but no agent is not a refusal: it reads as absent and is answered locally, which is the reading the spec gives its sender
- Context that is not an object with a non-empty string `type` → `ResolveError.MalformedContext`
- A context whose `type` names a **standard** FDC3 type and does not satisfy that type's schema (e.g. an `fdc3.instrument` with no `id`) → `ResolveError.MalformedContext`, detail `"not a valid \`fdc3.instrument\`: …"`. Applied on **every** raise origin — container-targeted, forwarded to a peer, and container-origin outbound. An **unknown** type is not an error: it degrades to the base `context.schema.json`, and **extra fields are always accepted** (the base context is `"additionalProperties": true`). Results are not validated against these schemas at all
- No app registers the intent → `ResolveError.NoAppsFound`; the intent exists but not at the named app → `ResolveError.TargetAppUnavailable`; arguments failing the target's `inputSchema` → `ResolveError.MalformedContext`, detail `"'<appId>' does not accept this context: …"` — the same literal as the standard-context refusal above, told apart by that detail
- Dispatch failures, phase-split: `HANDLER_ERROR` → `ResultError.IntentHandlerRejected`; `TIMEOUT` → `ResolveError.IntentDeliveryFailed` before resolution, `ResultError.NoResultReturned` after; `NO_HANDLER` → `IntentDeliveryFailed`; `DISCONNECTED` → `TargetInstanceUnavailable` / `NoResultReturned`; `UNAUTHORIZED` (a policy refusal, reachable via the kernel ingress gate) → `IntentDeliveryFailed`
- A raise naming an unknown `desktopAgent` → `ResolveError.DesktopAgentNotFound`; an agent raising at itself through the bridge → `ResolveError.TargetAppUnavailable`, `"an agent cannot raise at itself through the bridge"`
- Container-origin raise naming no agent or the container's own → `ResolveError.TargetAppUnavailable`; a raise that would re-enter an in-flight inbound raise → `IntentDeliveryFailed`, `"… refusing to close the loop"`
- A peer that answers nothing inside `PeerRequestTimeoutMs` → an `errorSource` with `BridgingError.ResponseToBridgeTimedOut`; a peer whose queue was full → the same wire literal but a different log line and `PeerFailureReasons.QueueFull`; a peer whose success payload will not bind → `BridgingError.MalformedMessage`; a peer's own error literal is carried through, **sanitised** through `FromPeer` with `IntentDeliveryFailed` as the fallback
- A target agent's malformed `intentResolution`/`intentResult` on a forwarded raise → `BridgingError.MalformedMessage` to the origin with the responder recorded as the error source, rather than relaying the bad frame
- A target that dies mid-raise → `FailAllPending` fails every waiter immediately with `BridgingError.AgentDisconnected`, ahead of any timer
- An internal exception in a background handler → `ResolveError.ResolverUnavailable`, `"internal error"` — **the same literal a quota refusal uses**, so an agent cannot tell them apart
- `findIntentsByContext` finding no intents with no failing peer → `ResolveError.NoAppsFound` (the same rule as `findIntent`; the spec: "This includes the case where no intents with associated apps are found, when the `ResolveError.NoAppsFound` message should be used", `DesktopAgent.md`); with only failing peers → an empty list carrying `errorSources`, because a failed peer might have had the app
- A result-typed `findIntent`/`findIntentsByContext` → every app whose intent binding did not declare that **exact** result type is dropped (`MatchesResultType`), including every app that declared none and every launchable latent (which has no binding to declare one). An intent left with no candidates is omitted entirely rather than answered with an empty app list, so the by-context form agrees with `findIntent`'s `NoAppsFound`
- …with **one** non-exact rule, the spec's own: a bare `"channel"` request also matches `channel<X>` declarations (`api/ref/DesktopAgent.md`), pinned to conformance cases `2.0-FindIntentAppDByResultChannel1`/`2`. It widens one way only — `"channel<X>"` never matches a bare `"channel"` declaration, because "some channel" is not a promise of one carrying `X`

**Does not own**

- Registering a remote agent's apps into `CapabilityRegistry` — bridging has **no `addIntentListener` message**, so remote apps are discovered only by fan-out and never enter the registry. That is why they never reach the MCP surface: the exclusion is **structural, not a filter** in `ToolCatalog`
- Which container app answers, argument validation, deadlines → `Platform.Core.ProviderResolver` / `IInvocationDispatcher`; the catalog owns no routing rules of its own
- WebSockets, close codes, and the `/fdc3` route → `Fdc3.Server`
- The kernel-side half of the container-origin path (the interop broker's `handleInfoForIntent`, `handleFiredIntent`, the proxy result listener, and the proxy PrivateChannel that fronts a remote result channel) → the TypeScript kernel package
- Channel *messaging* beyond a result channel — `broadcast`, user and app channels — despite owning the connect-time channel-state merge. `PrivateChannel.*` for a channel handed back as an intent result is owned by `ResultChannelRegistry` (below)
- `open`, `findInstances`, `getAppMetadata` — out of scope
- The agent role (joining someone else's bridge) — this process only hosts

**Gaps and deviations**

- Views and `visibility` (MCP Apps) are **ignored**: an app-only tool bound to an intent is still discoverable and raisable by a Desktop Agent. Visibility is a statement about MCP hosts and their models, and an FDC3 agent is neither
- A quota refusal is **wire-indistinguishable** from the internal-error path: FDC3 has no "rate limited" member, so both send `ResolveError.ResolverUnavailable`. The distinguishing detail lives in a WARNING log and in `mcpbridge.fdc3.requests.rejected{reason}`
- A post-connection policy refusal (`UNAUTHORIZED`) is wire-indistinguishable from a genuine delivery failure: bridging has no "refused by policy" member, so both are `ResolveError.IntentDeliveryFailed` and only the log says which. (`ChannelError.AccessDenied` is scoped to `joinUserChannel`/`getOrCreateChannel`; `AgentError` is not in the closed union.)
- A repeated agent-supplied `requestUuid` is dispatched twice — a caller-facing idempotency gap, unfixable cleanly because FDC3 has no "duplicate request" member
- The rate window is **fixed, not sliding**: an agent can send up to 2× the ceiling across a window boundary
- Recovery from `Degraded` on an inbound frame proves the peer is *talking*, not *listening*. A peer whose bytes the OS accepts but whose process never reads them flaps between `Degraded` and `Active` until sustained load pins the queue full. No signal at this layer closes it
- Loop protection cannot cross a socket (bridging frames are spec-fixed, so no hop record can ride one), so a cycle through two cooperating peer agents is bounded only by the per-agent quotas, not detected
- Result-typed discovery sees only what is **running**: a launchable latent is a directory entry with no binding, so it can declare no result type and is excluded. A cold app that would have answered is therefore invisible to a caller who filters by result type
- A remote agent's result **channel** is now consumable by a container app, but the bridge's half is all that is headless-provable: whether a PrivateChannel minted in the kernel window arrives in a *desk's* window as a usable one is OpenFin's behaviour, not ours. See docs/FDC3-COVERAGE.md, "All four directions of a result channel"
- `_channels` is keyed on `ResultChannelKey` — the **(creating agent, id) pair** — because FDC3 scopes id uniqueness to the minting agent, so two agents may conformantly choose the same id. A socket frame carries only the id, so the missing half comes from the **sender**: a creator is looked up directly by its own assigned name, and a holder is found among the channels it actually holds. Resolution and the standing check are therefore one operation. **The residual is the standard's, not ours:** a holder of two same-id channels from different creators cannot address either, and is refused rather than guessed — it has one id and no field to qualify it. The container leg is immune, `fdc3.remote.channelEvent` carrying `desktopAgent` explicitly
- Standard-context validation is a **floor, not a ceiling**, and deliberately so: it enforces required members and declared types, and by the standard's own `"additionalProperties": true` it can never reject an unrecognised field. A context that is well-formed but semantically wrong for the receiving app is the app's problem, not the bridge's
- Context validation covers **raises only**. `findIntent`/`findIntentsByContext` read a context's `type` for filtering and do not validate it — the spec's filter is by type name — and intent *results* are not validated against the standard schemas either
- `AgentNames.QualifyRemoteAppId` / `IsRemote` exist and are tested but are **not called from production code** — remote apps never enter the registry, so the namespacing is a latent guard rather than an active one
- Unknown fields on an inbound frame are tolerated but never round-tripped: the bridge re-emits only what it models
- `Fdc3Diagnostics` tags most instruments with the agent name, whose value set is unbounded; `requests.rejected` deliberately omits it for that reason

**Proven by** — `dotnet/tests/Fdc3.Core.Tests` (`AgentSessionRegistryTests`, `AgentNamesTests`, `AgentQuotaTests`, `BridgingFrameCodecTests`, `ChannelsStateTests`, `ContextSchemaCatalogTests` (evaluated against the real vendored files, including a `$ref`-crossing type), `IntentCatalogTests`, `IntentFanoutTests`, `RemoteIntentTests` (including the Channel arm being tracked and bound to the container before the raise answers), `ResultChannelTests` (the Channel arm's demand, fan-out, the container-as-holder direction and every teardown path), `IntentWireGoldenTests` and `RemoteIntentWireGoldenTests` — golden JSON shared with the TypeScript reference agent — `Fdc3ErrorLiteralParityTests`, which re-derives the 24-member union from the vendored `api.schema.json` at run time, `Fdc3DiagnosticsTests`, `OutboundFrameSchemaTests` — with the suite's recording socket, `FakeAgentChannel`, evaluating **every frame the bridge sends** against the vendored bridge-direction schema for its `type`, so each scenario above is also a conformance test for what it provoked — `BridgingSchemaCatalogTests` (the agent → bridge half of that catalog, and that the shared schema set does not leak bridging types into the context catalog) and `InboundSchemaCheckTests` (each consequence of `warn` and of `refuse`, every case a malformation only the schema can see, so the tests prove the gate and not the hand-written bind)), a project with a single project reference for the same reason `Platform.Core.Tests` has one.

### Fdc3.Server

`dotnet/src/Fdc3.Server` — the FDC3 front end as a server library: `AddFdc3Surface()`, the `/fdc3`
WebSocket endpoint and its receive loop, the WebSocket channel adapter, the sweep worker and the
remote-intent worker. It exists separately from `Fdc3.Core` for the same reason `Mcp.Server` does:
the state machine must be drivable without a socket, a Kestrel host or a real clock, so everything
transport-shaped is pushed up here. What a client on the far side of that socket sees — every frame,
close code, error literal and limit — is [FDC3-WIRE-SPEC.md](FDC3-WIRE-SPEC.md).

**Owns**

- `AddFdc3Surface()` — binds `Fdc3BridgeOptions` with `ValidateDataAnnotations().ValidateOnStart()`, registers `Fdc3Diagnostics`, `IAgentAuthenticator`, an **eagerly-constructed** `ContextSchemaCatalog` and `BridgingSchemaCatalog` (so absent vendored schemas fail the host at startup rather than per raise or per frame), `IIntentCatalog`, `IPeerIntentBroker`, `IRaiseLoopGuard`, `IIntentRequestRouter`, `AgentSessionRegistry` behind both `IAgentSessionRegistry` and `IAgentPeers`, `IRemoteIntentGateway`, `IRemoteIntentCoordinator`, `Fdc3SocketHandler`, and the two hosted services
- `IAgentChannelFactory` / `WebSocketAgentChannelFactory` — how an accepted socket becomes the `IAgentChannel` a session writes to. A seam (registered with `TryAdd`) because a peer that stops reading is what the outbound bulkhead exists for and the one thing an in-memory test socket cannot reproduce: TestServer applies no backpressure, so `Platform.Server.Tests` swaps in a channel that parks (`StallingChannelFactory`) and proves the bound deterministically rather than by out-producing a pump
- `Fdc3ProtocolSurface` — maps `/fdc3` **only when `Fdc3:Enabled`**; applies `OriginPolicy` **before the WebSocket upgrade** (refusal is `403 Forbidden` + a warning log naming the origin, so a browser gets a readable status rather than an opaque socket close, and no `hello` is spent on a caller being refused); contributes `fdc3Agents` (name, state, lastSeen per agent) and `fdc3Limits` (every effective bound and timeout, `authRequired`, `allowedOrigins` and `inboundSchemaCheck` as postures). Also maps **`POST /fdc3/validate`** (only when enabled): one bridging frame in, the vendored schema's verdict out — `valid`, the schema(s) it was held to, `detail` — with `?direction=bridge-to-agent` to check a frame a client parses; `400` for a body that is not one JSON object or an unknown direction, never for a frame that merely fails its schema; body bounded by `MaxFrameBytes`. Deliberately not ASP.NET's `WebSocketOptions.AllowedOrigins`, which is Kestrel-wide and would apply the FDC3 policy to the dev bus on `/bus` as well
- `Fdc3SocketHandler` — accept → `hello` → receive loop → guaranteed teardown in a `finally`; the transport accumulation ceiling `MaxFrameBytes + 1`, checked **mid-message** so a never-terminated message cannot grow unbounded
- `WebSocketAgentChannel` — the only place in the FDC3 stack that knows what a WebSocket is; `AgentCloseReason` → RFC 6455 close status (`MessageTooBig`, `ProtocolError`, `PolicyViolation`, `EndpointUnavailable`, `NormalClosure`), and close-reason truncation to 120 UTF-8 **bytes** without splitting a surrogate pair
- `Fdc3SweepWorker` — drives `SweepAsync` on `Fdc3:SweepIntervalMs` through the injected `TimeProvider`, and drains every agent concurrently at shutdown
- `Fdc3RemoteIntentWorker` — a loop-less hosted service that attaches `RemoteIntentCoordinator` before the bus connects and disposes it at shutdown

**Refuses, and how it says so**

- A non-WebSocket request to `/fdc3` → `400` with the body `"expected a websocket upgrade"`
- `Fdc3:Enabled=false` → the route is **not mapped at all**; the request 404s rather than being answered rudely
- Accumulated message bytes over `MaxFrameBytes + 1` → the session is removed with `FrameTooLarge` mid-message, before the last continuation frame arrives
- `AgentFrameOutcome.Closed` from the registry → the receive loop returns and the `finally` tears the session down
- A `WebSocketException` → `Unresponsive` + `"socket error"`, logged at Info; a cancelled token → `"bridge shutting down"`
- A close on an already-closing socket → swallowed ("the peer went first")
- `Fdc3:AuthRequired=true` with an authenticator that cannot verify → `SurfaceReadiness.NotReady("requires authentication but no verifier is configured — every agent handshake will be refused")`, which the host turns into a `503` prefixed `fdc3: `
- Degraded agents → deliberately **not** a not-ready condition; they are reported in `fdc3Agents` and nothing more

**Does not own**

- The connection state machine, naming, quotas, the intent surface, the error vocabulary → `Fdc3.Core`
- The WebSocket keep-alive interval — that is Kestrel-level (`Bridge:WebSocketKeepAliveMs`) and set once by the host for every socket it accepts
- The bus connection the remote-intent coordinator subscribes on → the host
- The port it listens on, and the loopback binding → the host's Kestrel `Urls`

**Gaps and deviations**

- `/fdc3` is co-hosted on the bridge's existing listener rather than bound in the spec's **RECOMMENDED 4475–4575** range, so agents must be pointed at a URL instead of discovering the bridge by scanning. Knowing deviation; reversible by mapping a second Kestrel endpoint
- No TLS: loopback HTTP only
- The endpoint is unauthenticated by default (`Fdc3:AuthRequired=false`), and loopback is not an authorisation boundary — any local process can connect and be assigned an agent name
- `Fdc3SweepWorker` uses the injected `TimeProvider` for its `PeriodicTimer`, which is what makes the deadlines fake-clock testable; the socket handler's loop does not

**Proven by** — `dotnet/tests/Platform.Server.Tests` (`ReadinessTests` for the surface contribution and the auth 503, `ProtocolAbuseTests` for the oversized frame closing only its own socket, `ShutdownTests` for the announced bounded drain, `ValidateEndpointTests` for `POST /fdc3/validate` in both directions and the difference between a bad request (`400`) and a bad frame (`200 {valid:false}`), `SlowConsumerTests` for the outbound bound on the real intent path — which is what `IAgentChannelFactory` exists to make deterministic, via `StallingChannelFactory`).

### Platform.Server

`dotnet/src/Platform.Server` — the composition root and nothing else: Kestrel + Serilog, the
OpenTelemetry pipeline, the platform bus (transport selection, the dev `/bus` hub, the bridge's own
seat), the neutral core services both surfaces project, the health endpoints, and the neutral runtime
loops. It is the only project that may know both protocol surfaces exist, and the only one that
references the OpenTelemetry SDK.

**Owns**

- `Program.cs` — every DI registration for the neutral core; `AddMcpSurface()` and `AddFdc3Surface()` registered **before** `BridgeWorker` so surface lifecycle hooks attach before the bus delivers anything
- Transport selection: `Bridge:Transport=openfin` → `OpenFinTransport`, anything else → `LocalHubTransport` over `BusHub`; `/bus` is mapped **only** for `Bridge:Transport=wshub` (under `openfin` it 404s)
- Dispatcher selection: `Bridge:Topology=kernel` → `KernelIngressDispatcher`, else `DirectInvocationDispatcher` — both handed `BridgeDiagnostics` explicitly
- `GET /healthz` — pure liveness, `200 {"status":"ok"}`, consulting nothing that can legitimately be not-ready
- `GET /readyz` — the verdict plus the effective configuration: `status`, `transport`, `topology`, `apps`, `launchable`, host `limits`, and each surface's own keys. `status` values: `ready` (200), `draining`, `bus disconnected`, `surface not ready` (all 503). The body is identical either way
- The verdict order: **draining first** (a draining host's dead bus is the consequence, not the cause), then bus connectivity, then surface verdicts joined with `; ` and each prefixed by the surface's `Name`
- `app.Map("/bus")` — the dev-mode platform bus WebSocket endpoint, a host concern rather than a protocol surface; mapped only with the development transport (`Bridge:Transport=wshub`), since the hub accepts any local WebSocket client and checks no `Origin`
- `WebSocketHubHandler` — adapts one dev socket to a `BusHub` member; per-socket send lock; mid-message ceiling at `Bridge:HubMaxFrameBytes`
- `OpenFinTransport` — the container-mode `IBusTransport`: a client of the platform provider's bus hub (the OpenFin Channel `platform-bus`). Connects with the connect payload `{ key: Bridge:BusKey }`; `sub`/`unsub`/`env` are dispatches; inbound envelopes are the hub's `env` dispatches. A per-connect session guard (a discarded connection's late `Closed` or delivery never reaches its successor), and every `ConnectAsync` first disconnects the previous connection (disposing the runtime the connector opened for it), so a reconnect or a failed session open never leaves an admitted connection holding claims at the hub; a `CloseAsync` during an in-flight connect makes that connect disconnect what it opened and fail `DISCONNECTED`. The connector bounds every disconnect (channel and runtime) at 5 s, so a dead runtime cannot hold `BusConnection`'s connect gate. Self-instance loopback filtering, and the mapping of a hub refusal (`BusRefusal`) back to its own code, non-retryable
- `IBusChannelConnector` / `IBusChannelClient` — the seam over the adapter's Channel API — and `AdapterBusChannelConnector`, its implementation: one runtime connection per session, `runtime.GetService<IChannels>().CreateClient(new ChannelConnectOptions("platform-bus", payload) { Wait = true })`, `RegisterTopic<JsonElement>("env", …)` before connecting, `IChannel.Closed` and `IRuntime.Disconnected` as the down signals, and every payload handed over as a `JsonElement` built by `PlatformJson`, so the adapter's own camelCase serializer cannot rename it
- `BridgeWorker` — attach the control plane and sampling coordinator, connect the bus (retrying forever), publish `bridge.hello` on `Bridge:HelloIntervalMs`, sweep the registry on `Bridge:SweepIntervalMs` against `Bridge:AppTtlMs`
- `TelemetryOptions` (section `Telemetry`) — `Enabled`, `ServiceName` (`mcp-bridge`), `ConsoleMetrics`, `ConsoleMetricIntervalMs`, `ConsoleTraces`, `MetricCardinalityLimit`, `AspNetCoreInstrumentation`, `Otlp`, `OtlpEndpoint`; the OTel pipeline subscribes **by name** to `BridgeDiagnostics.MeterName` / `ActivitySourceName`, and states its own `ParentBasedSampler` so that ASP.NET's unsampled `HttpRequestIn` activity cannot veto the bridge's spans while a remote caller's `-00` still can (ARCHITECTURE "The instruments live in the core"; pinned by `TelemetryTests`)
- **The deployment's collector policy, and only that**: an explicit `MetricStreamConfiguration` cardinality budget applied by name to the seven streams tagged by a tool, capability or agent name and to no others (`BridgeDiagnostics.ResolutionCountMetricName`, the two `McpDiagnostics.ToolCall*MetricName`, and the four `Fdc3Diagnostics.*MetricName` tagged by agent), and — off unless asked for — ASP.NET request tracing with `/healthz` and `/readyz` filtered out. Both are facts about this deployment rather than about the bridge, which is why they live here and not beside the instruments; pinned by `TelemetryControlsTests`
- One `UseWebSockets` policy (`Bridge:WebSocketKeepAliveMs`) for every socket the host accepts — Kestrel-level, so it cannot be per-surface
- Serilog's two-stage bootstrap, so a `ValidateOnStart` failure is logged rather than silent

**Refuses, and how it says so**

- Any options section failing `[Range]`/`[Required]`/`[AllowedValues]`/`[Url]` → the **process fails to start** (`ValidateOnStart`), with the bootstrap logger capturing it and `Log.Fatal("bridge terminated unexpectedly")` on the way out
- `Bridge:Transport=openfin` with no `Bridge:BusKey` → the process fails to start the same way (`BridgeOptions.Validate`: "Bridge:BusKey is required when Bridge:Transport=openfin…")
- `Bridge:Transport=openfin` with `Bridge:Topology=app-direct` → the process fails to start the same way ("Bridge:Transport=openfin requires Bridge:Topology=kernel: the container bus is the bus hub the platform provider (kernel) window hosts…"). App-direct is a dev-hub topology
- A non-WebSocket request to `/bus` → `400`, `"expected a websocket upgrade"`
- A `/bus` frame over `Bridge:HubMaxFrameBytes` → the socket is closed with `MessageTooBig`, checked mid-message
- A malformed `/bus` JSON frame → logged at Warning and **skipped**; the socket stays open
- The hub refusing the connect (a `Bridge:BusKey` that does not match) → `ConnectAsync` throws `PlatformBusException(UNAUTHORIZED, "the bus key presented does not match the key this platform issued")`; `BusConnection` logs `bus connect attempt N failed (…)` at Warning, backs off and retries; `/readyz` reports `bus disconnected`
- The hub refusing a `sub` or an `env` → `PlatformBusException(UNAUTHORIZED, "<subscribe to|send to> <topic> refused: <reason>")`; a hub `PROTOCOL_ERROR` or `INTERNAL` → that code, likewise non-retryable. `BusConnection` skips a failed non-inbox subscribe for the session (Error log), drops such a publish instead of queueing it, and lets such a request throw with its code
- Any other dispatch failure → `PlatformBusException(DISCONNECTED, "<what> failed: …", retryable: true)`
- A delivery that will not deserialise or has no `Id` → Warning, **dropped**; one from this instance, or on a topic this side no longer subscribes → **dropped silently** (the no-loopback rule, and a delivery that raced an unsubscribe)
- Shutdown begun → `/readyz` 503 `"draining"`, *before* the bus is consulted
- Bus not connected → 503 `"bus disconnected"`, with an OpenFin-specific reason naming the hub channel (`platform-bus`), the security realm and `Bridge:BusKey`; `limits.busKeyConfigured` says whether a key is set, never the key
- Any surface reporting not-ready → 503 `"surface not ready"` with `"<name>: <reason>"`

**Does not own**

- How either protocol surface is built, or its endpoint path → `AddMcpSurface()` / `AddFdc3Surface()`; the host maps endpoints through `foreach (IProtocolSurface) MapEndpoints` and names neither protocol
- The MCP `listChanged`/logging forwarders and the task-store sweep → `Mcp.Server`'s own hosted service (tasks are an MCP concept)
- The FDC3 sweep and the remote-intent attach → `Fdc3.Server`'s workers
- Surface-specific readiness keys or verdicts → the surfaces
- Any instrument definition — it subscribes by name and defines none

**Gaps and deviations**

- `/healthz` and `/readyz` are **unauthenticated**, and `/readyz` names the topology, the connected agents and every tuned limit. Right for loopback, wrong for anything else
- `/readyz` answers *"was I admitted to the fabric"*, not *"is anyone home"*: under `Transport=openfin` the bridge is connected once the platform provider's hub admits it, so a container with the provider up and no desks running reports **ready**. "The desks are gone" must be read from `apps`/`launchable`
- Under `Transport=openfin` the bridge needs the platform provider window running (it hosts the hub), and a provider restart mints a new bus key the bridge must be given; until it is, the reconnect loop presents the old key and is refused
- No exporter is on by default — `Telemetry:Otlp`, `ConsoleMetrics` and `ConsoleTraces` are all off, because a dev machine has no collector and the console is also the demo's narration
- Log correlation is on the **file** sink only (`[{TraceId}/{SpanId}]`); the console template stays clean because it is the demo's narration. The ids populate even with tracing off — ASP.NET creates its request activity regardless — so with no exporter running they correlate log lines to each other and to nothing in a backend
- No HttpClient auto-instrumentation, and it would instrument nothing: the bridge makes no outbound HTTP calls of its own
- Single-instance assumptions throughout: one bridge process, one container; the OpenFin licence key in the manifests is a placeholder (reported on `/readyz` as a boolean, never the value)
- The project name is now a misnomer — it hosts two protocols. The rename is a tracked, purely mechanical decision about timing
- `Bridge:HubMaxFrameBytes` and `Fdc3:MaxFrameBytes` carry the same 1 MiB default but are deliberately **separate knobs**, because they bound two transports facing two populations

**Proven by** — `dotnet/tests/Platform.Server.Tests` (`BridgeHost`/`FakeAgent` harness over `WebApplicationFactory<Program>`, plus `IsolationTests`, `SlowConsumerTests`, `AgentFailureTests`, `ProtocolAbuseTests`, `QuotaTests`, `ReadinessTests` (incl. the `Bridge:BusKey` startup refusal and `busKeyConfigured`), `ShutdownTests`) and `OpenFinTransportTests` (the container transport against a fake channel behind `IBusChannelConnector`) — the only suite that drives the assembled host over its real endpoints with several agents connected at once.

## TypeScript packages

### @platform/interop

`packages/interop` — the shared wire: every platform message shape as a zod schema, the envelope bus that carries them, the transports underneath, and the FDC3-like intent/channel/broadcast routers on top. It lives here and not in `@platform/platform` because the bridge-facing *contract* is consumed by three unrelated consumers — apps (via `@platform/platform`), the kernel/router (`@platform/kernel`), and the demo apps directly — none of which should depend on the registration ergonomics.

**Owns**

- `Envelope` / `EnvelopeSchema` / `createEnvelope` / `PROTOCOL_VERSION` (= 1) — the one frame every platform message is wrapped in, `traceparent` (optional W3C header string, declared so zod does not strip it; carried verbatim, never validated) included. C# twin: `dotnet/src/Platform.Core/Protocol/Envelope.cs`.
- `MessageKind` — `publish` | `request` | `response` | `error` | `progress`. `progress` is the only non-terminal kind. C# twin: `MessageKind` in `Envelope.cs`.
- `tracing.ts` — `contextFromTraceparent` / `traceparentOf` (the W3C string rendered and parsed by hand, so a page with no SDK — whose global propagator is a no-op — still relays it), `startClientSpan` / `startServerSpan` / `endSpan` / `annotateSpan` on the `@platform/interop` tracer, and `TraceAttributes` (`platform.topic`, `platform.kind`, `platform.source.app_id`, `platform.ignored`, `platform.intent`, `platform.target.app_id`). The only telemetry dependency in this package is `@opentelemetry/api`.
- `AttestedIdentity` / `stripAttestation` — the container-stamped `(uuid, name)`: the bus hub's record of the sending connection, attached by `OpenFinTransport` from the delivery's `sender`. Deliberately **absent from `EnvelopeSchema`** and stripped by every transport's `send`; it is an in-process fact with no C# twin (the .NET bridge does not attest).
- `Topics` — `platform/control`, `platform/sampling`, `platform/intents/<name>`, `platform/channels/<id>`, `platform/broadcast/<type>`, `platform/replies/<instanceId>`. C# twin: `Topics` in `Envelope.cs`.
- `TopicPrefixes` and the app-scoped builders `toolRequestTopic` (`platform/tools/<appId>/<tool>`), `templateReadTopic`, `templateCompletionTopic` (`platform/templates/<appId>/…`) and `viewReadTopic` (`platform/views/<appId>/…`). The builders are written on the prefixes so the kernel's bus policy can classify a topic by family without a hand-written string; `@platform/platform` re-exports the four builders.
- The container bus wire (`protocol/busChannel.ts`): `BUS_CHANNEL_NAME` = `platform-bus`, `BusChannelActions` (`sub`, `unsub`, `env` — the action name is the discriminator, so no payload has a `type`), `BusConnectPayloadSchema` (`{ key? }`, non-empty when present), `BusTopicsSchema`, `BusSendSchema`, `BusDeliverySchema` (`{ envelope, sender: { uuid, name, entityType?, role? } }` — the hub's own classification of the sending connection: the runtime entity type, and the platform role if any), and `encodeBusRefusal`/`decodeBusRefusal` — a hub refusal travels as the text `"<CODE>: <message>"` because a Channel rejection carries only a message; every code the hub throws (`UNAUTHORIZED`, `PROTOCOL_ERROR`, `INTERNAL`) is decoded, because one that read as a retryable `DISCONNECTED` would be re-queued for a reconnect that never comes. C# twin: `Platform.Core/Protocol/BusChannel.cs`.
- `KernelTopics` — `platform/kernel/bridge`, `platform/kernel/ingress`, `platform/router/route`, `platform/kernel/query`. C# twin: constants on `Topics` in `Envelope.cs` (C# flattens them into one class; TS keeps a separate object).
- `Fdc3RemoteTopics.remote` = `platform/fdc3/remote` — the container-as-asker link (request/response: `fdc3.remote.findIntent` / `…findIntentsByContext` / `…raiseIntent` / `…channelEvent`), and `.remoteChannel` = `platform/fdc3/remote/channel` — the bridge-as-teller push for a remote result channel (publish/subscribe: `fdc3.remote.channel.broadcast` / `…closed`). Two topics because the direction differs, not the vocabulary. C# twin: `dotnet/src/Fdc3.Core/Protocol/RemoteIntentMessages.cs`.
- Control-plane shapes (`protocol/control.ts`): `bridge.hello`, `heartbeat`, `capabilities.register`, `capabilities.unregister`, `bridge.resync`, `task.complete`, `ControlMessageSchema`. C# twin: `Platform.Core/Protocol/Messages.cs`.
- Registration shapes (`protocol/capabilities.ts`): `ToolDefinitionSchema`, `ToolBindingSchema` (`intent` | `request`), `ResourceDefinitionSchema`, `ResourceTemplateDefinitionSchema`, `ResourceTemplateCompletionSchema`, `IconSchema`, `ToolAnnotationsSchema`, `CapabilityRegistrationSchema`, `RegistrationAckSchema`, `TOOL_NAME_PATTERN`. C# twin: `Platform.Core/Protocol/Capabilities.cs`.
- View shapes (`protocol/capabilities.ts`): `ViewDefinitionSchema`, `ViewCspSchema`, `VIEW_PERMISSIONS` (`camera`, `microphone`, `geolocation`, `clipboardWrite`), `ViewReadRequestSchema` (`{ name }`), `ViewContentSchema` (`{ html }`), and on `ToolDefinitionSchema` the optional `view` and `visibility` (`TOOL_VISIBILITY` = `model`, `app`; non-empty, no repeats). C# twins: `ViewDefinition`, `ViewCsp`, `ViewPermissions`, `ViewReadRequest`, `ViewContent`, `ToolVisibility` in `Capabilities.cs`
- Invocation shapes (`protocol/messages.ts`): `IntentRaiseSchema` (`intent.raise`), `ChannelDataSchema`, `ChannelListenersSchema`, `ChannelSnapshotRequestSchema`/`…ResponseSchema`, `BroadcastSchema`, `ContextSchema`. C# twin: `Platform.Core/Protocol/Messages.cs`.
- Result wrappers: `TOOL_RESULT_TYPE` = `platform.toolResult` + `ToolResultEnvelopeSchema` (carries `resourceLinks`), `DEFERRED_RESULT_TYPE` = `platform.deferredResult` + `DeferredResultEnvelopeSchema` (carries `deferralId`/`immediate`). C# twin: `Platform.Core/Protocol/Messages.cs`.
- Kernel shapes (`protocol/kernel.ts`): `InvocationSchema`, `KernelIngressSchema`, `RouterRouteSchema`, `KernelQuerySchema` (`kernel.query.handlers` | `kernel.query.busKey` | the launch reports | `kernel.query.apiKeyCreate`/`apiKeyList`/`apiKeyRevoke`, TS-only like the rest of the kernel↔router query, and `kernel.query.apiKeyVerify`, twinned because the bridge sends it), `ApiKeyRevokedSchema` (`kernel.apiKeyRevoked`, twinned), `KernelRegistrySchema`, `AppRegistrySchema`, `INVOCATION_PROGRESS_TYPE` = `invocation.progress` + `InvocationProgressSchema`. C# twin: `Platform.Core/Protocol/KernelMessages.cs`.
- Sampling shapes (`protocol/sampling.ts`): `SAMPLING_CREATE_MESSAGE_TYPE` = `sampling.createMessage`, `SamplingMessageSchema`, `SamplingCreateMessageSchema`, `SamplingResultSchema`. C# twin: `Platform.Core/Protocol/SamplingMessages.cs`.
- Remote-intent shapes (`protocol/fdc3Remote.ts`): `RemoteIntentMessageTypes` (`fdc3.remote.findIntent` / `…findIntentsByContext` / `…raiseIntent`), `Fdc3ResponseErrorDetailSchema` (the closed 24-member `ErrorMessages` union), `Fdc3AppIdentifierSchema`, `Fdc3AppIntentSchema`, `Fdc3IntentResolutionSchema`, `Fdc3IntentResultSchema`, `RemoteRoutSchema`/`RemoteRaisePhase`. C# twin: `Fdc3.Core/Protocol/RemoteIntentMessages.cs`.
- `WsFrameSchema` — the dev hub's `sub`/`unsub`/`env`/`ping`/`pong`. C# twin: `Platform.Core/Protocol/WsFrame.cs`.
- `ErrorCodes` / `PlatformError` / `SerializedError` / `isPlatformError` — the one error taxonomy: `TIMEOUT`, `VALIDATION_FAILED`, `NO_HANDLER`, `AMBIGUOUS_HANDLER`, `DISCONNECTED`, `HANDLER_ERROR`, `ABORTED`, `PROTOCOL_ERROR`, `UNAUTHORIZED`, `INTERNAL`. C# twin: `ErrorCodes` in `Platform.Core/Protocol/Envelope.cs`.
- Utilities: `withRetry`, `withTimeout`, `backoffDelay` (full jitter), `sleep`, `DEFAULT_RETRY`, `TypedEmitter`, `createLogger`/`setLogLevel`, `newId`.
- `connectInterop` / `Interop` — the app-facing entry point that picks the transport, starts the bus, and opportunistically attaches the native FDC3 handle.

**Refuses, and how it says so**

- A sender that writes `attested` into its own JSON → zod's `z.object` drops the undeclared key at parse; only a transport can set it post-parse. **Silent** by construction.
- An `Icon.src` that is not `https:` or `data:image/*` → not refused here; the guard is in `@platform/platform` (`assertIconsSafe`).
- A tool `name` outside `TOOL_NAME_PATTERN` (`/^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$/`) → the registration frame fails `CapabilityRegistrationSchema` at whichever boundary parses it.
- A `timeoutMs` above 120 000 on a tool or template → schema failure (`.max(120_000)`).
- Prose where the FDC3 wire wants a literal → `Fdc3ResponseErrorDetailSchema` is a rejecting `z.enum`, so a `RemoteRaiseIntentResponse` carrying an explanation in `error`/`errorDetails` fails to parse. Prose has one legal home on this link: the non-spec `errorDetail` field.
- `connectInterop` with `nativeBroker` set but no reachable broker → `interop.native` is `undefined`; **never a boot failure**.

**Does not own**

- Enforcing input against a tool's registered schema → `@platform/platform` (app side) and the .NET bridge (`IProviderResolver`) — the interop layer validates envelope/wire shape only.
- The MCP tool/resource projection (`tools/list`, `resources/templates/list`) → `Mcp.Core`/`Mcp.Server`.
- FDC3 Desktop Agent **Bridging** frame shapes → `packages/fdc3-agent/src/wire.ts` (TS) and `Fdc3.Core/Protocol` (C#). `protocol/fdc3Remote.ts` restates only the *api* types the container's own link speaks, deliberately not importing from the reference agent.
- Any registry of who handles what → `@platform/kernel`'s `KernelRegistry` and the bridge's `CapabilityRegistry`.

**Gaps and deviations**

- `IconSchema.sizes` is a **single string** (`'48x48'`); MCP 2025-11-25 `Icon.sizes` is an *array* of strings. `dotnet/src/Mcp.Server/McpSurfaceExtensions.cs` wraps it (`Sizes = [i.Sizes]`) at the MCP boundary — so the registration wire is narrower than the spec by design, not by accident.
- `IconSchema` omits MCP's `theme` field entirely; a registering app cannot express a light/dark icon variant.
- Sampling is **text-only**: `SamplingMessageSchema` is `{ role, text }`. SEP-1577 tools-in-sampling has no wire here.
- `Fdc3IntentResultSchema` models all three arms including `channel`, but the container end of a REMOTE agent's result channel is unimplemented — the id arrives and cannot be subscribed to (see the Fdc3.Core gaps).
- `protocol/fdc3Remote.ts` duplicates FDC3 api types that also exist in `packages/fdc3-agent/src/wire.ts`. The duplication is deliberate (agent independence) and unguarded by a cross-package test — only the shared `errorLiteralParity` suites pin both to the vendored schema.

**Proven by** — `packages/interop/test/protocol.test.ts`, `views.test.ts`, `bus.test.ts`, `bus.tracing.test.ts` + `tracing.test.ts` (spans against a real in-memory SDK, and the no-SDK relay), `router.test.ts`, `retry.test.ts`, `progress.test.ts`, `attestation.test.ts`, `busChannel.test.ts` (golden parity with `BusChannelParityTests`), `busRefusal.test.ts`, `nativeFdc3.test.ts`, `fdc3Remote.test.ts`, `errorLiteralParity.test.ts` (re-derives the FDC3 union from the vendored `api.schema.json` at run time). All unit; no live tests in this package.

### PlatformBus

`packages/interop/src/bus/bus.ts` — one connection per app instance, multiplexing all platform traffic over a `Transport` with uniform resilience semantics. It sits above the transports and below the routers so that reconnection, correlation and deadlines are written exactly once.

**Owns**

- `subscribe(topic, handler)` — refcounted; the transport subscription is created on the first handler and torn down on the last.
- `publish(topic, payload, { context? })` — fire-and-forget, buffered while reconnecting; the given (or active) trace context rides the envelope as `traceparent`, with no span of its own.
- `request(topic, payload, { timeoutMs, signal, onProgress, context? })` — correlated request/response with a hard deadline, inside a `bus.request` `CLIENT` span whose context becomes the envelope's `traceparent`. `context` is explicit because nothing ambient survives an `await` in a browser without a zone-patching context manager, which a library must not impose.
- `handleRequests(topic, handler)` — serve requests inside a `bus.serve` `SERVER` span parented to the envelope's `traceparent`; the handler receives `(payload, env, ctx)` and passes `ctx` on to nest its own requests. The return value becomes the response, a throw becomes an `error` envelope (and an error status on the span); `IGNORE_REQUEST` ends the span marked `platform.ignored`.
- `reportProgress(request, payload)` — interim `progress` envelopes on the requester's inbox.
- `IGNORE_REQUEST` — the sentinel a handler returns to decline without answering.
- The **reply inbox** convention: responses go to `platform/replies/<requester instanceId>`, never the shared topic.
- **Session epochs** — a late `onDown` from a replaced session is discarded by epoch comparison.
- `BusState` (`idle`/`connecting`/`connected`/`reconnecting`/`closed`) and the `stateChanged`/`connected` events.
- The `subscribeRefused` / `sendRefused` events — a subscription that failed and is not retried this session, and a publish that got a final answer (`UNAUTHORIZED`, `PROTOCOL_ERROR` or `INTERNAL`, non-retryable) and was dropped.

**Refuses, and how it says so**

- `request()` while not `connected` → throws `PlatformError(DISCONNECTED, "cannot send request while <state>")`, `retryable: true`. Requests are never queued.
- A request nobody answers within `timeoutMs` (default 10 000) → rejects `TIMEOUT`; the pending entry is removed by `onTimeout`.
- The session drops with requests in flight → every pending rejects `DISCONNECTED "session down: <reason>"`, retryable. Never leaked.
- `publish()` on a **closed** bus → dropped with a `warn` log. The caller gets no error — a **silent** refusal.
- `publish()` past `outboundQueueLimit` (default 200) while reconnecting → the **oldest** queued publish is dropped with a warn log. Silent to both ends.
- `reportProgress()` while not connected → returns immediately; the frame is dropped, never queued.
- A `progress` frame whose `correlationId` is unknown, already settled, or whose request passed no `onProgress` → dropped silently; the pending map is deliberately untouched.
- A `response`/`error` with no `correlationId` → warn log, dropped. An uncorrelated one (late/duplicate) → debug log, dropped.
- A request handler that throws → the error travels back as an `error` envelope carrying `PlatformError.from(err, HANDLER_ERROR).toJSON()`, plus a `warn` log.
- `start()` in any state but `idle` → throws `PlatformError(INTERNAL, "start() called in state <state>")`.
- A topic handler that throws → logged at `error`; the remaining handlers for that topic still run.
- A subscribe the fabric refuses (`UNAUTHORIZED`) → `error` log "subscribe refused by the bus" and a `subscribeRefused { topic, error }` event; the handler stays registered and receives nothing. During a session open only the **reply inbox** failing fails the session — the hub refuses it while a previous connection of this participant still holds it (resolved by backoff, since the transport disconnects that connection first) or when the id is bound to another identity (persists until the binding expires). Any other topic that gets a final answer at open is reported the same way and the session opens without it; a RETRYABLE failure fails the open (the fabric is failing, not answering). A session that reported itself down while opening is never declared connected, and the connect loop is single-flight, so two down signals start one reconnect. Each session-open subscribe is bounded by `sessionOpenStepTimeoutMs` (10 000): one that never settles fails the open as retryable `DISCONNECTED`, so a dead provider cannot hold the single-flight slot.
- A publish that gets a final answer (`UNAUTHORIZED`, `PROTOCOL_ERROR` or `INTERNAL`, non-retryable) → `error` log "publish refused by the bus; dropped" and a `sendRefused` event; **not** queued. Such a `request()` rejects with that error itself.

**Does not own**

- Knowing who handles an intent → `IntentRouter` has no registry either; the authority is `KernelRegistry` (container) or the bridge's `CapabilityRegistry`.
- Reconnect *transport* mechanics (socket lifetimes, ping/pong) → `WebSocketTransport`.
- Envelope validation → the transports parse with `EnvelopeSchema` before handing the bus anything.

**Gaps and deviations**

- Reconnect is infinite with no circuit breaker; a permanently-dead hub produces an endless warn-log loop.
- The outbound queue has no per-topic fairness — one chatty topic can evict another's publishes.

**Proven by** — `packages/interop/test/bus.test.ts`, `busRefusal.test.ts` (unit).

### Transports (`Transport` / `TransportSession`)

`packages/interop/src/transport/` — three interchangeable ways to move envelopes: `OpenFinTransport` (a client of the container's bus hub, the Channel `platform-bus` the provider window hosts), `WebSocketTransport` (the bridge's dev `/bus` hub), `MemoryTransport`/`MemoryHub` (tests and no-dependency fallback). They live behind one interface so the bus's resilience logic is transport-agnostic and OpenFin stays out of the dependency graph (structural typing on `fin`, no `@openfin/core`).

**Owns**

- `isOpenFin()` / `getOpenFin()` — the host probe that decides which transport `connectInterop` picks.
- `OpenFinTransport` — `Channel.connect('platform-bus', { wait: true, payload: {} })` (a view needs no key; the runtime identifies it), `sub`/`unsub`/`env` as dispatches, inbound as the hub's `env` dispatch, and `onDown` from the client's `onDisconnection`, once per session. A `close` during an in-flight `connect` makes that connect disconnect the client it opened and reject `DISCONNECTED`. Every `connect` first detaches and disconnects the previous client, so a reconnect (or a failed session open, after which the bus connects again) never leaves an admitted connection holding claims at the hub. The topic is recorded before the `sub` dispatch settles, because the hub's first delivery can overtake its ack. The constructor's optional third argument injects the Channel API (tests stand one fabric up per client).
- **Attestation capture** — the delivery's `sender` (the hub's record of the sending connection) becomes `env.attested`, after the parse has dropped anything a sender wrote.
- The **no-loopback** rule — every transport drops a participant's own publishes (`OpenFinTransport` by `source.instanceId` on top of the hub never delivering to the sender, `MemoryHub` by member identity, the dev hub server-side).
- Application-level ping/pong liveness on the WebSocket (`pingIntervalMs` 10 000, `pongTimeoutMs` 5 000) and socket-scoped event guards.

**Refuses, and how it says so**

- A hub delivery failing `BusDeliverySchema` (no `sender`, a malformed envelope) → `warn` "dropping malformed delivery from the bus hub", dropped. **Silent to the sender.**
- A delivery on a topic this side is not (or no longer) subscribed to → dropped silently (a delivery that raced an unsubscribe).
- The hub refusing a `sub` or an `env` → the call rejects with `PlatformError(UNAUTHORIZED, "<subscribe to|send to> <topic> refused: <reason>")`, decoded from the rejection text (a hub `PROTOCOL_ERROR` or `INTERNAL` likewise keeps its code, non-retryable); the hub refusing the connect (a key that does not match, a malformed payload) → `connect` rejects with the decoded code.
- Any other channel failure → `PlatformError(DISCONNECTED, '<what> failed: …')`, retryable; an operation with no live client → `DISCONNECTED '…: not connected to the bus hub'`, retryable.
- `fin` absent when `OpenFinTransport.connect` reaches for the Channel API → `PlatformError(DISCONNECTED, 'OpenFin runtime (fin) is not available')`, `retryable: false`.
- WebSocket connect failing or exceeding `connectTimeoutMs` (5 000) → `PlatformError(DISCONNECTED, 'websocket connect failed: <url>')` retryable; the socket is closed on timeout.
- `send`/`sendFrame` while the socket is not `OPEN` → `PlatformError(DISCONNECTED, 'websocket is not open')`, retryable.
- A frame that is not JSON, or fails `WsFrameSchema` → `warn` + drop.
- No inbound traffic within `pongTimeoutMs` of a ping → `session.onDown('no traffic within …ms of ping')`.
- Events from a socket already replaced by a reconnect → ignored (`markDown` compares identity). This is the guard against reconnect death-spirals under background-tab socket churn.
- `MemoryTransport.send`/`subscribe` while disconnected → `PlatformError(DISCONNECTED, 'memory transport is not connected')`, retryable.

**Does not own**

- Reconnection policy and backoff → `PlatformBus.connectLoop`.
- Who may subscribe, send and receive on the container bus → `@platform/kernel`'s `BusHub` and `PlatformBusPolicy`; the transport only reports the hub's answer.
- The dev hub *server* (`/bus`) → `dotnet/src/Platform.Server` composition root.
- Deciding whether an app is under a container → the callers (`connectInterop`, `createDefaultLauncher`, kernel/router boot) each call `isOpenFin()` themselves.

**Gaps and deviations**

- `OpenFinTransport` connects to whichever participant holds the name `platform-bus`. A client-side identity check would not help: a client is handed the channel record as the provider's identity (`browser-process.js`, `createChannel`: `{ ...getEntityIdentity(creator), channelName, channelId }`), and `getEntityIdentity` keeps the outside markers only for a creator it finds among the external connections by the uuid presented; an outside process that sends a `requestingIdentity` naming an existing window comes back as `{ uuid, name, isExternal: false }`, its `runtimeUuid`/`entityType` dropped. So an outside process that creates `platform-bus` before the provider does, naming the provider window, is indistinguishable from the provider to every client, and no client-side check can catch it. The mitigation is on the provider's side (`startBusHub`: claim the name first in boot, fail closed if it is taken; see the bus hub entry). Same exposure class as squatting the broker's `interop-broker-<uuid>` channel.
- `WebSocketTransport` carries no auth; the dev hub is loopback-only and unauthenticated, and delivers by topic with no per-recipient policy (the container hub's policy deliberately does not apply to it).
- Neither the WebSocket nor the memory transport can attest anything, so every attestation-derived guarantee (attested registration, lifecycle eviction) is a **container-only** property.

**Proven by** — `packages/interop/test/attestation.test.ts` (`OpenFinTransport` against a fake Channel), `bus.test.ts` (via `MemoryTransport`), and `packages/kernel/test/busHub.test.ts` (real `OpenFinTransport`s through the real hub over an in-memory Channel fabric) — unit.

### Broker lifecycle (`brokerLifecycle`)

`packages/interop/src/transport/brokerLifecycle.ts` — the container's interop broker observed as what it actually is: the IAB channel provider `interop-broker-<uuid>` created by `fin.Interop.init`. It lives beside the transports because it is a fact about the fabric, not about any one consumer, and both the kernel (refusing a second install) and every app (re-attaching) read it.

**Owns**

- `interopBrokerChannelName(brokerUuid)` — the adapter's own name for the broker provider; the single fact everything else here rests on.
- `probeInteropBroker(brokerUuid)` → `'installed' | 'absent' | 'unknown'` — is a broker already installed.
- `watchInteropBroker(brokerUuid, { onInstalled, onLost })` → `Unsubscribe` — provider (re)creation and loss, as events.

**Refuses, and how it says so**

- No container, no Channel API, or an enumeration that throws → `'unknown'`, **never** `'absent'`. The tri-state is the guarantee: the one caller is the kernel deciding whether to refuse its own install, and "I could not look" collapsing into "nothing is there" would reintroduce the silent failure this module exists to end.
- A runtime with no Channel event surface → the watch is **inert**, reported once at info, and the unsubscribe is safe to call. A bus-plane-only app is a normal mode, not an error.
- A lifecycle event for another channel → ignored silently (matched on `channelName`).

**Does not own**

- Obtaining a handle, or anything FDC3-shaped → `attachNativeFdc3` below.
- Deciding what to do about a restart → `connectInterop` (re-attach) and the kernel boot (refuse).

**Gaps and deviations**

- Creation is **edge-triggered**: an app that starts while the broker is absent gets no retroactive event, and waits for the next install.
- The watch cannot distinguish "reloaded" from "restarted by the runtime" — both are one new provider, which is all the repair needs.

**Proven by** — `packages/interop/test/brokerLifecycle.test.ts` (unit; the channel name, the tri-state, name-matched dispatch, inert fallback). The integration itself is only provable in a container — see ARCHITECTURE, "The broker is an instance, not an address".

### Native FDC3 attach (`attachNativeFdc3`)

`packages/interop/src/transport/nativeFdc3.ts` — the opportunistic handle onto the container's own FDC3 fabric, plus the reserved shapes the native planes ride. It lives in `interop` rather than in `platform` or `kernel` because three consumers need it: the app client (dual-wiring intent listeners), the router (native delivery), and the kernel broker (its own proxy listener).

**Owns**

- `attachNativeFdc3(brokerUuid, logger)` → `NativeFdc3 | undefined` — connect to a kernel-owned interop broker and obtain an FDC3 2.0 handle.
- `Fdc3Subset` / `Fdc3PrivateChannel` / `Fdc3Listener` / `Fdc3IntentResolution` / `Fdc3IntentMetadata` — the structurally-typed sliver of OpenFin's FDC3 2.0 surface (the `on*` function forms; no 2.2 `addEventListener`).
- `NATIVE_RESULT_TYPE` = `platform.nativeResult`, `NativeResultEnvelopeSchema`, `wrapNativeResult` / `wrapNativeFault` / `unwrapNativeResult` — the context-shaped envelope every native intent result rides, because FDC3 2.0 drops a result object with no `type` (`getResult()` → `NoResultReturned`). Two arms: `{ type, value? }` and `{ type, fault: SerializedError }`. `unwrapNativeResult` returns the value or **throws** `PlatformError.fromSerialized(fault)`; `wrapNativeFault` maps a non-`PlatformError` to `HANDLER_ERROR`, as the bus does. The arm is `fault`, never `error`: the OpenFin 44.146.101.5 `getResult()` rejects any result with a truthy `error` member as `IntentHandlerRejected` before reading `type`.
- `NATIVE_DEADLINE_MEMBER` = `platform.deadline` — the reserved context member carrying a native raise's absolute deadline (epoch ms), stamped by the router and stripped by the app's native listener.
- `RESOURCE_STREAM_INTENT_PREFIX` = `platform.GetResourceStream:`, `resourceStreamIntent(channelId)` / `resourceStreamChannelId(intent)` — the reserved per-channel stream intent.
- `RESOURCE_REQUEST_CONTEXT` = `platform.resource.request`, `RESOURCE_DATA_CONTEXT` = `platform.resource.data`.

**Refuses, and how it says so**

- Not under OpenFin → returns `undefined` immediately, **no log, no throw**. Absence is a normal mode.
- `fin.Interop.connectSync` missing → `warn` "native fdc3 unavailable: fin.Interop.connectSync is missing", returns `undefined`.
- A broker that hangs or throws → bounded by `CONNECT_TIMEOUT_MS` (3 000); `warn` "native fdc3 attach failed — falling back to the bus plane", returns `undefined`. **It never throws**, which is why every consumer treats `undefined` as "bus only" rather than handling a rejection.
- A client that connects but yields no FDC3 handle (`getFDC3Sync`/`getFDC3` both absent or throwing) → the half-attached client is released via `client.disconnect?.()` in a `finally`, then `undefined`. This is the one leak path and it is closed explicitly.

**Does not own**

- Installing the broker → `createKernelInteropOverride` in `@platform/kernel`, called from `apps/platform-services/src/kernel/boot.ts`.
- Deciding *when* to attach → `connectInterop({ nativeBroker })`; each app/window passes `{ uuid: 'platform-kernel' }` only under `isOpenFin()`.
- Retrying a failed attach → the caller. `Interop.native` is settled once at connect; `KernelInteropBroker` is the only consumer that busts its own memo and retries.

**Gaps and deviations**

- `Fdc3Subset` covers `addIntentListener`, `raiseIntent` and `createPrivateChannel` only — no `broadcast`/`addContextListener`/`getUserChannels` on the app-facing handle.
- The lifecycle getters on `Fdc3PrivateChannel` (`onAddContextListener`/`onUnsubscribe`/`onDisconnect`) are all optional and probed; a handle missing them degrades to a stream with no demand signal.
- `disconnect` is optional; on a runtime that does not expose it the interop client is never released.

**Proven by** — `packages/interop/test/nativeFdc3.test.ts` (unit; covers the two `undefined` paths and the result-envelope round trip). The attach itself is only exercised for real by the orchestrator's live OpenFin runs.

### IntentRouter / ChannelClient / BroadcastClient

`packages/interop/src/router/` — the FDC3-like verbs over the platform bus: intents as request/response, channels as named streams with a demand signal, broadcast as fan-out by context type. They are thin by design: routing policy lives in the kernel/bridge, so these hold no registry.

**Owns**

- `IntentRouter.addIntentListener(intent, handler)` / `raiseIntent(intent, context, { target, timeoutMs, signal })` — the bus intent plane on `platform/intents/<name>`.
- The `IntentHandler` meta contract: `{ intent, raisedBy }`, where `raisedBy` is `env.source.appId`.
- `ChannelClient.publish` / `onData` / `onListenerCount` / `serveSnapshots` — the data plane on `platform/channels/<id>`.
- `BroadcastClient.broadcast` / `addContextListener` — one topic per context type.

**Refuses, and how it says so**

- A payload on an intent topic that fails `IntentRaiseSchema` → `PlatformError(PROTOCOL_ERROR, 'malformed intent.raise on <topic>')` with the first three zod issues in `details`, delivered as an `error` envelope to the raiser.
- A raise whose `intent` differs from the listener's, or whose `target.appId`/`target.instanceId` is another participant → `IGNORE_REQUEST`. **Completely silent** — no reply at all, which is what lets a targeted raise ride a shared topic.
- An unaddressed raise with no live handler → **`TIMEOUT`**, not `NO_HANDLER`. The router has no registry; only the bridge and the kernel can fail fast.
- `raiseIntent`/`broadcast` with a context missing a non-empty string `type` → `ContextSchema.parse` throws a raw **zod** error, not a `PlatformError`.
- Channel messages for the wrong `channelId`, or of the wrong discriminated type → dropped silently by `onData`/`onListenerCount`; `serveSnapshots` returns `IGNORE_REQUEST`.

**Does not own**

- Ambiguity or launch resolution → `InteropRouterCore` (kernel topology) / the bridge's `IProviderResolver`.
- The subscriber **count** on `channel.listeners` → the .NET bridge authors it from MCP-side `resources/subscribe` only; a passive bus join never inflates it.
- Producer start/stop → `hostResource` in `@platform/platform`.

**Gaps and deviations**

- An unaddressed raise answered by whichever handler replies first — there is no first-writer-wins arbitration, so two live listeners on the bus plane race.
- `raisedBy` is `env.source.appId`, an honour-system claim; on the native plane it degrades to the literal `'native'` (see `@platform/platform`).

**Proven by** — `packages/interop/test/router.test.ts` (unit).

### @platform/kernel

`packages/kernel` — the container kernel and Interop Router *cores*, as plain classes with no window, no React and no OpenFin dependency. The windows that host them are `apps/platform-services`; the split exists so every kernel behaviour is testable headlessly with a `MemoryHub` and a fake `LifecycleSource`.

**Owns**

- `BusHub`, `PlatformBusPolicy`, `BusKey` — the container bus: delivery per recipient (see the next entry).
- `attestedAppId` / `LaunchLedger` / `isOutsideIdentity` / `isWindowOrView` / `DEFAULT_HOSTING_UUIDS` (`attestation.ts`) — the one rule that turns a container identity into an appId (the uuid; under a hosting uuid, only the app the launch ledger records for the window's name AND entity type), shared by the control plane's attested-registration check and the bus hub.
- `KernelControlPlane` — the container's registration authority and satellite ingress.
- `KernelRegistry` — live instances and their capabilities.
- `InteropRouterCore` — invocation delivery and launch-on-intent.
- `createKernelInteropOverride` / `DEFAULT_CONTAINER_AGENT_NAME` (`openfin-container`) — the OpenFin interop-broker override.
- `NativeResourceBridge` — the router-side native resource plane.
- `ContainerLifecycleWatcher` / `LifecycleSource` — container lifecycle as liveness.
- `AppDirectory` — the hosted app-registry client.
- `AllowAllIngressGate` / `IngressGate` — the satellite ingress seam.
- `BrowserTabLauncher` / `OpenFinWindowLauncher` / `createDefaultLauncher` / `AppLauncher`.

**Does not own**

- Any bus topic constants or message shapes → `@platform/interop`.
- The MCP surface (tool merging, `targetAppId` enums, schema validation before dispatch) → the .NET bridge. `KernelRegistry`'s doc states this explicitly: the kernel validates envelope identity and wire shape, the bridge validates schemas.
- Window creation policy or the app-registry document itself → `apps/platform-services`.

**Proven by** — `packages/kernel/test/kernel.test.ts`, `attestedRegistration.test.ts`, `lifecycle.test.ts`, `nativeResource.test.ts`, `remoteIntents.test.ts`, `busHub.test.ts`, `busKey.test.ts`, `launchLedger.test.ts` (the ledger rules, router-only reports, report-time liveness, grace versus gone, and one owner per channel id) (all unit) and `remoteIntents.live.test.ts` **(live** — needs a bridge on `:7346` reporting `transport: "wshub"`; skips itself otherwise).

### BusHub, PlatformBusPolicy and BusKey (the container bus)

`packages/kernel/src/busHub.ts`, `busPolicy.ts`, `busKey.ts` — every envelope of the container bus passes through the platform provider window, which delivers it per recipient. The hub is delivery only (connections, subscriptions, reply-inbox claims) and never interprets a payload; every judgement about a topic is the policy's. It lives in the provider window because registration, the router and launch must not depend on the bridge process, and the provider is already the identity authority.

**Owns**

- `startBusHub(options)` — claims the OpenFin Channel `platform-bus` for the provider window and attaches a `BusHub` in the same continuation; `BusHub.attach(provider)` wires `onConnection`, `onDisconnection` and the `sub`/`unsub`/`env` actions. Returns `{ ok: true, hub }` or `{ ok: false, squatted, reason, activity }` (an `unauthorized` entry): a failure is a result the caller must act on, not a throw. `Channel.create` is one `create-channel` action to the core and needs nothing `fin.Platform.init` provides, so the kernel calls this first in its boot.
- `BusHub.memberTransport()` — the provider's own in-process seat (role `provider`): a `Transport` the kernel's `PlatformBus` runs over, delivering asynchronously like the real ones.
- **Admission**, once per connection, from the identity the runtime supplied: an outside connection (`entityType: "external connection"` or any `runtimeUuid`) gets no app id and never the router role — the bridge role with the valid key, no role without one; the router role needs uuid **and** name (default `DEFAULT_ROUTER_IDENTITY` = `interop-router`/`interop-router`, the router application's main window); only a **window or view** (`entityType`) can hold the router role or an app id — an iframe or an unknown entity type is admitted like an outsider with no key; an identity with no `name` never matches the router role and gets no app id under a hosting uuid; every other window or view speaks for `attestedAppId(identity)`, evaluated on demand, so a launch reported or forgotten later counts.
- **Reply-inbox claims and bindings**: the first subscriber to `platform/replies/<id>` claims `<id>` and binds it to its identity key (`role:<role>` for a role, `<entityType>:<uuid>/<name>` otherwise). The claim is released on `unsub` and on disconnect; the binding stays, so only the same identity may claim `<id>` again (a reconnecting bridge, a reloaded window). A binding is dropped after ten minutes unheld (checked on every claim and departure) or by `forgetInstance(id)`, which the kernel boot calls when an instance unregisters or is evicted.
- **Sender binding**: an `env` must carry a `source.instanceId` whose inbox the connection holds right now, and from an app connection a `source.appId` equal to its app.
- `PlatformBusPolicy` — `maySubscribe` (categorical only), `maySend`, `mayDeliver` (asked per recipient at delivery time, so it answers everything that depends on the registry): replies to the claimant only; `platform/control` and `platform/broadcast/*` open; `platform/tools|templates|views/<appId>/…` served by that app and sent by roles; `platform/intents/<intent>` subscribed by apps, sent by roles, delivered to apps whose live registration binds the intent; `platform/channels/<id>` subscribed by apps and roles, sent by roles and the app that OWNS the channel (`KernelRegistry.channelOwner`, judged per envelope: a foreign desk can neither ask the owner for a snapshot nor forge data or listener counts), delivered to roles and the owner; `platform/sampling` served by the provider, sent by apps; the kernel/router/FDC3-remote plumbing for roles only, and on `platform/kernel/query` the API-key questions narrower still (`apiKeyQueryRole`): `kernel.query.apiKeyVerify` from the **bridge** role only, `kernel.query.apiKeyCreate`/`apiKeyList`/`apiKeyRevoke` from the **router** role only; anything else refused. `classifyTopic` reads the family from `TopicPrefixes`.
- The launch ledger as the hub uses it: the arrival of a connection the runtime vouches for (a window or view, not outside) marks a pending launch of its `(uuid, name)` connected when its entity type is the entry's; `hasConnection(uuid, name)` answers the kernel's report-time check, counting only such vouched-for windows and views (an outside process presenting a name through `requestingIdentity`, or an iframe, neither blocks a launch nor completes one); `rememberInstance(id)` (on re-registration) cancels a binding drop `forgetInstance` scheduled. `LaunchLedger` itself: entries `{ appId, launchId, entityType, pending }`; first report wins; `forgetLaunch` by launch id; `forgetWindow` on the container's word only; pending entries dropped after 120 s with no connection. Windows, views and frames share one name namespace per uuid (`browser-process.js`, `entityExists`), so two live entities cannot hold one name; the entity-type check keeps a later one from inheriting a recorded name.
- A refused app-topic subscribe is not retried until the next reconnect — acceptable because the router reports a launch before it creates the window, so a launched desk's app id is in place before it can subscribe.
- `BusKey` — 32 bytes from `crypto.getRandomValues`, base64url, memory only, constant-time `matches`, redacted `toString`/`toJSON`. Handed to `KernelControlPlane` to answer `kernel.query.busKey`.
- `withheldCount` and the `activity` event (`withheld`, at most once per connection and topic per minute; `unauthorized` for a refused connect; `register` when a bridge connects).

**Refuses, and how it says so**

- A connect presenting a key that does not match (from anyone) → `onConnection` throws `"UNAUTHORIZED: the bus key presented does not match the key this platform issued"`; the client's connect rejects with it; an `unauthorized` activity line.
- A malformed connect payload, or a runtime identity with no uuid or endpoint → `"PROTOCOL_ERROR: …"`, connect refused.
- `platform-bus` already in use when `startBusHub` claims it (the core's "channelName … is already in use") → **fails closed**: no hub is attached to anything, `squatted: true`, a `console.error` naming the squat ("… the container bus is COMPROMISED …") and an `unauthorized` activity entry. Never retried, no fallback fabric. Any other create failure → the same, `squatted: false`, carrying the core's message.
- A `sub` the policy refuses, to an inbox another live connection holds, or to an inbox bound to another identity ("…bound to another participant") → the dispatch rejects `"UNAUTHORIZED: subscribe to <topic> refused: <reason>"`. All topics of one `sub` are judged before any is applied.
- An `env` from a connection with neither role nor app, with an unclaimed `source.instanceId`, with another app's `source.appId`, or that the policy refuses → `"UNAUTHORIZED: send to <topic> refused: <reason>"`; for an API-key question from the wrong role the reason is `"<type> on platform/kernel/query is for the <role> role only"`.
- An action from a connection the hub never admitted → `"UNAUTHORIZED: this connection is not admitted to the bus"`; a malformed payload → `"PROTOCOL_ERROR: malformed <action> payload"`.
- A delivery `mayDeliver` refuses → **silent to the would-be recipient**; counted, and logged as a `withheld` activity line at most once per connection and topic per minute.
- A dispatch to a recipient that has just left → debug log, dropped.

**Does not own**

- The dev WebSocket hub (`BusHub` in `Platform.Core`, `/bus`) — untouched and policy-free by decision.
- What a topic's payload means → the participants.
- Whether a reply into an inbox came from the party the request targeted → nobody (out of scope; a reply from anyone is accepted).

**Gaps and deviations**

- A provider reload destroys the hub; every client's `onDisconnection` fires and each bus reconnects (with `wait: true`) to the new hub — the CLAUDE.md reload gotcha now applies to the bus too — and the new hub has a new key, so the bridge must be given it. A provider reload is already an unsupported state.
- The router role's default name is the router application's main-window name as the runtime assigns it (`name = uuid`); it is configurable on the hub, and the live run confirms it.
- **Channel-id squatting (residual, by design of "first live registrant wins")**: the first live instance to declare a channel id owns it, and nothing declares ownership ahead of time (the app directory does not list channels). So an app that registers another app's channel id while the rightful owner is not live — before it starts, or while it is reloading or has been evicted — owns that id until every one of its own instances goes away; meanwhile the rightful owner's registration of that resource (or result-channel tool) is refused per item, and its stream reaches nobody but the squatter. Choose channel ids unique to the app (prefix with the appId).
- **Residual squatting gap, stated precisely:** a client is handed the channel record as the provider's identity (`browser-process.js`, `createChannel`: `{ ...getEntityIdentity(creator), channelName, channelId }`), and `getEntityIdentity` keeps the outside markers only for a creator it finds among the external connections by the uuid presented; an outside process that sends a `requestingIdentity` naming an existing window comes back as `{ uuid, name, isExternal: false }`, its `runtimeUuid`/`entityType` dropped. So an outside process that creates `platform-bus` before the provider does, naming the provider window, is indistinguishable from the provider to every client, and no client-side check can catch it. Mitigation: early creation (the first step of the provider's boot, before `fin.Platform.init`) plus fail-closed detection when the name is taken; a squatter that wins the race is announced by the provider failing closed (the kernel window shows the bus compromised), not prevented. Same exposure class as squatting `interop-broker-<uuid>`.
- The hub's own check of its CLIENTS (an outside connection never gets an app id or the router role) is unaffected: `connectToChannel` hands the provider `{ ...e, endpointId, connectionUrl }` with the sender's raw identity `e`, so `entityType`/`runtimeUuid` survive on that side; only the provider record passes through `getEntityIdentity`.

**Proven by** — `packages/kernel/test/busHub.test.ts` (every policy row allowed and refused incl. the channel send rule, admission incl. entity types, nameless identities and the launch ledger, the key, inbox claim/release/binding/expiry, the fail-closed `startBusHub`, late registration and unregistration, sender binding, withheld rate limiting, the provider seat, and real `OpenFinTransport`/`PlatformBus` clients over an in-memory Channel fabric that mirrors the runtime's identity and error semantics), `busKey.test.ts` (unit).

### KernelControlPlane

`packages/kernel/src/controlPlane.ts` — the kernel *is* the thing answering `platform/control` in kernel topology, so apps speak the identical protocol they speak to the bridge in app-direct. It owns registration, forwarding, eviction and the satellite ingress choke point.

**Owns**

- The app-facing contract on `Topics.control`: `bridge.hello` (its own `sessionId`, `heartbeatIntervalMs` default 5 000), `capabilities.register` → `RegistrationAck`, `heartbeat`, `capabilities.unregister`, `task.complete`, `bridge.resync`.
- **Per-item acceptance** of `capabilities.register`, at the bridge's granularity (`CapabilityRegistry`): the header (type, `appId`, `instanceId`, `appTitle`, each item list being an array) is parsed strictly, then each tool, resource, template and view with its own schema. Only what parsed is stored and forwarded. The ack has a row per tool and resource (a refused one: `{ name, accepted: false, error }`, the first zod issue's message, `name` falling back to `"(unnamed)"` / `"(no uri)"`); a refused template or view is dropped without a row and only clears `accepted`.
- The kernel↔bridge link on `KernelTopics.kernelBridge`: forwarded registrations (delegated identity; only the items that parsed, refused tools, resources, templates and views stripped), heartbeat relay, `kernel.registry` launch-metadata push, and **replay of every registration on every bridge hello** (the healing path — no dirty flags, no retry queue).
- Satellite ingress on `KernelTopics.kernelIngress` — the single choke point every invocation passes through, with a −250 ms hop margin (`Math.max(budget, 500)`) so the innermost timeout surfaces first, and progress relayed up the *same* correlation. The ingress runs under the bus's `bus.serve` span (annotated with `platform.intent` / `platform.target.app_id`), and the router request is made with that context so the next hop nests beneath it; the sampling forward passes its context the same way.
- Liveness queries on `KernelTopics.kernelQuery` (`kernel.query.handlers`), and `kernel.query.busKey` — the key the hub issued, for the router window; refused `NO_HANDLER` when the kernel hosts no hub. Safe because the hub admits `platform/kernel/query` to platform roles only. Also the router's launch reports, `kernel.query.launch { name, appId, launchId }` → `{ recorded }` and `kernel.query.launchAborted { name, launchId }` → `{ recorded: false }`, accepted only from the router ROLE (the hub's classification on the attestation), recorded under the reporter's attested uuid as a pending `window` entry, never replacing an existing entry, and an abort removing only the entry its own launch created (unattested reports are acknowledged and recorded nowhere). Only a lifecycle eviction that means the window ENDED (`gone`: crashed, closed, destroyed) forgets the entry — never a grace-period or TTL eviction.
- **User-issued API keys** for the bridge's `/mcp`, through `ApiKeyService` (`packages/kernel/src/apiKeys.ts`, handed in as `apiKeys`; the provider boot keeps it in `localStorage` under `platform.apiKeys`): `kernel.query.apiKeyCreate { label, scope }` → `{ keyId, key }` (the only time the key exists outside the client: `mcpk_` + 32 random bytes base64url, an independent 8-hex `keyId`), `kernel.query.apiKeyList` → `{ keys }` (label, scope, `createdAt`, `lastUsedAt?`; no hashes), `kernel.query.apiKeyRevoke { keyId }` → `{ revoked }`, which also publishes `kernel.apiKeyRevoked { keyId }` on `KernelTopics.kernelBridge`, and `kernel.query.apiKeyVerify { sha256 }` → `{ valid: true, keyId, label, scope }` or `{ valid: false }`. Only SHA-256 hex is stored (no salt, no KDF: the secret is 256 random bits); every stored hash is compared on every verify, each in constant time; `lastUsedAt` is written at most once a minute per key.
- **One owner per channel id**: a registration's resource, or tool whose `resultChannelId` is, a channel id a live instance of a DIFFERENT app already declares is refused per item (`{ name, accepted: false, error: "channel <id> is owned by <app>; one app owns a channel id" }`) with an `unauthorized` activity line; the rest of the registration stands. The same app (another instance, a re-registration, a restart) is fine. Residual gap: the FIRST live registrant of a channel id owns it, so an app that registers an id before its rightful owner starts holds it until it goes away — nothing declares channel ownership ahead of time (the app directory does not list channels).
- Sampling forwarding on `Topics.sampling` — app → kernel → bridge, relayed back along both correlations. `samplingForwardTimeoutMs` default 65 000, an **outer** bound only.
- `attestationVerdict` — the one helper both authority-bearing app→kernel messages run: registration and `task.complete` (and `capabilities.unregister`). An attested claim must equal `attestedAppId(attested)`, the rule the bus hub assigns app ids by.
- `DEFAULT_HOSTING_UUIDS` = `['interop-router']` (`attestation.ts`) — the allow-list of container uuids trusted to host *other* apps' windows, and the reason a launch-on-intent desk attesting `{ uuid: 'interop-router', name: 'fx-trader' }` is fx-trader (and not the router).
- `announceEviction` — the single path both TTL and lifecycle evictions take, publishing the same `capabilities.unregister` frame to **both** `kernelBridge` and `Topics.control`.
- `KernelActivity` kinds: `register`, `unregister`, `evict`, `lifecycle`, `resync`, `bridge-hello`, `forward`, `ingress`, `ingress-rejected`, `unauthorized`, `withheld` (written by the bus hub), `warn`.
- Defaults: `appTtlMs` 15 000, `sweepIntervalMs` 5 000, `helloIntervalMs` 10 000, `forwardTimeoutMs` 3 000.

**Refuses, and how it says so**

- Malformed `capabilities.register` **header** (wrong `type`, empty `appId`/`instanceId`, an item list that is not an array) → `PlatformError(PROTOCOL_ERROR, 'malformed capabilities.register payload')` on the correlated response, first three zod issues in `details`. A malformed **item** refuses only that item (see Owns): one bad tool costs the app that tool, not its surface, and the client's sync loop is not sent round the same bad set forever.
- `registration.appId`/`instanceId` ≠ `env.source` → `VALIDATION_FAILED` naming both sides. Honour-system — it only proves the message is internally consistent, because the sender wrote both.
- A claimed `appId` the container contradicts → `UNAUTHORIZED` "registration of X refused: claimed appId X but the container attests uuid/name", plus an `unauthorized` activity line naming both. Nothing is registered. A window under a hosting uuid whose name no launcher reported → the same refusal, "…a window no launcher reported".
- A launch report from anything but the router role → `UNAUTHORIZED` "only the Interop Router reports launches; …" + `unauthorized` activity.
- An attested API-key question from the wrong role (verify from anyone but the bridge; create/list/revoke from anyone but the router) → `UNAUTHORIZED` "<type> is for the <role> role only" + `unauthorized` activity — the hub's rule checked again on the attestation. Unattested askers (the dev planes) are answered. With no `apiKeys` service → `NO_HANDLER` "this kernel runs no API-key service", which the bridge turns into a 503, never "invalid". A verify for an unknown hash → `{ valid: false }` with no reason. Stored keys that do not parse → read as none, with a warning log.
- A launch report for a `(uuid, name)` a live bus connection already holds, of any entity type (`identityLive`, the hub's `hasConnection`) → `UNAUTHORIZED` "… is already held by a live connection; launch report refused"; the router fails that launch with an `error` activity line and never creates the window.
- A registration whose `instanceId` is already held by a **different** app → `KernelRegistry.register` returns `false` → `UNAUTHORIZED` "instanceId already belongs to another app" + `unauthorized` activity. This is the one claim attestation cannot catch, because everything the rogue says about *itself* is true.
- `capabilities.unregister` for another `appId`, or failing attestation → **silently dropped** with an `unauthorized` activity line. It is a publish, so there is no correlation to fail — the activity feed is the only signal.
- `task.complete` for another `appId`, or failing attestation → **silently dropped** with an `unauthorized` activity line. Same reason.
- **Unattested** messages → *accepted*. Deliberate: the dev WebSocket and in-memory transports cannot attest, and refusing would outlaw dev-browser and app-direct mode. Enforcement is exactly as strong as the plane the message arrived on.
- Heartbeats → **pointedly not gated**. They carry no authority and sit on the hottest path.
- A heartbeat from an unknown `instanceId` → not relayed to the bridge; instead a `bridge.resync` is published on `Topics.control` naming that instance, with a `resync` activity line.
- Ingress failing the gate → `PlatformError(UNAUTHORIZED, 'ingress rejected: <reason>')` + `ingress-rejected` activity. `UNAUTHORIZED` rather than `VALIDATION_FAILED` because a policy refusal cannot be reshaped past.
- Malformed `kernel.ingress` / `sampling.createMessage` / `kernel.query` payloads → `PROTOCOL_ERROR` on the correlated response; the sampling case never touches the bridge.
- A foreign `bridge.hello` on `platform/control` → a `warn` activity line "is an app-direct bridge running?" — narrated, never acted on.
- A registration forward that fails → **not** surfaced to the app (it is registered with the kernel); a `warn` log, healed on the next bridge hello.
- `start()` twice → `PlatformError(INTERNAL, 'kernel already started')`.

**Does not own**

- Delivering an invocation → `InteropRouterCore` (the kernel hands off on `KernelTopics.routerRoute`).
- Native FDC3 brokering → `createKernelInteropOverride`, installed separately at the composition root.
- Listening to `fin.System` → `ContainerLifecycleWatcher`, injected as a `LifecycleSource` so the control plane keeps zero OpenFin dependency.
- MCP-surface validation beyond the wire schema (absolute URIs, input schemas of `type: "object"`, view links, result-channel collisions) → the .NET bridge, which judges the forwarded items again.
- Deciding a satellite's credentials → `IngressGate` (a stub here; see below).

**Gaps and deviations**

- `AllowAllIngressGate` accepts everything. The property that is real is *where* the gate sits, not what it checks.
- Registration forwarding is fire-and-forget from the app's perspective: an ack means the **kernel** accepted, not the bridge.
- `task.complete` is best-effort with no ack or resend — a frame lost while the bus is down means the approval window simply expires.
- Eviction announcements rely on the no-loopback rule to avoid echoing; a transport that delivered a participant's own publishes would break that assumption (the registry check makes it a no-op even then).

**Proven by** — `packages/kernel/test/kernel.test.ts`, `attestedRegistration.test.ts`, `lifecycle.test.ts`, `apiKeys.test.ts` (create, verify, revoke and its push, persistence through a reload, the hash never the key at rest, last-used resolution, the role refusals) (unit).

### KernelRegistry

`packages/kernel/src/registry.ts` — the kernel's view of live app instances, keyed by `instanceId`. Leaner than the bridge's `CapabilityRegistry` on purpose: validating the same thing in two codebases is how two validators drift.

**Owns**

- `register(registration, attested?)` — idempotent upsert per `instanceId`, returning `false` on a cross-app collision.
- `heartbeat(instanceId)` → `false` for unknown instances (the caller's cue to ask for a resync).
- `unregister(appId, instanceId)`, `sweep(ttlMs)`, `evictByContainerIdentity({ uuid, name? })`.
- `ownerOfResourceChannel(channelId)` — in-process resolution of a `platform.GetResourceStream:<id>` raise; **not a wire shape**.
- `appBindsIntent(appId, intent)` and `channelOwner(channelId)` — the registry questions the bus hub's policy asks per envelope (app-level). `channelOwner` is the app of the first live instance declaring the id (a channel-bound resource or a tool's `resultChannelId`); `appsDeclaringChannel(id)` is the registration-time ownership check.
- `liveHandlersOf(intent, contextType?, resultType?)` and `liveIntentsForContextType(contextType?, resultType?)` — the container's own half of FDC3 discovery, each candidate carrying the `resultType` its binding declares. Both apply the one result-type rule (`resultTypeMatches`), and the context-first form omits an intent left with no candidate. The result-type filter is exact and excludes apps that declared none — the same rule `IntentCatalog` applies to the socket origin, because a container app and an external agent must get the same answer about the same desks.
- `LiveInstance` including the stored `attested` identity, which is what makes a later `window-crashed {uuid, name}` able to name which registrations died.
- The `changed` event with reasons `register` | `unregister` | `evict`.

**Refuses, and how it says so**

- An upsert whose existing entry belongs to a different `appId` → returns `false` (the control plane turns that into `UNAUTHORIZED`). No state is mutated.
- `unregister` for an `instanceId` whose entry belongs to another `appId` → returns `false`, nothing removed, no event.
- `evictByContainerIdentity` against an **unattested** instance → never matches, silently. That is the correct answer, not a gap: guessing by `appId` would let one container event evict an unrelated WebSocket-connected app. Those instances keep the TTL backstop.
- A re-registration carrying no attestation → the previous attestation is **kept**, never erased (`attested ?? existing?.attested`). Attestation is a property of the plane, not of the message.

**Does not own**

- The launchable-app list → `AppDirectory`.
- Which of several live handlers should answer → `InteropRouterCore` (targeting/ambiguity) and the bridge.
- Tool/resource schema validity → the .NET bridge.

**Gaps and deviations**

- `ownerOfResourceChannel` is first-match-wins; two apps registering the same `channelId` is undefined behaviour rather than a refusal.
- `registeredAt` is preserved across an upsert but nothing tracks *how many* times an instance re-registered.

**Proven by** — `packages/kernel/test/lifecycle.test.ts` (`KernelRegistry.evictByContainerIdentity` block), `attestedRegistration.test.ts`, `remoteIntents.test.ts` (the discovery-narrowing block) — unit.

### InteropRouterCore

`packages/kernel/src/router.ts` — every validated invocation entering the container is delivered by this window: to a live instance, or by launching the declaring app first. It is stateless about liveness on purpose — two components tracking "who is alive" is a split-brain generator, so it asks the kernel.

**Owns**

- The `KernelTopics.routerRoute` handler, and the deadline chain: `deadline = now + (invocation.timeoutMs ?? defaultTimeoutMs 10 000) − hopMarginMs 250`.
- Targeting, ambiguity and the launch decision for intent invocations; direct topic dispatch for `request` invocations.
- **Launch-on-intent**: for a launcher with `windowName` (the OpenFin one: windows under the router's own uuid), first `kernel.query.launch { name, appId, launchId }` (a fresh id per launch), awaited — the kernel's launch ledger is what lets that window speak for the app, so the report precedes the window; a refused report fails the launch with an `error` activity line — then `AppLauncher.launch(entry)`, and on a launch failure `kernel.query.launchAborted { name, launchId }`, tried three times with a short backoff (the kernel's 120 s pending expiry is the backstop); a report that fails — refused, or its answer lost — is withdrawn the same way before the launch fails, since it may have been recorded; then polling `kernel.query.handlers` every `launchPollIntervalMs` (300) until the app's *own live registration* appears. The registry's intent declarations are routing hints, never schema contracts.
- Progress narration via `ProgressReporter` (`progressThrottleMs` 100, `progressMaxUpdates` 20), emitted unconditionally — the router cannot know whether the far MCP client asked for it, and the bridge relays only if it did. The "waiting" frame is paced to ~1 s rather than per poll tick.
- The FDC3 context stamp: `{ ...payload, type: invocation.contextType }` — the router is the last hop that knows the binding.
- Native delivery (`raiseNative`) when `options.native` is present: `fdc3.raiseIntent(intent, context, { appId })` → `getResult()` → `unwrapNativeResult`, raced against the remaining deadline. The context carries the invocation's absolute deadline as `platform.deadline`, because the runtime parks a raise at a listener that is not ready and can deliver it after the caller was answered `TIMEOUT`.
- `RouterActivity` kinds: `route`, `raise`, `launch`, `launch-blocked`, `error`; the `launchBlocked` event carrying `{ entry, error }`.
- Trace context: the route runs under the bus's `bus.serve` span (annotated with `platform.intent` / `platform.target.app_id`), and that context is threaded explicitly through the liveness query, the launch wait and the raise, so each is a `bus.request` child of the route and the desk's own span nests under the raise.

**Refuses, and how it says so**

- Malformed `router.route` payload → `PROTOCOL_ERROR` with the first three zod issues.
- More than one live handler and no target → `AMBIGUOUS_HANDLER` listing every candidate appId, "address a target".
- No live handler and no launchable candidate → `NO_HANDLER` "…and the app registry declares no launchable one".
- No live handler and several launchable candidates → `AMBIGUOUS_HANDLER` listing them.
- A target that is neither live nor declared launchable *for that intent* → `NO_HANDLER` naming both facts.
- An intent invocation whose `payload` is not a JSON object → `PROTOCOL_ERROR` "intent invocation payload must be a JSON object".
- A launched app that does not register before the deadline → `TIMEOUT` "launched 'X' but it did not register within the invocation deadline", `retryable: true`.
- `BrowserTabLauncher` blocked by a popup blocker (`window.open` returns `null`) → `PlatformError(INTERNAL, …, { retryable: true })` naming the fix, **and** a `launchBlocked` event so the router window can render a click-to-launch card. This is the dev-browser path; under OpenFin window creation is a platform API and cannot be blocked.
- `OpenFinWindowLauncher` with no `fin` → `INTERNAL` "OpenFin runtime not available in this window".
- A native raise that overruns → `TIMEOUT` from `withTimeout`. A result in the `fault` arm → the handler's own `PlatformError` (`fromSerialized`), so `HANDLER_ERROR` / `VALIDATION_FAILED` / `TIMEOUT` keep code and message. Any other fault (a runtime rejection) is normalised through `PlatformError.from` at the raise seam, because `getResult()` is thinner than our taxonomy.
- A native raise **never falls back to the bus** per invocation. A partial-attach container (router native, app not) fails the call honestly rather than papering over a broken fabric.
- `start()` twice → `PlatformError(INTERNAL, 'router already started')`.

**Does not own**

- Who is alive → `KernelControlPlane`/`KernelRegistry` via `kernel.query.handlers`.
- The gate on incoming invocations → `IngressGate` at the kernel; the router trusts what the kernel forwards.
- The launch *mechanism* → `AppLauncher`.
- Elicitation (asking a human which desk, or whether to launch) → the .NET bridge, before the invocation ever reaches ingress.

**Gaps and deviations**

- Native delivery targets by **appId only** — `invocation.target.instanceId` has no native mapping, so two windows of one app are indistinguishable on the native plane (the bus plane still honours `instanceId`).
- Native delivery carries **no trace context** — `fdc3.raiseIntent` has no place for the envelope's `traceparent`, so a natively delivered intent is the one container leg the bridge's trace cannot reach (the bus raise relays it).
- The "wait for registration" loop is a poll; a production kernel would offer an await-app-ready subscription.
- One extra bus round trip per intent for the liveness query, by design.

**Proven by** — `packages/kernel/test/kernel.test.ts` (`ingress → router → app` and `router native FDC3 delivery` blocks) — unit.

### Kernel interop broker (`createKernelInteropOverride`)

`packages/kernel/src/interopBroker.ts` — the `interopOverride` `fin.Platform.init` installs, making the kernel window *be* the container's Desktop Agent rather than sit beside it. It exists because a bare OpenFin platform's `handleFiredIntent` is **unimplemented**, so without it every `raiseIntent` in the container rejects.

**Owns**

- `handleInfoForIntent` / `handleInfoForIntentsByContext` — the **merge**: the kernel's own registry plus the bridge's `findIntent` fan-out across every connected Desktop Agent, as one answer. Remote candidates carry their own `desktopAgent`, which is what makes them addressable. The caller's `resultType` is passed to **both** halves, so the container's own apps are narrowed by exactly what the fan-out narrows peers by. It is read where the runtime's FDC3 2.0 client puts it (OpenFin 44.146.101.5): `findIntent` sends `{ name, context, metadata: { resultType } }` (`metadata` always present, `resultType` possibly `undefined`); `findIntentsByContext` sends the context alone, or `{ context, metadata: { resultType } }` when a result type was given — that wrapper is unwrapped (an object `context` beside a `metadata` member) and the bridge is sent the real context plus `resultType`. Container discovery lists **live** apps only: a container raise cannot launch (`setIntentTarget` parks an intent at a closed app), so a launchable one would be a candidate the caller cannot reach.
- `handleFiredIntent` — programmatic targeting via `setIntentTarget`, **never a resolver dialog**.
- The three-level addressing precedence: an explicit `target.desktopAgent` naming another agent → remote; else an explicit `appId` → local; else `resolveIntentTarget(intent)` (the resource-stream case) → local; else an error.
- `targetIntent` — one `setIntentTarget({ uuid, name })` call. The runtime looks the target up by window **name** only, never rejects for a missing listener, and parks the intent until one registers; there is no uuid-only retry, which would key the intent under an undefined name. A rejection that does occur reaches the raiser.
- The **proxy listener** that settles a remote raise's `getResult()`: an interop client to its own broker, one memoised intent listener per intent *name*, the raise targeted at the kernel's own identity, and the relayed remote result returned from that listener.
- The **proxy PrivateChannel** that makes a remote agent's result channel usable: `createPrivateChannel()` on the kernel's own handle, returned from the proxy listener so `getResult()` settles with a real channel; the three `on*` lifecycle getters reported outward as `fdc3.remote.channelEvent`; inbound broadcasts re-broadcast onto it; and inbound `closed` / a refused ack / `linkLost` each retiring it. Keyed on the PAIR `(desktopAgent, channelId)` — an id is unique only within its creator, and `channelKey` joins on `::`, which `AgentNames.Sanitize` guarantees cannot appear in an agent name.
- `RemoteChannelLink` — the two-way tap (`deliver` / `linkLost`) handed to the composition root at construction, so the broker stays free of bus plumbing.
- `REMOTE_RAISE_TOKEN` = `platform.remoteRaiseToken` — the correlation stamped on a **copy** of the context (FDC3 base contexts are `additionalProperties: true`, and the copy reaches nothing but the kernel's own listener).
- `NOTHING_CONTEXT_TYPE` = `fdc3.nothing` for a raise that carried no context.
- `PROXY_DELIVERY_WINDOW_MS` = 30 000 — the sweep on a parked remote answer.
- `KernelBrokerHooks` — the seam through which the composition root supplies registry lookups and the three bridge calls, keeping this file free of transport plumbing.
- `DEFAULT_CONTAINER_AGENT_NAME` = `openfin-container`.
- The sanctioned `any` confinement: the runtime hands us an `InteropBroker` base class no structural interface can express.

**Refuses, and how it says so**

- A targetless raise with no `resolveIntentTarget` hit → throws `Error('no target on intent raise — kernel routes programmatically only, no resolver')`, rejecting the app's `raiseIntent`. **Never a dialog.**
- A raise naming another `desktopAgent` but no `appId` → `Error("a raise at desktop agent 'X' must name an appId")` — the same rule as on the socket, where `raiseIntentRequest` MUST carry `app`.
- A remote raise with no `raiseRemoteIntent` hook wired → `Error("no bridge link — cannot raise …")`.
- A failed remote raise → throws an `Error` whose **message is the FDC3 error literal** (`answer.error`), so a container app branches on the same literal a remote agent would. It surfaces on the raise even when the failure was in the *result* phase, because a failed answer carries no `IntentResolution` to build from.
- A fan-out that throws or is unwired → **swallowed**; the app still gets the container's own apps, with an activity line "remote fan-out unavailable (…) — answering with container apps only". Narrowing discovery is never worth failing a call over.
- Peers that answered with an error → surfaced only as an activity line naming them and their `errorDetails`; FDC3's `AppIntent` has nowhere to put provenance.
- A proxy listener that could not be registered while on-container → an activity line "no proxy listener for 'X' — the raise resolves but getResult() will not settle". Loud on purpose: a silent version would be the least diagnosable failure available.
- A delivery at the proxy listener whose token matches nothing (arrived after its sweep, or something else targeted the kernel) → the listener **throws** `Error("no remote answer is waiting for this 'X' delivery")`. Returning nothing would look like a legitimate void result.
- A failed attach → **both** memos (`proxyFdc3` and the per-intent listener) are dropped so the next raise retries. `attachNativeFdc3` reports a merely-busy runtime as `undefined` rather than a throw, so memoising it would strand every later raise on one unlucky boot moment.
- A Channel arm on a fabric with no `createPrivateChannel`, a `createPrivateChannel` that throws, or an answer carrying a channel but no creating agent → the raise still resolves and `getResult()` settles with **nothing** (the void arm), with an activity line naming which. A rejection here would say the remote handler failed, which is not what happened.
- An inbound broadcast or `closed` for a pair this kernel does not front → an activity line, never a throw. Notably a right-id/wrong-agent push is *not* delivered, which is the whole point of the pair key.
- A holder event the bridge answers `{ accepted: false }` → the proxy is disconnected and forgotten, with an activity line "the bridge no longer tracks result channel …". A holder that cannot be told is a holder streaming into a void.
- A holder event whose bus request throws or times out → narrated only. The authoritative end of a channel is a `closed` push or a refused ack, never a missing reply.

**Does not own**

- Speaking to other Desktop Agents → the .NET `Fdc3.Core`/`Fdc3.Server`; the broker only calls the hooks.
- The bus wiring behind those hooks → `apps/platform-services/src/kernel/boot.ts` (`askBridge` on `platform/fdc3/remote`, the `platform/fdc3/remote/channel` subscription, and the `connected{reconnected}` edge that calls `linkLost`).
- Loop protection → the bridge (the self-target refusal, `IRaiseLoopGuard`). The broker only supplies `source.appId` for the guard.
- Authorisation. `callerAppId` reads `name` before `uuid` and is explicitly *attribution, not authorisation*; the authorisation-grade version is the control plane's attested-registration check.
- PrivateChannel hosting → the runtime's `InteropBroker` base class (runtime 44.146.101.5). It answers `createPrivateChannelProvider` by running a `PrivateChannelProvider` in this window, for every container PrivateChannel, resource streams included, so every broadcast on one crosses this window; nothing here overrides it.
- Intent results → the handling app's listener wrapper publishes them on the raise's own IAB result topic and the raiser's `getResult()` subscribes to it, so a local intent result never passes this broker.

**Gaps and deviations**

- The **return shapes** of all three overridden methods are `Promise<unknown>` in OpenFin's own declarations. Answering with an FDC3 `AppIntent`/`AppIntent[]` is an assumption about how OpenFin's FDC3 layer maps broker answers, confirmed only by the live run of 2026-07-27.
- Three further runtime assumptions live in `proxyRemoteResult` (that the intent object passed to `setIntentTarget` is the one delivered, that a kernel-window client is addressable by the kernel's identity, that a handler's return value settles `getResult()`); each fails safe as an unsettled `getResult()`, never a wrong result.
- The Channel arm adds a fourth, and it is OpenFin's rather than ours: that a PrivateChannel minted in the KERNEL window survives the intent-result boundary as a usable channel in the *desk's* window, and that its lifecycle getters fire from the desk's actions. The resource plane relies on the same mechanism in the opposite direction (an app mints, the router consumes — proven live); this direction is only proven by an OpenFin run. Fails safe as a stream nobody subscribes to.
- The proxy channels are **not** retired when the kernel's own broker is reinstalled: a provider reload is already a relaunch-the-container condition, and there is no `rebindNative` on this path.
- The container agent name exists in two places (here and the bridge's `Fdc3:ContainerAgentName`); a mismatch costs a refusal, not a loop. Demo-grade, recorded in `docs/PRODUCTION-READINESS.md`.
- The proxy client and its listeners are **never released** — they live as long as the platform provider window. Bounded by the container's intent vocabulary, not by traffic.
- **Reloading the kernel window silently stops intent delivery.** The broker is installed once by `fin.Platform.init`, apps' interop clients stay bound to that installation, so after a provider reload no handler runs, nothing is logged, and `getResult()` hangs until the container is relaunched. Open item in TASKS.md; the fix would be apps re-attaching on a provider-restart event plus the kernel refusing loudly if a broker is already installed.

**Proven by** — `packages/kernel/test/remoteIntents.test.ts` (unit; discovery merge, remote routing, the proxy listener incl. concurrent same-intent raises and the attach retry, and the proxy PrivateChannel incl. every teardown path, the pair key and the no-`createPrivateChannel` degradation), `nativeResource.test.ts` (`kernel interop broker resolver` block), and `remoteIntents.live.test.ts` **(live** — real bridge + real independent agent, though it drives the *wire* with a bus client standing in for the kernel; the runtime mapping itself is only proven by the orchestrator's OpenFin runs).

### NativeResourceBridge

`packages/kernel/src/nativeResourceBridge.ts` — the **router-side** half of native resource streaming. It lives in the router, not the kernel, so the kernel's own code (registry, ingress, control plane) never handles a datum. The kernel window is still a hop on every datum: the interop broker in the kernel window hosts each PrivateChannel's provider (see "Kernel interop broker" above), so app → kernel window → router is the native data path (ARCHITECTURE "Native resource streaming (Stage 4B)").

**Owns**

- Per-channel demand translation: on the bus `channel.listeners` 0→1 edge it raises `platform.GetResourceStream:<channelId>` **untargeted** (the kernel broker resolves the owner from its registry), takes the `PrivateChannel` from `getResult()`, and republishes each `platform.resource.data` context onto the bus channel — so the bridge's cache and `notifications/resources/updated` machinery is entirely untouched.
- Teardown on →0: drop the context listener, `pc.disconnect?.()`. **No PC pooling** — re-raised next time demand appears.
- Channel **discovery by snooping** `platform/control` registrations — no new wire shape and no shadow registry.
- The late-router heal: a heartbeat from an instance whose registration it never saw earns a `bridge.resync` on `Topics.control`, paced by `RESYNC_REASK_MS` (10 000).
- Reconciliation of a count flap that lands mid-handover (`engaging` / `dirtyWhileEngaging` — deferred, then reconciled **once** against the final level, never level-triggered forever).
- **Retry of a failed handover** while the channel's last count is above zero: jittered backoff (`backoffDelay`, full jitter) under a ceiling of 1 s doubling to a 15 s cap (`handoverRetryBaseMs` / `handoverRetryCapMs`). Cancelled, with its backoff reset, by the count reaching 0, a disengage, `rebindNative`, `unwatch` or `stop()`; a handover that lands resets it too. A rebind re-raises every channel with demand on the new fabric at once, a channel waiting out a retry included.
- `handoverTimeoutMs` default 3 000.

**Refuses, and how it says so**

- A handover that times out or throws (the raise, `getResult()`, or joining the channel) → `warn` log "native resource handover failed; bus plane still serves this channel"; a channel that was handed over but could not be joined is disconnected; `pc`/`dataListener` reset; the retry above is scheduled. **No error reaches the MCP side** — the bus plane keeps serving, so mixed containers never break, and a natively attached app's producer (which takes demand from the native plane only) starts once a retry lands instead of waiting for the count to leave zero.
- Demand falling to 0 (or `stop()`) while a handover is in flight → the freshly-minted PC is disconnected rather than leaked. Checked twice: after `getResult()` and again after the awaited `addContextListener`.
- A registration frame whose header the kernel would refuse (`RegistrationHeaderSchema`) → returned silently, no reconcile. A malformed **resource** in an otherwise good frame is skipped alone, so discovery watches exactly the resources the kernel accepted.
- `start()` twice → a plain `Error('NativeResourceBridge already started')` (not a `PlatformError`).

**Does not own**

- The subscriber count → the .NET bridge authors `channel.listeners` from MCP-side `resources/subscribe` only. The router's own bus join is passive and never inflates it.
- Minting the PrivateChannel → the app side (`createNativeResourcePlane` in `@platform/platform`).
- Snapshots — `resources/read` is request/response and **stays on the bus** in both modes.
- Crash translation for a dead app's PC → `ContainerLifecycleWatcher` + `KernelControlPlane.announceEviction`, which publishes `capabilities.unregister` on `platform/control` where this class is listening.

**Gaps and deviations**

- One asymmetric edge is accepted: an app whose native attach succeeded while the **router's** failed has handed its demand signal to a consumer that never engages — its producer stalls rather than double-runs (the safe direction).
- Discovery is snoop-only, so correctness depends on the resync heal; a router that restarts and whose resync frames are all lost stays blind to that instance until it re-registers for another reason.

**Proven by** — `packages/kernel/test/nativeResource.test.ts` (unit; incl. the late-router heal, the mid-handover count flap and, under fake timers, the handover retry: backoff, cap, every cancel path, the join failure and the rebind).

### ContainerLifecycleWatcher

`packages/kernel/src/lifecycleWatcher.ts` — runtime lifecycle events in, registry evictions out. It exists because heartbeats can only infer death from silence (honour-system, and a whole TTL window late) while the runtime simply knows: the 4B spike timed `view-crashed` at ~12 ms after a task-manager kill, against ~60 s of blindness from both candidate demand primitives.

**Owns**

- The watched `fin.System` event set: `view-crashed`, `window-crashed`, `application-crashed` (crash → evict **and** destroy); `view-destroyed`, `window-closed`, `application-closed` (close → evict only); `window-not-responding` (grace timer); `window-responding` (cancel).
- `APPLICATION_SCOPED` = `application-crashed`, `application-closed` — their `name` is dropped deliberately so eviction takes **every** window of the dead application.
- The **grace timer** for a frozen window: `notRespondingGraceMs` default 15 000, matching the control plane's `appTtlMs` so the one case lifecycle cannot decide immediately is never *slower* than the backstop. Repeated stalls do not extend it.
- Grace-timer storage as `uuid → (window name → timer)`, nested rather than a composite key because the container, not us, owns the rule about what characters a uuid or window name may contain.
- `destroyViaOpenFin` — `View.destroy()` / `Window.close(true)` / `Application.quit(true)` by event kind. Destroying the corpse is what frees the container's own channel primitives; evicting only fixes the MCP surface.
- `LifecycleObservation` / `LifecycleDisposition` (`evict` | `grace-armed` | `grace-cancelled` | `observed`) — every event it sees is narrated, mapped or not.
- The `LifecycleSource` seam the control plane accepts.

**Refuses, and how it says so**

- An event carrying no `uuid` → narrated as `observed` with "…carried no uuid — ignored" and **not acted on**. A shape surprise must surface on the feed rather than become a bogus eviction.
- An event the runtime does not emit → each subscription is wrapped **individually**; a rejection or throw costs a `warn` for that one event and the rest of the set is still wired.
- A `destroyEntity` hook that throws synchronously or rejects → `warn` "could not destroy crashed entity". It runs through a resolved promise specifically so a synchronous throw cannot escape into the runtime's event dispatch and take the rest of that event's listener chain with it.
- No `fin.System` surface (dev browser) → an `info` log "container lifecycle liveness inactive (heartbeat/TTL only)" and every path is inert. `attached` reports `false`.
- `start()` twice → `PlatformError(INTERNAL, 'ContainerLifecycleWatcher already started')`.
- A grace cancel is deliberately **uuid-tolerant**: a nameless cancel clears the whole application's bucket. A missed cancel is the worst failure available — the timer would outlive the entity and evict a *relaunched* instance with the same container identity.

**Does not own**

- Which registrations a dead entity held → `KernelRegistry.evictByContainerIdentity`.
- Announcing the eviction downstream → `KernelControlPlane.announceEviction`. The watcher's feed line says "evict **signal**" because one death is a cascade (`window-crashed`, then `application-crashed`/`application-closed`/`window-closed` within ~60 ms) and only the first takes anything.
- Whether to run at all → the composition root constructs it behind `isOpenFin()`.

**Gaps and deviations**

- Destroying the corpse is **unconditional** — it runs on every crash event, including entities that never joined the platform. Deliberate: the kernel is the platform provider, the target is already dead, and gating on "did we have a registration?" would skip exactly the case where an app died mid-registration while holding channel connections.
- Our desks are classic apps, so a kill fires `window-crashed`, **not** the `view-crashed` the 4B spike measured on a views-based harness. Betting on the spike's event name alone would have shipped a watcher that never fired.
- No coverage at all in dev-browser or app-direct mode; heartbeat/TTL is the whole story there.

**Proven by** — `packages/kernel/test/lifecycle.test.ts` (unit; incl. the cascade, the uuid-tolerant cancel, a rejecting and a synchronously-throwing destroy hook, and the one-bad-event-costs-one-event wiring).

### AppDirectory, launchers and IngressGate

`packages/kernel/src/appDirectory.ts`, `launcher.ts`, `ingressGate.ts` — the three host-specific seams the kernel and router depend on but do not implement. Each is an interface plus one or two concretes, so the routing logic that calls them stays host-agnostic.

**Owns**

- `AppDirectory.fetch(url)` / `lookup(appId)` / `declaringIntent(intent)` / `toKernelRegistryMessage()` — the client for the hosted app registry (`apps/platform-services/public/app-registry.json`).
- The standing rule that the registry is **launch metadata, not registration**: no schemas travel in `kernel.registry`, because schemas belong to the running app and a registry copy would drift from the deployed code.
- `AppLauncher` with `BrowserTabLauncher` (dev, `window.open(url, appId)` — named so relaunching reuses the tab) and `OpenFinWindowLauncher` (`fin.Window.create({ name: appId, url, autoShow: true, 1280×820 })`). `createDefaultLauncher()` picks by `isOpenFin()`.
- `IngressGate` / `IngressVerdict` — the seam every satellite invocation passes through, plus `AllowAllIngressGate`.

**Refuses, and how it says so**

- Registry unreachable → `PlatformError(INTERNAL, 'app registry unreachable at <url>', { retryable: true })`. Both boot files catch it and log "launch-on-intent disabled" — the kernel's core job does not depend on it.
- Registry returning non-2xx → `INTERNAL` "…returned <status>", retryable.
- Registry that fails `AppRegistrySchema` → `VALIDATION_FAILED` "…is malformed" with the first three issues. Loud on purpose: a malformed registry is a deploy-time defect, not a runtime blip, and routing with a half-parsed document would be worse.
- `AllowAllIngressGate.validate` → always `{ ok: true }`. **It refuses nothing.** The `Envelope` parameter is unused today and is exactly what a real gate needs (source identity plus the transport session it arrived on).

**Does not own**

- Where a satellite's API key lives → deliberately **not on the wire**: `KernelIngressSchema` has no key field to "fill in later", because a key repeated in every payload gets logged, replayed and eventually pasted somewhere it should not be. Production credentials ride the transport/session.
- Refreshing the registry — it is fetched once at boot in both windows. A production kernel would refresh periodically or on a push.

**Gaps and deviations**

- The ingress gate is a stub; the property that is real is that every invocation passes through exactly one choke point.
- `BrowserTabLauncher`'s `window.open` outside a user gesture is popup-blocked by default, which is exactly what an MCP-triggered launch is — hence the retryable error and the router window's click-to-launch card. Some embedded browsers **navigate the Interop Router's own tab** instead of opening a new one, which kills the router's bus seat and makes every subsequent invocation time out; the recovery is to reopen `router.html`.

**Proven by** — `packages/kernel/test/kernel.test.ts` (launch-on-intent via a fake `AppLauncher`) — unit. `AppDirectory.fetch`'s failure paths are not directly covered.

### @platform/telemetry-web

`packages/telemetry-web/src/index.ts` — the composition-root half of tracing on the TypeScript side: the mirror of the OpenTelemetry block in the bridge's `Program.cs`. The libraries never see it; a page calls it once at boot.

**Owns**

- `enableWebTracing({ serviceName, otlpUrl?, console? })` — an `@opentelemetry/sdk-trace` `TracerProvider` with the page's `service.name`, a `SimpleSpanProcessor(ConsoleSpanExporter)` when `console` is on and a `BatchSpanProcessor(OTLPTraceExporter)` when `otlpUrl` is set, installed as the global provider beside a `StackContextManager` (no global propagator: the libraries render `traceparent` themselves). **Registers nothing when neither switch is on** — the bridge's "sane with nothing installed" rule — so the libraries' spans stay the API's no-ops and every hop relays the context it was handed.
- `enableWebTracingFromEnv(serviceName, import.meta.env)` — the same, switched by `VITE_CONSOLE_TRACES=true` / `VITE_OTLP_TRACES_URL`, so each app boot is one line. Called by the kernel, the router, fx-trader, fx-sales and the gallery.
- The choice of **no zone-patching context manager**: the libraries thread trace context explicitly, so the SDK's default `StackContextManager` (synchronous scope only) is enough.

**Does not own**

- Which spans exist, their names and attributes → `@platform/interop` (`tracing.ts`, `PlatformBus`).
- The bridge's own export → `Platform.Server` (`Telemetry:*` options).

**Gaps and deviations**

- Console and OTLP are the only exporters; there is no sampler configuration, so a page that exports exports everything.
- Typecheck only — no unit test of its own; the spans it would export are proven by the libraries' tests against an in-memory SDK.

### @platform/platform

`packages/platform/src/client.ts` — the app-facing registration API: zod in, JSON Schema on the wire. It is a separate package from `interop` because it is the only place that calls `z.toJSONSchema()` on an *app-authored* schema, which is why `zod` is a `peerDependency: ^4` here and an ordinary dependency in `interop`/`kernel`.

**Owns**

- `connectPlatform(options)` → `PlatformClient`.
- `registerIntentTool(spec)` — with an optional `handler`, in which case the intent listener is wired here off `spec.intent` (the intent name is declared **once**) behind input validation, and unwired by `unregisterTool`. `spec.resultType` (optional) becomes the binding's declared FDC3 result type; it is **never derived from `spec.output`**, because a zod schema is a shape and a result type is a vocabulary name.
- `registerIntentTool({ resultType: 'channel<X>', resultChannel: { channelId, start } })` — the **intent whose answer is a stream**. `start`/stop is the same demand-driven producer contract `registerResource` uses (it is `hostResource` underneath, keyed by tool name rather than URI, with a null snapshot because a result channel has no `resources/read`), and the bridge mints one PrivateChannel per raise over that channel. The `handler` still runs and its value is what the **MCP** projection of the same tool returns — one registration, a stream for a Desktop Agent and a value for an agent. Disposed by `unregisterTool` and by `close()`, including for a handler-less spec.
- `registerRequestTool(spec)` — served on `toolRequestTopic(appId, name)` = `platform/tools/<appId>/<name>`.
- `registerResource(spec)` → `ResourceHostHandle<T>`.
- `registerResourceTemplate(spec)` — reads on `templateReadTopic(appId, templateName)` = `platform/templates/<appId>/<name>/read`, completions on `templateCompletionTopic(...)` = `.../complete/<variable>`. `ExtractPathVars<T>` types `read`'s variables and `complete`'s keys from the `{var}` names at **compile** time.
- `registerView(spec)` / `unregisterView(name)` — an MCP Apps view, read on `viewReadTopic(appId, name)` = `platform/views/<appId>/<name>/read` and answered with `{ html: await spec.html() }` on every read. The definition is built by **parsing** `ViewDefinitionSchema`, so a bad name or permission fails at the register call. Tool specs take `view` (a registered view's name) and `visibility` (`['model']`, `['app']`, or both)
- `unregisterTool(name)` / `unregisterResource(uri)` / `whenRegistered()` / `close()`.
- `toolResult(structured, { resourceLinks })` and `deferredResult(deferralId, immediate, { resourceLinks })` — the two result wrappers.
- `resolveDeferred(deferralId, result)` — the out-of-band `task.complete`, keyed by id rather than a closure because the listener that created the draft and the button that approves it are different call stacks.
- `requestSampling(request)` — the inverted arrow; default `timeoutMs` 65 000, an **outer** bound only.
- The **sync machinery**: a dirty-version reconciliation loop, not a message queue. Every mutation bumps `version`; a single-flight `syncLoop` re-sends the **full** capability set until `ackedVersion` catches up, with a 25 ms debounce collapsing a startup burst into one message and jittered backoff (`registrationBaseMs` 500, `registrationCapMs` 10 000) on failure.
- Re-registration triggers: a `bridge.hello` with a new `sessionId`, a directed `bridge.resync` naming *this* instance, and a bus reconnect (`connected` with `reconnected: true`).
- Heartbeats at the cadence `bridge.hello` advertises (initial default 5 000).
- `pagehide` → best-effort `capabilities.unregister` **plus suspend**; `pageshow` with `persisted: true` → resume and re-register. Suspension is the anti-zombie measure: without it a bfcached page's stray timer tick emits a heartbeat, earns a resync, and resurrects a surface nobody can see.
- `assertIconsSafe` — the registration-time icon scheme guard.
- Dual-wiring: when `interop.native` is present, the **same** `runValidated` body is also wired via `native.fdc3.addIntentListener`. That listener **never throws**: a result is returned as `wrapNativeResult`, and any fault (validation included) as `wrapNativeFault`, because a thrown handler reaches the raiser as a bare `IntentHandlerRejected` and makes the runtime's broker mark the listener not ready. It strips `platform.deadline` from the context before validation and the handler.

**Refuses, and how it says so**

- A duplicate tool name → `PlatformError(VALIDATION_FAILED, 'tool already registered: <name>')`, thrown synchronously at the register call.
- A duplicate resource `uri` or template `uriTemplate` → `VALIDATION_FAILED` "resource already registered" / "resource template already registered".
- A `resultChannel.channelId` that is a registered resource's `channelId`, or a resource `channelId` that already hosts a result channel → `VALIDATION_FAILED` `<label>: channel "<id>" is already …; a result channel and a resource cannot share a channel id`, thrown at the register call before anything is hosted, in either order. Both publish an absolute `channel.listeners` count on the channel, so they would overwrite each other's demand. The bridge refuses the same tool per item; this puts the error where the mistake was made.
- A duplicate view name → `VALIDATION_FAILED` 'view already registered: <name>'; a view name outside the tool-name pattern, or a permission outside the four → a zod `ZodError` thrown at `registerView`. A tool whose `view` names no registered view is **not** caught here: the bridge refuses it per tool in the registration ack
- An `input` schema that is not an object schema → `VALIDATION_FAILED` `tool "<name>": input schema must be an object schema (got type "<x>")`, at **registration** rather than at call time.
- An icon `src` that is not `https:` or `data:image/*` → `VALIDATION_FAILED` `<label>: icon src must be an https: URL or a data:image/* URI (rejected "<first 40 chars>")`. This closes `javascript:`, `data:text/html`, `http:`, `file:` at the boundary the platform owns. It is **not** sanitization: a `data:image/svg+xml` payload can still carry active content, and rendering it inert stays the consuming MCP client's job.
- Handler input failing the registered zod schema → `PlatformError(VALIDATION_FAILED, 'invalid input for tool <name>')` with up to **5** `path: message` issue strings. Identical body on both the bus and native planes; on the native plane it is returned in the envelope's `fault` arm rather than thrown, and so is a throwing handler's error.
- A native delivery whose `platform.deadline` has passed → the `fault` arm with `TIMEOUT`, **without running the handler**. The runtime parks a raise at a listener that is not ready and delivers it on registration, so this is the only point where a call whose caller has given up can still be stopped.
- Any `register*` / `unregisterTool` / `unregisterResource` / `resolveDeferred` / `requestSampling` after `close()` → `PlatformError(DISCONNECTED, 'platform client closed')`. `whenRegistered()` rejects with the same.
- A registration ack that fails `RegistrationAckSchema` → `PROTOCOL_ERROR` 'malformed registration ack from bridge'; the sync loop treats it as a failed attempt and retries.
- A registration attempt that fails for any reason → **retried forever** with jittered backoff. The caller sees nothing except a pending `whenRegistered()` and `warn` logs — there is no give-up path.
- `unregisterTool` / `unregisterResource` with an unknown name/uri → a **silent no-op**, not an error.
- No connected client declaring the MCP `sampling` capability → `requestSampling` rejects with `PlatformError` code **`NO_HANDLER`** (raised by the bridge), which apps are expected to render in-UI rather than treat as a crash. `TIMEOUT` if the model is too slow.
- A sampling result that fails `SamplingResultSchema` → `PROTOCOL_ERROR` 'malformed sampling result from bridge'.
- `resolveDeferred` for a `deferralId` nobody is awaiting → **silently dropped at the bridge**. Apps may return `deferredResult` unconditionally; a manual, non-agent draft is harmless.
- A native intent-listener wire that fails → `warn` "native intent listener wiring failed; bus path unaffected". Fire-and-forget, so a slow or failed native attach never delays or breaks bus registration.
- `close()` teardown errors on the native listener → swallowed; teardown must not throw.

**Does not own**

- Enforcing the *output* schema → the .NET bridge validates handler results against the registered `outputSchema` before the MCP client sees them. The app re-validating (as both desks do with `CreateFxOrderResult.parse`) is belt-and-braces.
- Merging same-named tools across apps, or the `targetAppId` enum → the bridge.
- Where a deferred result goes → the bridge correlates `appId:deferralId` to a still-awaiting MCP task.
- Choosing which sampling-capable client answers → the bridge picks the most recently connected one.
- Which plane delivers → `Interop.native`'s presence, decided in `connectInterop`.

**Gaps and deviations**
- App handlers (`registerIntentTool`, `registerRequestTool`, template reads and completions) receive `(input, meta)` and **not the trace context** the bus served them under, so a bus request an app makes from inside a handler starts a fresh trace instead of nesting; the bus-level `bus.serve` span still covers the handler's duration. The seam to close it is this package's handler signature.

- Only `handler`-carrying specs are **dual-wired**. A decoupled listener added via `addIntentListener` is **bus-only**, so an app choosing that form is unreachable on the native plane. Every in-repo app uses the `handler` form.
- On the native plane `meta.raisedBy` falls back to the literal `'native'`, because OpenFin's FDC3 2.0 implementation delivers no `metadata.source.appId` to an intent listener. Stage 4C's attestation work does not close this — it attests the sender of a *bus* envelope, whereas this gap is inside the FDC3 fabric's own intent delivery.
- zod `.transform()` and refinements validate in-handler but never reach the wire schema (`z.toJSONSchema` with `io: 'input'`), so the bridge's pre-dispatch check is looser than the app's.
- No `rawSchema(jsonSchema)` escape hatch — a team that already has JSON Schema, or uses a different validator, cannot register without zod (ARCHITECTURE design-feedback #2, open).
- `task.complete` is best-effort with no ack or resend.
- `close()` disposes handles and sends a goodbye but cannot guarantee delivery; the TTL remains the backstop for crashes.

**Proven by** — `packages/platform/test/client.test.ts` (unit; 24 cases covering bulk registration, retry-until-available, resync, both intent planes and their unwiring, icon rejection, sampling both ways, deferrals, templates, views, and the native resource plane).

### hostResource, DemandSource and the native resource plane

`packages/platform/src/resourceHost.ts`, `nativeResourcePlane.ts`, `schema.ts` — the app-side resource lifecycle and the zod→JSON Schema conversion. `hostResource` is separately exported so an app can drive a producer without the whole registration client.

**Owns**

- `hostResource(channels, spec)` → `{ publish, producing, dispose }` — serves `channel.snapshot` (i.e. `resources/read`) and starts/stops the producer on the demand source's 0→1 / →0 edges.
- `DemandSource` — the injectable demand signal. Default: the bridge-authored bus `channel.listeners` count. Injected: PrivateChannel lifecycle.
- The **exclusive arbitration** rule: with an injected demand source the bus count is observed *only to be logged and ignored*, because under the native plane the router is itself a bus subscriber and reacting to both would double-count one logical consumer.
- The **one bus copy per datum** rule: `spec.onPublish` *replaces* the bus publish (the native plane fans out to PCs, the router republishes the single bus copy).
- `createNativeResourcePlane(native, channelId, logger)` — wires `platform.GetResourceStream:<channelId>`, mints a fresh `PrivateChannel` per raise as the intent **result** (the only handover shape FDC3 gives a PC), and derives demand from `onAddContextListener` / `onUnsubscribe` / `onDisconnect`.
- The `live` vs `listening` set distinction: a consumer that connects but never listens adds **no** demand; the +1 is on `onAddContextListener`, not on handover. Tracked separately so the router's →0 teardown (which fires unsubscribe *and* disconnect) decrements at most once.
- `toJsonSchema(schema)` (draft-2020-12, `io: 'input'`, `$schema` stripped) and `toToolInputSchema(schema, toolName)`.

**Refuses, and how it says so**

- A fabric handle with no `createPrivateChannel` → `createNativeResourcePlane` returns `undefined` with a `warn` "native fabric cannot mint PrivateChannels — resource stays on the bus plane". Never throws.
- A stream-intent listener that fails to wire → `warn` "native resource intent wiring failed; bus plane unaffected"; the promise rejection is caught, not propagated.
- A `pc.broadcast` that throws → `warn` "PrivateChannel broadcast failed"; the remaining PCs still receive the datum.
- A producer `start` that throws → logged at `error`; `stop` stays undefined so `producing` reports `false` and the next 0→1 edge retries.
- A producer `stop` that throws → logged at `error`; teardown continues.
- `publish` after `dispose` → silently returns.
- A raise arriving after `dispose` → the freshly-minted PC is disconnected immediately and still returned (the handover contract needs a value).
- An input schema whose JSON Schema `type` is not `object` → `VALIDATION_FAILED` at registration (see `PlatformClient`).

**Does not own**

- The subscriber count's truth → the .NET bridge.
- Consuming the PrivateChannel → `NativeResourceBridge` in `@platform/kernel` (the router).
- Snapshots on the native plane — `resources/read` is request/response and **stays on the bus** in both modes; the bridge serves reads snapshot-first with its cache only as fallback.

**Gaps and deviations**

- No PC pooling: a PC is minted on 0→1 and disconnected on →0, re-raised next time.
- If the app's attach succeeded but the router's failed, the producer **stalls** rather than double-running — the safe failure direction, and the reason partial-fabric detection was pushed to the lifecycle work.
- `toJsonSchema` silently loses `.transform()`/refinement semantics; only the structural shape reaches the wire.

**Proven by** — `packages/platform/test/client.test.ts` (the native-plane cases: PC-driven demand, PC-only publishing, dispose unwiring the stream intent) — unit.

### @demo/fdc3-agent

`packages/fdc3-agent` — a minimal FDC3 Desktop Agent Bridging **client** that shares no code with the bridge. It exists so the bridge's wire is proven FDC3-shaped rather than accidentally C#-shaped, and so a demo can show an external process raising into the container. Zero dependencies (global `WebSocket`, Node 22+); `zod` is a peer.

**Owns**

- `wire.ts` — the TS mirror of the C# bridging records, field names quoted verbatim from `spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/{api,bridging}/`. C# twins: `Fdc3.Core/Protocol/BridgingEnvelopes.cs`, `BridgingIdentity.cs`, `IntentApiTypes.cs`, `IntentMessages.cs`, `ResponseErrorDetail.cs`.
- `IntentMessageTypes` — `findIntentRequest`/`Response`, `findIntentsByContextRequest`/`Response`, `raiseIntentRequest`/`Response`, `raiseIntentResultResponse`.
- `ConnectionStepTypes` — `hello`, `handshake`, `authenticationFailed`, `connectedAgentsUpdate`.
- `ResolveError` / `ResultError` / `BridgingError` — verbatim and complete, including that the timeout member's **wire value** is `ResponseToBridgeTimedOut` while the spec's TypeScript names the key `ResponseTimedOut`.
- `ResponseErrorDetailSchema` — the closed 24-member `ErrorMessages` union, as a **rejecting** `z.enum`. That rejection is what makes the package evidence: keeping it permissive is what let the bridge emit prose in `meta.errorDetails` unnoticed.
- `Fdc3Agent` — `connect()` (bridge speaks first with `hello`, the agent replies `handshake`, the bridge answers with the **assigned** name in `connectedAgentsUpdate`), `findIntent`, `findIntentsByContext`, `raiseIntent`, `close()`.
- The two-phase raise contract: the promise settles on `raiseIntentResultResponse`, and the preceding `IntentResolution` is handed back via the `onResolution` callback and in the resolved `{ resolution, result }`.
- **Provider mode** (`provides: { apps, onRaise, onRaiseChannel }`) — answering the `findIntentRequest` / `findIntentsByContextRequest` / `raiseIntentRequest` frames the bridge forwards, which is what makes it a peer other agents and the container can discover and raise at.
- Both halves of `PrivateChannel`. As a **holder**: `subscribeResultChannel(channel, contextType, handler)`. As a **creator**: `onRaiseChannel` returns a `ChannelProduction` (`{ channelId, onListen, onStop }`), consulted before `onRaise` so an intent declared as a stream cannot accidentally answer with a value; holders are counted so two of them are one producer, starting on 0→1 and stopping on →0. The creator half exists so the fourth direction of a result channel — a remote creator and a container holder — has a remote creator to raise at.
- `Fdc3BridgeError` — carries `fdc3Error` plus `errorDetails`, and suppresses the redundant parenthetical when the details say nothing the literal does not.
- `assignedName` — the name the **bridge** assigned, never the one proposed.

**Refuses, and how it says so**

- Any response whose `meta.errorDetails` or `payload.error` is not a member of the union → the zod parse **throws**. A bridge that writes prose there fails this agent's parse, by design.
- A raise request with no `app` → `RaiseIntentRequestPayloadSchema` rejects. Bridged raises are always pre-targeted.
- A context with no non-empty string `type` → `ContextSchema` rejects. (The *result* context is deliberately lenient — `IntentResultSchema.context` is any record — so a container desk's structured output need not be reshaped into a formal FDC3 context.)
- Provider mode, a raise at an app it does not front → `respondError(raiseIntentResponse, ResolveError.TargetAppUnavailable)`.
- Provider mode, a `findIntent` no app handles → `respondError(findIntentResponse, ResolveError.NoAppsFound)`.
- Provider mode, an `onRaise` that throws → `respondError(raiseIntentResultResponse, ResultError.IntentHandlerRejected)`.
- The human explanation for any of the above goes to `console.warn`, **never onto the frame** — the agent holds itself to the standard it exists to check.
- Connect not completing within `requestTimeoutMs` (default 3 000, the spec's recommended client wait) → `Error('timed out connecting to the fdc3 bridge')`.
- `authenticationFailed` → `Error('authentication failed: <message>')`.
- The socket closing with requests in flight → every pending fails with `BridgingError.AgentDisconnected`. A dropped socket is a stronger signal than any timer.
- A frame that is not JSON, or matches nothing → silently ignored.

**Does not own**

- Declaring its apps to anyone. `provides` is a purely **local** declaration: FDC3 bridging has **no `addIntentListener` message** (confirmed against the vendored `schemas/bridging/` file set — there is no such schema), so a peer's apps are only ever learned by the bridge fanning a `findIntent` out and this handler answering it.
- Assigning its own name → the bridge is "ultimately responsible for assigning each Desktop Agent a name"; a client only proposes via `requestedName`.
- Reconnection, channels, `open`, `findInstances`, `getAppMetadata`, broadcast → none are implemented; the agent speaks the intent subset only.
- The container's own FDC3 shapes → `packages/interop/src/protocol/fdc3Remote.ts` restates those separately, on purpose, so this package stays independent of everything in the container.

**Gaps and deviations**

- No reconnect: `close()` or a dropped socket is terminal for the instance.
- The creator half of `PrivateChannel` models only what a stream needs: it ignores `meta.destination` (broadcasting unaddressed and letting the bridge repeat per listening holder), and it never sends `eventListenerAdded`/`Removed` — which the bridge does not implement either.
- `ChannelProduction.channelId` is the caller's to keep unique **within this agent**, which is all FDC3 requires: the bridge keys on the (creating agent, id) pair, so another agent's identical id is not a conflict. Two productions of *this* agent sharing one id still would be.
- Provider mode's instance ids are synthesised (`app.instanceId ?? '<appId>-1'`) — good enough for a reference agent, not a real instance registry.
- `metadataOf` self-stamps `desktopAgent` with its own assigned name; this once masked a real bridge defect (the bridge was not stamping `desktopAgent` on collated peers' `AppMetadata`, which `agent-bridging/ref/findIntent.md` assigns to the bridge). Fixture coverage now exists for the unstamped-peer case.
- It now sets `meta.destination` on a targeted raise (copied from `app`, per `spec.md:531`) and accepts an optional `desktopAgent` on `findIntent`/`findIntentsByContext` to target one agent. Omitting it always was the second thing that masked a real bridge defect: a raise's `payload.app.desktopAgent` carries the same name, so a bridge routing off the payload alone looked correct against this agent — an agent that only ever sends the redundant copy is not evidence about the field that matters.

**Proven by** — `packages/fdc3-agent/test/wire.test.ts` (unit; golden-JSON parity with the C# `IntentWireGoldenTests`), `errorLiteralParity.test.ts` (unit; re-derives the union from the vendored `api.schema.json` at run time), `e2e.live.test.ts` **(live** — needs a bridge on `:7346` with `transport: "wshub"`; registers its own desk over `/bus` then raises over `/fdc3`), `two-agent.live.test.ts` **(live** — two independent agents, `/healthz` check only; covers both the Context arm and a full Channel-arm stream: handover, the demand edge, a broadcast reaching the holder, unsubscribe stopping the producer, and disconnect).

### @demo/fx-contracts

`packages/fx-contracts` — the published demo-domain vocabulary, deliberately not app-local. It is a package rather than a shared file because the mechanical forcing function is real: the bridge advertises **one** `outputSchema` for a merged tool (the primary provider's) while validating each call against the *answering* provider's, so same-named tools across desks must share an output contract or the advertised schema lies about runtime results.

**Owns**

- `OrderStatus` — `PENDING_APPROVAL` | `QUOTED` | `FILLED` | `REJECTED`, the full lifecycle across both desks.
- `CreateFxOrderResult` — `{ orderId, status, deskMessage, rate? }`, the one output contract both desks register for `create-fx-order`. `rate` is optional because the sales desk quotes up front while the trader desk has none until approval.
- `CREATE_FX_ORDER_RESULT_TYPE` — `'demo.fx.orderAck'`, the FDC3 result type both desks declare on the `CreateFxOrder` binding. It lives here for the same forcing function one line up: two halves of a merged tool must not advertise different answers to `findIntent(…, resultType)`. It is a **name**, not a schema, which is why it is a separate export rather than something derived from `CreateFxOrderResult` — and it reads `orderAck` rather than `order` because what comes back acknowledges an order instead of being one.

**Refuses, and how it says so**

- A status outside the published lifecycle → zod enum failure at the app's own `.parse()` call, before the result leaves the handler.
- A non-positive `rate`, or a result missing `orderId`/`status`/`deskMessage` → zod failure.

**Does not own**

- App **input** schemas — those stay app-local on purpose (Desk 7 books to `DEMO-DESK-7`, Desk 4 to `SALES-DESK-4`), and the platform carries them opaquely as JSON Schema.
- Enforcing that both desks actually register the same contract — nothing checks it; the coupling is by convention plus this package's existence.
- Any wire shape. It has no C# twin and never crosses the platform protocol as a named type; it becomes an anonymous JSON Schema in the registration.

**Gaps and deviations**

- Zero runtime coupling to the bridge: if one desk drifted to a different output schema the failure would surface as a runtime validation error on a call, not at registration.

**Proven by** — `packages/fx-contracts/test/contracts.test.ts` (unit).

## Demo apps

### apps/fx-trader

`apps/fx-trader` — the primary demo desk (React 19 + Vite, dev port 5173): FX order ticket, blotter, quote panel, Desk Assistant and a platform activity feed. It is the integrated showcase — `create-fx-order` alone combines an intent tool, an output contract, annotations, an icon, a resource link and a deferred/task-shaped result in one call.

**Registers** (`src/platform/boot.ts`, appId `fx-trader`, title *FX Trader — Desk 7*)

- `create-fx-order` — intent tool on `CreateFxOrder` / context `demo.fx.order` / result type `demo.fx.orderAck`, input `CreateFxOrderInput`, output `CreateFxOrderResult`, `timeoutMs` 10 000, annotations `{ readOnlyHint: false, destructiveHint: false, idempotentHint: false }`, blue "7" data-URI SVG icon. Returns `deferredResult(orderId, PENDING_APPROVAL, { resourceLinks: [fx://blotter] })`.
- `get-fx-quote` — request tool, annotations `{ readOnlyHint: true, idempotentHint: true }`, served headlessly by the pricer.
- `stream-fx-quotes` — intent tool on `StreamFxQuotes` / context `demo.fx.streamRequest`, result type **`channel<demo.fx.quote>`** over the app-hosted channel `fx.quotes`: the desk's answer to an FDC3 caller is a live PrivateChannel, not a value. The producer ticks at 1 s while a holder is listening and stops at →0; the handler still runs (it sets `watchPair`) and its acknowledgement is what an **MCP** `tools/call` of the same tool receives.
- `fx://orders/{orderId}` — resource template; `read` answers from the live blotter (plus the pending ticket), `complete.orderId` autocompletes from the same source so every id offered is readable.
- `fx://blotter` — channel resource on `fx.blotter`; `start` publishes on real blotter changes **and** runs a 6.5 s simulated flow, both torn down on →0.
- Broadcast listener on `demo.fx.instrument`.

**Demonstrates** — deferred/task-shaped approval (`approveDraft`/`rejectDraft` → `resolveDeferred`), the resource-link → subscribe → fill loop, ad-hoc deregistration (`setPricerOnline(false)` removes just `get-fx-quote`), and **sampling** (`summariseBlotter` — the desk consuming the agent).

**Refuses, and how it says so**

- A `LIMIT` order with no `limitRate` → the handler throws `Error('LIMIT orders require limitRate')` → `HANDLER_ERROR` to the caller. A business rule the schema cannot express.
- A second order while a ticket is already parked → `Error('a ticket is already awaiting trader approval — try again shortly')`. Only one draft at a time.
- A template read for an unknown id → `Error("no order 'X' on Desk 7 — it may have settled off-screen or never existed")`, delivered as a clean structured error, never a hang.
- `summariseBlotter` with an empty blotter → returns `{ error: 'The blotter is empty…' }` without calling the bridge.
- `summariseBlotter` with no sampling-capable client → catches `NO_HANDLER` and returns the bridge's message as `{ error }` for the panel. **The degradation is the demo as much as the success path.**

**Does not own**

- Validating its own tool input → the platform does it against `CreateFxOrderInput` before the handler runs; the handler only adds business rules.
- The `targetAppId` enum or which desk answers → the bridge.
- The order-status vocabulary → `@demo/fx-contracts`.

**Gaps and deviations**

- `nativeBroker: { uuid: 'platform-kernel' }` is passed only under `isOpenFin()`, so the native plane is container-only.
- The simulated flow runs only while someone is subscribed, so a read of `fx://blotter` on a cold desk returns whatever the human put there.
- `stream-fx-quotes` streams **one** pair — the desk's `watchPair` — however many holders are listening and whatever each asked for. It is one desk channel; per-subscriber filtering is a product feature, not a protocol one, and the demo is about the channel lifecycle.

**Proven by** — no app-level test suite. Its capabilities are exercised by `packages/fdc3-agent/test/e2e.live.test.ts` **(live**, against a stand-in desk with the same shapes) and by the orchestrator's live OpenFin runs.

### apps/fx-sales

`apps/fx-sales` — the second desk (dev port 5174), whose whole point is registering the **same** tool name and intent as fx-trader with different behaviour: it auto-quotes and returns `QUOTED` immediately rather than parking a ticket for a human.

**Registers** (`src/boot.ts`, appId `fx-sales`, title *FX Sales — Desk 4*)

- `create-fx-order` — intent tool on `CreateFxOrder` / context `demo.fx.order` / the **same** published result type `demo.fx.orderAck` the trader desk declares, its **own** app-local `CreateFxOrderInput` (default account `SALES-DESK-4`), the **shared** `CreateFxOrderResult` output, `timeoutMs` 10 000, the same annotation triple, teal "4" icon. Returns `toolResult(output, { resourceLinks: [fx://sales/rfqs] })`.
- `fx://sales/rfqs` — channel resource on `fx.sales.rfqs`, streaming the RFQ log while subscribed.
- `broadcastInstrument(pair)` — publishes `demo.fx.instrument` for the cross-app broadcast demo.

**Demonstrates** — multi-provider merging and the `targetAppId` enum, dynamic registration (late-loading it emits `tools/list_changed` with no restart), launch-on-intent (it is the app the kernel demo deliberately leaves closed), and the shared-output-contract rule.

**Refuses, and how it says so**

- A currency pair not in `BASE_RATES` → `Error("sales desk does not quote <pair>")` → `HANDLER_ERROR`.
- A result that does not satisfy `CreateFxOrderResult` → the app's own `.parse()` throws before returning. Belt-and-braces: the bridge validates against the registered `outputSchema` anyway.

**Does not own**

- Any approval loop — that behavioural contrast with fx-trader is the reason `targetAppId` matters.
- The order-status vocabulary or the output contract → `@demo/fx-contracts`.

**Gaps and deviations**

- No resource template and no sampling; it is deliberately the thinner desk.
- Its input schema differs from fx-trader's while sharing the tool name — legitimate, because only the *output* contract must be shared, but it means the merged tool's advertised input is the primary provider's.

**Proven by** — no app-level test suite; exercised by live runs and the FDC3 live e2e's `fx-sales` assertions.

### apps/platform-services

`apps/platform-services` — one Vite server (dev port 5175), two pages: `kernel.html` and `router.html`. It is the **composition root** for everything in `@platform/kernel`, plus the host of the app-registry document. Nothing here is reusable logic; the logic is in the package.

**Registers** — nothing with the platform API. It takes two bus seats: `platform-kernel` and `interop-router`.

**Owns**

- `src/kernel/boot.ts` — under OpenFin, FIRST claims the bus (`BusKey.generate()`, `startBusHub`) before anything else in the boot awaits; then installs the interop broker via `fin.Platform.init({ interopOverride })` **before** the bus seat exists (nothing can raise an intent before init returns), wires `KernelBrokerHooks` to `platform/fdc3/remote` through `askBridge`, feeds the broker's `RemoteChannelLink` from a `platform/fdc3/remote/channel` subscription, calls its `linkLost` on the bus's `connected{reconnected}` edge, fetches the app registry, constructs `ContainerLifecycleWatcher` behind `isOpenFin()`, and starts `KernelControlPlane`. The hub's `PlatformBusPolicy` reads the live registry through a holder; the kernel's bus seat is the hub's in-process `memberTransport()`, the key goes to the control plane, and the hub's activity joins the kernel window's feed. `bootKernel` resolves to `{ state: 'running', … }` or `{ state: 'compromised', activity }`.
- `src/router/RouterApp.tsx` — the **Bus key** field (hidden by default, Show and Copy buttons), read with `kernel.query.busKey` and re-read on every bus reconnect, because a provider restart mints a new key. Shows "no bus key — …" where there is none (the dev browser).
- `src/router/ApiKeysPanel.tsx` — the **API keys** panel beside it: create (label up to 64 characters, scope `read` or `read-write`; the full key shown once, with Copy and "you won't see this again"), list (label, scope, created, last used; re-read on reconnect and every 30 s) and Revoke, each a `kernel.query.apiKey*` request the hub admits from the router role only. The panel says that a `read` key is only as strict as the apps' `readOnlyHint` marks. `src/kernel/boot.ts` builds the `ApiKeyService` over `localStorage` only where it hosts the container bus hub (under OpenFin) and hands it to the control plane; in a dev browser the panel shows "no key list — NO_HANDLER …".
- `src/router/boot.ts` — attaches the native fabric (`nativeBroker: { uuid: 'platform-kernel' }` under OpenFin), picks the launcher via `createDefaultLauncher()`, starts `InteropRouterCore`, and starts `NativeResourceBridge` **only** when `interop.native` is present.
- `public/app-registry.json` — the hosted registry: `fx-trader` (5173), `fx-sales` (5174), `capability-gallery` (5176), each with declared intents and an icon.
- The three remote-call deadlines: `REMOTE_DISCOVERY_TIMEOUT_MS` 3 000 (strictly outside the bridge's 1 500 ms per-peer budget, so the bridge's partial-result answer — which names the slow peer — surfaces instead of a timeout that names nobody), `REMOTE_RAISE_TIMEOUT_MS` 65 000, and `REMOTE_CHANNEL_EVENT_TIMEOUT_MS` 3 000 (the bridge has nothing to wait on for a channel event, so a slow answer means the link is unwell rather than the work being hard).
- `containerApp()` — stamping container apps with `DEFAULT_CONTAINER_AGENT_NAME`.
- The two windows' activity feeds (`useActivity.ts`, `KernelApp.tsx`, `RouterApp.tsx`), including the manual **Launch ▸** card the router shows on a `launchBlocked` event.

**Refuses, and how it says so**

- `fin.Platform.init` unavailable or throwing (dev browser, a classic-app manifest, not a platform provider) → caught, `warn` "native intent brokering disabled". The kernel's bus-plane duties are unaffected and apps stay on the bus delivery path.
- App registry unreachable or malformed → caught in both boots, `warn` "app registry unavailable — launch-on-intent disabled". Deliberately non-fatal: the kernel's core job does not depend on it.
- A bridge answer to a remote call that fails its schema → `schema.parse` throws, so a malformed answer fails as a validation error rather than as an undefined property three frames later.
- `askBridge` before the bus seat is up → `Error('the kernel bus seat is not up yet')`.
- An API-key request the provider refuses or does not answer → the panel shows the error text under the create form, or "no key list — …" in place of the list.
- The bus cannot be claimed (`platform-bus` already in use, or any other create failure) → the kernel **fails closed**: no hub, no bus seat, no control plane; the broker is still installed (holding its own channel name), the masthead reads "bus COMPROMISED", a banner and the feed carry the `unauthorized` entry, and the console has the error. No retry; relaunch the container.

**Does not own**

- Any kernel/router behaviour → `@platform/kernel`.
- The MCP surface → the .NET bridge.
- Refreshing the registry (boot-time fetch only).

**Gaps and deviations**

- The registry is fetched once at boot in each window; adding an app to the JSON needs a reload.
- The kernel window must not be reloaded under OpenFin (see the interop-broker entry): a provider reload strands every app's interop client with no error anywhere. It also destroys the bus hub: buses reconnect to the new one by themselves, but the new hub has a new key, so the bridge must be restarted with it.
- In a dev browser, launching an app can navigate the router's own tab, killing its bus seat — reopen `router.html` to recover.

**Proven by** — no test suite of its own; every class it composes is covered by `packages/kernel/test/*`.

### apps/gallery

`apps/gallery` — the Capability Gallery (dev port 5176, appId `capability-gallery`): the platform API as a graduated ladder, one small module per registration method under `src/rungs/`. Where the desks concentrate every capability into one dense call, this shows where the *floor* is — rung 1 is ~10 lines.

**Registers** (`registerAllRungs`, rungs 1–8; rung 9 registers nothing)

- rung 1 `echo-upper` — `registerRequestTool`, input schema + handler and nothing else.
- rung 2 `set-status-banner` — `registerIntentTool` on `SetStatusBanner` / context `gallery.banner`; drives the visible banner. Returns an **object** even at the simplest rung, because MCP `structuredContent` must be a JSON object. Declares **no** `resultType` — it never names what it hands back, and is correspondingly invisible to result-typed discovery.
- rung 3 `roll-dice` — request tool with a validated output contract.
- rung 4 `desk-clock` — annotations (`readOnly`/`idempotent`) plus a branding icon.
- rung 5 `gallery://ticks` — `registerResource` on channel `gallery.ticks`; the counter advances only between the 0→1 and →0 edges.
- rung 6 `watch-ticks` — a `toolResult` carrying a `resource_link` to `gallery://ticks`.
- rung 7 `gallery://notes/{noteId}` — `registerResourceTemplate` with live id autocompletion.
- rung 8 `confirm-action` — intent tool on `ConfirmAction` / context `gallery.confirm`, returning `deferredResult` settled by the Approve/Deny buttons via `resolveConfirmation`. Declares `resultType: 'gallery.confirmation'`: a deferred answer is still a typed one, since the immediate PENDING and the terminal APPROVED/DENIED share a shape.
- rung 9 — **no registration**; `askAgent` calls `requestSampling`.

**Demonstrates** — the per-capability cost in isolation; it is the spine of `docs/APP-TEAMS.md`, and `RUNGS` in `src/rungs/index.ts` is the metadata the UI and the docs both render.

**Refuses, and how it says so**

- rung 8, `resolveConfirmation` with no pending confirmation → silent early return.
- rung 9, no sampling-capable client → catches `NO_HANDLER` and renders the message in the panel; any other error is rendered as its message. Never a crash.
- Input validation for every rung is the platform's (`VALIDATION_FAILED` before the handler runs), not the rung's.

**Does not own**

- Any domain vocabulary — the rungs are deliberately trivial so the *registration* is the visible part.
- The native resource plane's behaviour, though `gallery://ticks` is the resource the container demo drives natively.

**Gaps and deviations**

- Rungs 1–4 have no failure-path demonstration at all; they are floor examples by design.
- The ladder covers registration methods, not the bridge-side features they unlock (elicitation, progress, tasks) — those are demonstrated by the desks and the bridge.

**Proven by** — `apps/gallery/test/tickProducer.test.ts` (unit; the rung-5 producer's start/stop discipline). No other app-level tests.

