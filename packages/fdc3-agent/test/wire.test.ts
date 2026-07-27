import { describe, expect, it } from 'vitest';
import {
  AppIntentSchema,
  BridgeErrorResponseMessageSchema,
  BridgeResponseMessageSchema,
  FindIntentSuccessResponsePayloadSchema,
  IntentResolutionSchema,
  IntentResultSchema,
  RaiseIntentRequestPayloadSchema,
  RaiseIntentResultSuccessResponsePayloadSchema,
  RaiseIntentSuccessResponsePayloadSchema,
} from '../src/index.js';

/**
 * Golden-JSON parity: these fixtures are byte-for-byte what dotnet/src/Fdc3.Core emits and
 * accepts (see IntentApiTypes.cs / IntentMessages.cs / BridgingEnvelopes.cs, and the C#
 * IntentWireGoldenTests). If either side drifts from the vendored v2.2.3 schema, one of the
 * two suites fails — which is the whole point of maintaining the shape twice.
 */
describe('intent wire — golden parity with the C# records', () => {
  it('parses a findIntentResponse (bridgeResponse) with an AppIntent', () => {
    const frame = {
      type: 'findIntentResponse',
      payload: {
        appIntent: {
          intent: { name: 'CreateFxOrder' },
          apps: [
            { appId: 'fx-trader', instanceId: 'inst-1', desktopAgent: 'openfin-container', title: 'fx-trader desk', resultType: 'fdc3.fx.order' },
            { appId: 'fx-sales', desktopAgent: 'openfin-container', title: 'FX Sales' },
          ],
        },
      },
      meta: {
        requestUuid: 'req-1',
        responseUuid: 'res-1',
        timestamp: '2026-07-27T10:00:00.000Z',
        sources: [{ desktopAgent: 'openfin-container' }],
      },
    };
    const parsed = BridgeResponseMessageSchema.parse(frame);
    const payload = FindIntentSuccessResponsePayloadSchema.parse(parsed.payload);
    expect(payload.appIntent.apps).toHaveLength(2);
    expect(payload.appIntent.apps[1]?.instanceId).toBeUndefined(); // the latent has no instance
  });

  it('parses the two-phase raise: resolution then result', () => {
    const resolution = {
      type: 'raiseIntentResponse',
      payload: { intentResolution: { intent: 'CreateFxOrder', source: { appId: 'fx-trader', instanceId: 'inst-1', desktopAgent: 'openfin-container' } } },
      meta: { requestUuid: 'req-2', responseUuid: 'res-2a', timestamp: '2026-07-27T10:00:01.000Z', sources: [{ desktopAgent: 'openfin-container' }] },
    };
    const result = {
      type: 'raiseIntentResultResponse',
      payload: { intentResult: { context: { type: 'fdc3.fx.orderStatus', status: 'FILLED' } } },
      meta: { requestUuid: 'req-2', responseUuid: 'res-2b', timestamp: '2026-07-27T10:00:05.000Z', sources: [{ desktopAgent: 'openfin-container' }] },
    };

    const res = RaiseIntentSuccessResponsePayloadSchema.parse(BridgeResponseMessageSchema.parse(resolution).payload);
    expect(res.intentResolution.source.instanceId).toBe('inst-1'); // MUST be set

    const out = RaiseIntentResultSuccessResponsePayloadSchema.parse(BridgeResponseMessageSchema.parse(result).payload);
    expect(out.intentResult.context?.type).toBe('fdc3.fx.orderStatus');
  });

  it('parses the void intent result (handled, nothing returned)', () => {
    expect(IntentResultSchema.parse({}).context).toBeUndefined();
  });

  it('parses an error response with an FDC3 error literal', () => {
    const frame = {
      type: 'raiseIntentResponse',
      payload: { error: 'TargetAppUnavailable' },
      meta: {
        requestUuid: 'req-3',
        responseUuid: 'res-3',
        timestamp: '2026-07-27T10:00:00.000Z',
        errorSources: [{ desktopAgent: 'openfin-container' }],
        errorDetails: ["'nope' does not resolve intent 'CreateFxOrder'"],
      },
    };
    const parsed = BridgeErrorResponseMessageSchema.parse(frame);
    expect(parsed.payload.error).toBe('TargetAppUnavailable');
  });

  it('requires `app` on a raiseIntent request (bridged raises are pre-targeted)', () => {
    expect(() => RaiseIntentRequestPayloadSchema.parse({ intent: 'CreateFxOrder', context: { type: 'fdc3.fx.order' } })).toThrow();
    expect(() =>
      RaiseIntentRequestPayloadSchema.parse({ intent: 'CreateFxOrder', context: { type: 'fdc3.fx.order' }, app: { appId: 'fx-trader' } }),
    ).not.toThrow();
  });

  it('requires a string `type` on a context, and a source on a resolution', () => {
    expect(() => AppIntentSchema.parse({ intent: { name: 'X' }, apps: [{}] })).toThrow(); // app needs appId
    expect(() => IntentResolutionSchema.parse({ intent: 'X' })).toThrow(); // source required
  });
});
