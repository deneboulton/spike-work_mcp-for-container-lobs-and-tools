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

`fdc3/v2.2.3/MANIFEST.json` records every file with its size and **git blob SHA**; all 274
files were verified byte-for-byte against those SHAs at vendoring time. Re-verify at any
time:

```bash
node -e "const fs=require('fs'),cp=require('crypto'),p=require('path');const m=JSON.parse(fs.readFileSync('spec/fdc3/v2.2.3/MANIFEST.json','utf8'));let bad=0;for(const f of m.files){const b=fs.readFileSync(p.join('spec/fdc3/v2.2.3',f.path));const h=cp.createHash('sha1').update('blob '+b.length+'\0').update(b).digest('hex');if(h!==f.sha){bad++;console.log('MISMATCH',f.path)}}console.log('checked',m.files.length,'mismatches:',bad)"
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
