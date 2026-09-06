import { describe, expect, it } from 'vitest';
import {
  RemoteChannelEventAckSchema,
  RemoteChannelEventSchema,
  RemoteChannelInboundSchema,
  RemoteFindIntentResponseSchema,
  RemoteFindIntentSchema,
  RemoteFindIntentsByContextResponseSchema,
  RemoteFindIntentsByContextSchema,
  RemoteRaiseIntentResponseSchema,
  RemoteRaiseIntentSchema,
} from '../src/index.js';

/**
 * Golden-JSON parity for the kernel↔bridge remote-intent link: these fixtures are byte-for-byte
 * the ones asserted in C# by dotnet/tests/Fdc3.Core.Tests/RemoteIntentWireGoldenTests.cs against
 * the records in Fdc3.Core/Protocol/RemoteIntentMessages.cs. If either side drifts, one of the
 * two suites fails — which is the whole point of maintaining the shape twice.
 */
describe('remote-intent wire — golden parity with the C# records', () => {
  it('parses a findIntent request with a context, resultType, source and route', () => {
    const request = RemoteFindIntentSchema.parse({
      type: 'fdc3.remote.findIntent',
      intent: 'ViewChart',
      context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
      resultType: 'fdc3.chart',
      source: { appId: 'fx-trader' },
      route: ['openfin-container'],
    });
    expect((request.context?.id as Record<string, unknown>).ticker).toBe('AAPL');
    expect(request.source?.appId).toBe('fx-trader');
    expect(request.route).toEqual(['openfin-container']);
  });

  it('parses a collated findIntent response with the provenance trio', () => {
    const response = RemoteFindIntentResponseSchema.parse({
      appIntent: {
        intent: { name: 'ViewChart' },
        apps: [{ appId: 'blotter', instanceId: 'i-1', desktopAgent: 'zenith' }],
      },
      sources: [{ desktopAgent: 'zenith' }],
      errorSources: [{ desktopAgent: 'acme' }],
      errorDetails: ['ResponseToBridgeTimedOut'],
    });
    expect(response.appIntent.apps[0]?.desktopAgent).toBe('zenith');
    // errorSources/errorDetails are "ordered the same" — the pair is what lets a caller tell
    // "no apps" from "we could not ask everyone", and name the peer that was missing.
    expect(response.errorSources).toHaveLength(response.errorDetails!.length);
    // …and each entry is a verdict from the FDC3 vocabulary, not an account of what happened:
    // this trio mirrors the bridging one, so it inherits `ErrorMessages` too.
    expect(response.errorDetails).toEqual(['ResponseToBridgeTimedOut']);
    expect(() =>
      RemoteFindIntentResponseSchema.parse({
        appIntent: { intent: { name: 'ViewChart' }, apps: [] },
        errorSources: [{ desktopAgent: 'acme' }],
        errorDetails: ['no response before the peer deadline'],
      }),
    ).toThrow();
  });

  it('parses the context-first request and its merged response', () => {
    const request = RemoteFindIntentsByContextSchema.parse({
      type: 'fdc3.remote.findIntentsByContext',
      context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
    });
    expect(request.route).toBeUndefined();

    const response = RemoteFindIntentsByContextResponseSchema.parse({
      appIntents: [
        { intent: { name: 'ViewChart' }, apps: [{ appId: 'blotter', instanceId: 'i-1', desktopAgent: 'zenith' }] },
      ],
      sources: [{ desktopAgent: 'zenith' }],
    });
    expect(response.appIntents[0]?.intent.name).toBe('ViewChart');
  });

  it('parses a raise request carrying the target agent, the raiser and the route', () => {
    const request = RemoteRaiseIntentSchema.parse({
      type: 'fdc3.remote.raiseIntent',
      intent: 'ViewChart',
      context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
      app: { appId: 'blotter', desktopAgent: 'zenith' },
      source: { appId: 'fx-trader', instanceId: 'inst-1' },
      route: ['openfin-container'],
    });
    expect(request.app.desktopAgent).toBe('zenith'); // what makes the raise remote
    expect(request.source?.appId).toBe('fx-trader'); // the loop guard's input, not addressing
  });

  it('parses a raise response carrying BOTH phases', () => {
    const response = RemoteRaiseIntentResponseSchema.parse({
      resolution: { intent: 'ViewChart', source: { appId: 'blotter', instanceId: 'i-1', desktopAgent: 'zenith' } },
      result: { context: { type: 'fdc3.chart', status: 'shown' } },
      source: { desktopAgent: 'zenith' },
    });
    // The collapse: two messages on the FDC3 socket, one answer on the single-settling bus.
    expect(response.resolution?.source.instanceId).toBe('i-1');
    expect(response.result?.context?.type).toBe('fdc3.chart');
    expect(response.error).toBeUndefined();
  });

  it('parses a raise response carrying the Channel arm', () => {
    // Same fixture as RemoteIntentWireGoldenTests.RaiseIntent_response_carries_the_Channel_arm_to_the_container.
    const response = RemoteRaiseIntentResponseSchema.parse({
      resolution: { intent: 'QuoteStream', source: { appId: 'blotter', instanceId: 'i-1', desktopAgent: 'zenith' } },
      result: { channel: { id: 'pc-remote-1', type: 'private' } },
      source: { desktopAgent: 'zenith' },
    });
    expect(response.result?.channel).toEqual({ id: 'pc-remote-1', type: 'private' });
    expect(response.result?.context).toBeUndefined();
    // Load-bearing, not provenance: the kernel keys its proxy on (agent, channelId).
    expect(response.source?.desktopAgent).toBe('zenith');
  });

  it('parses a failed raise, keeping the FDC3 error literal and its phase', () => {
    const response = RemoteRaiseIntentResponseSchema.parse({
      error: 'IntentHandlerRejected',
      errorDetail: 'the handler threw',
      errorPhase: 'result',
      source: { desktopAgent: 'zenith' },
    });
    expect(response.error).toBe('IntentHandlerRejected');
    expect(response.errorPhase).toBe('result');
    expect(response.resolution).toBeUndefined();
  });

  it('rejects a context with no `type`, and an unknown error phase', () => {
    expect(() =>
      RemoteRaiseIntentSchema.parse({
        type: 'fdc3.remote.raiseIntent',
        intent: 'ViewChart',
        context: { ticker: 'AAPL' },
        app: { appId: 'blotter', desktopAgent: 'zenith' },
      }),
    ).toThrow();
    expect(() => RemoteRaiseIntentResponseSchema.parse({ error: 'X', errorPhase: 'somewhere' })).toThrow();
  });
});

