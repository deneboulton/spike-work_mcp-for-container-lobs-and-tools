# @demo/fdc3-agent — the reference FDC3 bridging client

A complete, dependency-free TypeScript client for the bridge's `/fdc3` surface: FDC3 2.2.3
**Desktop Agent Bridging** over one WebSocket. It connects, takes the name it is given, discovers,
raises, consumes result channels, and — in provider mode — answers the requests the bridge forwards
to it. Every frame it receives is validated against a mirror of the vendored schemas, so it is also
the repository's independent check that the wire is genuinely FDC3-shaped.

If you are building your own agent in another language, start with
[docs/FDC3-WIRE-SPEC.md](../../docs/FDC3-WIRE-SPEC.md) — it is written to stand alone — and use
this package as corroboration. Two files answer most "what exactly do I send?" questions:
[`src/wire.ts`](src/wire.ts) (every payload and `meta` shape as a validating schema, each annotated
with the vendored file it came from) and [`src/agent.ts`](src/agent.ts) (the connection dance, the
two-phase raise, the holder half of `PrivateChannel`, provider-mode answering).

## Run it against a bridge

```bash
npm run bridge                 # the dev bridge, /fdc3 on ws://localhost:7346
```

Then, in a workspace package (`zod` v4 is a peer dependency):

```ts
import { Fdc3Agent, Fdc3BridgeError } from '@demo/fdc3-agent';

const agent = new Fdc3Agent({ url: 'ws://localhost:7346/fdc3', requestedName: 'acme', requestTimeoutMs: 15_000 });
const assigned = await agent.connect();      // the bridge assigns the name; `assigned` is what to use from here on
```

`connect()` resolves once the bridge's `connectedAgentsUpdate` has named you. The bridge speaks
first (`hello`); the client answers with `handshake`; you never send anything before that.

## Discover, raise, stream

```ts
// findIntent — a collated answer from the container's apps and every other connected agent.
const { apps } = await agent.findIntent('CreateFxOrder', { type: 'fdc3.fx.order' });

// raiseIntent — two phases, one promise. The optional callback fires on the resolution
// (who took it), the promise settles on the result.
const { resolution, result } = await agent.raiseIntent(
  'CreateFxOrder',
  { type: 'fdc3.fx.order', symbol: 'EURUSD', side: 'BUY', quantity: 1_000_000 },
  { appId: 'fx-trader', desktopAgent: 'openfin-container' },
  (r) => console.log('taken by', r.source.instanceId),
);
console.log(result.context?.status);        // the Context arm …

// … or the Channel arm: a PrivateChannel you listen on. Demand starts at the listener, not at
// the handover, and `disconnect()` is what releases the producer.
const stream = await agent.raiseIntent('StreamFxQuotes', { type: 'demo.fx.streamRequest', pair: 'EURUSD' },
  { appId: 'fx-trader', desktopAgent: 'openfin-container' });
const sub = agent.subscribeResultChannel(stream.result.channel!, 'demo.fx.quote', (quote) => console.log(quote));
// later:
sub.disconnect();
```

Errors are `Fdc3BridgeError`s carrying the spec's own literal in `fdc3Error` (`NoAppsFound`,
`TargetAppUnavailable`, `MalformedMessage`, …) plus the bridge's `errorDetails`. See the wire doc's
[section 5](../../docs/FDC3-WIRE-SPEC.md#5-failure-the-whole-surface) for every literal and what
provokes it, and note one rule that surprises people: a fan-out that finds nothing is
`NoAppsFound` only when **no** peer failed; if another connected agent did not answer, the same
query is a success with an empty `apps`.

## Provider mode: be the app other agents raise at

Give the agent `provides` and it answers the bridge's forwarded `findIntent` /
`findIntentsByContext` / `raiseIntent` for the apps it declares:

```ts
const zenith = new Fdc3Agent({
  url: 'ws://localhost:7346/fdc3',
  requestedName: 'zenith',
  provides: {
    apps: [{ appId: 'zenith-charts', instanceId: 'chart-1', title: 'Zenith Charts',
             intents: [{ intent: 'ViewChart', contextType: 'fdc3.instrument' }] }],
    onRaise: ({ intent, context }) => ({ type: 'fdc3.chart', status: 'shown' }),
    // or, for an intent whose result is a stream:
    onRaiseChannel: ({ intent }) => ({
      channelId: 'quotes-1',
      onListen: (broadcast) => { /* start producing; call broadcast(context) */ },
      onStop: () => { /* last listener left */ },
    }),
  },
});
await zenith.connect();
```

A client-mode agent (no `provides`) ignores forwarded requests entirely — which makes it a
"failed peer" in every other agent's fan-out while it is connected. Keep that in mind when several
agents share one bridge.

## Check a frame before you send it

The bridge validates every frame against the vendored schemas and reports violations without
refusing them (warn-only). You can ask for the same verdict on demand, no socket needed:

```bash
curl -s -X POST http://localhost:7346/fdc3/validate -H 'content-type: application/json' \
  -d '{ "type": "findIntentRequest", "payload": { "intent": "ViewChart" },
        "meta": { "requestUuid": "r-1", "timestamp": "2026-09-06T10:00:00Z", "source": { "appId": "acme-app" } } }'
```

`?direction=bridge-to-agent` checks a frame you *parse* instead. Details in the wire doc's
[section 8.1](../../docs/FDC3-WIRE-SPEC.md#81-post-fdc3validate-the-schemas-verdict-before-you-connect).

## Tests

| Suite | Needs | Proves |
|---|---|---|
| `test/wire.test.ts` | nothing | golden-JSON parity with the C# records (`dotnet/tests/Fdc3.Core.Tests/IntentWireGoldenTests.cs`) |
| `test/errorLiteralParity.test.ts` | nothing | the 24-member error union, re-derived from the vendored `api.schema.json` |
| `test/e2e.live.test.ts` | a bridge on `:7346` (`npm run bridge`) | outside → in: a real raise into a headless desk, both result arms, end to end |
| `test/two-agent.live.test.ts` | a bridge on `:7346` | two independent agents: fan-out, a forwarded raise, and a full channel-arm stream |

The live suites skip themselves when no bridge answers. **Close any browser fx-trader desk before
running them** — they register their own headless desk under the same `fx-trader` appId with
different bindings, and with both up the failures read like a discovery regression rather than a
collision.
