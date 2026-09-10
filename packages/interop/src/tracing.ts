import {
  ROOT_CONTEXT,
  SpanKind,
  SpanStatusCode,
  context as otelContext,
  isSpanContextValid,
  trace,
  type Attributes,
  type Context,
  type Span,
} from '@opentelemetry/api';

/**
 * Trace context on the TypeScript side, mirroring the .NET posture exactly: the LIBRARY speaks
 * only the vendor-neutral API (`@opentelemetry/api`, the analogue of the BCL's `ActivitySource`),
 * and whether anything is recorded or exported is decided once, at a composition root, by
 * registering an SDK (`@platform/telemetry-web`). With nothing registered every call here is a
 * no-op that costs an allocation — and, crucially, still PROPAGATES: the API's no-op tracer
 * hands a valid parent context through to the child span unchanged, so a hop on a page with no
 * SDK relays the bridge's `traceparent` verbatim, which is what the W3C rules ask of an
 * uninstrumented hop. Once an SDK is registered the same code starts real spans and the relayed
 * value becomes each hop's own span, as it must.
 *
 * The W3C header is rendered and parsed by hand rather than through `propagation.inject` /
 * `extract`, and that is deliberate: the API's global propagator is a no-op until an SDK sets
 * one, so a page with nothing installed would strip the context at every hop. The format is
 * three hex fields; `Platform.Core/Diagnostics/TraceContext` does the same with the BCL.
 * Same leniency rule as there: malformed is absent, never an error — trace context is an
 * operator's convenience riding on a caller's message and must never cost the caller its call.
 */

/** Instrumentation scope for every span the bus starts. Stable, so an operator can filter on it. */
export const TRACER_NAME = '@platform/interop';

const tracer = trace.getTracer(TRACER_NAME);

// W3C Trace Context `traceparent`: version-traceid-spanid-flags, lowercase hex. Version `ff`
// is forbidden, and an all-zero trace id or span id is invalid.
const TRACEPARENT = /^([0-9a-f]{2})-([0-9a-f]{32})-([0-9a-f]{16})-([0-9a-f]{2})$/;
const ZERO_TRACE = '0'.repeat(32);
const ZERO_SPAN = '0'.repeat(16);

/** The context a `traceparent` names, or {@link ROOT_CONTEXT} when absent or malformed. */
export function contextFromTraceparent(traceparent: string | undefined): Context {
  if (traceparent === undefined) return ROOT_CONTEXT;
  const m = TRACEPARENT.exec(traceparent);
  if (!m) return ROOT_CONTEXT;
  const [, version, traceId, spanId, flags] = m as unknown as [string, string, string, string, string];
  if (version === 'ff' || traceId === ZERO_TRACE || spanId === ZERO_SPAN) return ROOT_CONTEXT;
  return trace.setSpanContext(ROOT_CONTEXT, {
    traceId,
    spanId,
    traceFlags: Number.parseInt(flags, 16),
    isRemote: true,
  });
}

/** The `traceparent` for the span in a context, or undefined when the context holds no valid span. */
export function traceparentOf(ctx: Context): string | undefined {
  const sc = trace.getSpanContext(ctx);
  if (!sc || !isSpanContextValid(sc)) return undefined;
  return `00-${sc.traceId}-${sc.spanId}-${sc.traceFlags.toString(16).padStart(2, '0')}`;
}

/** Attribute keys, in one place so the kernel, router and bus slice by the same names. */
export const TraceAttributes = {
  /** The bus topic a request was sent on or served from. */
  topic: 'platform.topic',
  /** The envelope kind (`request` | `publish`). */
  kind: 'platform.kind',
  /** The appId of the participant that sent the request being served. */
  sourceAppId: 'platform.source.app_id',
  /** Set by a handler that declined with IGNORE_REQUEST: the span is real, the work was not ours. */
  ignored: 'platform.ignored',
  /** The intent an invocation names (kernel ingress, router route). */
  intent: 'platform.intent',
  /** The appId an invocation targets, when it names one. */
  targetAppId: 'platform.target.app_id',
} as const;

/**
 * Start the span for one outbound request. `SpanKind.CLIENT` because from this participant's
 * point of view the far side is a service it is waiting on. The parent is explicit — the
 * context a relay was handed, or whatever is active — because browser pages have no reliable
 * ambient context across `await` without a zone-patching context manager, and a bus library
 * must not impose one; the .NET side threads an explicit `ActivityContext` at its seams for
 * the same reason.
 */
export function startClientSpan(topic: string, parent: Context | undefined): { span: Span; context: Context } {
  const base = parent ?? otelContext.active();
  const span = tracer.startSpan(
    'bus.request',
    { kind: SpanKind.CLIENT, attributes: { [TraceAttributes.topic]: topic, [TraceAttributes.kind]: 'request' } },
    base,
  );
  return { span, context: trace.setSpan(base, span) };
}

/**
 * Start the span for one inbound request being served, parented to the context its envelope
 * carried (a remote parent), or a root when it carried none. `SpanKind.SERVER` — the mirror of
 * the requester's CLIENT span.
 */
export function startServerSpan(topic: string, sourceAppId: string, carried: Context): { span: Span; context: Context } {
  const span = tracer.startSpan(
    'bus.serve',
    {
      kind: SpanKind.SERVER,
      attributes: { [TraceAttributes.topic]: topic, [TraceAttributes.kind]: 'request', [TraceAttributes.sourceAppId]: sourceAppId },
    },
    carried,
  );
  return { span, context: trace.setSpan(carried, span) };
}

/**
 * End a span with the outcome: an error code and message when the work failed, OK otherwise.
 * OK is set explicitly rather than left Unset (the OpenTelemetry default for a library) so the
 * container's spans read the same as the bridge's, whose `Activity` status is stated on every
 * path — one convention across both halves of a trace is worth more than either default.
 */
export function endSpan(span: Span, failure?: { code: string; message: string }): void {
  if (failure) {
    span.setStatus({ code: SpanStatusCode.ERROR, message: `${failure.code}: ${failure.message}` });
    span.setAttribute('platform.error.code', failure.code);
  } else {
    span.setStatus({ code: SpanStatusCode.OK });
  }
  span.end();
}

/** Add attributes to the span a handler is running under — a no-op when there is none. */
export function annotateSpan(ctx: Context, attributes: Attributes): void {
  trace.getSpan(ctx)?.setAttributes(attributes);
}
