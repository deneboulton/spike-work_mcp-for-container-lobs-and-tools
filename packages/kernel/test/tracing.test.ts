import { afterAll, afterEach, beforeAll, describe, expect, it } from 'vitest';
import { SpanKind, trace } from '@opentelemetry/api';
import { BasicTracerProvider, InMemorySpanExporter, SimpleSpanProcessor, type ReadableSpan } from '@opentelemetry/sdk-trace-base';
import {
  IGNORE_REQUEST,
  IntentRaiseSchema,
  KernelTopics,
  MemoryHub,
  MemoryTransport,
  PlatformBus,
  Topics,
  TraceAttributes,
  contextFromTraceparent,
  setLogLevel,
  type CapabilityRegistration,
} from '@platform/interop';
import { AppDirectory } from '../src/appDirectory.js';
import { InteropRouterCore } from '../src/router.js';
import { KernelControlPlane } from '../src/controlPlane.js';
import type { AppLauncher } from '../src/launcher.js';

setLogLevel('error');

/**
 * The container legs of a trace, with a real (in-memory) SDK registered: kernel ingress →
 * router → desk, each hop recording its own SERVER and CLIENT spans beneath the one in front
 * of it, all in the satellite's trace. `kernel.test.ts` pins the no-SDK behaviour (the value
 * relayed unchanged); this file pins what changes once a page registers an SDK — the hops
 * stop relaying and start recording, and the value on the wire becomes each hop's own span.
 * The two files stay honest only under vitest's default `isolate: true` (see the note in
 * `packages/interop/test/bus.tracing.test.ts`).
 */