describe('remote result-channel traffic — golden parity with the C# records', () => {
  it('parses a holder event carrying the pair and an explicit null contextType', () => {
    // Same fixture as
    // RemoteIntentWireGoldenTests.ChannelEvent_request_round_trips_with_the_pair_and_the_required_nullable_contextType.
    const event = RemoteChannelEventSchema.parse({
      type: 'fdc3.remote.channelEvent',
      event: 'addContextListener',
      channelId: 'pc-remote-1',
      desktopAgent: 'zenith',
      contextType: null,
    });
    expect(event.event).toBe('addContextListener');
    // The pair, not the id alone: an id is unique only within the agent that minted it.
    expect(event.desktopAgent).toBe('zenith');
    // `null` is the VALUE for an untyped listener, mirroring the spec's own PrivateChannel payload —
    // it must survive parsing as null rather than collapsing to undefined.
    expect(event.contextType).toBeNull();
  });

  it('accepts a disconnect with no contextType at all', () => {
    // A disconnect ends every listener the holder had, so it says nothing about types.
    const event = RemoteChannelEventSchema.parse({
      type: 'fdc3.remote.channelEvent',
      event: 'disconnect',
      channelId: 'pc-remote-1',
      desktopAgent: 'zenith',
    });
    expect(event.contextType).toBeUndefined();
  });

  it('refuses an event that is not one of the holder`s three acts, or that names no agent', () => {
    const base = { type: 'fdc3.remote.channelEvent', channelId: 'pc-remote-1', desktopAgent: 'zenith' };
    expect(() => RemoteChannelEventSchema.parse({ ...base, event: 'broadcast' })).toThrow();
    expect(() => RemoteChannelEventSchema.parse({ ...base, desktopAgent: '', event: 'disconnect' })).toThrow();
  });

  it('parses the bridge`s ack, including a refusal with its reason', () => {
    expect(RemoteChannelEventAckSchema.parse({ accepted: true }).reason).toBeUndefined();
    const refused = RemoteChannelEventAckSchema.parse({ accepted: false, reason: "no result channel 'pc-x' is tracked" });
    // A refusal is a FACT, not an error: it is the kernel's cue to retire its proxy.
    expect(refused.accepted).toBe(false);
    expect(refused.reason).toContain('pc-x');
  });

  it('discriminates the two inbound pushes on the channel topic', () => {
    // Same fixtures as RemoteIntentWireGoldenTests.The_inbound_channel_pushes_carry_the_pair_and_their_own_discriminators.
    const broadcast = RemoteChannelInboundSchema.parse({
      type: 'fdc3.remote.channel.broadcast',
      channelId: 'pc-remote-1',
      desktopAgent: 'zenith',
      context: { type: 'demo.fx.quote', pair: 'EURUSD' },
    });
    expect(broadcast.type).toBe('fdc3.remote.channel.broadcast');
    if (broadcast.type === 'fdc3.remote.channel.broadcast') expect(broadcast.context.pair).toBe('EURUSD');

    const closed = RemoteChannelInboundSchema.parse({
      type: 'fdc3.remote.channel.closed',
      channelId: 'pc-remote-1',
      desktopAgent: 'zenith',
      reason: 'creating agent disconnected',
    });
    expect(closed.type).toBe('fdc3.remote.channel.closed');

    // A broadcast payload IS a context, so a `type`-less one is not a broadcast at all.
    expect(() =>
      RemoteChannelInboundSchema.parse({
        type: 'fdc3.remote.channel.broadcast',
        channelId: 'pc-remote-1',
        desktopAgent: 'zenith',
        context: { pair: 'EURUSD' },
      }),
    ).toThrow();
  });
});
