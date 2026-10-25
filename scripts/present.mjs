#!/usr/bin/env node
// present.mjs — the "npm run present" demo driver.
//
// TWO MCP client connections drive the same bridge, on purpose:
//   - `client` is a LEGACY (2025-11-25) session, opened with the plain `initialize`
//     handshake. Acts 1/2/3/6/7 stay on it because sampling, the logging channel, and
//     `resources/subscribe` delivery are session-only survivors (CLAUDE.md) — they do not
//     work over a stateless per-request 2026-07-28 connection.
//   - `modernClient` negotiates the 2026-07-28 era via `server/discover`
//     (`versionNegotiation: { mode: 'auto' }`). Act 5's elicitation rides the real Multi
//     Round-Trip Request pattern (spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/patterns/mrtr.mdx)
//     transparently through the SAME `setRequestHandler('elicitation/create', …)` handler —
//     the SDK's auto-fulfilment engine answers the embedded request in-process and retries.
//
// Act 7's sampling push is answered correctly by `@modelcontextprotocol/client` (verified live on
// 2.0.0) — this was re-verified against the real bridge (not just a mock): the standalone GET SSE stream
// opens, the request arrives, the handler's reply POSTs back, and the bridge answers 202. A
// live run that appeared to show this failing (bridge log: "sent … over the standalone GET
// SSE stream", desk: "timed out after 60s") was actually `cleanupAndExit`'s shutdown racing
// the reply: the driver signalled the act done and started closing the client the instant
// the handler began building its answer, not once the answer had actually gone out over the
// wire — `client.close()` aborts the shared transport `AbortController`, which the in-flight
// response POST's `fetch()` is also gated on, so a fast enough shutdown could cancel a reply
// that was already correctly constructed and about to be sent. See `armSamplingWaiter` and
// `cleanupAndExit`'s grace delay below for the actual fix — no SDK swap was needed once the
// real cause was found (confirmed by re-running the identical exchange against the live
// bridge with an unhurried shutdown: it completes every time).
//
// Act 4 (tasks) cannot use either Client connection's `callTool()`/`request()`. Verified
// against @modelcontextprotocol/client@2.0.0 and re-checked in the 2.4.0 sources (there is no
// `@modelcontextprotocol/sdk@2.x` — the SDK split into scoped packages at 2.0.0 and the
// original `@modelcontextprotocol/sdk` stayed on the 1.x line): the tasks extension
// (`io.modelcontextprotocol/tasks`) has no runtime in either release on EITHER wire era.
// `Task`/`TaskCreationParams`/`TaskAugmentedRequestParams` are marked "@deprecated
// 2025-11-25 wire vocabulary with no SDK runtime; kept importable for interoperability
// only" in the SDK's own source, and the 2026-07-28 wire's `tools/call` response schema is
// a plain union of `CallToolResultSchema` and `InputRequiredResultSchema` — no third "task"
// member. Confirmed empirically too (InMemoryTransport probe): a hand-crafted
// `resultType: "task"` response makes `client.callTool()` throw
// `SdkError(UNSUPPORTED_RESULT_TYPE)` with only `{resultType, method}` on `.data` — the
// taskId/status never reach the caller, on either era. So act 4 speaks the wire directly
// with `rawMcpRequest()` below, bypassing both Client instances for that one call — see the
// comment on that helper for the exact spec citations.
//
// It declares the elicitation capability (modernClient, for act 5's MRTR) and the sampling
// capability (client, for act 7's real server push): the elicitation handler renders
// picks/consent in the terminal; the sampling handler answers with a clearly-labelled
// SCRIPTED completion (no real LLM).
//
// Dependency-light on purpose: @modelcontextprotocol/client + node builtins (fetch, no zod
// needed once the SDK's own typed schemas cover every call). ESM, plain node (no
// TypeScript). Nothing here mutates the repo — it only drives the running bridge.
//
// Every tool name / argument / URI / status string below is verified against the app
// sources (see the header comment on each act for the file it came from). If an expected
// app is absent the relevant act degrades with a note instead of hanging.

import readline from 'node:readline';
import { stdin, stdout, argv, exit } from 'node:process';
import { Client, StreamableHTTPClientTransport } from '@modelcontextprotocol/client';

// ---------------------------------------------------------------------------
// Config + tiny presentation helpers
// ---------------------------------------------------------------------------

const MCP_URL = 'http://localhost:7346/mcp';
const READYZ_URL = 'http://localhost:7346/readyz';
const CLIENT_INFO = { name: 'fx-bridge-presenter', version: '2.0.0' };

const NO_COLOR = !!process.env.NO_COLOR;
const paint = (code, s) => (NO_COLOR ? s : `[${code}m${s}[0m`);
const bold = (s) => paint('1', s);
const dim = (s) => paint('2', s);
const cyan = (s) => paint('36', s);
const green = (s) => paint('32', s);
const yellow = (s) => paint('33', s);
const red = (s) => paint('31', s);
const mag = (s) => paint('35', s);

const line = (s = '') => stdout.write(`${s}\n`);
const rule = () => line(dim('─'.repeat(72)));

