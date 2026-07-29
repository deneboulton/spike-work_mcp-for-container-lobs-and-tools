import { describe, expect, it } from 'vitest';
import {
  AppIntentSchema,
  BridgeErrorResponseMessageSchema,
  BridgeResponseMessageSchema,
  ChannelSchema,
  FindIntentSuccessResponsePayloadSchema,
  IntentResolutionSchema,
  IntentResultSchema,
  PrivateChannelBroadcastPayloadSchema,
  PrivateChannelDisconnectPayloadSchema,
  PrivateChannelListenerPayloadSchema,
  PrivateChannelMessageTypes,
  RaiseIntentRequestPayloadSchema,
  RaiseIntentResultSuccessResponsePayloadSchema,
  RaiseIntentSuccessResponsePayloadSchema,
  ResponseErrorDetailSchema,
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
        errorDetails: ['TargetAppUnavailable'],
      },
    };
    const parsed = BridgeErrorResponseMessageSchema.parse(frame);
    expect(parsed.payload.error).toBe('TargetAppUnavailable');
    // One error source, so one verdict, and it is the same literal the payload carries.
    expect(parsed.meta.errorDetails).toEqual(['TargetAppUnavailable']);
  });

  it('rejects prose in errorDetails — the items are ErrorMessages, not messages', () => {
    // `common.schema.json#/$defs/BridgeResponseErrorDetails` items are
    // `api/common.schema.json#/$defs/ErrorMessages`. This agent is the repo's INDEPENDENT check
    // that the bridge's frames are schema-legal, so it has to be the one that says no — a
    // reference agent that accepts anything cannot witness anything.
    const frame = {
      type: 'raiseIntentResponse',
      payload: { error: 'TargetAppUnavailable' },
      meta: {
        requestUuid: 'req-4',
        responseUuid: 'res-4',
        timestamp: '2026-07-27T10:00:00.000Z',
        errorSources: [{ desktopAgent: 'openfin-container' }],
        errorDetails: ["'nope' does not resolve intent 'CreateFxOrder'"],
      },
    };
    expect(() => BridgeErrorResponseMessageSchema.parse(frame)).toThrow();
  });

  it('spells the bridging timeout member with its wire value, not its enum key', () => {
    // agent-bridging/spec.md declares `ResponseTimedOut = 'ResponseToBridgeTimedOut'`, and
    // ref/findIntent.md names the member by its KEY. The wire carries the value.
    expect(ResponseErrorDetailSchema.safeParse('ResponseToBridgeTimedOut').success).toBe(true);
    expect(ResponseErrorDetailSchema.safeParse('ResponseTimedOut').success).toBe(false);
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

  // --- the Channel arm and the traffic it carries ----------------------------
  // Same fixtures as the C# IntentWireGoldenTests methods of the matching names.

  it('parses the Channel arm of an intent result', () => {
    const result = {
      type: 'raiseIntentResultResponse',
      payload: { intentResult: { channel: { id: 'pc-9f2c', type: 'private' } } },
      meta: { requestUuid: 'req-3', responseUuid: 'res-3', timestamp: '2026-07-29T10:00:05.000Z', sources: [{ desktopAgent: 'openfin-container' }] },
    };

    const out = RaiseIntentResultSuccessResponsePayloadSchema.parse(BridgeResponseMessageSchema.parse(result).payload);

    expect(out.intentResult.channel).toEqual({ id: 'pc-9f2c', type: 'private' });
    expect(out.intentResult.context).toBeUndefined(); // the arms are exclusive by schema
  });

  it('closes the Channel shape against extra members, as the schema does', () => {
    // api.schema.json#/definitions/Channel is `additionalProperties: false`, which is why a
    // channel crosses a bridge as an id and nothing else — no route, no owning agent, no topic.
    expect(() => ChannelSchema.parse({ id: 'pc-1', type: 'private', ownerAgent: 'acme' })).toThrow();
    expect(() => ChannelSchema.parse({ id: 'pc-1', type: 'ephemeral' })).toThrow();
    expect(() => ChannelSchema.parse({ type: 'private' })).toThrow();
  });

  it.each([
    ['fdc3.instrument', PrivateChannelMessageTypes.onAddContextListener],
    [null, PrivateChannelMessageTypes.onUnsubscribe],
  ])('parses a listener event with contextType %s (required, nullable)', (contextType, type) => {
    const parsed = PrivateChannelListenerPayloadSchema.parse({ channelId: 'pc-9f2c', contextType });
    expect(parsed.contextType).toBe(contextType);
    expect(type.startsWith('PrivateChannel.')).toBe(true);
    // Omitting it is malformed: "Should be null for an untyped listener" is an instruction to send
    // null, not to leave the member out.
    expect(() => PrivateChannelListenerPayloadSchema.parse({ channelId: 'pc-9f2c' })).toThrow();
  });

  it('parses a repeated PrivateChannel broadcast with its destination', () => {
    const frame = {
      type: 'PrivateChannel.broadcast',
      payload: { channelId: 'pc-9f2c', context: { type: 'demo.fx.quote', pair: 'EURUSD', mid: 1.0842 } },
      meta: {
        requestUuid: 'req-5',
        timestamp: '2026-07-29T10:00:07.000Z',
        source: { appId: 'fx-trader', instanceId: 'inst-1', desktopAgent: 'openfin-container' },
        destination: { appId: 'acme-chart', instanceId: 'chart-1', desktopAgent: 'acme' },
      },
    };

    const payload = PrivateChannelBroadcastPayloadSchema.parse(frame.payload);

    expect(payload.channelId).toBe('pc-9f2c');
    expect(payload.context.type).toBe('demo.fx.quote');
  });

  it('parses onDisconnect, whose payload is the channel id alone', () => {
    expect(PrivateChannelDisconnectPayloadSchema.parse({ channelId: 'pc-9f2c' }).channelId).toBe('pc-9f2c');
    expect(() => PrivateChannelDisconnectPayloadSchema.parse({})).toThrow();
  });
});
