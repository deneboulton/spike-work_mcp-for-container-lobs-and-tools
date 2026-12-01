# CLAUDE.md

Guidance for Claude Code sessions in this repo. For what the system *is*, read
README.md → ARCHITECTURE.md; for work state, TASKS.md is authoritative — keep it
updated in the same commit as the work it describes.

**Starting cold, or picking up the next piece of work?** TASKS.md opens with a
*"Start here"* section: what state the repo is in, what to read in what order, and
the self-contained briefs for the work that is ready to be taken. Read the rest of
this file first — the house rules below bind every session, agent and orchestrator
alike — then go there.

## Working model: orchestrator + agents

Multi-item work in this repo runs as a planner/orchestrator pattern (agreed
2026-07-12, used for Stage 3):

- **The main session (orchestrator)** plans batches, writes self-contained agent
  briefs, integrates results, runs the live end-to-end verification itself, flips
  TASKS.md checkboxes, and commits. Agents never commit and never edit TASKS.md
  status.
- **Complex code and every architecture decision are the orchestrator's own work**
  (agreed 2026-09-06): the production-grade libraries — `Platform.Core`, `Mcp.Core`,
  `Mcp.Server`, `Fdc3.Core`, `Fdc3.Server` — protocol behaviour, seams, and anything
  needing design judgement are written by the main session, test-first. Agents get the
  work that a script can describe: **scripted live runs and test procedures** and
  **mechanical docs passes** → `general-purpose` with `model: sonnet` (opus when
  judgement is needed); **git chores** (gate, commit, tag, push) → `model: haiku` with an
  exact ordered script; **doc diagrams** → the orchestrator or opus, never sonnet.
  Briefs must be self-contained (agents start cold): embed the repo context, the item's
  spec, the house rules below, and the gotchas — agents don't inherit this file's
  conversation context.
- **Exception, agreed 2026-09-09: complex coding goes to a Fable agent the user invokes.**
  The orchestrator still owns every architecture decision, the review integration and the
  brief itself — what moved is the typing, not the deciding. So a handed-over brief must
  arrive with its decisions already made and written down (TASKS.md → *"Ready to hand to a
  Fable agent"*), and an agent that finds one under-specified should say so and stop rather
  than choose for the repo. The orchestrator keeps the small and mechanical tier inline.
  **Live e2e does not move**: an implementation agent runs `dotnet test dotnet` and
  `npm test` and never starts the bridge, the dev servers or an MCP client, so every brief's
  acceptance is split into the agent's half and the orchestrator's.
- **Ranking work: production libraries first** (Dene, 2026-09-09). The purpose of this repo
  is the production-quality code and its implementation; the apps, desks and demo surfaces
  exist to *demonstrate* that code. When two pieces of work compete, the one that improves
  `Platform.Core` / `Mcp.Core` / `Mcp.Server` / `Fdc3.Core` / `Fdc3.Server` outranks the one
  whose payoff is a better demo — and never sell a library feature on its demo value, or
  treat a demo-app policy question as though it blocked library work.
- **Docs carry the learning, not just the state**: where two spec revisions shaped a
  design (MCP 2025-11-25 vs 2026-07-28), the docs and the code comments say what each
  revision offered, what the design kept constant across them and why — the end state,
  explained by the forces that produced it.
- **Review**: a `feature-dev:code-reviewer` agent (opus) passes over the diff
  before every commit. Sub-threshold findings that reveal a deliberate design edge
  get one line in ARCHITECTURE.md rather than a code change.
- **Cadence**: batch-by-batch check-ins with the user by default — verify, review,
  commit, report, wait for go-ahead. Don't run multiple implementation agents into
  overlapping files; parallelism is only for genuinely disjoint file sets (e.g. a
  docs agent writing `docs/` alongside a code batch).
- **Live e2e is the orchestrator's job**: implementation agents run unit suites
  only (`npm test`, `dotnet test dotnet`) and must NOT start the bridge, dev
  servers, or MCP clients. The orchestrator verifies against a real MCP client
  over streamable HTTP before anything is called done.

## House rules (embed these in every implementation brief)

- **Wire discipline**: every message shape exists twice — TS zod
  (`packages/interop/src/protocol`) and C# records
  (`dotnet/src/Platform.Core/Protocol`) — with golden-JSON parity tests both
  ways, so the two languages never drift.
- **Spec fidelity — compare verbatim, never from memory**: any claim about a wire
  shape, message name, enum member, field name, required-ness or timeout in an
  external spec (MCP, FDC3) must be checked against the vendored copy in `spec/`,
  and quoted, BEFORE it is written into code, tests or docs. If it is not in
  `spec/`, vendor it first (verbatim files + a MANIFEST with source, tag, date and
  git blob SHAs — see `spec/README.md`). *"I recall the field is called X"* is not a
  source. This binds agents and the orchestrator equally, and reviewers should treat
  an unsourced protocol claim as a finding. Prefer generating or validating types
  from the vendored machine-readable schemas over transcribing them by hand.
- **Target end state discipline**: the repo presents one coherent current design.
  Breaking wire changes are fine — update every in-repo app/test in the same commit.
  Optional fields are API design, not versioning. Milestone states are preserved by
  tags, so never keep code or write docs to preserve/narrate history; docs describe
  the end state, never the journey. Spec migrations: tag the last old-revision state,
  migrate behind the seams, delete old shapes in the same commit.
- C# payload records with discriminators need a **serialized `type` property**
  (expression-bodied) — a missing discriminator means silently dropped messages.
- **Prod-like .NET**: dispose everything ownable; named delegates on events you
  don't own; interfaces at behavioural seams (concretes only at the composition
  root); options pattern with ValidateOnStart; Core stays free of the MCP SDK —
  SDK mapping lives only in `McpSurfaceMap` (Server composition root).