function sayBlock(text) {
  // A compact talking-point header mirroring PRESENTER.md's "Say" line.
  line(dim('SAY  ') + text);
}
function doNote(text) {
  line(cyan('DO   ') + text);
}
function seeNote(text) {
  line(green('SEE  ') + text);
}
function warn(text) {
  line(yellow('!    ') + text);
}
function fail(text) {
  line(red('✗    ') + text);
}
function fallback(text) {
  line(yellow('↳    ') + dim('if it goes sideways: ') + text);
}

// ---------------------------------------------------------------------------
// readline: one shared interface, used sequentially (main loop AND handlers)
// ---------------------------------------------------------------------------

const rl = readline.createInterface({ input: stdin, output: stdout });
function ask(question) {
  return new Promise((resolve) => rl.question(question, (a) => resolve(a)));
}
// Returns `true` when the caller quit ('q') so `main()`'s loop can break before running the
// next act — `cleanupAndExit` schedules process teardown but does not itself stop execution,
// so without this signal the loop fell through to `act.run()` for the FOLLOWING act while the
// exit was still pending (observed: quitting after act 1 still printed act 2's header).
async function pressEnter(label = 'Press Enter to run this act') {
  const a = await ask(dim(`\n[${label}, or 'q' to quit] `));
  if (a.trim().toLowerCase() === 'q') {
    line(dim('bye.'));
    cleanupAndExit(0);
    return true;
  }
  return false;
}
async function sleep(ms) {
  return new Promise((r) => setTimeout(r, ms));
}

// A bounded poll with a visible timeout and skip. `probe` returns a truthy value to finish.
// Every exception `probe` throws is swallowed so one bad tick can't kill the poll — but the
// LAST one is remembered and printed on a timeout, so a poll that never succeeds because
// every tick errors (e.g. a missing required header on the probed call) shows the actual
// cause instead of just "it never left working" (this is exactly how act 4's `tasks/get`
// missing-`Mcp-Name` bug hid behind a bare timeout before the header was fixed).
async function pollUntil(probe, { timeoutMs = 90_000, intervalMs = 1_500, label = 'waiting' } = {}) {
  const deadline = Date.now() + timeoutMs;
  let ticks = 0;
  let lastError = null;
  while (Date.now() < deadline) {
    let result;
    try {
      result = await probe();
    } catch (err) {
      lastError = err;
      result = undefined;
    }
    if (result) {
      // The countdown line has no trailing newline; end it before the act's SEE line
      // so the payoff moment isn't concatenated onto leftover countdown text.
      if (ticks >= 4) stdout.write('\n');
      return result;
    }
    ticks++;
    if (ticks % 4 === 0) {
      const left = Math.ceil((deadline - Date.now()) / 1000);
      stdout.write(dim(`\r     ${label}… (${left}s left, Ctrl-C to abort)   `));
    }
    await sleep(intervalMs);
  }
  stdout.write('\n');
  if (lastError) line(dim(`     (last error while ${label}: ${lastError.message ?? lastError})`));
  return null;
}

// Wrap any promise with a hard timeout so an act can never hang the show.
function withTimeout(promise, ms, label) {
  let t;
  const timeout = new Promise((_, rej) => {
    t = setTimeout(() => rej(new Error(`${label} timed out after ${ms}ms`)), ms);
  });
  return Promise.race([promise, timeout]).finally(() => clearTimeout(t));
}

// ---------------------------------------------------------------------------
// Live-request waiters for server-initiated flows (sampling)
// ---------------------------------------------------------------------------

// Act 7 (sampling) is triggered by the presenter clicking a desk button, which makes the
// BRIDGE send us a sampling/createMessage request. We arm a waiter the handler resolves.
let samplingWaiter = null;
function armSamplingWaiter() {
  let resolve;
  const promise = new Promise((r) => (resolve = r));
  samplingWaiter = { promise, resolve };
  return promise;
}

// ---------------------------------------------------------------------------
// The two clients + their handlers
// ---------------------------------------------------------------------------

// Legacy (2025-11-25) session: acts 1/2/3/6/7. Declares sampling for act 7's real
// server-initiated `sampling/createMessage` push — a session-only survivor (CLAUDE.md),
// unreachable over the stateless modern connection below.
const client = new Client(CLIENT_INFO, { capabilities: { sampling: {} } });

// Modern (2026-07-28) connection: act 5 only. `versionNegotiation: { mode: 'auto' }` probes
// `server/discover` at connect time and negotiates 2026-07-28 when the bridge offers it,
// falling back to the plain legacy handshake otherwise — so this act degrades to the
// classic server-push elicitation (same handler, unchanged) rather than breaking outright.
const modernClient = new Client(CLIENT_INFO, {
  capabilities: { elicitation: {} },
  versionNegotiation: { mode: 'auto' },
});

