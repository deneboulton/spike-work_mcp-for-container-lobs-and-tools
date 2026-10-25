import { afterEach, describe, expect, it, vi } from 'vitest';
import { context, trace } from '@opentelemetry/api';
import { enableWebTracing, enableWebTracingFromEnv } from '../src/index.js';

/**
 * The composition root's two promises: nothing is installed unless a switch is on, and a switch
 * that is on yields real, recorded spans. The second is the one a package migration can break
 * silently. A provider that is built but never installed leaves every span the API's no-op.
 */
describe('enableWebTracing', () => {
  afterEach(() => {
    trace.disable();
    context.disable();
    vi.restoreAllMocks();
  });

  it('installs nothing when neither switch is on, so spans stay the no-op relays', () => {
    const handle = enableWebTracingFromEnv('fx-trader', {});

    expect(handle.enabled).toBe(false);
    expect(trace.getTracer('probe').startSpan('probe').isRecording()).toBe(false);
  });

  it('records and exports a span when the console switch is on', async () => {
    const printed = vi.spyOn(console, 'dir').mockImplementation(() => undefined);
    const handle = enableWebTracing({ serviceName: 'fx-trader', console: true });

    const span = trace.getTracer('probe').startSpan('probe');
    expect(span.isRecording()).toBe(true);
    span.end();
    await handle.shutdown();

    // ConsoleSpanExporter prints each finished span with console.dir; its service.name is the page's role.
    expect(printed).toHaveBeenCalled();
    expect(JSON.stringify(printed.mock.calls[0]?.[0])).toContain('fx-trader');
  });

  it('installs a context manager, so a span made active is the active span inside its scope', () => {
    enableWebTracing({ serviceName: 'fx-trader', console: true });
    vi.spyOn(console, 'dir').mockImplementation(() => undefined);
    const tracer = trace.getTracer('probe');

    const parent = tracer.startSpan('parent');
    const activeInScope = context.with(trace.setSpan(context.active(), parent), () =>
      trace.getSpan(context.active())?.spanContext().spanId,
    );

    expect(activeInScope).toBe(parent.spanContext().spanId);
  });
});