- **The core is two assemblies and the arrow points one way**: `Platform.Core` is
  protocol-neutral (bus, protocol, registry, dispatch, provider resolution) and
  **never references `Mcp.Core`** — the project reference is the boundary, so the
  rule is kept by the compiler rather than by convention. `Mcp.Core` is the MCP
  projection on top. Placement test: *would a non-MCP front end still need this?*
  When a neutral type appears to need an MCP-shaped one, there are exactly two
  honest moves — conclude it was neutral all along and move it down, or put a seam
  interface in `Platform.Core` with the implementation above it (`ISamplingBroker`
  and `IInteractionGate` are that pattern). Never add the reverse reference.
- **Educational comments**: justify design reasoning, teach the pattern; never
  narrate the next line. **The bar is "rebuildable elsewhere"** (Dene, 2026-10-25): the
  production libraries are a reference implementation, so a reader who comes back to one file
  with no other context should be able to re-implement the same behaviour in another codebase
  from its comments — what the spec requires (quoted, with its `spec/` path), what the design
  chose where the spec left room, the alternatives rejected and why, and the edge that would
  bite a reimplementation. Applies to `Platform.Core`, `Mcp.Core`, `Mcp.Server`, `Fdc3.Core`,
  `Fdc3.Server` and the app SDK packages; demo apps need only ordinary comments.
- **Docs ship with the feature**: FLOWS.md diagram + README worked example +
  ARCHITECTURE.md decision note land in the same commit. The audience docs
  (`docs/APP-TEAMS.md`, `docs/USING-WITH-CLAUDE.md`, `docs/SPEC-COVERAGE.md`)
  update in the same commit as any surface they describe. `docs/CAPABILITIES.md` is the
  per-component inventory (owns / refuses / does not own / gaps): update the affected entry
  whenever a component's surface, refusals or boundaries change — a stale boundary claim
  there is worse than no entry, because the file is written to be trusted as a lookup.
