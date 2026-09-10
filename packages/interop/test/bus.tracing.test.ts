import { afterAll, afterEach, beforeAll, describe, expect, it } from 'vitest';
import { SpanKind, SpanStatusCode, context, trace } from '@opentelemetry/api';
import { BasicTracerProvider, InMemorySpanExporter, SimpleSpanProcessor, type ReadableSpan } from '@opentelemetry/sdk-trace-base';
import { PlatformBus, IGNORE_REQUEST } from '../src/bus/bus.js';
import { MemoryHub, MemoryTransport } from '../src/transport/memory.js';
import { contextFromTraceparent, TRACER_NAME, TraceAttributes } from '../src/tracing.js';
import type { Envelope } from '../src/protocol/envelope.js';
import { setLogLevel } from '../src/logger.js';

setLogLevel('error');

/**
 * The bus's spans, observed through a REAL (in-memory) SDK rather than a mock of the API —
 * the same posture as the C# `DiagnosticsTests`: a test double for the tracer would prove only
 * that we call our own abstraction. The SDK is registered globally, which is why this file is
 * separate from `bus.test.ts`: that file pins what the bus does with NO SDK (relay unchanged),
 * and a provider left registered would silently change that. That separation relies on
 * vitest's default `isolate: true` (one worker and one `globalThis` per test file) — the
 * `afterAll` `trace.disable()` is hygiene, not the guarantee, because the library's tracer
 * caches its resolved delegate and `disable()` does not clear it. Turn isolation off and the
 * no-SDK files would keep recording into a shut-down provider, failing in a way that reads
 * like a bus regression.
 */
