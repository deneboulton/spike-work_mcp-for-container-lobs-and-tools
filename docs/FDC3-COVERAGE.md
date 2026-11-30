# FDC3 Desktop Agent Bridging coverage map

The "start here" index for anyone auditing this repo's fidelity to **FDC3 Desktop Agent
Bridging**. Each row: a spec feature → its status here → where to see it proven. Legend:
✅ implemented · 🔜 planned · ❌ deliberately out of scope · ➕ local addition the spec does not define.

> ### ⚠️ `@experimental` — read this before building against it
>
> **Desktop Agent Bridging is an `@experimental` feature of FDC3**, quoted verbatim from the
> vendored spec (`spec/fdc3/v2.2.3/website/docs/agent-bridging/spec.md`):
>
> > "Desktop Agent Bridging is an experimental feature added to FDC3 in 2.1, hence, its design
> > may change in the future and it is exempted from the FDC3 Standard's normal versioning and
> > deprecation polices in order to facilitate any necessary change."
>
> It is **optional for the purposes of compliance**, and **breaking changes may be made
> between versions without a major release**. Everything in this document is therefore pinned
> to one vendored version, and every spec-shaped type plus the frame codec lives inside
> `dotnet/src/Fdc3.Core` so that a wire migration is a leaf change — nothing outside that
> assembly may depend on a bridging message shape.

> **Building a client rather than auditing the bridge?** This document is the *coverage map* —
> what of the standard exists here and why. The **wire contract** is
> [FDC3-WIRE-SPEC.md](FDC3-WIRE-SPEC.md): every frame in both directions with real bytes, the
> connection lifecycle, every error literal and what provokes it, every timeout and limit, and
> everything deliberately not implemented. It is written for a consuming team outside this repo
> and stands alone.

**Implemented against FDC3 `v2.2.3`**, vendored verbatim at
[`spec/fdc3/v2.2.3/`](../spec/fdc3/v2.2.3/) (274 files, SHA-verified — see
[`spec/README.md`](../spec/README.md)). One version at a time, the same discipline
[SPEC-COVERAGE.md](SPEC-COVERAGE.md) applies to MCP.

> **Maintenance rule:** this file must be updated in the **same commit** as any change that
> alters coverage. A ✅ with a stale file pointer is a bug.

## What exists today: connection + the intent surface, both directions

An external Desktop Agent can connect, be authenticated, be **named by the bridge**, be
tracked, and be torn down — and every connected agent is told when any of that happens. On top
of that, a connected agent can now **discover and raise intents into the container**:
`findIntent` / `findIntentsByContext` are answered from the live registry, and `raiseIntent`
runs the two-phase `IntentResolution` → `IntentResult` against the same resolve → validate →
dispatch pipeline the MCP surface uses. Proven headlessly end to end by an independent TS
reference agent (`packages/fdc3-agent`).

The **inside → out** direction exists too. The bridge is a multi-agent hub: it initiates
`findIntent` fan-out across connected agents and forwards a pre-targeted `raiseIntent` down the
owning agent's socket (proven live, agent-to-agent, by two independent reference agents). And a
**container app** can now be the asker: the kernel's interop broker merges the bridge's fan-out
into its own `fdc3.findIntent`, and routes a raise naming another `desktopAgent` out over the
`platform/fdc3/remote` bus link. That last leg is verified headlessly (xunit + vitest, both wire
halves) **and live under OpenFin**: a real desk's `fdc3.findIntent` lists the remote app, its
`raiseIntent` reaches the remote handler, and `getResult()` settles with that handler's answer (see
"What the live OpenFin run found" below).

Both directions are now also proven **live under OpenFin**, against the real desks. For outside → in
(2026-07-28) an external agent's `findIntent` returned both running desks stamped
`desktopAgent: openfin-container` with their real `instanceId`s, and its `raiseIntent` populated an
order ticket on the actual `fx-trader` window, answering with the two-phase
`IntentResolution` → `IntentResult` that carried the desk's own deferred envelope and its
`fx://blotter` resource link. **Kernel and app-direct topologies behaved identically from the
agent's side** — which is the whole claim the two topologies exist to make: an external agent
cannot tell which one it is talking to.

An intent result may now also be a **channel**. A container app declares `channel<contextType>` on
its intent binding beside the app-hosted channel it streams over, and a raise is answered with the
`Channel` arm of `IntentResult`: a per-raise PrivateChannel whose lifecycle
(`onAddContextListener` / `onUnsubscribe` / `onDisconnect`) the bridge translates into the same
demand-driven producer contract a channel-backed resource uses. The traffic rides the spec's own
`PrivateChannel.*` exchanges. It travels **both ways**: a container app that raises at a remote
agent and is answered with that agent's channel gets a real `PrivateChannel` from `getResult()`,
because the kernel's interop broker fronts the remote channel with a proxy of its own (see "all four
directions of a result channel" below). **Still out of scope:** user and app channels, and
`broadcast` outside a result channel.

## Coverage

