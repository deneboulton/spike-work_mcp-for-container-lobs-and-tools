import { OTLPTraceExporter } from '@opentelemetry/exporter-trace-otlp-http';
import { resourceFromAttributes } from '@opentelemetry/resources';
import { ATTR_SERVICE_NAME } from '@opentelemetry/semantic-conventions';
import {
  BatchSpanProcessor,
  ConsoleSpanExporter,
  SimpleSpanProcessor,
  WebTracerProvider,
  type SpanProcessor,
} from '@opentelemetry/sdk-trace-web';

/**
 * The composition-root half of tracing on the TypeScript side — the mirror of the OpenTelemetry
 * block in the bridge's `Program.cs`. The libraries (`@platform/interop`, `@platform/kernel`)
 * speak only `@opentelemetry/api` and never see this package; a page that wants its spans
 * recorded calls {@link enableWebTracing} once at boot, and nothing else changes.
 *
 * The dev posture is the bridge's, "sane with nothing installed": with neither switch on this
 * function registers NOTHING, so the API's no-op tracer stays in place and every hop simply
 * relays the context it was handed. The two switches are the bridge's two, by name:
 * `console` prints each finished span to the page's console (the zero-infrastructure way to
 * read the container legs of a trace), `otlpUrl` exports to a collector over OTLP/HTTP.
 *
 * No zone-patching context manager is installed, on purpose. The libraries thread the trace
 * context explicitly (a handler is handed its context and passes it on), exactly as the .NET
 * side threads an `ActivityContext` at its seams, so the ambient context only has to survive
 * synchronous code — which the SDK's default `StackContextManager` does — and `zone.js` never
 * has to patch every async primitive on the page.
 */
export interface WebTracingOptions {
  /** `service.name` on every span — the page's role: `platform-kernel`, `interop-router`, `fx-trader`… */
  serviceName: string;
  /** OTLP/HTTP traces endpoint (e.g. `http://localhost:4318/v1/traces`). Unset: no export. */
  otlpUrl?: string;
  /** Print finished spans to the console. Off by default: this console is also the demo's narration. */
  console?: boolean;
}

/** The provider's shutdown, for a page that wants to flush before it goes away. */
export type WebTracingHandle = { enabled: boolean; shutdown: () => Promise<void> };

export function enableWebTracing(options: WebTracingOptions): WebTracingHandle {
  const spanProcessors: SpanProcessor[] = [];
  if (options.console) {
    // Simple, not batched: a console reader wants the span the moment it ends.
    spanProcessors.push(new SimpleSpanProcessor(new ConsoleSpanExporter()));
  }
  if (options.otlpUrl) {
    spanProcessors.push(new BatchSpanProcessor(new OTLPTraceExporter({ url: options.otlpUrl })));
  }
  if (spanProcessors.length === 0) {
    return { enabled: false, shutdown: () => Promise.resolve() };
  }

  const provider = new WebTracerProvider({
    resource: resourceFromAttributes({ [ATTR_SERVICE_NAME]: options.serviceName }),
    spanProcessors,
  });
  provider.register();
  return { enabled: true, shutdown: () => provider.shutdown() };
}

/**
 * The Vite-shaped way to turn the switches on, so every app boot is one line: `VITE_CONSOLE_TRACES=true`
 * and/or `VITE_OTLP_TRACES_URL=http://…/v1/traces` in the environment the dev server (or build)
 * ran with. Read off `import.meta.env` by the caller, because only the app's own module sees
 * its statically-replaced env.
 */
export function enableWebTracingFromEnv(serviceName: string, env: Record<string, unknown>): WebTracingHandle {
  const otlpUrl = typeof env['VITE_OTLP_TRACES_URL'] === 'string' && env['VITE_OTLP_TRACES_URL'] !== '' ? env['VITE_OTLP_TRACES_URL'] : undefined;
  const consoleOn = env['VITE_CONSOLE_TRACES'] === 'true' || env['VITE_CONSOLE_TRACES'] === true;
  return enableWebTracing({ serviceName, ...(otlpUrl !== undefined ? { otlpUrl } : {}), console: consoleOn });
}
