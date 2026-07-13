# MCP 2025-11-25 spec-coverage map

The "start here" index for anyone auditing this repo's fidelity to the MCP
**2025-11-25** spec. Each row: a spec feature → its status here → where to see it
proven. Legend: ✅ showcased end to end · 🔜 planned (see TASKS.md) ·
❌ deliberately out of scope.

> **Maintenance rule:** this file must be updated in the **same commit** as any change
> that alters coverage — the same rule the audience docs and FLOWS/README worked
> examples follow. A ✅ with a stale file pointer is a bug.

Built against stable **2025-11-25** on `ModelContextProtocol.AspNetCore` **1.4.1**
(full support). The repo implements exactly **one revision at a time** — on migration
the old-revision shapes are tagged then deleted, never carried in parallel (policy in
ARCHITECTURE.md "Single-revision policy"). The **2026-07-28** revision is a locked release candidate that reshapes
a few planned items — see the [RC deltas](#2026-07-28-rc-deltas) section. Every ✅ below
carries a real, verified file pointer.

## Coverage

| Spec feature | Status | Where it's proven |
|---|---|---|
| **initialize / capability negotiation** | ✅ | Handled by the SDK; the bridge declares its capabilities in `dotnet/src/McpBridge.Server/Program.cs` (`ServerCapabilities`: `Tools{ListChanged}`, `Resources{Subscribe, ListChanged}`, `Completions`, `Logging`) with `ServerInfo`/`ServerInstructions`. `GET /readyz` shows transport, topology, live + launchable apps. README "Kernel-topology demo". |
| **tools/list + listChanged** | ✅ | `WithListToolsHandler` in `Program.cs` lists the live registry (dynamic, not attribute-discovered); `listChanged` fired by `dotnet/src/McpBridge.Server/Mcp/BridgeNotifier.cs` (`OnRegistryChanged` → `ToolListChangedNotification`). ARCHITECTURE "Capability registration"; FLOWS "Capability registration". |
| **tools/call with structuredContent** | ✅ | `WithCallToolHandler` in `Program.cs` sets `CallToolResult.StructuredContent`. Tools: `create-fx-order` (intent), `get-fx-quote` (request). README "Things to try"; FLOWS "Tool call". |
| **input schema validation** | ✅ | Bridge validates arguments against the registered JSON Schema **before** dispatch: `dotnet/src/McpBridge.Core/Bridge/ToolCatalog.cs`. Schemas authored from zod in `packages/platform/src/schema.ts`. ARCHITECTURE "Tool invocation" step 2; TASKS.md e2e "bad args → rejected at the bridge". |
| **output schema validation** | ✅ | Handler responses validated against the registered `outputSchema` before the client sees them: `ToolCatalog.cs`. Demoed via the shared `CreateFxOrderResult` (`packages/fx-contracts`), which **both** desks that provide the merged `create-fx-order` register — so the tool's one advertised schema and every answering desk's result agree. TASKS.md Round 2 "Output-schema enforcement at the bridge". |
| **tool annotations** | ✅ | `ToolAnnotationsSchema` in `packages/interop/src/protocol/capabilities.ts`; mapped by `McpSurfaceMap.ToAnnotations` in `Program.cs`. `get-fx-quote` = readOnly+idempotent, `create-fx-order` = neither (`apps/fx-trader/src/platform/boot.ts`). README "Reading tool annotations"; ARCHITECTURE "Tool annotations, icons, resource links". |
| **icons (SEP-973)** | ✅ | `IconSchema` in `capabilities.ts`; `McpSurfaceMap.ToIcons` in `Program.cs`. Inline data-URI monograms `DESK_ICON` in `apps/fx-trader/src/platform/boot.ts` + `apps/fx-sales/src/boot.ts`; launchable-app icons ride `kernel.registry`. README "Branded tools and resources". |
| **resource_link content blocks** | ✅ | `ResourceLinkSchema` + `ToolResultEnvelopeSchema` in `packages/interop/src/protocol/messages.ts`; `toolResult` helper in `packages/platform/src/client.ts`; emitted as `ResourceLinkBlock` in `Program.cs` `WithCallToolHandler`. `create-fx-order` links `fx://blotter`/`fx://sales/rfqs`. README "Worked example: place an order…"; FLOWS "Tool call" return leg; ARCHITECTURE "Tool annotations, icons, resource links". |
| **resources/list + read** | ✅ | `WithListResourcesHandler` + `WithReadResourceHandler` in `Program.cs`; snapshot round-trip in `dotnet/src/McpBridge.Core/Bridge/ResourceCoordinator.cs` (cache fallback). Resource `fx://blotter` in `apps/fx-trader/src/platform/boot.ts`. FLOWS "Resource lifecycle". |
| **resources/subscribe + updated** | ✅ | `WithSubscribeToResourcesHandler` / `WithUnsubscribeFromResourcesHandler` in `Program.cs`; `resources/updated` from `BridgeNotifier.OnResourceUpdated`. Demand-driven producer lifecycle (0→1 start / →0 stop) in `packages/platform/src/resourceHost.ts`. README "Read / subscribe fx://blotter"; FLOWS "Subscription survival across provider loss". |
| **resource templates + completions** | ✅ | `fx://orders/{orderId}` registered as a resource template; `resources/templates/list` via `WithListResourceTemplatesHandler` and `completion/complete` via `WithCompleteHandler` in `Program.cs`. Wire: `ResourceTemplateDefinitionSchema` in `packages/interop/src/protocol/capabilities.ts` + `ResourceTemplateDefinition` in `dotnet/.../Protocol/Capabilities.cs` (golden-JSON both ways), riding the bulk registration (kernel forwards verbatim). Reads of an expansion and completions are **invocations**, dispatched through `IInvocationDispatcher` by `dotnet/src/McpBridge.Core/Bridge/ResourceTemplateCatalog.cs` (both topologies); completions capped at 100 with `total`/`hasMore`. Answered live from the desk's blotter (`apps/fx-trader/src/platform/boot.ts` `registerResourceTemplate`); offline/unknown id → clean structured error. README "Autocomplete an order id and read one order"; FLOWS "Resource templates + completions"; ARCHITECTURE "Resource templates and completions". Tests: `ResourceTemplateCatalogTests`, `client.test.ts` (template read+complete), golden-JSON in `ProtocolJsonTests`/`protocol.test.ts`. |
| **logging channel** | ✅ | `logging` capability declared in `Program.cs`; `WithSetLoggingLevelHandler` records a per-session level into `dotnet/src/McpBridge.Server/Mcp/McpLogForwarder.cs`, which forwards registration/invocation lifecycle as `notifications/message` **alongside** Serilog. Filtering/fan-out is the SDK-free `dotnet/src/McpBridge.Core/Observability/SessionLogRouter.cs` (unit-tested). Loggers: `bridge.registry/tools/resources/launch/session`. Default level `warning`; per-envelope hot paths silent by design. README "Turning on the MCP logging channel"; ARCHITECTURE "Progress narration and the MCP logging channel". |
| **progress** | ✅ | New non-terminal `progress` envelope kind (`packages/interop/src/protocol/envelope.ts` + `dotnet/.../Protocol/Envelope.cs`) carrying `invocation.progress {progress, total?, message}` (`protocol/kernel.ts` + `KernelMessages.cs`, golden-JSON both ways). Router narrates stages via `ProgressReporter` (`packages/interop/src/progress.ts`, bounded+throttled); kernel relays upstream; the bridge maps to `notifications/progress` on a client `progressToken` (`dotnet/.../Mcp/McpProgressRelay.cs`). App-direct emits none by design. README "Watching progress during a launch-on-intent call"; FLOWS "Progress narration during launch-on-intent". |
| **elicitation** | ✅ | Ambiguity resolution + launch consent, capability-gated per session, bridge↔client only (no app/kernel wire change). Core seam `IInteractionGate` in `dotnet/src/McpBridge.Core/Bridge/InteractionGate.cs`, decision logic in `ToolCatalog.CallAsync` (`dotnet/src/McpBridge.Core/Bridge/ToolCatalog.cs`); SDK mapping in `dotnet/src/McpBridge.Server/Mcp/McpElicitationGate.cs` (`McpServer.ElicitAsync`, SEP-1330 `TitledSingleSelectEnumSchema`, capability check via `McpServer.ClientCapabilities.Elicitation`). Clients without the capability keep fail-fast-with-candidates / auto-launch. Human think-time excluded from the invocation deadline. README "Being asked instead of erroring"; FLOWS "Elicitation inside a tool call"; ARCHITECTURE "Elicitation: ambiguity and launch consent". Tests: `dotnet/tests/McpBridge.Core.Tests/ToolCatalogElicitationTests.cs`. |
| **tasks** | ✅ | Task-augmented `create-fx-order` returns `CreateTaskResult` immediately; **Approve ▸ Fill**/**Reject** completes the task with the true terminal `FILLED`/`REJECTED`, retrieved via `tasks/get`/`tasks/result` (also `tasks/list`/`tasks/cancel`). Late completion rides a `task.complete` control frame (`packages/interop/src/protocol/control.ts` + `dotnet/.../Protocol/Messages.cs`, golden-JSON both ways) correlated by an app-minted `deferralId`; the immediate/pending value rides a `platform.deferredResult` wrapper. Durable state behind the SDK-free `ITaskStore` seam (`dotnet/src/McpBridge.Core/Bridge/TaskStore.cs`) with an explicit retention window; the deferral correlation table is `DeferredInvocationRegistry.cs`. SDK mapping only in `dotnet/src/McpBridge.Server/Mcp/McpTaskStoreAdapter.cs`; because the tool surface is dynamic, `McpTaskExecutor.cs` drives the task lifecycle manually (the SDK auto-augments only registered `McpServerTool`s). **Non-task-augmented calls are byte-identical to before.** Restart loses pending tasks by design (the seam's raison d'être). README "The approval as a durable MCP task"; FLOWS "Deferred results (durable approval)"; ARCHITECTURE "Why approval is task-shaped". Tests: `TaskStoreTests`, `DeferredInvocationRegistryTests`, `ToolCatalogTests` (deferred branch), `ControlPlaneTests` (task.complete). |
| **sampling (incl. SEP-1577)** | 🔜 | Planned (stretch) — "Sampling with tools (SEP-1577)": app-initiated `sampling/createMessage` (a "Summarise blotter" button), gated on client support, demoed behind MCP Inspector. New app-initiated bridge-bound request class. TASKS.md Stage 3. |
| **prompts** | ❌ | Out of scope — no prompt-template use case in the FX demo domain, and nothing would exercise the topology. Verified: no `WithPrompt*`/prompts capability in `Program.cs` and no prompts capability advertised. |
| **roots** | ❌ | Out of scope — `roots` is a **client-side** capability (the client exposes filesystem/URI roots to the server). The bridge is a desktop capability broker with no need to consume client roots; it advertises none and requests none. |
| **pagination** | ❌ | Not implemented — the list handlers (`tools/list`, `resources/list`) return the full set with no `nextCursor` (`Program.cs`: `catalog.List()` / `coordinator.List()` mapped straight to results). Honest reason: the surface is a handful of desk capabilities; cursoring would be ceremony with nothing to page. Would become warranted if a deployment aggregated many apps. |

## 2026-07-28 RC deltas

The **2026-07-28** revision (locked release candidate, final 28 July 2026; C# SDK
tracks it as `v2.0.0-preview.1`) reshapes the wire shape of three planned items. Per
the house rule, each is being built behind our own seam so the migration is a leaf
change. These deltas are mirrored in the "MCP spec status" callouts in
[README.md](../README.md), [ARCHITECTURE.md](../ARCHITECTURE.md), and
[TASKS.md](../TASKS.md) — keep all four in lockstep.

| Feature | RC delta |
|---|---|
| **tasks** | Move from experimental core to an **official extension** (`io.modelcontextprotocol/tasks`, **SEP-2663**). Containment is built: the `ITaskStore` seam (Core) plus `McpTaskStoreAdapter` (Server) are the only SDK-facing surfaces, so the migration reshapes the adapter + Program.cs wiring and nothing in the dispatch path or the deferral machinery. |
| **elicitation** | Rebuilt as a stateless **Multi Round-Trip Request** (**MRTR, SEP-2322**): the server returns `InputRequiredResult` + opaque state and the client re-issues the call, instead of the server calling the client. The elicitation call sits behind one interface so the swap is contained. |
| **sampling** | Same **MRTR (SEP-2322)** reshaping as elicitation; same seam rule. |

Annotations, icons, and resource links are **not** reshaped by the RC — they are stable
registration metadata and ordinary content blocks, mapped in exactly one place
(`McpSurfaceMap` in `Program.cs`).