describe('PlatformBus spans (with an SDK registered)', () => {
  const exporter = new InMemorySpanExporter();
  const provider = new BasicTracerProvider({ spanProcessors: [new SimpleSpanProcessor(exporter)] });
  const buses: PlatformBus[] = [];

  beforeAll(() => {
    trace.setGlobalTracerProvider(provider);
  });
  afterAll(async () => {
    await provider.shutdown();
    trace.disable();
  });
  afterEach(async () => {
    exporter.reset();
    await Promise.all(buses.splice(0).map((b) => b.close().catch(() => undefined)));
  });

  /** A transport that keeps every envelope this member sent — replies included. */
  class RecordingTransport extends MemoryTransport {
    readonly sent: Envelope[] = [];
    override send(env: Envelope): Promise<void> {
      this.sent.push(env);
      return super.send(env);
    }
  }

  function makeBus(hub: MemoryHub, appId: string): { bus: PlatformBus; transport: RecordingTransport } {
    const transport = new RecordingTransport(hub);
    const bus = new PlatformBus({ appId, transport, requestTimeoutMs: 500, reconnectBaseMs: 1, reconnectCapMs: 5 });
    buses.push(bus);
    return { bus, transport };
  }

  async function flush(): Promise<void> {
    await new Promise((r) => setTimeout(r, 0));
    await new Promise((r) => setTimeout(r, 0));
  }

  const spans = (): ReadableSpan[] => exporter.getFinishedSpans();
  const one = (name: string, topic: string): ReadableSpan => {
    const matches = spans().filter((s) => s.name === name && s.attributes[TraceAttributes.topic] === topic);
    expect(matches, `${name} ${topic}`).toHaveLength(1);
    return matches[0]!;
  };

  it('a request opens a CLIENT span under the given parent and the served side a SERVER span under that', async () => {
    const hub = new MemoryHub();
    const { bus: a, transport: aT } = makeBus(hub, 'app-a');
    const { bus: b, transport: bT } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();
    let served: Envelope | undefined;
    b.handleRequests('t/work', (_payload, env) => {
      served = env;
      return 'ok';
    });

    // The caller's own span — what an app or a test harness has at hand. The bus never reads
    // ambient context across an await, so the parent is handed over explicitly.
    const root = trace.getTracer('test').startSpan('caller');
    await a.request('t/work', { n: 1 }, { context: trace.setSpan(context.active(), root) });
    root.end();

    const client = one('bus.request', 't/work');
    const server = one('bus.serve', 't/work');
    expect(client.kind).toBe(SpanKind.CLIENT);
    expect(server.kind).toBe(SpanKind.SERVER);
    expect(client.spanContext().traceId).toBe(root.spanContext().traceId);
    expect(client.parentSpanContext?.spanId).toBe(root.spanContext().spanId);
    expect(server.spanContext().traceId).toBe(root.spanContext().traceId);
    expect(server.parentSpanContext?.spanId).toBe(client.spanContext().spanId);
    expect(server.attributes[TraceAttributes.sourceAppId]).toBe('app-a');
    expect(client.status.code).toBe(SpanStatusCode.OK);
    expect(server.status.code).toBe(SpanStatusCode.OK);
    expect(client.instrumentationScope.name).toBe(TRACER_NAME);

    // The wire: the request envelope names the CLIENT span; the reply names nothing (W3C has
    // no response-side propagation, and the .NET side leaves its replies bare for the same reason).
    expect(served?.traceparent).toBe(`00-${client.spanContext().traceId}-${client.spanContext().spanId}-01`);
    const request = aT.sent.find((e) => e.kind === 'request');
    expect(request?.traceparent).toBe(served?.traceparent);
    const reply = bT.sent.find((e) => e.kind === 'response');
    expect(reply).toBeDefined();
    expect('traceparent' in reply!).toBe(false);
  });

  it('a relay that passes the handler context on replaces the carried value with its own span', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: relay } = makeBus(hub, 'relay');
    const { bus: c } = makeBus(hub, 'app-c');
    await a.start();
    await relay.start();
    await c.start();
    let atRelay: string | undefined;
    let atC: string | undefined;
    relay.handleRequests('t/outer', async (_payload, env, ctx) => {
      atRelay = env.traceparent;
      return relay.request('t/inner', {}, { context: ctx });
    });
    c.handleRequests('t/inner', (_payload, env) => {
      atC = env.traceparent;
      return 'deep';
    });

    const upstream = contextFromTraceparent('00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01');
    const result = await a.request('t/outer', {}, { context: upstream });
    expect(result).toBe('deep');

    // One trace, four spans, each parented to the one in front of it — and the value on the
    // wire changes at every hop that records, which is the whole point of phase B.
    const outerClient = one('bus.request', 't/outer');
    const outerServer = one('bus.serve', 't/outer');
    const innerClient = one('bus.request', 't/inner');
    const innerServer = one('bus.serve', 't/inner');
    for (const s of [outerClient, outerServer, innerClient, innerServer]) {
      expect(s.spanContext().traceId).toBe('4bf92f3577b34da6a3ce929d0e0e4736');
    }
    expect(outerClient.parentSpanContext?.spanId).toBe('00f067aa0ba902b7');
    expect(outerServer.parentSpanContext?.spanId).toBe(outerClient.spanContext().spanId);
    expect(innerClient.parentSpanContext?.spanId).toBe(outerServer.spanContext().spanId);
    expect(innerServer.parentSpanContext?.spanId).toBe(innerClient.spanContext().spanId);
    expect(atRelay).toContain(outerClient.spanContext().spanId);
    expect(atC).toContain(innerClient.spanContext().spanId);
    expect(atC).not.toBe(atRelay);
  });

  it('a failing handler marks both the SERVER span and the caller CLIENT span as errors', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();
    b.handleRequests('t/fail', () => {
      throw new Error('boom');
    });

    await expect(a.request('t/fail', {})).rejects.toMatchObject({ code: 'HANDLER_ERROR' });

    expect(one('bus.serve', 't/fail').status.code).toBe(SpanStatusCode.ERROR);
    const client = one('bus.request', 't/fail');
    expect(client.status.code).toBe(SpanStatusCode.ERROR);
    expect(client.attributes['platform.error.code']).toBe('HANDLER_ERROR');
  });

  it('a reply that fails to leave marks the SERVER span as an error, so the tree cannot contradict itself', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    // The responder's transport drops the reply on the floor — the mid-blip case.
    class ReplyLosingTransport extends MemoryTransport {
      override send(env: Envelope): Promise<void> {
        if (env.kind === 'response') return Promise.reject(new Error('socket closed'));
        return super.send(env);
      }
    }
    const b = new PlatformBus({ appId: 'app-b', transport: new ReplyLosingTransport(hub), requestTimeoutMs: 100, reconnectBaseMs: 1, reconnectCapMs: 5 });
    buses.push(b);
    await a.start();
    await b.start();
    b.handleRequests('t/lost', () => 'answered');

    await expect(a.request('t/lost', {})).rejects.toMatchObject({ code: 'TIMEOUT' });

    // The handler answered fine; the span still says the request was NOT served, because the
    // caller never got the answer — the same verdict its CLIENT span records.
    const server = one('bus.serve', 't/lost');
    expect(server.status.code).toBe(SpanStatusCode.ERROR);
    expect(server.attributes['platform.error.code']).toBe('DISCONNECTED');
    expect(one('bus.request', 't/lost').status.code).toBe(SpanStatusCode.ERROR);
  });

  it('a declined request still ends its SERVER span, marked as not ours', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    const { bus: c } = makeBus(hub, 'app-c');
    await a.start();
    await b.start();
    await c.start();
    b.handleRequests('t/pick', () => IGNORE_REQUEST);
    c.handleRequests('t/pick', () => 'c');

    expect(await a.request('t/pick', {})).toBe('c');

    const servers = spans().filter((s) => s.name === 'bus.serve' && s.attributes[TraceAttributes.topic] === 't/pick');
    expect(servers).toHaveLength(2);
    expect(servers.filter((s) => s.attributes[TraceAttributes.ignored] === true)).toHaveLength(1);
  });

  it('a publish carries the given context on the wire without a span of its own', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();
    const seen: Array<string | undefined> = [];
    b.subscribe('t/x', (env) => seen.push(env.traceparent));

    const root = trace.getTracer('test').startSpan('caller');
    a.publish('t/x', { n: 1 }, { context: trace.setSpan(context.active(), root) });
    a.publish('t/x', { n: 2 });
    root.end();
    await flush();

    // A span per publish would bury a trace under heartbeats; the context rides, the span does not.
    expect(seen).toEqual([`00-${root.spanContext().traceId}-${root.spanContext().spanId}-01`, undefined]);
    expect(spans().filter((s) => s.name.startsWith('bus.'))).toHaveLength(0);
  });
});
