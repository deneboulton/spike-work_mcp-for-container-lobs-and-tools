import { describe, expect, it } from 'vitest';
import { ROOT_CONTEXT, trace } from '@opentelemetry/api';
import { contextFromTraceparent, traceparentOf } from '../src/tracing.js';

/**
 * The W3C `traceparent` string, rendered and parsed by hand rather than through the API's
 * global propagator — which is a no-op until an SDK registers one, and would therefore strip
 * the context at every hop on a page with nothing installed. Same leniency rule as the C#
 * `TraceContext`: malformed is absent, never an error.
 */
describe('traceparent <-> context', () => {
  const traceId = '4bf92f3577b34da6a3ce929d0e0e4736';
  const spanId = '00f067aa0ba902b7';

  it('parses a well-formed header into a remote span context', () => {
    const ctx = contextFromTraceparent(`00-${traceId}-${spanId}-01`);
    const sc = trace.getSpanContext(ctx);
    expect(sc).toMatchObject({ traceId, spanId, traceFlags: 1, isRemote: true });
  });

  it('renders a context back to the same header', () => {
    const header = `00-${traceId}-${spanId}-01`;
    expect(traceparentOf(contextFromTraceparent(header))).toBe(header);
  });

  it('renders the sampled flag as sent, not always 01', () => {
    const header = `00-${traceId}-${spanId}-00`;
    expect(traceparentOf(contextFromTraceparent(header))).toBe(header);
  });

  it.each([
    undefined,
    '',
    'not-a-traceparent',
    `00-${traceId}-${spanId}`, // flags missing
    `00-00000000000000000000000000000000-${spanId}-01`, // all-zero trace id is invalid per W3C
    `00-${traceId}-0000000000000000-01`, // all-zero span id is invalid per W3C
    `ff-${traceId}-${spanId}-01`, // version ff is forbidden
    `00-${traceId.toUpperCase()}-${spanId}-01`, // W3C: lowercase hex only
  ])('treats a malformed value as absent: %s', (value) => {
    expect(contextFromTraceparent(value)).toBe(ROOT_CONTEXT);
    expect(traceparentOf(contextFromTraceparent(value))).toBeUndefined();
  });

  it('renders nothing for a context with no valid span in it', () => {
    expect(traceparentOf(ROOT_CONTEXT)).toBeUndefined();
  });
});
