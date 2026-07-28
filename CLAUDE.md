# CLAUDE.md

Guidance for Claude Code sessions in this repo. For what the system *is*, read
README.md → ARCHITECTURE.md; for work state, TASKS.md is authoritative — keep it
updated in the same commit as the work it describes.

## Working model: orchestrator + agents

Multi-item work in this repo runs as a planner/orchestrator pattern (agreed
2026-07-12, used for Stage 3):

- **The main session (orchestrator)** plans batches, writes self-contained agent
  briefs, integrates results, runs the live end-to-end verification itself, flips
  TASKS.md checkboxes, and commits. Agents never commit and never edit TASKS.md
  status.
- **Implementation** goes to `general-purpose` agents with `model: opus`, one per
  batch. Briefs must be self-contained (agents start cold): embed the repo context,
  the item's spec, the Definition of Done from TASKS.md Stage 3, the house rules
  below, and the gotchas — agents don't inherit this file's conversation context.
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
  narrate the next line.
- **Docs ship with the feature**: FLOWS.md diagram + README worked example +
  ARCHITECTURE.md decision note land in the same commit. The audience docs
  (`docs/APP-TEAMS.md`, `docs/USING-WITH-CLAUDE.md`, `docs/SPEC-COVERAGE.md`)
  update in the same commit as any surface they describe.
- Mind the **MCP spec status** callouts (README/ARCHITECTURE/TASKS.md): stable =
  2025-11-25 on SDK 1.4.1; the 2026-07-28 RC reshapes tasks/elicitation/sampling —
  build those behind our own seams so migration is a leaf change.
- **One MCP revision at a time**: everything in this repo implements exactly ONE MCP
  revision (currently 2025-11-25 — docs/SPEC-COVERAGE.md is the anchor). When a
  migration forces two shapes of the same feature to coexist temporarily, label BOTH
  with their revision (e.g. `[MCP 2025-11-25]` / `[MCP 2026-07-28]`) in code and docs
  for that duration — but the Target end state rule above prefers not to coexist:
  tag-then-delete. Protocol-version negotiation is the SDK's job; we do not maintain
  parallel wire shapes.

## Build / test / run gotchas

- `npm test` (vitest) and `dotnet test dotnet` (xunit) are the unit suites.
- A running bridge **locks DLLs** — stop `McpBridge.Server` before any
  `dotnet build`.
- `dotnet run --no-build` after only `dotnet test` runs a **stale** Server binary —
  full-build the solution before restarting the bridge.
- Old Vite dev servers survive session restarts on :5173–:5175; they serve live
  from this working tree, so reusing them is fine.
- Dev-browser caveat: a launch-on-intent `window.open` can navigate the Interop
  Router's own tab (killing the router seat → invocations time out). Reopen
  `router.html` to recover.
- **Never `location.reload()` the kernel window under OpenFin** — the interop broker
  is installed once by `fin.Platform.init`, and apps' interop clients stay bound to
  that installation, so a reload silently stops delivering intents to apps: no
  handler runs, nothing is logged, `getResult()` just hangs. It looks exactly like a
  product bug and has already cost one bogus finding. Relaunch the container instead,
  and re-run any measurement taken after a reload.
- Demo entry points: `npm run demo` (app-direct) / `npm run demo:kernel` (kernel
  topology; bridge takes `--Bridge:Topology=kernel`).