- Mind the **MCP spec status** callouts (README/ARCHITECTURE/docs/SPEC-COVERAGE.md/TASKS.md),
  and keep them in lockstep: the bridge is **dual-era** on SDK 2.3.0
  (`ModelContextProtocol.AspNetCore` + `ModelContextProtocol.Extensions.Tasks`), serving
  **2025-11-25** clients as sessions and **2026-07-28** clients statelessly per request on
  one `/mcp` via `HttpServerSessionMode.StatefulForInitializeClients`, with no server-side
  `ProtocolVersion` pin. Both revisions are vendored under `spec/`. Four things differ by
  era and nothing else does: `structuredContent` (objects only for a session, SEP-2106 for
  a modern request), tasks (a modern-era per-request extension, SEP-2663),
  `subscriptions/listen` (the modern era's only server→client channel, and the bridge owns
  the stream — `McpListenStreams.cs`), and the session-only survivors, sampling and the
  logging channel (both Deprecated by SEP-2577). **Change delivery is not one of them:**
  resource subscriptions and listChanged reach both eras — same behaviour, two mechanisms,
  pushed unsolicited down a session and carried on a granted listen stream for a modern
  request, over ONE demand count (`ResourceCoordinator` keys subscribers by an opaque
  `subscriberKey`). The `resources/subscribe` *method* is session-only; the capability is
  not. The per-request log level is deliberately not built (Logging is Deprecated; the
  bridge's OpenTelemetry metrics and spans are the migration path), and a `traceparent`
  in `_meta` parents the bridge's tool-call span. Every era claim is
  gated by the assembled-host suite in `dotnet/tests/Platform.Server.Tests/Mcp*Tests.cs`,
  where `McpModernEraTests` pins 2026-07-28 and the rest pin 2025-11-25 — red before
  production code moves.
- **One MCP revision of OUR OWN at a time**: dual-era serving is the SDK's negotiation, not
  a second wire shape of ours — one handler set answers both eras, and the era-dependent
  decisions are confined to `McpSurfaceMap` (`IsModern`, `DeclaresTasksExtension`), the
  session-keyed prelude in `RunSessionHandler`, and the listen handler in
  `McpListenStreams.cs`. Never add a second shape of one of our own messages to serve an
  era. Where a surface genuinely reaches only one era, label it `[MCP 2025-11-25]` or
  `[MCP 2026-07-28]` in code and docs so a reader can tell a deliberate era bound from an
  oversight; docs/SPEC-COVERAGE.md's Era column is the index of those. When a revision is
  eventually dropped: tag, then delete its shapes in one commit.

## Build / test / run gotchas

- **Stay on current package versions** (Dene, 2026-10-25): don't hold a dependency at an old
  version when a newer one exists. Upgrade, run both suites, typecheck and the app builds, and
  stop to discuss only when an upgrade needs real changes or cannot be made. Check with
  `dotnet list dotnet/Platform.slnx package --outdated` and `npm outdated`. `npm update` crashes
  on this workspace layout (`Cannot read properties of null (reading 'edgesOut')`), so rewrite
  the ranges with `npx npm-check-updates -u --workspaces --root` and then `npm install`. When a
  claim in a doc or comment names an SDK version ("SDK 2.3.0 does not…"), re-check it against
  the new version's source before relabelling it. Don't just change the number.
- **OpenTelemetry JS 3.0 consolidated the trace SDK into `@opentelemetry/sdk-trace`.**
  `sdk-trace-base` and `sdk-trace-web` 2.12 are deprecated ("Use @opentelemetry/sdk-trace
  package") and will get no 3.x. The new package has a plain `TracerProvider` and no
  `register()`, so `@platform/telemetry-web` installs its `StackContextManager` and global
  provider explicitly. The 3.0 line moves together: `api` ^1.10 (its peer range is
  `>=1.10 <1.11`), `core`/`resources`/`sdk-trace` ^3, `exporter-trace-otlp-http` ^0.300. Expect
  the next `api` minor to need the whole set bumped at once, or `npm install` fails with `ERESOLVE`.
- `openfin-cli` 4.0.0 (the latest) still depends on the deprecated `openfin-adapter`, which
  `npm ci` warns about on every run. Nothing to upgrade on our side.

- `npm test` (vitest) and `dotnet test dotnet` (xunit) are the unit suites.
- **After changing anything on the FDC3 wire, run `npm run capture:wire -- --check`** (needs the
  dev bridge + a freshly loaded fx-trader desk). It re-captures real frames and fails if a JSON
  example in `docs/FDC3-WIRE-SPEC.md` shows a member the bridge never sent. Neither unit suite can
  catch that class: they construct records directly, so a `hello` that had advertised
  `["2.2","2.2"]` to every agent it ever served passed everything for the life of the feature.
- **The capture harness and the live e2e suite want OPPOSITE worlds, and each fails plausibly in
  the other's.** `capture:wire` needs a browser fx-trader desk registered; `packages/fdc3-agent`'s
  `e2e.live.test.ts` registers *its own* headless desk under the same `fx-trader` appId with
  different context bindings, so with a browser desk also up it fails on `NoAppsFound` and on a
  find that should have rejected — failures that read exactly like a discovery regression. Close
  the desk page (eviction is ~1s) before the live suite; open it before capturing.
- **Reproduce a CI-only test failure by pinning to one core.** CI's two-core Linux runner has
  found three scheduler-dependent flakes this repo's multi-core machines never show, all of the
  same shape: a test that assumes a background pump has already drained a bounded queue. Do not
  guess at these — reproduce them. From PowerShell, start the test process and set its affinity
  (child `testhost` processes inherit it):
  ```powershell
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = 'dotnet'; $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true
  $psi.Arguments = 'test dotnet/tests/Fdc3.Core.Tests --no-build --nologo --filter FullyQualifiedName~TheTest'
  $p = [System.Diagnostics.Process]::Start($psi); $p.ProcessorAffinity = [IntPtr]1
  $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
  ```
  Run it 6–8 times: a real flake shows within a few. Worth doing over the whole suite before any
  change that touches the connection layer's pumps, queues or teardown.
- **A build that dies mid-write leaves a zero-byte cache and every later build fails with a
  stack trace that names neither.** Symptom: `MSB4018 ... DefineStaticWebAssets` and
  `JsonException: The input does not contain any JSON tokens`, surviving `--no-incremental`
  and `dotnet build-server shutdown`. Cause: an empty
  `dotnet/src/Platform.Server/obj/Debug/net10.0/rpswa.dswa.cache.json`. Delete that file (or
  the project's `obj/`) and build again. `find dotnet -name "*.json" -size 0` finds it in
  one go; four rebuilds and a process hunt do not.
- A running bridge **locks DLLs** — stop `Platform.Server` before any
  `dotnet build`.
- `dotnet run --no-build` after only `dotnet test` runs a **stale** Server binary —
  full-build the solution before restarting the bridge.
- Old Vite dev servers survive session restarts on :5173–:5175; they serve live
  from this working tree, so reusing them is fine.
- **Mermaid: a `;` inside a message or note ends the statement, and arrows cannot be chained.**
  Write `#59;` for a semicolon (a mime type like `text/html;profile=mcp-app` is the usual
  culprit), and split `A-->>B-->>C: x` into two messages. GitHub shows a parse error in place
  of the diagram, so check before committing. Install `@mermaid-js/mermaid-cli` in the
  scratchpad, give it the preinstalled Chromium through a puppeteer config
  (`{ "executablePath": "/opt/pw-browsers/chromium-*/chrome-linux64/chrome", "args": ["--no-sandbox"] }`),
  and run `mmdc -p <config> -i block.mmd -o block.svg` per block.
- Dev-browser caveat: a launch-on-intent `window.open` can navigate the Interop
  Router's own tab (killing the router seat → invocations time out). Reopen
  `router.html` to recover.
- **A reloaded kernel window recovers, but not instantly.** `fin.Platform.init` installs
  the broker as the IAB channel provider `interop-broker-<uuid>`, and an app's interop
  client is bound to that provider *instance* — so a reload leaves every app talking to a
  channel nobody serves. Apps now watch that provider's lifecycle and re-attach when a new
  one appears (measured: delivery back within ~4s). A raise issued **during** that window
  still fails, and it fails the old silent way, so a measurement taken seconds after a
  reload can still be a phantom. Prefer a freshly launched container for anything you
  intend to report, and re-run whatever you measured on a reloaded one. The reload also
  destroys the container's bus hub (the kernel window hosts the Channel `platform-bus`):
  every bus reconnects to the new hub by itself, but the new hub mints a new bus key, so the
  bridge is refused until it is restarted with the key the router window now shows.
- Demo entry points: `npm run demo` (app-direct) / `npm run demo:kernel` (kernel
  topology; bridge takes `--Bridge:Topology=kernel`).

## Live verification under real OpenFin (how to actually prove a container claim)

Unit suites and the `*.live.test.ts` runs prove wire shapes; neither proves what the
OpenFin runtime does. When a claim is about the *container* — an intent reaching a real
desk, `getResult()`, the interop broker — drive the real windows. The recipe, which is
not obvious and takes a while to rediscover:

1. **Temporarily** add `--remote-debugging-port=9222` to `runtime.arguments` in every
   `manifests/*.json` (the runtime is shared per security realm, so they must match).
   `git checkout manifests/` when done — never commit it.
2. Dev servers first (`npm run dev:apps`), then launch in order, waiting for each:
   `platform-kernel` → `interop-router` → desks (`npx openfin-cli --launch --config …`).
3. Bridge **last**, on the container's own fabric, with the bus key the router window shows
   (Bus key → Copy; or over CDP, `kernel.query.busKey` on `platform/kernel/query` from the router
   page — only a platform role is admitted to that topic):
   `dotnet run --project dotnet/src/Platform.Server -- --Bridge:Topology=kernel --Bridge:Transport=openfin --Bridge:BusKey=<key>`
   (the container runs only the kernel topology: its bus is the kernel window's hub, and the
   bridge refuses to start with `Transport=openfin` and any other topology). The kernel mints a new key every time it
   starts, so a relaunched container needs a restarted bridge. Without `--Bridge:Transport=openfin`
   the bridge sits on its dev ws hub and the container never joins it; with a wrong key the hub
   refuses it and `/readyz` stays `bus disconnected` — `/readyz` reports `transport` and
   `limits.busKeyConfigured`, so check it rather than assuming.
3a. **An MCP client needs an API key on the container.** `Transport=openfin` runs
   `Bridge:McpAuth=ApiKey` (the only value it accepts; `/readyz` reports `mcpAuth`). Mint one in
   the router window's **API keys** panel, or over CDP the same way as the bus key:
   `kernel.query.apiKeyCreate { label, scope }` on `platform/kernel/query` from the router page
   (the hub admits key management from the router role only, and `kernel.query.apiKeyVerify` from
   the bridge role only). Every client request then carries `Authorization: Bearer <key>`: none is
   `401` `Bearer`, a wrong or revoked one `401` `Bearer error="invalid_token"`, and a **`503` means
   the bridge could not reach the provider**, not a bad key. Keys persist in the provider window's
   `localStorage` (`platform.apiKeys`), so a freshly launched container still holds earlier keys;
   revoke stale ones in the panel; a revoke also closes the key's open sessions and listen streams.
   A `read` key hides every tool name not annotated `readOnlyHint: true` by EVERY providing desk
   (and any name a launchable desk could answer), so exercise writes with a `read-write` key. Keys
   are container-only: the bridge refuses `--Bridge:McpAuth=ApiKey` on the dev hub, which has no bus
   policy, and the dev-browser kernel runs no key service.
4. Drive a window over CDP: `GET http://localhost:9222/json/list`, pick the target by
   URL, connect to its `webSocketDebuggerUrl`, and send `Runtime.evaluate` with
   `awaitPromise: true, returnByValue: true`. A desk's FDC3 handle is
   `fin.Interop.connectSync('platform-kernel', {}).getFDC3Sync('2.0')` — the same handle
   the app's own boot obtains, so calls go through the real broker.
5. **Always bound in-page promises** (`Promise.race` with a timeout) — an unsettled
   `getResult()` otherwise hangs the CDP call with no diagnosis.
6. Assert on the **desk's own DOM**, not just the response. A raise that "succeeded"
   and a ticket that actually appeared are different claims, and a careless substring
   check will match a currency-pair button rather than an order.

Always start from a **freshly launched** container (see the reload gotcha above), and
re-run anything measured on a container you have reloaded.