// Elicitation: the bridge asks US two kinds of question inside a tool call (see
// dotnet/.../McpElicitationGate.cs):
//   • a PICK  — requestedSchema.properties.target is a titled single-select (oneOf of
//               {const: appId, title: label}); we answer { action:'accept', content:{ target } }.
//   • a CONFIRM (launch consent) — an EMPTY requestedSchema; accept/decline IS the answer.
//
// Registered once, unchanged, on modernClient: on a 2026-07-28 negotiation the SDK's
// multi-round-trip auto-fulfilment engine invokes this handler in-process to answer an
// embedded `elicitation/create` request inside an `InputRequiredResult`, then retries the
// original call — the handler never sees the difference from the classic server-initiated
// request it would have received on a legacy connection.
async function handleElicitation(req) {
  const { message, requestedSchema } = req.params;
  const props = (requestedSchema && requestedSchema.properties) || {};
  const pick = props.target;

  line('');
  line(mag('┌─ elicitation from the desk ────────────────────────'));
  line(mag('│ ') + message);

  if (pick && Array.isArray(pick.oneOf) && pick.oneOf.length > 0) {
    pick.oneOf.forEach((opt, i) => line(mag('│ ') + `  ${bold(String(i + 1))}. ${opt.title ?? opt.const} ${dim(`(${opt.const})`)}`));
    line(mag('└────────────────────────────────────────────────────'));
    const a = (await ask(dim('     pick a number, or d=decline: '))).trim().toLowerCase();
    if (a === 'd' || a === '') {
      warn('declined the pick — the call returns a clean error, nothing dispatched.');
      return { action: 'decline' };
    }
    const idx = Number.parseInt(a, 10) - 1;
    const chosen = pick.oneOf[idx];
    if (!chosen) {
      warn('not a valid option — declining.');
      return { action: 'decline' };
    }
    seeNote(`picked ${bold(chosen.const)} — the call proceeds as if targetAppId was passed.`);
    return { action: 'accept', content: { target: chosen.const } };
  }

  // No properties → a yes/no launch-consent dialog.
  line(mag('└────────────────────────────────────────────────────'));
  const a = (await ask(dim('     launch it? y/n: '))).trim().toLowerCase();
  if (a === 'y' || a === 'yes') {
    seeNote('consented — the launch-on-intent flow runs (watch the router window).');
    return { action: 'accept' };
  }
  warn('declined the launch — no window opens, the call returns a clean error.');
  return { action: 'decline' };
}
modernClient.setRequestHandler('elicitation/create', handleElicitation);

// Sampling: the arrow inverts — the DESK asks our LLM to complete messages. We answer with
// a clearly-labelled SCRIPTED completion so the round trip is visible without a real model.
// Legacy-only (client, not modernClient): a 2026-07-28 connection has no server→client
// request channel at all — server-initiated interactions ride the MRTR `input_required`
// path on a call the client itself made, and act 7's sampling request isn't a response to
// any call we made, so it can only reach us over the legacy session.
client.setRequestHandler('sampling/createMessage', async (req) => {
  const msgs = req.params.messages ?? [];
  const maxTokens = req.params.maxTokens;
  line('');
  line(mag('┌─ sampling/createMessage from the desk ─────────────'));
  line(mag('│ ') + `${msgs.length} message(s), maxTokens=${maxTokens ?? 'default'}`);
  if (req.params.systemPrompt) line(mag('│ ') + dim(`system: ${String(req.params.systemPrompt).slice(0, 70)}…`));
  line(mag('└────────────────────────────────────────────────────'));

  const text =
    '[SCRIPTED completion from the presenter driver — no real LLM] ' +
    'Busiest pair EURUSD, net buying, one large ticket and no rejects. ' +
    'Connect MCP Inspector as the client to have a real model answer this.';
  seeNote('answered with a scripted completion — it renders back in the desk panel.');
  if (samplingWaiter) {
    samplingWaiter.resolve(true);
    samplingWaiter = null;
  }
  return {
    model: 'scripted-presenter-model',
    role: 'assistant',
    content: { type: 'text', text },
    stopReason: 'endTurn',
  };
});

// ---------------------------------------------------------------------------
// Small call helpers (all verified against the app sources)
// ---------------------------------------------------------------------------

// Extract the human-facing text + structured object from a CallToolResult.
function readToolResult(res) {
  const structured = res.structuredContent;
  const textBlock = Array.isArray(res.content) ? res.content.find((c) => c.type === 'text') : undefined;
  const links = Array.isArray(res.content) ? res.content.filter((c) => c.type === 'resource_link') : [];
  return { structured, text: textBlock?.text, links, isError: res.isError };
}

// Read fx://blotter and parse the JSON rows out of contents[0].text.
async function readBlotterRows() {
  const res = await client.readResource({ uri: 'fx://blotter' });
  const raw = res.contents?.[0]?.text;
  if (!raw) return [];
  try {
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed : [];
  } catch {
    return [];
  }
}

// Create an order on Desk 7 (fx-trader), retrying the orphaned-ticket case out loud.
// Legacy `client` only — act 3's plain (non-task, non-elicited) call. `callTool()` is the
// SDK's typed path (output-schema validation included) now that no act routes a
// task-shaped CreateTaskResult through it.
async function createTraderOrder(extraParams = {}) {
  const params = {
    name: 'create-fx-order',
    arguments: { pair: 'EURUSD', side: 'BUY', notional: 5_000_000, targetAppId: 'fx-trader' },
    ...extraParams,
  };
  for (;;) {
    const res = await withTimeout(client.callTool(params), 20_000, 'create-fx-order');
    const parsed = readToolResult(res);
    const msg = parsed.text ?? '';
    if (parsed.isError && /already awaiting trader approval/i.test(msg)) {
      fail('Desk 7 already has a ticket awaiting approval.');
      fallback('click Reject on the Desk 7 window to clear it, then press Enter to retry.');
      const a = (await ask(dim("     press Enter to retry, or 's' to skip: "))).trim().toLowerCase();
      if (a === 's') return null;
      continue;
    }
    if (parsed.isError) {
      // Any other error must be SAID, not barreled past — on stage, silence is worse
      // than failure. The commonest cause is a frozen/evicted app tab.
      fail(`create-fx-order failed: ${msg || 'no error text'}`);
      fallback('bring the Desk 7 tab to the front (background tabs can freeze and get evicted), wait ~2s for it to re-register, then press Enter to retry.');
      const a = (await ask(dim("     press Enter to retry, or 's' to skip: "))).trim().toLowerCase();
      if (a === 's') return null;
      continue;
    }
    return res;
  }
}