describe('trace context through the kernel and router (with an SDK registered)', () => {
  const exporter = new InMemorySpanExporter();
  const provider = new BasicTracerProvider({ spanProcessors: [new SimpleSpanProcessor(exporter)] });
  const cleanups: Array<() => Promise<void> | void> = [];

  beforeAll(() => {
    trace.setGlobalTracerProvider(provider);
  });
  afterAll(async () => {
    await provider.shutdown();
    trace.disable();
  });
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
    exporter.reset();
  });

  function bus(hub: MemoryHub, appId: string, instanceId?: string): PlatformBus {
    return new PlatformBus({
      appId,
      ...(instanceId !== undefined ? { instanceId } : {}),
      transport: new MemoryTransport(hub),
      requestTimeoutMs: 800,
      reconnectBaseMs: 1,
      reconnectCapMs: 5,
    });
  }

  const noLauncher: AppLauncher = {
    name: 'fail',
    launch: () => Promise.reject(new Error('launcher should not be used in this test')),
  };

  function registration(appId: string, instanceId: string): CapabilityRegistration {
    return {
      appId,
      instanceId,
      appTitle: appId,
      tools: [
        {
          name: 'create-fx-order',
          description: 'Populate the FX order ticket',
          inputSchema: { type: 'object' },
          binding: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order' },
        },
      ],
      resources: [],
    };
  }

  const traceId = '4bf92f3577b34da6a3ce929d0e0e4736';
  const satelliteSpan = '00f067aa0ba902b7';

  const span = (name: string, topic: string, sourceAppId?: string): ReadableSpan => {
    const matches = exporter
      .getFinishedSpans()
      .filter(
        (s) =>
          s.name === name &&
          s.attributes[TraceAttributes.topic] === topic &&
          (sourceAppId === undefined || s.attributes[TraceAttributes.sourceAppId] === sourceAppId),
      );
    expect(matches, `${name} ${topic}`).toHaveLength(1);
    return matches[0]!;
  };

  it('records one tree from the satellite through kernel and router to the desk, each hop under the last', async () => {
    const hub = new MemoryHub();
    const kernelBus = bus(hub, 'platform-kernel');
    await kernelBus.start();
    const kernel = new KernelControlPlane(kernelBus, { helloIntervalMs: 60_000, sweepIntervalMs: 60_000, directory: new AppDirectory([]) });
    kernel.start();
    const routerBus = bus(hub, 'interop-router');
    await routerBus.start();
    const router = new InteropRouterCore(routerBus, noLauncher, new AppDirectory([]), {
      defaultTimeoutMs: 900,
      hopMarginMs: 50,
      launchPollIntervalMs: 25,
      progressThrottleMs: 0,
    });
    router.start();
    const satellite = bus(hub, 'mcp-bridge');
    await satellite.start();
    const desk = bus(hub, 'fx-sales', 'sales-1');
    await desk.start();
    cleanups.push(async () => {
      router.stop();
      kernel.stop();
      await Promise.all([routerBus.close(), kernelBus.close(), satellite.close(), desk.close()]);
    });

    let atDesk: string | undefined;
    desk.handleRequests(Topics.intent('CreateFxOrder'), (payload, env) => {
      const raise = IntentRaiseSchema.parse(payload);
      if (raise.target && raise.target.appId !== 'fx-sales') return IGNORE_REQUEST;
      atDesk = env.traceparent;
      return { status: 'QUOTED' };
    });
    await desk.request(Topics.control, { type: 'capabilities.register', registration: registration('fx-sales', 'sales-1') });
    exporter.reset(); // the registration exchange is not the tree under test

    const result = await satellite.request(
      KernelTopics.kernelIngress,
      {
        type: 'kernel.ingress',
        invocation: {
          type: 'intent',
          intent: 'CreateFxOrder',
          contextType: 'demo.fx.order',
          payload: { pair: 'EURUSD' },
          target: { appId: 'fx-sales' },
          timeoutMs: 900,
        },
      },
      { context: contextFromTraceparent(`00-${traceId}-${satelliteSpan}-01`) },
    );
    expect(result).toEqual({ status: 'QUOTED' });

    // satellite CLIENT → kernel SERVER → kernel CLIENT → router SERVER → router CLIENT → desk SERVER
    const satelliteClient = span('bus.request', KernelTopics.kernelIngress);
    const kernelServer = span('bus.serve', KernelTopics.kernelIngress);
    const kernelClient = span('bus.request', KernelTopics.routerRoute);
    const routerServer = span('bus.serve', KernelTopics.routerRoute);
    const routerClient = span('bus.request', Topics.intent('CreateFxOrder'));
    const deskServer = span('bus.serve', Topics.intent('CreateFxOrder'));
    const chain = [satelliteClient, kernelServer, kernelClient, routerServer, routerClient, deskServer];
    for (const s of chain) expect(s.spanContext().traceId).toBe(traceId);
    expect(satelliteClient.parentSpanContext?.spanId).toBe(satelliteSpan);
    for (let i = 1; i < chain.length; i++) {
      expect(chain[i]!.parentSpanContext?.spanId, `hop ${i}`).toBe(chain[i - 1]!.spanContext().spanId);
    }
    expect(kernelServer.kind).toBe(SpanKind.SERVER);
    expect(routerClient.kind).toBe(SpanKind.CLIENT);

    // The liveness lookup is work the router does while serving, so it sits under the router's span.
    expect(span('bus.request', KernelTopics.kernelQuery).parentSpanContext?.spanId).toBe(routerServer.spanContext().spanId);

    // The hops annotate the span they serve under, so an operator can read the invocation off the tree.
    expect(kernelServer.attributes[TraceAttributes.intent]).toBe('CreateFxOrder');
    expect(routerServer.attributes[TraceAttributes.intent]).toBe('CreateFxOrder');
    expect(routerServer.attributes[TraceAttributes.targetAppId]).toBe('fx-sales');

    // And the value on the wire is the router's own span by the time the desk sees it — not the
    // satellite's — because a hop that records must replace what it was handed.
    expect(atDesk).toBe(`00-${traceId}-${routerClient.spanContext().spanId}-01`);
  });
});