| Spec feature | Status | Where it's proven |
|---|---|---|
| **Websocket connection** | ✅ | `/fdc3` endpoint mapped by `Fdc3ProtocolSurface.MapEndpoints` in `dotnet/src/Fdc3.Server/Fdc3SurfaceExtensions.cs` (behind `Fdc3:Enabled`), socket adapter `dotnet/src/Fdc3.Server/Fdc3SocketHandler.cs` + `WebSocketAgentChannel.cs`. See the transport deviation below. |
| **Step 2 — `hello`** (bridge → agent) | ✅ | `HelloMessage` in `dotnet/src/Fdc3.Core/Protocol/ConnectionSteps.cs`; sent on accept by `AgentSessionRegistry.AcceptAsync`. Carries `desktopAgentBridgeVersion`, `supportedFDC3Versions`, `authRequired` and the optional bridge `authToken`. Test: `Sends_hello_on_accept_before_the_agent_says_anything`. |
| **Step 3 — `handshake`** (agent → bridge) | ✅ | `HandshakeMessage`; bound and validated in `AgentSessionRegistry.HandshakeAsync`. A handshake missing a schema-required field is refused, not coerced. Tests: `Binds_a_frame_to_its_typed_message`, `Binding_returns_null_when_a_required_schema_field_is_missing`. |
| **Step 4 — auth + name assignment** | ✅ | `IAgentAuthenticator` seam (`dotnet/src/Fdc3.Core/Connection/IAgentAuthenticator.cs`); name decision in `AgentNames.Assign`. The bridge assigns; the client only proposes. Collisions derive (`acme` → `acme-2`) per spec, or refuse under `Fdc3:DuplicateNamePolicy=reject`. Tests: `AgentNamesTests`, `A_second_agent_claiming_a_live_name_is_derived_not_merged`, `Auth_required_with_no_verifier_fails_closed`. |
| **Step 4 — `authenticationFailed`** | ✅ | `AuthenticationFailedMessage`, sent then followed by a close ("the socket should be disconnected by the bridge"). The message never discloses *which* check failed. Test: `A_second_agent_claiming_a_live_name_is_refused_under_the_strict_policy`. |
| **Step 5 — channel state synchronisation** | ✅ | The merge algorithm, implemented verbatim from the spec, in `dotnet/src/Fdc3.Core/Protocol/ChannelsState.cs`: existing state takes precedence, previously unseen context types are appended. This is part of *connecting*, not of channel messaging — see the channels row below. Tests: `ChannelsStateTests`, `Merges_and_publishes_channel_state_on_join`. |
| **Step 6 — `connectedAgentsUpdate`** | ✅ | Broadcast to **all** connected agents on join, quoting the handshake's `meta.requestUuid`, carrying `addAgent`, `allAgents` and the merged `channelsState`. `AgentSessionRegistry.Broadcast`. Test: `Connected_agents_update_reaches_every_connected_agent_on_join_and_on_leave`. |
| **Step 7 — disconnects** | ✅ | Same message with `removeAgent`, `requestUuid == responseUuid`, `channelsState` omitted. The last agent leaving broadcasts nothing and the bridge discards its channel state. Tests: `The_last_agent_leaving_broadcasts_nothing_and_discards_channel_state`, `Removing_the_same_session_twice_is_a_no_op`. |
| **Atomic processing of steps 3–6** | ✅ | A connection semaphore in `AgentSessionRegistry` — "the Desktop Agent Bridge must process steps 3-6 ... as a single atomic unit". Without it two simultaneous dial-ins can be handed the same name by two racing lookups. |
| **Message envelope (`{ type, payload, meta }`)** | ✅ | `dotnet/src/Fdc3.Core/Protocol/BridgingEnvelopes.cs` models all four BMP envelopes plus both error variants, keeping **direction** (`agentRequest` vs `bridgeRequest`) and **success/error** separate exactly as the schemas do. Codec: `BridgingFrameCodec.cs` — bounded at 1 MiB, structured rejections, no exception escapes. Tests: `BridgingFrameCodecTests`. |
| **Loopback binding** | ✅ | The bridge binds `http://localhost:7346` (`dotnet/src/Platform.Server/appsettings.json`), satisfying "the websocket MUST be bound to the loopback adapter IP address (127.0.0.1)". |
| **Recommended port range 4475–4575 + discovery by scanning** | ❌ | **Knowing deviation, accepted by Dene 2026-07-26.** `/fdc3` is co-hosted on the bridge's existing listener: one process, one port, one lifecycle. Agents must be pointed at the URL rather than discovering the bridge by scanning the range. Reversible by binding a second Kestrel endpoint in the range if scan-discovery is ever needed. Recorded in `Fdc3ProtocolSurface.MapEndpoints` at the endpoint. |
| **Browser origin allowlist (`Fdc3:AllowedOrigins`)** | ➕ | **A local addition, not a spec feature** — bridging has no notion of an origin, because it assumes agents are desktop processes and relies on loopback binding to contain them. A browser-hosted Desktop Agent (a portal page fronting its child apps — an intended client here, Dene 2026-07-31) satisfies that and defeats its intent: `ws://localhost` is potentially-trustworthy so an `https` page connects unblocked (measured), and WebSocket handshakes ignore CORS. Applied **before the upgrade** (`403`, body `origin not allowed`), so it adds no field to any bridging frame and cannot affect conformance. **A request sending no `Origin` is always admitted**, which is what keeps native agents unaffected — and equally why this is scoping, not authorisation. **A present `Origin` is admitted only if listed, and the empty list (the default) admits no browser origin** — safe by default, because the header's absence already protects native agents. The rule is `Platform.Core.Admission.OriginPolicy`, shared with `/mcp` (`Bridge:McpAllowedOrigins`, which the MCP transport requires: "Servers **MUST** validate the `Origin` header on all incoming connections to prevent DNS rebinding attacks", `spec/mcp/2026-07-28/.../basic/transports/streamable-http.mdx`); tests `OriginPolicyTests`, `OriginAdmissionTests`. |
| **JWT authentication** | 🔜 | The *seam* exists and the `authRequired` / `authenticationFailed` path is complete; no JWT verifier ships. The default `DevOpenAgentAuthenticator` is **dev-open and not fit for production** — see "Security posture" below. |
| **`findIntent` / `findIntentsByContext`** | ✅ | Batch 2. Registry projection in `IntentCatalog` (`dotnet/src/Fdc3.Core/Intents/IntentCatalog.cs`), wired to the socket by `IntentRequestRouter`. Answers from the *live* registry — running providers carry an `instanceId`, launchable apps ride along as latents without one. **Filtering follows the spec's MUST** — *"An optional input context object and/or `resultType` argument may be specified, which the resolver MUST use to filter the returned applications such that each supports the specified input and result types"* (`api/ref/DesktopAgent.md`) — so a context type no app binds yields no candidates, and the caller correctly sees `ResolveError.NoAppsFound` — on `findIntentsByContext` too: "This includes the case where no intents with associated apps are found, when the `ResolveError.NoAppsFound` message should be used" (`api/ref/DesktopAgent.md`). Only when a peer failed does the bridge answer an empty list carrying `errorSources` instead, since that peer might have had the app; the `resultType` half of that same sentence has its own row below. Worth knowing when integrating: a *wrong* context type is therefore indistinguishable from "nobody handles this intent". Tests: `IntentCatalogTests`, `IntentWireGoldenTests`, and live in `packages/fdc3-agent/test/e2e.live.test.ts`. |
| **`resultType` (filtering, and `AppMetadata.resultType`)** | ✅ | An intent binding declares what it RETURNS — an optional `resultType` on the registration wire (TS `ToolBindingSchema` ↔ C# `ToolBinding`, golden parity both ways), written by the app team beside the intent and input context type. `IntentCatalog.AppsOf` surfaces that declaration on `AppMetadata.resultType` — *"The type of output returned for any intent specified during resolution"* (`api.schema.json`) — reading each provider's OWN binding, since a merged capability group is several apps' claims and not one. Filtering is **exact string equality**, which the conformance suite settles: `findIntent("cTestingIntent", testContextX, "testContextZ")` returns only the app registered `cTestingIntent(testContextX) => testContextZ` (`api/conformance/Intents-Tests.md`). **An app that declared nothing is excluded** from a result-typed query while staying fully discoverable without one — the same table's app **G** behaves that way, and "unknown" must not be read as "matches". A launchable latent has no binding, so result-typed discovery sees only what is running. Tests: `IntentCatalogTests` (declared / undeclared / wrong-type / latent / unfiltered), `ProtocolJsonTests`, `packages/interop/test/protocol.test.ts`. |
| **`resultType`: the `channel` / `channel<type>` convention** | ✅ | FDC3 spells a channel result `"channel"` or `"channel<contextType>"` (`api/spec.md`). A binding may declare either, **paired with the app-hosted channel it streams over** (`ToolBinding.resultChannelId`); `CapabilityRegistry.ValidateTool` and the TS zod schema refuse each half without the other. The pairing is what makes the declaration checkable rather than a promise about handler behaviour — see "What `channel<X>` guarantees" below. The spec's one **non-exact filter rule** is implemented and pinned to the conformance suite: *"If intent resolution to an app returning a channel is requested without a specified context type, the desktop agent MUST include both apps that are registered as returning a channel and those registered as returning a channel with a specific type in the response"* (`api/ref/DesktopAgent.md`). So `findIntent(…, "channel")` matches both `channel` and `channel<X>` declarations, while `findIntent(…, "channel<X>")` stays exact — `2.0-FindIntentAppDByResultChannel1` returns apps **E** and **F**, `…Channel2` returns **F** alone (`api/conformance/Intents-Tests.md`). Widening is one-way on purpose: an app that promised only "a channel" has not promised one carrying `X`. **Applies to CONTAINER apps only, and that is a boundary rather than a gap:** a remote agent's apps are filtered by that agent, the only party that knows them, and the bridge relays what a peer sends without re-filtering it — second-guessing a peer's own declarations would be inventing facts. So a sloppy peer's non-matching candidates reach the caller unaltered, which `docs/FDC3-WIRE-SPEC.md` now tells clients to re-check. `packages/fdc3-agent` implements the same three clauses independently (restated, not imported, so agreement is evidence) and is live-tested against them. Tests: `IntentCatalogTests.A_channel_request_widens_onto_typed_channel_declarations` / `…A_typed_channel_request_stays_exact…`, `packages/interop/test/protocol.test.ts`, `two-agent.live.test.ts`. |
| **`raiseIntent` → `raiseIntentResponse` → `raiseIntentResultResponse`** | ✅ | Batch 2. The two-phase raise: phase 1 `IntentResolution` (who took it — `source.instanceId` MUST be set, so a live provider answers early and a launch target answers with its result), phase 2 `IntentResult` (the answer). Same resolve → validate → dispatch pipeline as MCP (`IntentCatalog` over `IProviderResolver` + `IInvocationDispatcher`). The spec requires `raiseIntentRequest` to carry `app: AppIdentifier`, so a bridged raise is always pre-targeted and the bridge never resolves ambiguity. |
| **Context validation** | ✅ | Two gates, in this order. **(1) The standard context schemas**, vendored at `spec/fdc3/v2.2.3/packages/fdc3-context/schemas/context/` and embedded in `Fdc3.Core` — `ContextSchemaCatalog` evaluates every raise's context against the schema its `type` names, with an unknown type degrading to the base `context.schema.json`. This answers the spec's SHOULD: *"Where this contract is enforceable by schema… the FDC3 API implementation SHOULD enforce compliance and return an error if the interface is not met"* (`api/spec.md`). It is a **floor, not a ceiling** — the base context is `"additionalProperties": true` and the standard says derived types "define the minimum set of fields… but this can always be extended with custom fields as appropriate" (`context/spec.md`), so a standard context carrying an organisation's own fields is accepted. It runs on **every** raise origin: socket-origin at a container app, socket-origin forwarded to a peer, and container-origin outbound — the forwarded cases have no other contract available, since bridging has no `addIntentListener` and a remote app's `inputSchema` is never ours to see. **(2) The target's registered `inputSchema`**, for a container target only (via the resolver). Both refusals wear `ResolveError.MalformedContext` — the spec's only member for an unusable context — and are told apart by the logged detail: gate 1 names the standard schema, gate 2 names the app. Results are deliberately **not** gated: an intent result is the app's own structured output, delivered as `IntentResult.context` as-is (see "Why raising at a container app needs no app-side change"). |
| **`IntentResult`: `Context` and `void`** | ✅ | A JSON-object handler result is the Context arm; a null/absent result is void ("handled, nothing to return"). The result context is delivered **as-is** (the app's domain object) rather than forcing every desk to reshape its output into a formally-typed FDC3 context — see the byte-identity note below. |
| **`IntentResult`: `Channel`** | ✅ | The third arm. `api.schema.json#/definitions/Channel` is `{ id, type: "app"\|"private"\|"user" }` with `additionalProperties: false`, so a channel crosses a bridge as **an id and nothing else** — every other fact about it is bridge-side state (`Fdc3.Core/Intents/ResultChannelRegistry.cs`), which is exactly what the spec asks for. That state is keyed on the **(creating agent, id) pair**, not the id alone, because FDC3 scopes id uniqueness to the minting agent — two agents may conformantly mint `quotes-1`, and an id-keyed table let the second silently destroy the first. The half a socket frame cannot carry comes from the sender instead: a creator is found by its own assigned name, a holder among the channels it holds. Residual, and it is the standard's rather than ours: a holder of two same-id channels from different creators can address neither, and is refused rather than guessed. A container app's raise is answered with a freshly minted `private` channel per raise, including when the raise had to launch the app (its binding is read back from the instance the launch registered, `IntentCatalogTests.A_launched_app_that_declares_a_result_channel…`); a remote agent's channel is recorded on relay so its holder's traffic routes back, whether that holder is another agent or the container itself. Wire: `Fdc3Channel` + `IntentResult.Channel` (C#) ↔ `ChannelSchema` (`packages/fdc3-agent/src/wire.ts`) ↔ `Fdc3ChannelSchema` (`packages/interop/src/protocol/fdc3Remote.ts`), golden parity both ways. Tests: `IntentWireGoldenTests`, `ResultChannelTests`, `RemoteIntentWireGoldenTests`, `packages/fdc3-agent/test/wire.test.ts`, and live end to end in `packages/fdc3-agent/test/e2e.live.test.ts`. |
| **`PrivateChannel.broadcast` / `.onAddContextListener` / `.onUnsubscribe` / `.onDisconnect`** | ✅ | The traffic a result channel carries, in the **spec's own shapes** (`bridging/privateChannel*.schema.json`) rather than ours — the opposite of the choice made for the container link, and for the plain reason that the spec defines these and defines no bridging `addIntentListener`. All four are "Request only" exchanges, routed by the rule the spec states: *"Broadcasts and event messages should be addressed to the Desktop Agent that created the channel… If any of those listeners are remote, the message should be repeated back to the bridge, once for each listener with the destination set as a full `AppIdentifier`."* Where the creator is a container app, the events are translated onto that app's bus `channel.listeners` count instead of relayed, so the app's producer starts at 0→1 and stops at →0 with no app-side awareness of FDC3. Where the **holder** is a container app the same translation runs in reverse: the holder's three events arrive on `platform/fdc3/remote` as one `fdc3.remote.channelEvent` and are re-expanded into the spec's exchanges before they reach the creating agent, and the creator's broadcasts are published inward on `platform/fdc3/remote/channel`. **Standing is gated once, for all four types, before any effect**: only the channel's creator or one of its holders may send on it, and a frame from anyone else is dropped rather than relayed to the creator — the privacy property the per-raise `pc-<32 hex>` id exists to provide, and now identical on both planes (the container leg has always refused an event naming a non-creating agent). Silent to the sender because "Request only" leaves no frame to refuse on; logged bridge-side. `PrivateChannelMessages.cs` ↔ `wire.ts`; the container leg is `RemoteIntentMessages.cs` ↔ `fdc3Remote.ts`. |
| **`PrivateChannel.eventListenerAdded` / `.eventListenerRemoved`** | ❌ | **Knowing omission.** They tell the bridge which lifecycle handlers a channel's CREATOR has registered, so a Desktop Agent may skip sending events nobody listens for. This bridge always forwards, so the optimisation has nothing to switch off; a message whose only effect would be to suppress correct behaviour is better absent than half-honoured. Reversible without a wire change. |
| **FDC3 error mapping** | ✅ | `Fdc3ErrorMap` (`dotnet/src/Fdc3.Core/Protocol/Fdc3ErrorMap.cs`), phase-split: resolution failures → `ResolveError` space (`NoAppsFound`, `TargetAppUnavailable`, `MalformedContext`), result failures → `ResultError` space (`IntentHandlerRejected`, `NoResultReturned`). **Policy refusal:** bridging has no "refused by policy" member, so a post-connection `UNAUTHORIZED` maps to `ResolveError.IntentDeliveryFailed` — *"Returned if the intent and context could not be delivered to the selected application or instance, for example because it has not added an intent handler within a timeout"*. The member states the fact (not delivered) and offers one cause among others rather than fixing it, which is what makes it honest here. The near-misses are category errors, not close calls: the only admissible `AccessDenied` is `ChannelError`'s, scoped to `joinUserChannel`/`getOrCreateChannel`, and `AgentError` is scoped to `getAgent` and is not in the closed union at all. Deviation: a policy refusal is wire-indistinguishable from a genuine delivery failure; the reason reaches the log and the kernel activity feed only. |
| **`findIntent` fan-out to connected agents** | ✅ | Batch 3. `IntentRequestRouter.FanOutAsync` asks the container's local catalog AND every other connected agent in parallel, each within `Fdc3:PeerRequestTimeoutMs` (default 1500ms, the spec's recommended max for a DA to answer the bridge). Tests: `IntentFanoutTests`, and **live agent-to-agent** in `packages/fdc3-agent/test/two-agent.live.test.ts`. |
| **Per-exchange `meta` requirements** | ✅ | The generic `agentRequest` meta requires `["requestUuid","timestamp"]`, but three exchange schemas tighten it, and one of them is an exchange we serve: `raiseIntentAgentRequest` gives its meta `required: ["requestUuid","timestamp","destination","source"]`. A raise missing either is now refused `BridgingError.MalformedMessage` before anything is forwarded — which `spec.md:861` makes a **MUST**, not an option: *"It is the Bridge's responsibility to validate all messages that flow to and from Desktop Agents."* We previously accepted both omissions, reasoning that the bridge could route from `payload.app.desktopAgent` and did not need `source`; that answered the wrong question, since the bridge validates because the standard says it must, not because it needs the field. Presence is checked, not shape — `source` may be the agent-only arm of its `oneOf`, and a `destination` without `desktopAgent` is honoured as local (`:531` makes that member a SHOULD). `openAgentRequest` and `broadcastAgentRequest` also require `source`, but neither exchange is served here. Tests: `IntentFanoutTests.A_raise_missing_the_meta_its_schema_requires_is_MalformedMessage` (Theory over both members and both together). |
| **`meta.destination` as the routing key (both branches of `spec.md:887`)** | ✅ | The bridge reads `meta.destination.desktopAgent` first and falls back to `payload.app.desktopAgent`. A destination naming a connected agent takes the spec's **single-destination** branch — "forward it to the specified destination agent, annotate the request as requiring only a response from the specified agent" — which for **discovery** is the only way a request can be targeted at all, since `findIntent`/`findIntentsByContext` carry no `payload.app`. A destination naming `ContainerAgentName` scopes the request to the container's own registry; one naming an unconnected agent is refused `ResolveError.DesktopAgentNotFound` rather than widened back to a fan-out. A destination that names an app but no agent reads as **absent** and is answered locally, which is the reading the spec gives its sender (:531, *"should assume that the call relates to a local application"*). The single-destination branch deliberately does **not** apply the fan-out branch's source exclusion — that clause exists only in the `else` arm — so an agent naming itself is asked; refusing it would need an error member the closed union does not have. `IntentRequestRouter.RouteDiscovery` / `DestinationAgentOf`; tests `IntentFanoutTests` (6, five mutation-checked against the destination read) and live in `two-agent.live.test.ts`, where a **third** agent fronting the same intent is what makes the targeted answer evidence rather than a coincidence. |
| **Bridge collation of multi-agent responses** | ✅ | Batch 3. Collated into one response carrying `meta.sources` (agents that answered) and `meta.errorSources`/`errorDetails` (timed out / errored) — the spec's own partial-result disclosure, so a caller tells "no apps" from "we could not ask everyone". A slow peer is recorded against its own health, never blocking the asker. The bridge also **stamps `desktopAgent` onto every peer's `AppMetadata`**, which the spec assigns to it and not to the answering agent — *"the `AppMetadata` elements in the `AppIntent` do not have a `desktopAgent` field yet, and the `meta` element does not contain a `sources` element, both of which the bridge will add"* (`agent-bridging/ref/findIntent.md`). Without it a remote candidate is indistinguishable from a local app and the caller's follow-up raise resolves against its own agent. A value the peer did set is preserved, so an agent fronting a further agent's apps keeps that provenance. |
| **Forwarded `raiseIntent` to a remote agent** | ✅ | Batch 3. `IntentRequestRouter.ForwardRaiseAsync`: a raise pre-targeted at `{appId, desktopAgent}` of another connected agent is forwarded down its socket and its two-phase `IntentResolution`/`IntentResult` relayed back; a dropped target fails the origin fast with `AgentDisconnected`, an unconnected one with `DesktopAgentNotFound`, and a remote handler throw with `ResultError.IntentHandlerRejected`. Verified **live, agent-to-agent**, by two independent reference agents against the real bridge (`two-agent.live.test.ts`). |
| **Registering a connected agent's apps into `CapabilityRegistry`** | ❌ | **Not done, and deliberately so — see the loud note below.** Remote apps are discovered by fan-out, never registered, so they never reach the MCP surface (the "FDC3 bridge doesn't extend MCP" decision holds structurally). |
| **Container app *initiating* discovery + a raise at a remote app** | ✅ | Batch 3c. The kernel's interop broker overrides `handleInfoForIntent` / `handleInfoForIntentsByContext` to **merge** its own registry with a bridge fan-out, and `handleFiredIntent` routes a target naming another `desktopAgent` out instead of calling `setIntentTarget`. The bridge half is `RemoteIntentGateway` (`dotnet/src/Fdc3.Core/Intents/RemoteIntentGateway.cs`) over the same `IPeerIntentBroker` the socket-origin direction uses — one fan-out implementation, two origins. Wire: `platform/fdc3/remote`, mirrored TS (`packages/interop/src/protocol/fdc3Remote.ts`) ↔ C# (`Fdc3.Core/Protocol/RemoteIntentMessages.cs`) with golden parity both ways. Tests: `RemoteIntentTests`, `RemoteIntentWireGoldenTests`, `packages/kernel/test/remoteIntents.test.ts`, `packages/interop/test/fdc3Remote.test.ts`. Proven **live under OpenFin** (2026-07-27) for the Context arm: a real desk's `findIntent` lists the remote app, its `raiseIntent` reaches the remote handler, and `getResult()` settles from the kernel's proxy listener. The **Channel** arm's runtime half is still awaiting its own live run — see "All four directions of a result channel" for exactly what that run must confirm. |
| **Loop protection on remote raises** | ✅ | Batch 3c, and deliberately **never as extra fields on FDC3 frames** (their shapes are spec-fixed; a non-standard field would break conforming agents). Two mechanisms instead: a self-target refusal, and bridge-internal in-flight state (`IRaiseLoopGuard`) that refuses app *X* raising at agent *A* while *A*'s raise into *X* is still being handled — the cycle that crosses a socket that cannot carry a hop record. There is no `route` on our own bus message either: only the container's provider sends `fdc3.remote.*` requests, so a route could only ever hold the container itself, which the self-target refusal already covers. A cycle through cooperating peers is bounded only by the per-agent quotas. |
| **Channels: `broadcast`, user channels, app channels** | ❌ | Out of scope for this surface. Note the three distinctions. Channel *state* is synchronised at connect (step 5, required to connect at all). `PrivateChannel.*` messaging **is** implemented, but only for a channel handed back as an intent result (the rows above) — that is the whole of the channel messaging here. Plain `broadcast` on a user or app channel is not implemented: an agent that broadcasts will not reach container apps. |
| **`open`, `findInstances`, `getAppMetadata`** | ❌ (refused, not dropped) | Out of scope — the plan's remit is intent-based workflows and what directly supports them, and none of the three adds anything an intent caller lacks: a `findIntent` candidate **is** an `AppMetadata` and carries `instanceId` when the provider is running, while `open` launches an app *without* an intent (the intent equivalent, launch-on-intent, already works). But all three are **Request/Response** exchanges, so a caller waits — dropping them cost a conforming client its whole timeout to learn a fact we knew instantly, and left it unable to tell a refusal from a slow bridge. They now answer `ResolveError.ResolverUnavailable`, chosen because it is the only member of the closed union whose definition fits (*"not currently able to handle the request"*) and it is legal on all three: `open`'s error payload is `OpenError \| BridgingError` and the other two are `ResolveError \| BridgingError`, and `ResolverUnavailable` belongs to both enums (verified against `schemas/api/*Response.schema.json`). **Recorded deviation:** a client cannot tell "never implemented" from a genuine refusal or a quota rejection — the union has no "unsupported exchange" member and inventing one breaks every agent that validates. The distinguishing sentence goes to the log. `UnsupportedExchanges`; tests `ProtocolAbuseTests.An_unimplemented_request_response_exchange_is_refused_not_dropped` (a Theory over all three, mutation-checked) and its `Request only` complement. |
| **Duplicate `requestUuid` suppression** | ✅ | A repeat is not dispatched a second time **while the first is in flight**, and the window stops exactly there because the spec does: *"a Desktop Agent Bridge implementation MUST retain a record of `requestUuid` fields for request message, until the request is fully resolved"* (`spec.md:788`). Nothing is sent back, and that is what made the item fixable at all — the union has no "duplicate request" member and none is needed, since the first request is still running under that id and answers on it. **One id, one answer.** A repeat arriving after resolution is a fresh request and is dispatched: uniqueness is the sender's SHOULD (`:743`), and the spec's only uuid-invalidity rule concerns omission (`:745`), never repetition. `AgentRequestLedger`, per session and bounded by the in-flight quota; counted as `requests.rejected{reason=duplicate_request_uuid}`, which is the only outward sign. |

> ### ⚠️ FDC3 Desktop Agent Bridging has **no `addIntentListener` message**
>
> An agent **never declares its apps to the bridge**. `addIntentListenerRequest` exists only in
> the *api* schemas (an app talking to its OWN local agent); there is **no bridging variant**. The
> only discovery mechanism the bridging spec defines is **`findIntent` fan-out**, collated by the
> bridge. So this bridge does exactly that — it does **not** register remote apps into
> `CapabilityRegistry` (which would be a non-standard extension against the "stay idiomatic to
> FDC3" rule, and would leak remote apps onto the MCP surface).
>
> **This may be worth revisiting on performance.** Fan-out means a caller's discovery inherits
> remote-agent latency — which is exactly why the spec bakes in per-agent timeouts. If that
> becomes a problem, the fix is a **bridge-side cache** populated from fan-out results and
> invalidated on `connectedAgentsUpdate` (every join/leave is already broadcast) — an
> implementation detail **behind the same wire, NOT a protocol extension**. The fan-out seam is
> deliberately swappable. Tracked in [PRODUCTION-READINESS.md](PRODUCTION-READINESS.md).

## The container's own leg is not FDC3 wire, and one thing about it is a knowing deviation

A connected Desktop Agent reaches the bridge over a WebSocket. The container's Desktop Agent —
the kernel's interop broker — cannot: it is the bridge's process-local twin (see "Two spec roles
in one process" below), so it asks over the platform bus, on `platform/fdc3/remote`, in shapes
that are **ours** (`fdc3.remote.findIntent` / `…findIntentsByContext` / `…raiseIntent`). The
vocabulary inside them is FDC3's own — `AppIntent`, `AppMetadata`, `IntentResolution`,
`IntentResult`, `AppIdentifier.desktopAgent`, the `ResolveError`/`ResultError` literals — and the
responses carry the spec's own partial-result trio, quoted verbatim from
`bridging/common.schema.json#/$defs/BridgeResponseSources`: *"Array of DesktopAgentIdentifiers for
the sources that generated responses to the request… multiple values for responses that were
collated by the bridge"*, with `errorSources`/`errorDetails` alongside it. A container app gets the
same disclosure a remote agent does, because "no apps" and "we could not ask everyone" are
different answers — and it gets it in the spec's vocabulary: mirroring the trio means
`errorDetails` items are `ErrorMessages` here too. The one free-text field on this link is a failed
raise's `errorDetail`, which exists precisely because a bridging frame has nowhere to say *why*.

**The knowing deviation: on this leg the two-phase raise collapses into one response.** On the
socket a raise answers twice — `raiseIntentResponse` (the `IntentResolution`: who took it), then
`raiseIntentResultResponse` (the `IntentResult`). The platform bus settles a request exactly once,
and its only non-terminal frame, `invocation.progress`, is explicitly **advisory**: it is dropped
rather than queued under back-pressure. An `IntentResolution` is load-bearing (the spec is emphatic
that `source.instanceId` MUST be set — it names the instance that took the call), so putting it on
a frame the transport is entitled to discard would make phase 1 silently loss-prone. Both phases
therefore ride the single settled response, and the container app learns who took its intent at the
same moment it learns the answer. Nothing on the FDC3 wire changes: the peer agent still sees, and
still sends, both spec messages.

**What the live OpenFin run found (2026-07-27).** Run under the real container (kernel topology,
bridge on the IAB, a real `fx-trader` desk, an independent agent `zenith` on `/fdc3`), driving the
desk's own FDC3 2.0 handle:

- **Discovery merges correctly.** `fdc3.findIntent('ViewChart', …)` from the desk returns
  `apps: [{ appId: "zenith-charts", instanceId: "chart-1", desktopAgent: "zenith", title: "Zenith
  Charts" }]` — nothing before the agent connects, the remote app the moment it does. The
  `AppIntent` shape we answer `handleInfoForIntent` with is the one OpenFin's FDC3 layer expects.
- **The raise resolves correctly.** `fdc3.raiseIntent(…, { appId: 'zenith-charts', desktopAgent:
  'zenith' })` returns an `IntentResolution` whose `source` is
  `{ appId: "zenith-charts", instanceId: "chart-1", desktopAgent: "zenith" }` with `intent:
  "ViewChart"`, and the remote handler runs — the external agent logs the raise and answers.
- **`getResult()` settles, through a proxy listener.** The run established what the type
  declarations could not: OpenFin builds the resolution's `getResult()` from its own intent-result
  plumbing, and that plumbing is keyed on a **local intent listener** — which a remote app, having
  no window in this container, cannot be. So the kernel fronts it: the broker holds an interop
  client to its own broker, registers a proxy intent listener per intent name, targets the answered
  raise at the kernel's own identity, and returns the relayed remote result from that listener.
  Concurrent raises of the same intent are correlated by a token the broker stamps on the *copy* of
  the context it targets (FDC3's base context schema is explicitly `"additionalProperties": true`,
  and the copy is delivered to nothing but the kernel's own listener), so the intent name — which
  concurrent raises share — is never load-bearing.

So the direction works end to end: discovery, delivery and the result leg. A desk uses plain FDC3
throughout and cannot tell a remote provider from a container one — which is the point, since a
private accessor on the resolution would have made container apps non-portable FDC3 clients. One
deviation remains on the failure path: a remote raise that fails **after** resolution
(`errorPhase: 'result'`, which FDC3 would surface on `getResult()`) rejects `raiseIntent` instead,
because a failed answer carries no `IntentResolution` to hand back and `source.instanceId` MUST be
set. The FDC3 error literal is preserved either way.

## What `channel<X>` guarantees, and what it does not

The dangerous version of this feature would be an app declaring `channel<demo.fx.quote>` and a
handler that forgets to return a channel: result-typed discovery would then advertise a desk that
answers with the wrong arm, and the caller finds out at the worst moment. That failure is designed
out rather than documented away.

**The binding declares the channel, and the platform returns it.** A channel result type is only
registrable together with `resultChannelId`, the app-hosted channel the stream lives on
(`CapabilityRegistry.ValidateTool` refuses either half alone). `IntentCatalog` then reads the arm
off the BINDING, not off the handler: a raise of such an intent is answered with a minted
PrivateChannel over that channel *whatever the handler returned*. So the guarantee is structural —
**a registered `channel<X>` cannot be dishonoured by handler code**, because handler code is not on
that path.

Three things it deliberately does not guarantee, stated because a guarantee whose edges are unclear
is worse than none:

- **That anything is published.** A hand-rolled registration naming a channel it never hosts yields
  a live, silent stream. The platform API (`registerIntentTool({ resultChannel })`) wires the
  producer for you, which is why that is the supported path; the registry cannot check a claim about
  behaviour the app has not exhibited yet.
- **That the contexts really are `X`.** The declared type is stamped onto a published datum that
  carries none — the outbound mirror of the dispatcher stamping the input `contextType` — so a
  subscriber's typed `addContextListener(X, …)` matches. An app that publishes contexts already
  typed as something else keeps its own type. Result contexts are not schema-gated anywhere on this
  surface (see "Why raising at a container app needs no app-side change"), and a stream is not the
  place to start.
- **Anything about MCP.** MCP has no channel primitive. The same tool over `tools/call` returns the
  handler's own value, which is why the handler still runs and still matters: one registration
  answers an agent with an acknowledgement and a Desktop Agent with a stream, and neither is a
  degraded version of the other.

## What closes a result channel

A result channel is the only thing on this surface with a lifetime longer than the request that
created it, so it is the only thing that can leak. Every path that ends one is an **event**, not a
timeout:

| The end | What happens |
|---|---|
| The holder calls `disconnect()` | `PrivateChannel.onDisconnect` → the bridge drops the holder, rebalances demand, and (no holders left) discards the channel. This is the spec's own retention rule: the tracked holder *"MUST be retained until the receiving application sends a `disconnect` message, after which it can be discarded."* |
| The holder unsubscribes | `PrivateChannel.onUnsubscribe` → demand −1; the channel survives and may be listened on again. |
| The holder's **socket** closes | `AgentSessionRegistry.RemoveAsync` → `IResultChannelRegistry.DropSession`, in the same teardown that fails its pending requests. A consumer that vanishes without a goodbye still stops the producer, immediately. |
| The **creating agent's** socket closes | Every holder is sent `PrivateChannel.onDisconnect` and the channel is discarded — a holder learns its stream ended from a message rather than from data merely stopping. A **container** holder gets the same fact as `fdc3.remote.channel.closed`, and the kernel disconnects the proxy so the desk's own disconnect handler fires. |
| The **creating app** is evicted, crashes or unregisters | The same, driven off `ICapabilityRegistry.Changed` and reconciled against the creating instance's own registration (not which instance is visible for the app), so a missed lifecycle event cannot strand a channel on a dead instance. |
| A **container holder's desk window** goes away | The proxy PrivateChannel's own `onDisconnect`, which the spec defines as *"called when the remote app terminates, for example when its window is closed or because disconnect was called"* — so a closing window is an event here too, not something to time out. The kernel reports `disconnect` outward and the bridge releases the holder. |
| The **bridge** shuts down | `ResultChannelRegistry.Dispose` closes every channel with `notifyHolders`, so a container holder is told while the bus seat is still up. The **ungraceful** version — a bridge that died without disposing — is caught on the kernel side: the bus link coming back is the only moment the kernel learns there was an outage, and it retires every proxy then, because a bridge that returned may be a different process with no memory of them. |
| The bridge **refuses** a holder event | Container leg only, because it is the only one that *can* answer: `{ accepted: false }` means "I no longer track that channel", and the kernel retires the proxy rather than leave a desk listening to a stream with no producer. On a socket the same situation is a dropped frame and a log line — the spec's "Request only" exchanges have no response to refuse on. |

What leaks if a peer vanishes: nothing on the bridge, because both vanishing cases above are
socket-close driven. What can still be wrong for a moment is the *app's* producer, for exactly as
long as a `channel.listeners` publish takes to reach it — the same window a dropped MCP subscription
has, and the same recovery.

Two bounds worth knowing. Result channels are **one-way** (creator → holder): a holder that
broadcasts onto a container-created channel is refused with a WARNING rather than published onto the
app's bus channel, because that channel's `channel.data` means "the producer produced" to every
other reader of it. And PrivateChannel traffic is **not** charged against the per-agent intent
quotas — those exist to be answered with a retryable refusal, and a "Request only" exchange has no
response frame to refuse on; what bounds it instead is the per-session outbound queue depth, which
already demotes a peer that stops reading.

## All four directions of a result channel

| Creator → holder | Status |
|---|---|
| container app → remote agent | ✅ proven headlessly (`e2e.live.test.ts`) |
| remote agent → remote agent | ✅ the bridge relays the arm, the holder's events and the creator's broadcasts (`ResultChannelTests`, and end to end over real sockets in `two-agent.live.test.ts`) |
| container app → container app | n/a — the container's own broker mints PrivateChannels natively; the bridge is not in that path |
| remote agent → container app | ✅ headlessly; the **runtime** half needs a live container run (below) |

The last one is the interesting one, because a channel cannot be relayed the way a value can. A
remote agent's channel has no existence inside this container: `Channel` is `{ id, type }` with
`additionalProperties: false`, so what crosses the bridge is an id and nothing else, and an id is not
something a desk can `addContextListener` on. So the kernel's interop broker **fronts** it — it mints
a PrivateChannel of its own and stands between the two ends:

- the proxy channel is what the proxy intent listener returns, so the desk's `getResult()` settles
  with a real `PrivateChannel` — the same trick the listener already plays for the Context arm,
  applied to a stream instead of a value;
- the proxy's `onAddContextListener` / `onUnsubscribe` / `onDisconnect` go out as one
  `fdc3.remote.channelEvent`, and the bridge re-expands each into the spec's own exchange before it
  reaches the creating agent — so the remote producer starts and stops on the desk's listener,
  exactly as it would for a peer agent;
- the creator's broadcasts come back on `platform/fdc3/remote/channel` and are re-broadcast on the
  proxy, which is what fires the desk's own context handler.

**Correlation is the pair `(creating agent, channel id)`, never the id alone.** An id is minted by
the agent that created the channel — FDC3 asks a Desktop Agent to *"Provide an ID for each
`PrivateChannel` created via `createPrivateChannel`"* (`api/spec.md`), which makes ids unique *within*
an agent and says nothing across agents — while agent names are assigned by the bridge
(`AgentNames.Assign` derives on collision and refuses duplicates), so they are unique across the
desktop. The pair therefore is too, and a desk holding two same-id channels from two agents gets two
proxies rather than one shared by accident. The bridge checks the pair on every container event and
refuses one naming an agent that did not create the channel.

**What a live container run still has to settle.** Everything above is headless-tested on both sides
of the wire, but two claims belong to OpenFin rather than to us: that a PrivateChannel minted by the
kernel window survives the intent-result boundary as a usable channel in the *desk's* window, and
that its lifecycle getters fire from the desk's actions. Both are the same mechanism the resource
plane already uses in the opposite direction (an app mints, the router consumes — proven live), which
is why this is now built rather than deferred; but the direction here is new. Each fails safe: a
wrong assumption costs an unsubscribed stream, never wrong data.

**One deviation remains on this leg, and it is ours by choice.** The container's three holder-side
events ride ONE message with an `event` member instead of three types, and the bridge **answers** it.
On a socket the three PrivateChannel exchanges are "Request only" with no response frame, so an
unroutable one is dropped in silence — the spec has nowhere to put the refusal. On our own link there
is somewhere, and the refusal is exactly the fact a holder needs, so this leg gives the holder an
ack. Our shape where the spec is silent; the spec's shape where it is not.

## Why raising at a container app needs no app-side change

The FDC3 surface is a **second projection of the same registry**, not a second system — so an
external `raiseIntent` reaches the *identical* handler an MCP `tools/call` reaches, with the
*identical* bytes. The one mechanical detail that makes this true, both ways:

- **Inbound:** an MCP call's arguments never carry the FDC3 `type` — the binding owns the
  context type and the dispatcher stamps it downstream. So `IntentCatalog` strips `type` from
  the incoming FDC3 context before validating against the registered `inputSchema` and
  dispatching; the dispatcher then re-stamps it. Validation and the bytes the app finally
  receives are byte-identical across both front ends ("apps cannot tell which plane delivered").
  The standard-context gate runs *before* the strip, on the whole context — it judges the FDC3
  vocabulary, and `type` is what selects the schema — and it changes nothing for the desks, whose
  `demo.*`/`gallery.*` types are not standard ones and so answer only to the base schema.
- **Outbound:** the app's intent result is its own structured domain output. The bridge
  delivers it as the `IntentResult.context` **as-is** rather than forcing every desk to reshape
  its output into a formally-typed FDC3 context — so the result leg needs no app change either.
  The reference agent's result-context schema is correspondingly lenient (`type` not required).

The consequence: the container desks (`fx-trader`, `fx-sales`) answer external FDC3 raises with
**zero code changes** — the same `create-fx-order` that MCP calls.

## The reference agent (independent second implementation)

`packages/fdc3-agent` is a self-contained TypeScript FDC3 bridging client — the independent
implementation the wire-discipline rule asks for, and a demo asset (an external process raising
into the container over `/fdc3`). Its `wire.ts` mirrors the C# records field-for-field, exercised
by golden-JSON fixtures shared with the C# `IntentWireGoldenTests` (drift on either side fails a
suite). Its `e2e.live.test.ts` is the headless conformance run: it registers a fake desk over
`/bus`, then discovers and raises into it over `/fdc3`, asserting the two-phase answer against
the schema-validated wire — no browser, no OpenFin, two implementations sharing no code.

It speaks **both halves** of `PrivateChannel` — holder (`subscribeResultChannel`) and creator
(`onRaiseChannel`, returning a `ChannelProduction` whose producer starts on the first listener and
stops on the last) — which is what makes the fourth direction of a result channel testable at all: a
container holder needs a remote creator to raise at.

It also has a **provider mode** (`provides: { apps, onRaise, onRaiseChannel }`) that answers the requests the
bridge forwards to it. That is what makes `two-agent.live.test.ts` possible: TWO independent agents
connect, and one discovers + raises at an app the *other* fronts, through the real bridge — the
live proof of the fan-out/forward machinery. Note what the provider does **not** do: it never
declares its apps to anyone. There is no `addIntentListener` in bridging, so the peer's app is
discovered *only* because the bridge fans the asker's `findIntent` out and the provider answers it.

## Two spec roles in one process

The spec's Bridge is a standalone hub that Desktop Agents connect *to*. This process plays
**both** roles: the Bridge (hosting the socket, assigning names, broadcasting) **and** one
connected Desktop Agent (the OpenFin container, whose apps come from `CapabilityRegistry`). A
reader who knows the spec will expect those separate, so it is stated plainly here rather than
discovered. The container's agent name is `Fdc3:ContainerAgentName` (default
`openfin-container`) and is permanently reserved: a remote agent that asks for it is given a
derivative.

The **agent** role — joining an existing bridge rather than hosting one — is not implemented.
Bridging is a star topology with a single bridge per desktop, so a desktop that already has
one will end up with two stars.

## Security posture

**The default configuration is dev-open and must not ship.** `Fdc3:AuthRequired` defaults to
`false`, which means any process on the desktop can connect and be assigned an agent name.
Loopback binding keeps the socket off the network but is **not** an authorisation boundary —
which is exactly why the spec offers optional JWT (`sub` = UUID of the signing key pair,
`iat` = ISO 8601 timestamp).

Setting `Fdc3:AuthRequired=true` without composing a real `IAgentAuthenticator` **refuses
every agent** rather than silently continuing to admit them. That is deliberate: the dangerous
configuration is the one that looks secure and is not.

An external agent is an **unattested plane**. Container apps carry container-attested identity
(Stage 4C); a remote agent carries only what the connection proves. Hence: the bridge assigns
identity, remote app ids are structurally namespaced (`ext:<agent>/<appId>`), and the socket
itself is the primary liveness authority, with a TTL as the backstop for half-open sockets.

## Limits

| Control | Default | Setting |
|---|---|---|
| Max frame bytes | 1 MiB | `Fdc3:MaxFrameBytes` |
| Outbound queue depth per agent | 256 frames | `Fdc3:OutboundQueueDepth` |
| Handshake deadline | 10 s | `Fdc3:HandshakeTimeoutMs` |
| Silence before `Degraded` | 60 s | `Fdc3:AgentTtlMs` |
| `Degraded` grace before close | 30 s | `Fdc3:DegradedGraceMs` |
| Drain budget at shutdown | 2 s | `Fdc3:DrainTimeoutMs` |
| One peer's answer to a bridge request | 1.5 s | `Fdc3:PeerRequestTimeoutMs` |
| A forwarded raise's total budget | 60 s | `Fdc3:ForwardRaiseTimeoutMs` |
| In-flight socket-origin requests per agent | 64 | `Fdc3:MaxInFlightRequestsPerAgent` |
| Socket-origin requests/second per agent | 200 | `Fdc3:MaxRequestsPerSecondPerAgent` |

The last two are **per agent session**, admitted at the entry to an intent request and released on
every exit including exceptions and teardown. They bound what an agent may *initiate*; a frame an
agent sends in reply to a bridge-initiated request (its answer to a fan-out) is never throttled,
because that would make a cooperative peer an `errorSource` for cooperating. The live values are on
`/readyz` under `fdc3Limits`.

**Deviation — a quota refusal is sent as `ResolveError.ResolverUnavailable`, which is imprecise.**
FDC3's error vocabulary has no member meaning "rate limited", "too many requests" or "try again":
the closed union (`common.schema.json#/$defs/ErrorMessages`) was read member by member and the only
one whose normative definition fits is `ResolverUnavailable` — *"Returned if the FDC3 desktop agent
implementation is not currently able to handle the request"* (`api/ref/Errors.md`). "Not currently
able" is exactly a quota: refused now, would succeed later. The near misses, for the record:
`ResolverTimeout` is specified for a timeout *"that required user interaction"* and its own text
redirects the non-UI case here (*"Please use `ResolverUnavailable` instead…"*);
`IntentDeliveryFailed` presumes a target we tried and did not reach; every `BridgingError` member
describes the bridge's own transport, none of which failed.

What that costs an agent: **a quota refusal is indistinguishable on the wire from the bridge's
internal-error path**, which uses the same literal. Closing the gap properly is a standards-track
change, not a private one — inventing a literal or adding a field to a bridging frame is what
breaks every agent that validates them (the same reasoning that keeps hop history off the wire).
Until then the distinguishing information lives where it can be honest: a WARNING log naming the
agent and the ceiling, and `mcpbridge.fdc3.requests.rejected` tagged `reason=in_flight_limit` or
`rate_limit`.

Several of these are exercised at the assembled host by `dotnet/tests/Platform.Server.Tests`, with a
misbehaving agent connected alongside a healthy one — the frame ceiling at both places it is
enforced, the queue depth as a refusal that demotes the session, the TTL/grace pair against a
half-open socket, and the drain budget at shutdown.

**`meta.errorDetails` carries error literals, and the type will not let it carry anything else.**
The schema constrains those items to `common.schema.json#/$defs/ErrorMessages` (a `oneOf` over the
ChannelError / OpenError / ResolveError / ResultError / BridgingError enums), and
`agent-bridging/ref/findIntent.md` says the same in prose — *"the appropriate error
(`ResolveError.DesktopAgentNotFound`, `BridgingError.ResponseTimedOut` or
`BridgingError.AgentDisconnected`) should be added to `meta.errorDetails`"*.

Both that field and `payload.error` are typed `ResponseErrorDetail` — the spec's own name for the
flattened union, and a type with no public constructor, so the only values in existence came
through a membership check against the 24 members. A prose sentence fails at the line that writes
it. The reference agent (`packages/fdc3-agent`, which shares no code with the bridge) validates the
same union with a zod enum, so the claim is checked by something that is not the implementation,
and `Fdc3ErrorLiteralParityTests` re-derives the union from `api.schema.json` at run time rather
than trusting the transcription.

Per error source, the verdict is: a peer that spent the budget silently →
`BridgingError.ResponseToBridgeTimedOut`; a peer that answered with an error → that peer's own
literal, sanitised to a member; a peer whose payload would not bind → `BridgingError.MalformedMessage`;
and on a `bridgeErrorResponse`, whose single error source is the bridge itself, the same literal
`payload.error` carries.

**Validation applies to every relayed response, not only collated ones.** *"It is the Bridge's
responsibility to validate all messages that flow to and from Desktop Agents"*, and *"where
responses to requests from other agents are malformed, the bridge MUST send a bridge error response
message with `BridgingError.MalformedMessage` to the sender and record `BridgingError.MalformedMessage`
as the error response from the responder that sent the malformed message"* (`agent-bridging/spec.md`).
So a forwarded raise binds the target's `intentResolution` and `intentResult` before relaying either
phase, exactly as a fan-out binds each peer's answer. The point is which agent absorbs a protocol
fault: a bridge that forwards a malformed frame makes the *innocent* agent's parser the one that
fails, and containing that is the job that justifies having a bridge. The relay still forwards the
peer's original JSON rather than a re-serialised copy of our record, so binding is a validity check
and never a filter that could drop a field we do not model. Tests:
`IntentFanoutTests.A_malformed_resolution_from_the_target_is_refused_not_relayed` and
`…A_malformed_result_from_the_target_is_refused_after_a_good_resolution`.

**And to every inbound request**, which is the same sentence's first half: *"When a request message
is malformed the bridge MUST send a bridge error response message with `BridgingError.MalformedMessage`
error to the sender"* (`agent-bridging/spec.md`). All three request types answer that way, and the
malformation that counts is a missing **required** member — so binding is `Fdc3Json.TryBind`, never a
raw `Deserialize`. The distinction is not stylistic: `Deserialize<T>` returns null for a JSON `null`
but *throws* for a missing `required` member, so a `payload is null` guard looks like coverage while
missing the only case that matters. Both directions now bind through the one helper, and the request
side is pinned by a Theory over all three types
(`IntentFanoutTests.A_request_missing_a_required_member_is_refused_with_MalformedMessage`), which also
asserts the socket survives — one bad frame is that agent's problem with that request, not the end of
its connection.

**And to everything the bridge itself emits, mechanically — and to everything it receives, as a
report.** `BridgingSchemaCatalog` (`Fdc3.Core/Protocol/`) evaluates a frame against the vendored
v2.2.3 schema for its `type` in the direction it travelled: the `*Bridge{Request,Response,
ErrorResponse}` and connection-step schemas for what the bridge sends, the `*Agent*` twins and
`handshake` for what an agent sends, never the wrong twin, with `format: date-time` asserted on every
timestamp and a `type` the protocol does not define for that direction a violation in itself. Three
uses. **Outbound, in tests:** the golden tests pin bytes against *our own* expectations, which cannot
notice a member the schema forbids, so the recording socket every `Fdc3.Core.Tests` scenario drives
(`FakeAgentChannel`) holds each sent frame to the catalog and fails the test at its next look at the
wire; the refusal of an unimplemented exchange is asserted directly and the historic stray `type`
inside a `PrivateChannel.broadcast` payload is re-introduced as a mutation and must be refused
(`OutboundFrameSchemaTests`). **Inbound, on the socket, warn-only:** every frame an agent sends is
evaluated — off the receive loop, on a bounded drop-oldest queue (`InboundSchemaReporter`), because a
full evaluation measures ≈180 µs and a diagnostic must not change the bridge's timing — and a
violation is logged (naming agent, type and the first violations) and counted
(`mcpbridge.fdc3.inbound.schema_violations`, by frame type — `unknown` for a type the protocol does
not define, so a scanner cannot mint series). It changes no outcome: the hand-written checks in
FDC3-WIRE-SPEC §5.3 remain the refusal gate. **Or refusing, when a deployment chooses it:**
`Fdc3:InboundSchemaCheck=refuse` takes the verdict synchronously on the receive loop and acts on it
through the spec's own two refusal shapes (`SchemaRefusals`) — `MalformedMessage` on the exchange's
response type for a request that has one, and on the generic `bridgeErrorResponse` typed as the
request for a Request-only exchange (*"the generic Bridge Error Response Message schema should be
used for such messages (with the type set to match the request message type)"*,
`agent-bridging/spec.md`) — plus a drop for a request with no `requestUuid`, a close for a
schema-invalid `handshake`, and responses passed through to the waiter that judges them. The default stays `warn`, because the spec's MUST is a
forward-compatibility decision as much as a conformance one (the v2.2.3 schemas close most payloads
against a later revision's members) and `warn` lets a deployment watch the counter go flat on its
actual agents before making it. **On
demand, for integrators:** `POST /fdc3/validate` returns the same verdict for a frame in either
direction (FDC3-WIRE-SPEC §8.1). Three constructs in the vendored schemas are normalised at load
(`Fdc3SchemaDialect`) because a 2020-12 evaluator cannot honour them as a draft-07 one would:
`unevaluatedProperties: false` is dropped — the boolean form only, since the context schemas use the
schema-valued form as a type rule on `id` members, which is kept — (not a draft-07 keyword;
evaluated, it closes `DesktopAgentIdentifier` so the schema's own `allOf` merges with
`AppIdentifier` can never match),
`oneOf` becomes `anyOf` (`ErrorMessages` and `BridgeParticipantIdentifier` have overlapping branches —
`ResolverUnavailable` is in two enums, which is exactly what `UnsupportedExchanges` relies on), and
the single-element tuple `items: [S]` on `BridgeResponseSources` becomes `items: S`. The identity
nodes the first rewrite leaves open are re-closed by hand. The vendored files stay verbatim; a test
pins that each construct is still there, so a spec bump that fixes one deletes its rewrite rather than
outliving it. **Posture on `additionalProperties: false`, recorded:** under the default it is
*reported* rather than enforced, for the reason above — the answer to "permissive by omission" is
"permissive on purpose, and visible" — and a deployment that wants the standard's MUST sets
`Fdc3:InboundSchemaCheck=refuse` and gets it, with the same literal on the same response type.
Tests: `OutboundFrameSchemaTests`, `BridgingSchemaCatalogTests`, `InboundSchemaCheckTests`
(`Fdc3.Core.Tests`) and `ValidateEndpointTests` (`Platform.Server.Tests`).

What that check settled about forwarded frames, each now the bridge's behaviour: a forwarded request's
`meta.source` is the originating **app** with `desktopAgent` added — *"Augment request messages with
`meta.source.desktopAgent` information"* (`agent-bridging/spec.md`), augment rather than replace, and
every exchange this bridge forwards except `findIntent` types the field as an `AppIdentifier`
(`findInstances` and `getAppMetadata` keep the wide `RequestSource` too, but are refused, never
forwarded); a forwarded
`raiseIntentRequest` carries `meta.destination` (its base schema requires it) and a `payload.app`
whose `desktopAgent` is the target's assigned name even when the origin routed by destination alone;
and a channel a remote handler created is recorded against the app phase 1 named, so every
`PrivateChannel.*` frame attributed to that creator carries the `AppRequestSource` its schema demands.
The container-origin direction supplies the same identity through an optional `source` on the
`fdc3.remote.findIntent` / `findIntentsByContext` requests (TS ↔ C#, golden parity). **Recorded
deviation:** a `raiseIntentRequest` whose `meta.source` names only an agent is still accepted, although
`raiseIntentAgentRequest.schema.json` narrows the field to `AppRequestSource`; what is then forwarded
and repeated to that holder is agent-only, which a strict peer may refuse. Refusing it is the inbound
validation item's decision, not this one's.

*Mind the spelling.* The TypeScript enum key is `ResponseTimedOut` and the wire value is
`"ResponseToBridgeTimedOut"` (`agent-bridging/spec.md`: `ResponseTimedOut =
'ResponseToBridgeTimedOut'`). Bridging prose cites the key; `api.schema.json` and every generated
type carry the value, and the value is what travels.

The human explanation has not been lost — it is the half worth reading. It goes to the bridge's
log at every emission site, and, on the container link whose shape is ours rather than the spec's,
to the `errorDetail` field beside the literal.

The spec's own timing guidance, for when those land: a **recommended maximum 1500 ms** for a
Desktop Agent to respond to the bridge, a **recommended maximum 3000 ms** for an agent awaiting
a bridge response, and a **minimum 5 second wait** before retrying a connection.

## Operational surface

`GET /readyz` reports `fdc3Agents` — each connected agent's assigned name, state and last-seen
timestamp. Per-agent state rather than a count, because "three connected" and "three connected,
one degraded" are different situations and only one of them is fine. Alongside it, `fdc3Limits`
carries every bound in the table above as the process is *actually* running it (plus `authRequired`
and `duplicateNamePolicy` as postures) — the answer to "which config is live?", which is not
reliably the same question as "what is in appsettings.json?".

A degraded agent is reported, not escalated: the surface's readiness verdict stays `ready`, because
a degraded agent is one this bridge is still serving. The one FDC3 state that *does* take `/readyz`
to 503 is `Fdc3:AuthRequired=true` with no verifier composed in — the endpoint accepts sockets,
advertises `authRequired`, and refuses every handshake, which is the configuration that looks
secure and is not. Verdict table: [PRODUCTION-READINESS.md](PRODUCTION-READINESS.md), *"Health and
readiness"*.