// ---------------------------------------------------------------------------
// Raw 2026-07-28 wire helper — ONLY for the tasks extension (act 4)
// ---------------------------------------------------------------------------
//
// Neither Client instance above can carry a task-augmented `tools/call` through — see the
// header comment for the two independent ways this was verified against
// @modelcontextprotocol/client (2.0.0, and still so in 2.4.0). So this speaks the wire directly, matching:
//   - the per-request envelope keys, verified by importing them from the SDK itself
//     (PROTOCOL_VERSION_META_KEY = 'io.modelcontextprotocol/protocolVersion',
//     CLIENT_INFO_META_KEY = 'io.modelcontextprotocol/clientInfo',
//     CLIENT_CAPABILITIES_META_KEY = 'io.modelcontextprotocol/clientCapabilities');
//   - the tasks extension's "Declare support" step, quoted from
//     spec/mcp/2026-07-28/docs/extensions/tasks/overview.mdx: the client "include[s] the
//     extension in its per-request capabilities" as
//     `_meta['io.modelcontextprotocol/clientCapabilities'].extensions['io.modelcontextprotocol/tasks'] = {}`.
//     That same overview also says task creation is "Server-directed. The server decides
//     per-request whether to create a task" — so, unlike the earlier (pre-2026-07-28) draft
//     this driver used to speak, there is no client-supplied `task: { ttl }` hint to send.
//   - the Streamable HTTP request-metadata headers, quoted from
//     spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/transports/streamable-http.mdx:
//     "Every POST request to the MCP endpoint MUST include an MCP-Protocol-Version header"
//     matching the body's `_meta` protocol-version field, plus "Mcp-Method" on every request
//     and "Mcp-Name" (from `params.name`) on a `tools/call`.
let rawId = 0;
async function rawMcpRequest(method, params, { mcpName } = {}) {
  const meta = {
    'io.modelcontextprotocol/protocolVersion': '2026-07-28',
    'io.modelcontextprotocol/clientInfo': CLIENT_INFO,
    'io.modelcontextprotocol/clientCapabilities': {
      extensions: { 'io.modelcontextprotocol/tasks': {} },
    },
  };
  const body = { jsonrpc: '2.0', id: `raw-${++rawId}`, method, params: { ...params, _meta: meta } };
  const headers = {
    'Content-Type': 'application/json',
    Accept: 'application/json, text/event-stream',
    'MCP-Protocol-Version': '2026-07-28',
    'Mcp-Method': method,
  };
  if (mcpName) headers['Mcp-Name'] = mcpName;

  const res = await fetch(MCP_URL, { method: 'POST', headers, body: JSON.stringify(body) });
  const contentType = res.headers.get('content-type') ?? '';
  let payload;
  if (contentType.includes('text/event-stream')) {
    // A single-shot request answered over SSE: the final response is the last `data:` line.
    const raw = await res.text();
    const dataLines = raw
      .split('\n')
      .filter((l) => l.startsWith('data:'))
      .map((l) => l.slice(5).trim());
    payload = JSON.parse(dataLines[dataLines.length - 1] ?? '{}');
  } else {
    payload = await res.json();
  }
  if (!res.ok || payload.error) {
    const msg = payload.error?.message ?? `HTTP ${res.status} ${res.statusText}`;
    throw new Error(`${method} failed: ${msg}`);
  }
  return payload.result;
}

// ---------------------------------------------------------------------------
// Environment snapshot (from /readyz) so acts can degrade when apps are absent
// ---------------------------------------------------------------------------

const env = {
  topology: 'unknown',
  transport: 'unknown',
  liveApps: [],
  launchable: [],
  hasTrader: false,
  hasGallery: false,
  salesReachable: false, // live OR launchable
  modernEra: false, // did modernClient actually negotiate 2026-07-28?
};

