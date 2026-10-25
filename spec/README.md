# Vendored specifications

Verbatim copies of the specifications this repo implements against, so that any claim about
a wire shape, message name, enum member, field name or timeout can be **checked and quoted**
rather than recalled.

This exists because recalling a spec does not work. Drafting
[docs/plans/fdc3-agent-bridge.md](../docs/plans/fdc3-agent-bridge.md) from memory got the
envelope shape, the two-phase raise and the collation fields right — and got the handshake
message names, an error enum member, the targeting requirement, the transport constraint,
the specified timeouts and the experimental status wrong or missing. Every one of those
would have become code.

## What is here

| Spec | Version | Retrieved | Source |
| --- | --- | --- | --- |
| FDC3 | `v2.2.3` | 2026-07-26 | [finos/FDC3@v2.2.3](https://github.com/finos/FDC3/tree/v2.2.3) |
| MCP | `2025-11-25` | 2026-07-28 | [modelcontextprotocol@c4c367f](https://github.com/modelcontextprotocol/modelcontextprotocol/tree/c4c367f9f58296a7053f5c78a52fd02bfbb56a49) |
| MCP | `2026-07-28` (tag) | 2026-09-06 | [modelcontextprotocol@5f5440b](https://github.com/modelcontextprotocol/modelcontextprotocol/tree/5f5440bb26a62e2cf3440b92da5a667efa03b267) |
| MCP Apps (`io.modelcontextprotocol/ui`) | `2026-01-26` (Stable), at `v2.0.3` | 2026-10-25 | [ext-apps@82221c0](https://github.com/modelcontextprotocol/ext-apps/tree/82221c0c8ce7661efa6771c9d461511b1650495f) |

Two MCP revisions are vendored because a migration is in progress: **2025-11-25 is the one
implemented** (docs/SPEC-COVERAGE.md is the anchor) and **2026-07-28 is the current, final
revision** being adopted (TASKS.md Stage 6). A diff between the two directories is the
migration review.

Each version directory carries a `MANIFEST.json` recording every file with its size and **git
blob SHA**; every file was verified byte-for-byte against those SHAs at vendoring time (274 FDC3
files, 27 + 44 MCP files, 5 MCP Apps files). Re-verify at any time:

```bash
# swap the root for spec/mcp/2025-11-25, spec/mcp/2026-07-28 or spec/mcp-apps/v2.0.3 to check the others
node -e "const fs=require('fs'),cp=require('crypto'),p=require('path');const root='spec/fdc3/v2.2.3';const m=JSON.parse(fs.readFileSync(p.join(root,'MANIFEST.json'),'utf8'));let bad=0;for(const f of m.files){const b=fs.readFileSync(p.join(root,f.path));const h=cp.createHash('sha1').update('blob '+b.length+'\0').update(b).digest('hex');if(h!==f.sha){bad++;console.log('MISMATCH',f.path)}}console.log('checked',m.files.length,'mismatches:',bad)"
```

### The high-value parts

- **`packages/fdc3-schema/schemas/bridging/`** (66 files) — the Desktop Agent Bridging wire.
  Machine-readable, so it can *generate or validate* our types instead of being transcribed.
  Note the six variants per message (`…AgentRequest`, `…BridgeRequest`, `…AgentResponse`,
  `…BridgeResponse`, `…AgentErrorResponse`, `…BridgeErrorResponse`) — direction and
  success/error are modelled separately, while the `type` string stays the same
  (e.g. `raiseIntentRequest`).
- **`packages/fdc3-schema/schemas/api/`** (85 files) — the API schemas the bridging schemas
  `$ref`, including the `type` constants.
- **`packages/fdc3-context/schemas/context/`** (29 files) — context payloads carried by
  intents.
- **`packages/fdc3-schema/generated/`** — the project's own generated TypeScript types, a
  reference implementation to compare our modelling against.
- **`website/docs/agent-bridging/`** — the normative prose the schemas cannot express:
  loopback binding, the 4475–4575 port range and discovery-by-scanning, the 1500ms/3000ms/5s
  timeout guidance, bridge-assigned agent naming and `meta.source.desktopAgent` overwriting.
- **`mcp/2025-11-25/schema/2025-11-25/schema.ts`** — MCP's *source of truth* (the JSON Schema
  beside it is generated from it), and the place to settle any question about a field's
  required-ness, its meaning or a fixed bound: `CreateMessageRequestParams.maxTokens` is
  "requested", not guaranteed; `CompleteResult.completion.values` "must not exceed 100 items".
- **`mcp/2025-11-25/docs/specification/2025-11-25/`** — the normative prose, including the
  utilities pages (completion, logging, pagination, progress, tasks) and the two
  server-initiated flows this repo implements (sampling, elicitation).
- **`mcp/2026-07-28/schema/2026-07-28/schema.ts`** and **`docs/specification/2026-07-28/`**
  — the final current revision. Start at `changelog.mdx` (every delta with its SEP),
  then `basic/versioning.mdx` (the dual-era compatibility matrix), `basic/patterns/mrtr.mdx`
  (Multi Round-Trip Requests, which replace server-initiated elicitation/sampling),
  `basic/patterns/subscriptions.mdx` (`subscriptions/listen`, which replaces
  `resources/subscribe`), `server/utilities/caching.mdx` (`ttlMs`/`cacheScope`) and
  `deprecated.mdx` (the registry: sampling and logging are Deprecated).
- **`mcp/2026-07-28/docs/extensions/`** — where the revision moved tasks
  (`tasks/overview.mdx`, `io.modelcontextprotocol/tasks`) and MCP Apps
  (`apps/`, `io.modelcontextprotocol/ui`), plus the client support matrix. The per-type
  JSON examples under upstream `schema/2026-07-28/examples/` are deliberately not vendored
  (illustrative, not normative).
- **`mcp-apps/v2.0.3/`** — the MCP Apps protocol itself, which the extension pages above only
  introduce and defer to. `specification/2026-01-26/apps.mdx` (SEP-1865, Stable) is the normative
  prose: the `ui://` resource, `_meta.ui` on a tool, the `text/html;profile=mcp-app` mime type, CSP
  and permissions, and the iframe↔host JSON-RPC dialect. `src/spec.types.ts` is the TypeScript
  source of truth (`LATEST_PROTOCOL_VERSION = "2026-01-26"`) and `src/generated/schema.json`
  the JSON Schema generated from it. `specification/draft/apps.mdx` is the revision still moving —
  diff it against the Stable one before relying on anything that is only in the draft. Vendored
  under its repository tag rather than inside `mcp/2026-07-28/`, because the extension versions
  independently of the core protocol and a vendored directory is never mutated.

## The rule

See CLAUDE.md → **Spec fidelity**. In short: if it is not in `spec/`, vendor it before
writing it down. "I recall the field is called X" is not a source.

## Updating

Vendor a new version into a new `spec/<name>/<tag>/` directory rather than mutating an
existing one — a diff between two vendored versions is exactly what a migration review
needs. Update the table above, and state the implemented version in the relevant coverage
doc (`docs/SPEC-COVERAGE.md` for MCP, `docs/FDC3-COVERAGE.md` for FDC3).

**FDC3 Agent Bridging is `@experimental`** — exempt from the Standard's versioning and
deprecation policies, optional for compliance, and breaking changes are permitted between
versions without a major release. Pinning the vendored copy is what makes that survivable.
