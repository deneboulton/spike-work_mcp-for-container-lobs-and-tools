import { IGNORE_REQUEST, type PlatformBus } from '../bus/bus.js';
import { ContextSchema, IntentRaiseSchema, type Context, type IntentRaise } from '../protocol/messages.js';
import { Topics } from '../protocol/envelope.js';
import { ErrorCodes, PlatformError } from '../errors.js';
import type { Unsubscribe } from '../events.js';

export type IntentHandler = (context: Context, meta: { intent: string; raisedBy: string }) => Promise<unknown> | unknown;

export interface RaiseIntentOptions {
  /** Address a specific app (and optionally instance). Unaddressed raises are answered by whichever handler responds first. */
  target?: { appId: string; instanceId?: string };
  timeoutMs?: number;
  signal?: AbortSignal;
}

/**
 * FDC3-like intent router over the platform bus. Intents are request/response:
 * `raiseIntent` resolves with the handler's IntentResolution-style result.
 *
 * Note on discovery: the router itself has no registry — an unaddressed raise with
 * no live handler surfaces as a TIMEOUT. The MCP bridge does have a registry (from
 * capability registration) and fails fast with NO_HANDLER / AMBIGUOUS_HANDLER.
 */
export class IntentRouter {
  constructor(private readonly bus: PlatformBus) {}

  addIntentListener(intent: string, handler: IntentHandler): Unsubscribe {
    return this.bus.handleRequests(Topics.intent(intent), async (payload, env) => {
      const parsed = IntentRaiseSchema.safeParse(payload);
      if (!parsed.success) {
        throw new PlatformError(ErrorCodes.ProtocolError, `malformed intent.raise on ${env.topic}`, {
          details: { issues: parsed.error.issues.slice(0, 3).map((i) => i.message) },
        });
      }
      const raise = parsed.data;
      if (raise.intent !== intent) return IGNORE_REQUEST;
      if (raise.target) {
        if (raise.target.appId !== this.bus.identity.appId) return IGNORE_REQUEST;
        if (raise.target.instanceId !== undefined && raise.target.instanceId !== this.bus.identity.instanceId) {
          return IGNORE_REQUEST;
        }
      }
      return handler(raise.context, { intent: raise.intent, raisedBy: env.source.appId });
    });
  }

  async raiseIntent<T = unknown>(intent: string, context: Context, options?: RaiseIntentOptions): Promise<T> {
    const validContext = ContextSchema.parse(context);
    const payload: IntentRaise = {
      type: 'intent.raise',
      intent,
      context: validContext,
      ...(options?.target ? { target: options.target } : {}),
    };
    return this.bus.request<T>(Topics.intent(intent), payload, {
      ...(options?.timeoutMs !== undefined ? { timeoutMs: options.timeoutMs } : {}),
      ...(options?.signal ? { signal: options.signal } : {}),
    });
  }
}