async function preflight() {
  rule();
  line(bold('PRE-FLIGHT'));
  try {
    const res = await withTimeout(fetch(READYZ_URL), 5_000, 'GET /readyz');
    const body = await res.json();
    env.topology = body.topology ?? 'unknown';
    env.transport = body.transport ?? 'unknown';
    env.liveApps = (body.apps ?? []).map((a) => a.appId ?? a.AppId);
    env.launchable = (body.launchable ?? []).map((l) => l.appId ?? l.AppId);
    env.hasTrader = env.liveApps.includes('fx-trader');
    env.hasGallery = env.liveApps.includes('capability-gallery');
    env.salesReachable = env.liveApps.includes('fx-sales') || env.launchable.includes('fx-sales');

    line(`  status   ${green(body.status ?? '?')}   topology ${bold(env.topology)}   transport ${env.transport}`);
    line(`  live     ${env.liveApps.length ? env.liveApps.join(', ') : dim('(none)')}`);
    line(`  launch   ${env.launchable.length ? env.launchable.join(', ') : dim('(none)')}`);
    line(`  sessions ${body.mcpSessions ?? '?'}`);
  } catch (err) {
    warn(`could not reach ${READYZ_URL}: ${err.message}`);
    warn("is the bridge up? start it with 'npm run demo:kernel' (main stage) then 'npm run dev -w gallery'.");
  }

  // Warn (don't exit) on missing expected apps.
  if (!env.hasTrader) warn("fx-trader (Desk 7) is not registered — acts 3, 4, 6, 7 will degrade.");
  if (!env.hasGallery) warn("capability-gallery is not registered — acts 1, 2 will degrade (run: npm run dev -w gallery).");
  if (!env.salesReachable) warn("fx-sales is neither live nor launchable — act 5's pick/launch may not fire (use kernel topology, keep fx-sales CLOSED).");

  // Connect the legacy session (client): acts 1/2/3/6/7.
  line('');
  doNote(`connecting to ${MCP_URL} as a 2025-11-25 session (declaring sampling)…`);
  const transport = new StreamableHTTPClientTransport(new URL(MCP_URL));
  try {
    await withTimeout(client.connect(transport), 15_000, 'MCP connect (legacy)');
  } catch (err) {
    fail(`could not connect to the bridge: ${err.message}`);
    warn("nothing to drive — start the bridge and re-run 'npm run present'.");
    cleanupAndExit(1);
  }
  printConnectionInfo('legacy session', client, transport);

  // Turn on the logging channel so lifecycle narration is visible during the show.
  // Deprecated as of 2026-07-28 (SEP-2577) but functional during the deprecation window —
  // exactly the "session-only survivor" this connection exists for.
  try {
    await client.setLoggingLevel('info');
  } catch {
    /* logging is best-effort; ignore if the server rejects the level */
  }

  const tools = await client.listTools().catch(() => ({ tools: [] }));
  line(green('  connected. ') + `tools on the surface: ${tools.tools.map((t) => t.name).join(', ') || dim('(none)')}`);

  // Connect the modern probe (modernClient): act 5 only. Failure here is non-fatal — act 5
  // just degrades to "no MRTR, no elicitation" rather than ending the show.
  line('');
  doNote(`connecting to ${MCP_URL} negotiating 2026-07-28 via server/discover (declaring elicitation)…`);
  const modernTransport = new StreamableHTTPClientTransport(new URL(MCP_URL));
  try {
    await withTimeout(modernClient.connect(modernTransport), 15_000, 'MCP connect (modern probe)');
    printConnectionInfo('modern probe', modernClient, modernTransport);
    env.modernEra = modernClient.getProtocolEra() === 'modern';
    if (!env.modernEra) {
      warn('the bridge answered but fell back to the legacy handshake — act 5 still works (classic elicitation push), just not via MRTR.');
    }
  } catch (err) {
    warn(`modern probe connect failed: ${err.message} — act 5 will be skipped.`);
  }
  rule();
}

function printConnectionInfo(label, c, transport) {
  const era = c.getProtocolEra() ?? 'unknown';
  const version = c.getNegotiatedProtocolVersion() ?? 'unknown';
  const sessionId = transport.sessionId;
  line(`  ${label}: era ${bold(era)} · protocol ${bold(version)} · session id ${sessionId ? bold(sessionId) : dim('(none — stateless)')}`);
}

// ---------------------------------------------------------------------------
// The acts
// ---------------------------------------------------------------------------

