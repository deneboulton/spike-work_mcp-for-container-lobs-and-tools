// Capture the real bytes on /fdc3, so docs/FDC3-WIRE-SPEC.md can quote them instead of
// paraphrasing them.
//
//   npm run capture:wire            → run every scenario, write the capture file
//   npm run capture:wire -- --check → run, then FAIL if a doc example disagrees with capture
//
// WHY THIS EXISTS. The wire doc is written for teams with no access to this repo, so its
// examples are the closest thing they have to the server. One of them was hand-written and
// wrong for the entire life of the feature: `hello` advertised supportedFDC3Versions
// ["2.2","2.2"] on every connection this bridge had ever served, while the doc showed the
// single entry its author expected. Nothing caught it, because every unit suite constructs
// records directly and the doc's own audit compared quotes against the SPEC rather than
// against the running process. A prose claim of "exact bytes as the bridge sends them" is not
// evidence; this script is how that claim gets earned.
//
// WHAT IT DRIVES. A real bridge, the real fx-trader desk, and two raw WebSocket agents on
// /fdc3 — raw because the point is the bytes, and the reference client in packages/fdc3-agent
// would normalise exactly the details under examination. Two agents rather than one because a
// whole class of frames only exists with an audience: the arrival and departure broadcasts,
// and the fan-out where the BRIDGE is the one asking.
//
// The desk is the shipped app rather than a fake registered from here, which is the stronger
// capture: nothing in this file gets to decide what a provider's metadata looks like. It also
// keeps the script dependency-free — the workspace packages export TypeScript, so importing
// them would drag a whole toolchain in behind a documentation tool.
//
// PREREQUISITES, both checked before anything is captured:
//   1. the dev-hub bridge   — `npm run bridge`
//   2. the fx-trader desk   — `npm run dev -w fx-trader`, then open http://localhost:5173
// Exits 2 if either is missing, rather than reporting a capture nobody took.
//
// Then CLOSE the desk page before running packages/fdc3-agent's live suite: it registers its own
// headless desk under the same `fx-trader` appId with different context bindings, and with both
// up it fails in a way that reads like a discovery regression rather than a collision.
import { readFileSync, writeFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { randomUUID } from 'node:crypto';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const WebSocket = require('ws');

const BRIDGE_HTTP = 'http://localhost:7346';
const BUS_URL = 'ws://localhost:7346/bus';
const FDC3_URL = 'ws://localhost:7346/fdc3';
const OUT = new URL('../docs/wire-capture.json', import.meta.url);
const DOC = new URL('../docs/FDC3-WIRE-SPEC.md', import.meta.url);

/** Every frame this run saw, in order, with who sent it and which scenario provoked it. */
const captured = [];
let scenario = 'connection';

/**
 * One agent's socket, recording verbatim. `raw` is kept alongside the parsed object because
 * the compact single-line form IS part of the contract the doc states ("one frame = exactly
 * one message"), and a pretty-printed round trip would quietly hide a framing change.
 */
class RawAgent {
  constructor(label) {
    this.label = label;
    this.pending = new Map();
    this.onBridgeRequest = null;
  }

  async open() {
    this.ws = new WebSocket(FDC3_URL);
    await new Promise((resolve, reject) => {
      this.ws.once('open', resolve);
      this.ws.once('error', reject);
    });
    this.ws.on('message', (data) => this.#receive(data.toString()));
    return this.next('hello');
  }

  #receive(raw) {
    const msg = JSON.parse(raw);
    captured.push({ scenario, direction: 'bridge→agent', agent: this.label, raw, message: msg });

    // A response we are waiting on, an unsolicited broadcast, or the bridge asking US.
    const waiter = this.pending.get(msg.type);
    if (waiter) {
      this.pending.delete(msg.type);
      waiter(msg);
      return;
    }
    if (msg.meta?.requestUuid && !msg.meta?.responseUuid && this.onBridgeRequest) {
      this.onBridgeRequest(msg);
    }
  }

  /**
   * Resolve on the next frame of `type`, with a bound so a missing frame names itself.
   *
   * The spare `.catch` is load-bearing. Several scenarios arm a waiter before provoking the
   * frame, so a run that fails early leaves armed waiters that later reject with nobody
   * awaiting them — an unhandled rejection, which kills the process outright and so skips the
   * capture flush. That turned a one-line diagnosis into a stale file that looked like a
   * successful run. Attaching a sink here does not stop the awaiter seeing the rejection.
   */
  next(type, budgetMs = 10_000) {
    const promise = new Promise((resolve, reject) => {
      const timer = setTimeout(
        () => reject(new Error(`[${this.label}] no ${type} within ${budgetMs}ms`)),
        budgetMs,
      );
      this.pending.set(type, (msg) => {
        clearTimeout(timer);
        resolve(msg);
      });
    });
    promise.catch(() => {});
    return promise;
  }

  send(message) {
    const raw = JSON.stringify(message);
    captured.push({ scenario, direction: 'agent→bridge', agent: this.label, raw, message });
    this.ws.send(raw);
  }

  /** Steps 3–6: propose a name, receive the one actually assigned. */
  async handshake(requestedName) {
    const waitFor = this.next('connectedAgentsUpdate');
    this.send({
      type: 'handshake',
      payload: {
        implementationMetadata: {
          fdc3Version: '2.2',
          provider: `${requestedName}-desktop`,
          providerVersion: '3.1.0',
          optionalFeatures: {
            OriginatingAppMetadata: false,
            UserChannelMembershipAPIs: false,
            DesktopAgentBridging: true,
          },
        },
        requestedName,
        channelsState: {},
      },
      meta: { requestUuid: randomUUID(), timestamp: new Date().toISOString() },
    });
    const update = await waitFor;
    this.assignedName = update.payload.addAgent;
    return update;
  }

  /**
   * A request/response exchange, correlated the way the doc tells a client to correlate.
   * `extraMeta` carries the members only some exchanges require — notably `source` and
   * `destination`, which the raise schema marks required and this bridge enforces.
   */
  async request(type, payload, responseType, extraMeta = {}, budgetMs = 20_000) {
    const waitFor = this.next(responseType, budgetMs);
    this.send({
      type,
      payload,
      meta: { requestUuid: randomUUID(), timestamp: new Date().toISOString(), ...extraMeta },
    });
    return waitFor;
  }

  close() {
    this.ws?.close();
  }
}

async function bridgeIsOnTheDevHub() {
  try {
    const res = await fetch(`${BRIDGE_HTTP}/readyz`, { signal: AbortSignal.timeout(1500) });
    if (!res.ok) return false;
    // Same check the live tests make: on the OpenFin container bus, /healthz answers identically but
    // /bus does not exist, so the desk would never join and every capture would be a lie.
    return (await res.json()).transport === 'wshub';
  } catch {
    return false;
  }
}

/** The desk must already be live and registered; this only confirms it. */
async function deskIsRegistered() {
  const ready = await fetch(`${BRIDGE_HTTP}/readyz`).then((r) => r.json()).catch(() => ({}));
  return (ready.apps ?? []).some((a) => a.appId === 'fx-trader');
}

async function main() {
  if (!(await bridgeIsOnTheDevHub())) {
    console.error('No dev-hub bridge on :7346. Start one with `npm run bridge`, then re-run.');
    process.exit(2);
  }
  if (!(await deskIsRegistered())) {
    console.error(
      'The fx-trader desk is not registered. Start it with `npm run dev -w fx-trader` and open\n' +
        'http://localhost:5173, then re-run. (Discovery answers from the LIVE registry, so with\n' +
        'no provider the captured frames would document an empty desktop.)',
    );
    process.exit(2);
  }

  const acme = new RawAgent('acme');
  const zenith = new RawAgent('zenith');

  try {
    // --- 1. connection protocol, and the arrival broadcast an audience makes visible ---
    await acme.open();
    await acme.handshake('acme');

    scenario = 'second-agent-arrival';
    const acmeSeesZenith = acme.next('connectedAgentsUpdate');
    await zenith.open();
    await zenith.handshake('zenith');
    await acmeSeesZenith;

    // zenith answers fan-outs, which is the only way to capture a bridgeRequest.
    // zenith fronts exactly one app, and answers HONESTLY — an empty `apps` array for an intent
    // it does not handle. An agent that claims every intent would make the no-apps scenario
    // below capture a lie, and that scenario is the one a client most needs to see.
    const ZENITH_INTENT = 'ViewChart';
    const zenithApps = [{ appId: 'zenith-charts', instanceId: 'chart-1', title: 'Zenith Charts' }];
    zenith.onBridgeRequest = (msg) => {
      if (msg.type !== 'findIntentRequest' && msg.type !== 'findIntentsByContextRequest') return;
      if (zenith.goSilent) return; // provokes the partial-result path below
      const isByContext = msg.type === 'findIntentsByContextRequest';
      const handles = isByContext
        ? msg.payload?.context?.type === 'demo.chart.request'
        : msg.payload?.intent === ZENITH_INTENT;
      zenith.send({
        type: isByContext ? 'findIntentsByContextResponse' : 'findIntentResponse',
        payload: isByContext
          ? { appIntents: handles ? [{ intent: { name: ZENITH_INTENT }, apps: zenithApps }] : [] }
          : {
              appIntent: {
                intent: { name: msg.payload?.intent ?? ZENITH_INTENT },
                apps: handles ? zenithApps : [],
              },
            },
        meta: {
          requestUuid: msg.meta.requestUuid,
          responseUuid: randomUUID(),
          timestamp: new Date().toISOString(),
        },
      });
    };

    // --- 2. discovery ---
    // NOTE the context type. Discovery filters on it — the spec makes that a MUST — so a raise
    // or a find carrying a type the provider does not bind comes back NoAppsFound, and is
    // indistinguishable from nobody handling the intent. `demo.fx.order` is fx-trader's real
    // binding; getting this wrong is how the first draft of this script "proved" an empty desktop.
    scenario = 'findIntent';
    await acme.request(
      'findIntentRequest',
      { intent: 'CreateFxOrder', context: { type: 'demo.fx.order' } },
      'findIntentResponse',
    );

    scenario = 'findIntent-no-apps';
    await acme.request(
      'findIntentRequest',
      { intent: 'NobodyHandlesThis', context: { type: 'fdc3.nothing' } },
      'findIntentResponse',
    );

    scenario = 'findIntentsByContext';
    await acme.request(
      'findIntentsByContextRequest',
      { context: { type: 'demo.fx.order' } },
      'findIntentsByContextResponse',
    );

    // A peer that never answers. The bridge stops waiting at PeerRequestTimeoutMs and returns
    // what it has, naming the silent agent in meta.errorSources — the partial-result contract
    // in section 5.4, which cannot be captured from agents that all behave.
    scenario = 'fan-out-partial';
    zenith.goSilent = true;
    await acme.request(
      'findIntentRequest',
      { intent: 'CreateFxOrder', context: { type: 'demo.fx.order' } },
      'findIntentResponse',
      {},
      10_000,
    );
    zenith.goSilent = false;

    // --- 3. the two-phase raise, and its result ---
    // The context types here are the fx-trader desk's real contract
    // (apps/fx-trader/src/domain/contracts.ts), not an invention of this script — a raise whose
    // context the provider's schema rejects captures a validation failure, not a raise.
    const raiseMeta = {
      // Both are `required` on raiseIntentAgentRequest.schema.json and enforced by the bridge.
      source: { appId: 'acme-blotter', instanceId: 'blotter-1' },
      // AppDestination (bridging/common.schema.json): appId AND desktopAgent, as the standard's own
      // example duplicates the `app` argument here. An agent-only destination is routed but reported
      // by the bridge's warn-only schema check — the capture must not itself be non-conformant.
      destination: { appId: 'fx-trader', desktopAgent: 'openfin-container' },
    };

    scenario = 'raiseIntent';
    await acme.request(
      'raiseIntentRequest',
      {
        intent: 'CreateFxOrder',
        context: { type: 'demo.fx.order', pair: 'EURUSD', side: 'BUY', notional: 5_000_000 },
        app: { appId: 'fx-trader', desktopAgent: 'openfin-container' },
      },
      'raiseIntentResponse',
      raiseMeta,
    );
    // Phase 2 arrives unsolicited on the same requestUuid.
    await acme.next('raiseIntentResultResponse');

    scenario = 'raiseIntent-channel-result';
    await acme.request(
      'raiseIntentRequest',
      {
        intent: 'StreamFxQuotes',
        context: { type: 'demo.fx.streamRequest', pair: 'EURUSD' },
        app: { appId: 'fx-trader', desktopAgent: 'openfin-container' },
      },
      'raiseIntentResponse',
      raiseMeta,
    );
    await acme.next('raiseIntentResultResponse');

    // --- 4. departure ---
    scenario = 'departure';
    const acmeSeesDeparture = acme.next('connectedAgentsUpdate');
    zenith.close();
    await acmeSeesDeparture;

    await delay(250);
  } finally {
    acme.close();
    zenith.close();
  }
}

/**
 * Always write what was seen, even when a scenario failed. A partial capture is the primary
 * diagnostic when a scenario stops working — the frames leading up to the silence are the
 * evidence, and discarding them because the run ended non-zero would throw away the only
 * record of what the bridge actually said.
 */
/**
 * Warn when a scenario captured an error arm. Not a failure — a rejection is a real frame worth
 * having — but the desk's CreateFxOrder is approval-gated and refuses a second order while one
 * is pending, so a run against a desk left dirty by the previous run silently captures
 * `IntentHandlerRejected` where a result was intended. Reload the desk page and re-run.
 */
function warnAboutErrorArms() {
  for (const f of captured) {
    if (f.direction === 'bridge→agent' && f.message.payload?.error && f.scenario.startsWith('raise')) {
      console.warn(
        `\n  ! [${f.scenario}] captured ${f.message.payload.error} rather than a result.` +
          '\n    The demo desk refuses a second order while one awaits approval — reload' +
          '\n    http://localhost:5173 and re-run to capture the success arm.',
      );
    }
  }
}

function flush() {
  writeFileSync(
    OUT,
    `${JSON.stringify({ capturedAt: new Date().toISOString(), frames: captured }, null, 2)}\n`,
  );
  console.log(`\nCaptured ${captured.length} frames → ${OUT.pathname}`);
  for (const f of captured) {
    console.log(`  [${f.scenario}] ${f.direction} ${f.agent}: ${f.message.type}`);
  }
  warnAboutErrorArms();
}

// ============================================================================
// --check: hold the doc to the capture.
//
// Compares KEY PATHS, not values: uuids, timestamps and instance ids differ every run, and a
// checker that flagged them would be turned off within a week. What it catches is the class of
// defect that actually reached readers — a member the doc shows and the bridge never sends, or
// (the ["2.2","2.2"] case) one the bridge sends and the doc has never shown.
// ============================================================================

/** Every JSON block in the wire doc, with the line it starts on. */
function docExamples(markdown) {
  const out = [];
  const lines = markdown.split('\n');
  for (let i = 0; i < lines.length; i++) {
    if (lines[i].trim() !== '```json') continue;
    const start = i;
    const body = [];
    for (i++; i < lines.length && lines[i].trim() !== '```'; i++) body.push(lines[i]);
    try {
      out.push({ line: start + 1, value: JSON.parse(body.join('\n')) });
    } catch {
      // Blocks with `<placeholder>` elision are prose, not frames; they cannot be checked.
    }
  }
  return out;
}

/** Sorted dotted key paths, with array indices collapsed so a 1-app example matches a 2-app one. */
function keyPaths(value, prefix = '') {
  if (Array.isArray(value)) {
    return [...new Set(value.flatMap((v) => keyPaths(v, `${prefix}[]`)))];
  }
  if (value && typeof value === 'object') {
    return Object.entries(value).flatMap(([k, v]) => {
      const path = prefix ? `${prefix}.${k}` : k;
      const nested = keyPaths(v, path);
      return nested.length ? nested : [path];
    });
  }
  return prefix ? [prefix] : [];
}

function check() {
  const markdown = readFileSync(DOC, 'utf8');
  const bridgeFrames = captured.filter((f) => f.direction === 'bridge→agent');
  const problems = [];

  // 1. Structural agreement, per frame type the bridge actually sent.
  //
  // Only frames the BRIDGE sends are checkable this way. Several types travel both ways —
  // `findIntentRequest` is a client's question and also the bridge's fan-out — and their shapes
  // legitimately differ by direction, so a doc example carrying `meta.source` (which only a
  // client sends) is compared against nothing and passes.
  const bridgeOnly = new Set(['hello', 'connectedAgentsUpdate']);
  for (const example of docExamples(markdown)) {
    const type = example.value?.type;
    if (!type || !example.value.meta) continue;
    const isBridgeToAgent = bridgeOnly.has(type) || 'responseUuid' in example.value.meta;
    if (!isBridgeToAgent) continue;
    const matching = bridgeFrames.filter((f) => f.message.type === type);
    if (matching.length === 0) continue; // this run did not provoke it

    // Compare against the BEST-matching capture, not the union of every frame sharing the type.
    // One type can carry either arm of a union — a raiseIntentResultResponse is a result OR an
    // error — and a success example measured against an error capture disagrees about
    // everything while both are correct. Zero overlap means this run captured only the other
    // arm, so there is nothing to say.
    const exampleKeys = keyPaths(example.value);
    const scored = matching
      .map((f) => {
        const keys = new Set(keyPaths(f.message));
        return { keys, overlap: exampleKeys.filter((k) => keys.has(k)).length };
      })
      .sort((a, b) => b.overlap - a.overlap)[0];
    if (scored.overlap <= 3) continue; // type + meta alone: not the same arm

    const captureKeys = scored.keys;
    const invented = exampleKeys.filter(
      (k) =>
        !captureKeys.has(k) &&
        // An empty array in a capture yields the container path as a leaf, so a doc example
        // that populates it is agreeing, not disagreeing.
        ![...captureKeys].some((c) => k.startsWith(`${c}[]`) || c.startsWith(`${k}[]`)),
    );
    if (invented.length) {
      problems.push(
        `FDC3-WIRE-SPEC.md:${example.line} (${type}) shows members the bridge never sent: ${invented.join(', ')}`,
      );
    }
  }

  // 2. The timestamp format claim, which is prose rather than an example and so is checked
  //    directly. It was wrong: trailing zeros are trimmed, so the fractional part is UP TO
  //    seven digits and a client pinning \d{7} rejects a frame roughly one run in ten.
  const fractions = new Set(
    bridgeFrames
      .map((f) => f.message.meta?.timestamp?.match(/\.(\d+)\+/)?.[1]?.length)
      .filter(Boolean),
  );
  const anythingButSeven = [...fractions].filter((n) => n !== 7);
  if (anythingButSeven.length && markdown.includes('**seven** fractional-second digits')) {
    problems.push(
      `FDC3-WIRE-SPEC.md claims "seven fractional-second digits", but this run also saw ${anythingButSeven.sort().join(' and ')}`,
    );
  }

  if (problems.length) {
    console.error(`\n${problems.length} doc/capture disagreement(s):`);
    for (const p of problems) console.error(`  - ${p}`);
    process.exit(1);
  }
  console.log('\nDoc examples agree with the capture.');
}

try {
  await main();
  flush();
  if (process.argv.includes('--check')) check();
} catch (err) {
  flush();
  console.error(`\nCapture incomplete: ${err.message}`);
  process.exit(1);
}
