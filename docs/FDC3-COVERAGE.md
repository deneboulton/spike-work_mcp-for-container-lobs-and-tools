# FDC3 Desktop Agent Bridging coverage map

The "start here" index for anyone auditing this repo's fidelity to **FDC3 Desktop Agent
Bridging**. Each row: a spec feature → its status here → where to see it proven. Legend:
✅ implemented · 🔜 planned · ❌ deliberately out of scope.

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

**Implemented against FDC3 `v2.2.3`**, vendored verbatim at
[`spec/fdc3/v2.2.3/`](../spec/fdc3/v2.2.3/) (274 files, SHA-verified — see
[`spec/README.md`](../spec/README.md)). One version at a time, the same discipline
[SPEC-COVERAGE.md](SPEC-COVERAGE.md) applies to MCP.

> **Maintenance rule:** this file must be updated in the **same commit** as any change that
> alters coverage. A ✅ with a stale file pointer is a bug.

## What exists today: the connection layer

An external Desktop Agent can connect, be authenticated, be **named by the bridge**, be
tracked, and be torn down — and every connected agent is told when any of that happens.
**Nothing can be raised yet.** Intents, discovery and channels are later batches.

## Coverage

| Spec feature | Status | Where it's proven |
|---|---|---|
| **Websocket connection** | ✅ | `/fdc3` endpoint mapped in `dotnet/src/McpBridge.Server/Program.cs` (behind `Fdc3:Enabled`), socket adapter `dotnet/src/McpBridge.Server/Fdc3/Fdc3SocketHandler.cs` + `WebSocketAgentChannel.cs`. See the transport deviation below. |
| **Step 2 — `hello`** (bridge → agent) | ✅ | `HelloMessage` in `dotnet/src/Fdc3.Core/Protocol/ConnectionSteps.cs`; sent on accept by `AgentSessionRegistry.AcceptAsync`. Carries `desktopAgentBridgeVersion`, `supportedFDC3Versions`, `authRequired` and the optional bridge `authToken`. Test: `Sends_hello_on_accept_before_the_agent_says_anything`. |
| **Step 3 — `handshake`** (agent → bridge) | ✅ | `HandshakeMessage`; bound and validated in `AgentSessionRegistry.HandshakeAsync`. A handshake missing a schema-required field is refused, not coerced. Tests: `Binds_a_frame_to_its_typed_message`, `Binding_returns_null_when_a_required_schema_field_is_missing`. |
| **Step 4 — auth + name assignment** | ✅ | `IAgentAuthenticator` seam (`dotnet/src/Fdc3.Core/Connection/IAgentAuthenticator.cs`); name decision in `AgentNames.Assign`. The bridge assigns; the client only proposes. Collisions derive (`acme` → `acme-2`) per spec, or refuse under `Fdc3:DuplicateNamePolicy=reject`. Tests: `AgentNamesTests`, `A_second_agent_claiming_a_live_name_is_derived_not_merged`, `Auth_required_with_no_verifier_fails_closed`. |
| **Step 4 — `authenticationFailed`** | ✅ | `AuthenticationFailedMessage`, sent then followed by a close ("the socket should be disconnected by the bridge"). The message never discloses *which* check failed. Test: `A_second_agent_claiming_a_live_name_is_refused_under_the_strict_policy`. |
| **Step 5 — channel state synchronisation** | ✅ | The merge algorithm, implemented verbatim from the spec, in `dotnet/src/Fdc3.Core/Protocol/ChannelsState.cs`: existing state takes precedence, previously unseen context types are appended. This is part of *connecting*, not of channel messaging — see the channels row below. Tests: `ChannelsStateTests`, `Merges_and_publishes_channel_state_on_join`. |
| **Step 6 — `connectedAgentsUpdate`** | ✅ | Broadcast to **all** connected agents on join, quoting the handshake's `meta.requestUuid`, carrying `addAgent`, `allAgents` and the merged `channelsState`. `AgentSessionRegistry.Broadcast`. Test: `Connected_agents_update_reaches_every_connected_agent_on_join_and_on_leave`. |
| **Step 7 — disconnects** | ✅ | Same message with `removeAgent`, `requestUuid == responseUuid`, `channelsState` omitted. The last agent leaving broadcasts nothing and the bridge discards its channel state. Tests: `The_last_agent_leaving_broadcasts_nothing_and_discards_channel_state`, `Removing_the_same_session_twice_is_a_no_op`. |
| **Atomic processing of steps 3–6** | ✅ | A connection semaphore in `AgentSessionRegistry` — "the Desktop Agent Bridge must process steps 3-6 ... as a single atomic unit". Without it two simultaneous dial-ins can be handed the same name by two racing lookups. |
| **Message envelope (`{ type, payload, meta }`)** | ✅ | `dotnet/src/Fdc3.Core/Protocol/BridgingEnvelopes.cs` models all four BMP envelopes plus both error variants, keeping **direction** (`agentRequest` vs `bridgeRequest`) and **success/error** separate exactly as the schemas do. Codec: `BridgingFrameCodec.cs` — bounded at 1 MiB, structured rejections, no exception escapes. Tests: `BridgingFrameCodecTests`. |
| **Loopback binding** | ✅ | The bridge binds `http://localhost:7346` (`dotnet/src/McpBridge.Server/appsettings.json`), satisfying "the websocket MUST be bound to the loopback adapter IP address (127.0.0.1)". |
| **Recommended port range 4475–4575 + discovery by scanning** | ❌ | **Knowing deviation, accepted by Dene 2026-07-26.** `/fdc3` is co-hosted on the bridge's existing listener: one process, one port, one lifecycle. Agents must be pointed at the URL rather than discovering the bridge by scanning the range. Reversible by binding a second Kestrel endpoint in the range if scan-discovery is ever needed. Recorded in `Program.cs` at the endpoint. |
| **JWT authentication** | 🔜 | The *seam* exists and the `authRequired` / `authenticationFailed` path is complete; no JWT verifier ships. The default `DevOpenAgentAuthenticator` is **dev-open and not fit for production** — see "Security posture" below. |
| **`findIntent` / `findIntentsByContext`** | 🔜 | Batch 2. A connected agent's messages of these types are currently dropped (and an agent is *not* killed for sending one). |
| **`raiseIntent` / `raiseIntentResult`** | 🔜 | Batch 2. Note the spec requires `raiseIntentRequest` to always carry `app: AppIdentifier` — a bridged raise is always pre-targeted and the bridge never resolves ambiguity. |
| **Registering a connected agent's apps** | 🔜 | Batch 3. `AgentNames.QualifyRemoteAppId` (`ext:<agent>/<appId>`) is the namespacing rule those registrations will use; nothing registers into `CapabilityRegistry` yet. |
| **Channels: `broadcast`, `PrivateChannel.*`** | ❌ | Out of scope for this surface. Note the distinction: channel *state* is synchronised at connect (step 5, required to connect at all), but no channel *messaging* is implemented. An agent that broadcasts will not reach container apps. |
| **`open`, `findInstances`, `getAppMetadata`** | ❌ | Out of scope — the plan's remit is intent-based workflows and what directly supports them. |
| **Bridge collation of multi-agent responses** | 🔜 | The wire fields exist (`meta.sources` / `errorSources` / `errorDetails` in `BridgingEnvelopes.cs`) and are the spec's own partial-result disclosure; nothing collates yet because nothing fans out yet. |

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

Per-agent request deadlines, rate limits, in-flight caps and loop protection arrive with the
batches that make requests possible.

The spec's own timing guidance, for when those land: a **recommended maximum 1500 ms** for a
Desktop Agent to respond to the bridge, a **recommended maximum 3000 ms** for an agent awaiting
a bridge response, and a **minimum 5 second wait** before retrying a connection.

## Operational surface

`GET /readyz` reports `fdc3Agents` — each connected agent's assigned name, state and last-seen
timestamp. Per-agent state rather than a count, because "three connected" and "three connected,
one degraded" are different situations and only one of them is fine.