const acts = [
  {
    n: 1,
    title: 'The floor — eleven lines of app code',
    // verified: apps/gallery/src/rungs/rung1-request-tool.ts (echo-upper, input { text })
    run: async () => {
      sayBlock('The whole ladder starts here. This tool is a request handler and an input schema — no UI, no output schema. Rung 1 of the gallery, about eleven lines.');
      if (!env.hasGallery) {
        warn("capability-gallery isn't registered — skipping. Run 'npm run dev -w gallery' and re-run --act 1.");
        return;
      }
      doNote("call echo-upper { text: 'hello desk' }");
      const res = await withTimeout(client.callTool({ name: 'echo-upper', arguments: { text: 'hello desk' } }), 15_000, 'echo-upper');
      const { structured, text } = readToolResult(res);
      seeNote(`result: ${bold(JSON.stringify(structured ?? text))}`);
    },
  },
  {
    n: 2,
    title: 'A call that moves real UI',
    // verified: apps/gallery/src/rungs/rung2-intent-tool.ts (set-status-banner, { text, tone })
    run: async () => {
      sayBlock('Rung 2: an intent tool. The call raises an FDC3-style intent that the gallery window is listening for. Watch the banner — the agent is driving a window a human is looking at.');
      if (!env.hasGallery) {
        warn("capability-gallery isn't registered — skipping.");
        return;
      }
      doNote("call set-status-banner { text: 'Driven by the presenter', tone: 'ok' }");
      seeNote('the gallery window banner changes to that message (green tone).');
      const res = await withTimeout(
        client.callTool({ name: 'set-status-banner', arguments: { text: 'Driven by the presenter', tone: 'ok' } }),
        15_000,
        'set-status-banner',
      );
      const { structured } = readToolResult(res);
      seeNote(`returned: ${dim(JSON.stringify(structured))}`);
    },
  },
  {
    n: 3,
    title: 'The desk order + follow the link',
    // verified: apps/fx-trader/src/platform/boot.ts (create-fx-order → deferredResult
    // PENDING_APPROVAL + resource_link fx://blotter; approveDraft books FILLED)
    run: async () => {
      sayBlock('Now the integrated desk. create-fx-order populates a ticket for a human, returns PENDING_APPROVAL, and hands back a resource_link to the blotter — the agent never had to know that URI. We subscribe, the trader approves, the fill lands.');
      if (!env.hasTrader) {
        warn("fx-trader isn't registered — skipping.");
        return;
      }
      doNote('call create-fx-order { EURUSD BUY 5,000,000, targetAppId: fx-trader }');
      const res = await createTraderOrder();
      if (!res) return;
      const { structured, links } = readToolResult(res);
      const orderId = structured?.orderId;
      seeNote(`immediate result: ${bold(structured?.status)} ${dim(orderId ?? '')}`);
      if (links[0]) seeNote(`resource_link → ${bold(links[0].uri)} (${links[0].name})`);

      doNote('follow the link: resources/subscribe fx://blotter');
      await client.subscribeResource({ uri: 'fx://blotter' }).catch((e) => warn(`subscribe failed: ${e.message}`));
      line('');
      line(bold('     → on the Desk 7 window, click Approve ▸ Fill'));
      const filled = await pollUntil(
        async () => {
          const rows = await readBlotterRows();
          return rows.find((r) => r.id === orderId && r.status === 'FILLED') || null;
        },
        { timeoutMs: 120_000, label: 'waiting for the trader to approve' },
      );
      if (filled) {
        seeNote(`blotter now shows ${bold(orderId)} ${green('FILLED')} @ ${filled.rate} (source ${filled.source}).`);
      } else {
        fail('no fill arrived in time.');
        fallback('bring the Desk 7 tab to front (background tabs freeze), click Approve ▸ Fill, then re-run --act 3.');
      }
      await client.unsubscribeResource({ uri: 'fx://blotter' }).catch(() => {});
    },
  },
  {
    n: 4,
    title: 'Durable approval as a task',
    // Tasks are the io.modelcontextprotocol/tasks extension, declared per request in _meta.
    // Neither Client instance above can carry this through (see the file header comment for
    // the two independent ways that was verified against @modelcontextprotocol/client, on
    // 2.0.0 and re-checked in 2.4.0), so this act speaks the wire directly via
    // rawMcpRequest(). Staged on create-fx-order (not gallery confirm-action) because the
    // desk's true FILLED/REJECTED is the repo headline and Approve ▸ Fill is the same
    // gesture the audience just learned.
    run: async () => {
      sayBlock('Same order, but task-augmented. The call returns a task id immediately — PENDING_APPROVAL is not the answer, the task is. The true FILLED only exists after a human clicks, maybe minutes later; a task-aware client polls for it instead of guessing.');
      if (!env.hasTrader) {
        warn("fx-trader isn't registered — skipping.");
        return;
      }
      doNote("declare the tasks extension in _meta and call create-fx-order over the raw 2026-07-28 wire (see the rawMcpRequest comment for why this bypasses both SDK clients)");
      try {
        const created = await withTimeout(
          rawMcpRequest(
            'tools/call',
            { name: 'create-fx-order', arguments: { pair: 'GBPUSD', side: 'SELL', notional: 3_000_000, targetAppId: 'fx-trader' } },
            { mcpName: 'create-fx-order' },
          ),
          20_000,
          'create-fx-order (task-augmented)',
        );
        if (created.resultType !== 'task' || !created.taskId) {
          seeNote(`synchronous answer: ${bold(JSON.stringify(created))}`);
          warn('the bridge answered this call directly instead of handing back a task — it may not implement the tasks extension yet, or chose not to for this request.');
          fallback('confirm the bridge is on the branch with the tasks extension wired up, then re-run --act 4. The desk still shows the ticket; Approve ▸ Fill settles it in the blotter regardless.');
          return;
        }
        const taskId = created.taskId;
        seeNote(`task ${bold(taskId)} status ${created.status} · ttlMs ${created.ttlMs ?? '?'} · pollIntervalMs ${created.pollIntervalMs ?? '?'}`);

        line('');
        line(bold('     → on the Desk 7 window, click Approve ▸ Fill (or Reject)'));
        const terminal = await pollUntil(
          async () => {
            // `Mcp-Name`: the vendored spec's Standard Request Headers table (streamable-http.mdx)
            // lists it as required only for `tools/call`, `resources/read`, `prompts/get` — NOT
            // `tasks/get`. The C# SDK server requires it anyway: a live run on 2.2.0 without it got
            // back `{"error":{"code":-32020,"message":"Missing required Mcp-Name header."}}` on
            // every poll, and 2.3.0 still registers `tasks/get` with `RoutingNameParameter =
            // "taskId"`. So it's sent here as a server-specific accommodation, not a spec
            // requirement — `taskId` is the only per-request name this call has to offer.
            const t = await rawMcpRequest('tasks/get', { taskId }, { mcpName: taskId });
            const status = t.status;
            // A terminal tasks/get carries the outcome itself: `result` on completed (the real
            // CallToolResult), `error` on failed. There is no separate result call.
            if (status && status !== 'working' && status !== 'input_required') return { status, result: t.result, error: t.error };
            return null;
          },
          { timeoutMs: 120_000, label: 'polling tasks/get for a status change' },
        );
        if (!terminal) {
          fail('the task never left working.');
          fallback('let the approval window lapse and it settles failed; or click Approve ▸ Fill and re-run --act 4.');
          return;
        }
        seeNote(`tasks/get → status ${bold(terminal.status)}`);
        if (terminal.status === 'completed' && terminal.result) {
          const parsed = readToolResult(terminal.result);
          seeNote(`tasks/get result → the real CallToolResult: ${bold(JSON.stringify(parsed.structured ?? parsed.text))}`);
        } else if (terminal.status === 'failed') {
          warn(`task failed: ${JSON.stringify(terminal.error ?? {}).slice(0, 200)}`);
        }
      } catch (err) {
        fail(`task-augmented call failed: ${err.message}`);
        fallback('the bridge may not be reachable on the 2026-07-28 wire, or does not implement the tasks extension yet. Confirm /readyz is ready, then re-run --act 4.');
      }
    },
  },
  {
    n: 5,
    title: 'Ask the human mid-call — pick, then launch consent',
    // verified: ToolCatalog.cs elicitation pick (target enum) + launch consent; the pick
    // fires only with 2+ candidates for create-fx-order. Runs on modernClient: on a
    // negotiated 2026-07-28 connection the pick and the launch-consent question both arrive
    // as embedded `elicitation/create` requests inside successive `InputRequiredResult`s
    // (MRTR — spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/patterns/mrtr.mdx),
    // fulfilled automatically through handleElicitation and retried by the SDK itself —
    // callTool() still just returns the final CallToolResult. If modernClient fell back to
    // the legacy handshake (env.modernEra false), the SAME handler answers a classic
    // server-initiated request instead — the act doesn't need to know which happened.
    run: async () => {
      sayBlock("Untargeted this time. Two desks can handle create-fx-order, so instead of erroring, the bridge asks me — a pick dialog — right inside the call. Pick the cold sales desk and it asks a second question: consent to launch it.");
      if (!env.hasTrader || !env.salesReachable) {
        warn('need fx-trader live AND fx-sales reachable (live or launchable) for the pick to fire.');
        warn('run the kernel topology and keep fx-sales CLOSED so it appears as launchable. Skipping.');
        return;
      }
      doNote(`call create-fx-order with NO targetAppId on the ${env.modernEra ? 'MRTR (2026-07-28)' : 'classic server-push (legacy)'} elicitation path — the pick dialog will pop below.`);
      warn('tip: pick fx-sales (QUOTED, no orphan ticket). Picking fx-trader parks a ticket you must Approve/Reject.');
      try {
        const res = await modernClient.callTool(
          { name: 'create-fx-order', arguments: { pair: 'EURUSD', side: 'BUY', notional: 2_000_000 } },
          { timeout: 180_000, resetTimeoutOnProgress: true, onprogress: (p) => line(dim(`     progress ${p.progress}${p.total ? '/' + p.total : ''} — ${p.message ?? ''}`)) },
        );
        const parsed = readToolResult(res);
        if (parsed.isError) {
          seeNote(`clean structured error (declined or launch failed): ${dim(parsed.text)}`);
          fallback('in a dev browser a gesture-less launch is popup-blocked — click the "Launch fx-sales ▸" card on router.html, then re-run --act 5. If the router tab navigated to the app, reopen router.html.');
        } else {
          seeNote(`resolved: ${bold(parsed.structured?.status)} ${dim(parsed.structured?.deskMessage ?? '')}`);
        }
      } catch (err) {
        fail(`the call failed: ${err.message}`);
        fallback('popup block / router-tab caveat: use the router.html Launch card, then re-run --act 5.');
      }
    },
  },
  {
    n: 6,
    title: 'Live autocompletion from the desk blotter',
    // verified: fx-trader registerResourceTemplate fx://orders/{orderId} with complete.orderId
    // (boot.ts). completion + read are answered LIVE by the running desk.
    run: async () => {
      sayBlock("The desk registers a resource template, fx://orders/{orderId}. The order-id autocompletion isn't cached bridge state — the running desk filters its live blotter. Every id it offers is one you can actually read.");
      if (!env.hasTrader) {
        warn("fx-trader isn't registered — skipping.");
        return;
      }
      doNote("completion/complete on fx://orders/{orderId} with orderId prefix 'ORD'");
      const comp = await withTimeout(
        client.complete({
          ref: { type: 'ref/resource', uri: 'fx://orders/{orderId}' },
          argument: { name: 'orderId', value: 'ORD' },
        }),
        15_000,
        'completion/complete',
      ).catch((e) => {
        warn(`completion failed: ${e.message}`);
        return null;
      });
      const values = comp?.completion?.values ?? [];
      if (values.length === 0) {
        // Empty has two very different causes; the data plane tells them apart, because
        // channel reads bypass the kernel/router while completions ride the invocation
        // path. Rows-but-no-completions means the invocation path is stalled.
        const rows = await readBlotterRows().catch(() => []);
        if (rows.length > 0) {
          fail('the blotter HAS rows but completion came back empty — the invocation path is stalled.');
          fallback('the Interop Router tab is probably frozen (backgrounded): bring router.html to the front (or reopen it), wait ~2s, then re-run --act 6.');
        } else {
          warn('no order ids yet — run acts 3/4 (fill an order) first, then re-run --act 6.');
        }
        return;
      }
      seeNote(`desk offered ${bold(String(values.length))} id(s): ${values.slice(0, 5).join(', ')}${values.length > 5 ? '…' : ''}`);
      const pick = values[0];
      doNote(`resources/read fx://orders/${pick}`);
      const read = await client.readResource({ uri: `fx://orders/${pick}` }).catch((e) => {
        warn(`read failed: ${e.message}`);
        return null;
      });
      const raw = read?.contents?.[0]?.text;
      if (raw) seeNote(`that one order: ${bold(raw.slice(0, 160))}`);
    },
  },
  {
    n: 7,
    title: 'The arrow inverts — the desk consumes the agent',
    // verified: fx-trader summariseBlotter → requestSampling (boot.ts). The desk INITIATES;
    // our sampling handler answers. Triggered by the presenter clicking the desk button.
    run: async () => {
      sayBlock("Everything so far was an agent driving the desk. This is the reverse: the Desk Assistant panel asks my LLM to summarise the blotter — an MCP sampling request. I answer with a scripted completion so the round trip is visible without a real model.");
      if (!env.hasTrader) {
        warn("fx-trader isn't registered — skipping.");
        return;
      }
      line('');
      line(bold('     → on the Desk 7 window, click "Summarise blotter ▸"'));
      warn('the blotter must have rows — if empty, subscribe for a minute or fill an order (acts 3/4) first.');
      const arrived = await withTimeout(armSamplingWaiter(), 90_000, 'sampling request').catch(() => false);
      if (arrived) {
        seeNote('handled the sampling/createMessage round trip — the summary renders in the desk panel.');
      } else {
        fail('no sampling request arrived.');
        fallback('bring the Desk 7 tab to front and click "Summarise blotter ▸"; if the blotter was empty the desk short-circuits with an in-UI note. Re-run --act 7.');
      }
    },
  },
];

// ---------------------------------------------------------------------------
// Runner
// ---------------------------------------------------------------------------

function parseStartAct() {
  const i = argv.indexOf('--act');
  if (i >= 0 && argv[i + 1]) {
    const n = Number.parseInt(argv[i + 1], 10);
    if (Number.isFinite(n)) return n;
  }
  return 1;
}

let exiting = false;
function cleanupAndExit(code) {
  if (exiting) return;
  exiting = true;
  try {
    rl.close();
  } catch {}
  // A server-initiated request handler (act 7's `sampling/createMessage`, above) returns its
  // result to the SDK, which then encodes and POSTs the reply ASYNCHRONOUSLY — that send
  // happens strictly after the handler's promise settles, not before, so there's a window
  // between "the handler answered" and "the reply actually left the process". `client.close()`
  // aborts the transport's shared AbortController, which that in-flight POST's `fetch()` is
  // also gated on — closing the instant an act finishes can cancel a reply that was already
  // correctly built and about to go out. This is exactly what a live run showed for act 7: the
  // bridge logged it sent `sampling/createMessage` and the desk showed a 60s timeout, with
  // nothing wrong in the request/response shapes themselves — closing beat the reply to the
  // wire. A short grace delay before closing (generous for a loopback HTTP round trip,
  // imperceptible on exit) lets any reply just sent actually leave first.
  const GRACE_MS = 300;
  setTimeout(() => {
    Promise.allSettled([client.close(), modernClient.close()]).finally(() => exit(code));
  }, GRACE_MS).unref?.();
  // Safety net: if close hangs, force exit (accounts for the grace delay above).
  setTimeout(() => exit(code), GRACE_MS + 1_500).unref?.();
}

async function main() {
  line('');
  line(bold('FX Bridge — Presenter Driver') + dim('   (press-Enter demo client; q to quit; --act N to jump)'));
  await preflight();

  const start = parseStartAct();
  for (const act of acts) {
    if (act.n < start) continue;
    line('');
    rule();
    line(bold(`ACT ${act.n}`) + '  ' + bold(act.title));
    const quit = await pressEnter(`Enter to run ACT ${act.n}`);
    if (quit) break;
    try {
      await act.run();
    } catch (err) {
      fail(`act ${act.n} error: ${err?.message ?? err}`);
      fallback('this act was caught so the show continues; fix state on the desk and re-run with --act ' + act.n + '.');
    }
  }

  // `quit` already ran cleanupAndExit and printed 'bye.' — don't also claim the show finished.
  if (exiting) return;

  line('');
  rule();
  line(green('All acts done.') + dim('  Reset for a re-run: see docs/demo/PRESENTER.md → Reset procedure.'));
  cleanupAndExit(0);
}

main().catch((err) => {
  fail(`fatal: ${err?.message ?? err}`);
  cleanupAndExit(1);
});
