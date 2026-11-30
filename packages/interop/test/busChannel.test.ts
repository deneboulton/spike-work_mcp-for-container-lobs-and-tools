import { describe, expect, it } from 'vitest';
import {
  BUS_CHANNEL_NAME,
  BusChannelActions,
  BusConnectPayloadSchema,
  BusDeliverySchema,
  BusSendSchema,
  BusTopicsSchema,
  ErrorCodes,
  decodeBusRefusal,
  encodeBusRefusal,
} from '../src/index.js';

/**
 * Golden-JSON parity for the bus channel (`platform-bus`): these fixtures are byte-for-byte the
 * ones asserted in C# by dotnet/tests/Platform.Core.Tests/BusChannelParityTests.cs against the
 * records in Platform.Core/Protocol/BusChannel.cs. If either side drifts, one of the two suites
 * fails.
 */
describe('bus channel wire — golden parity with the C# records', () => {
  it('names the channel and its three actions', () => {
    expect(BUS_CHANNEL_NAME).toBe('platform-bus');
    expect(BusChannelActions).toEqual({ sub: 'sub', unsub: 'unsub', env: 'env' });
  });

  it('parses a connect payload with and without a key', () => {
    expect(BusConnectPayloadSchema.parse({ key: 'k3y' })).toEqual({ key: 'k3y' });
    expect(BusConnectPayloadSchema.parse({})).toEqual({});
    expect(() => BusConnectPayloadSchema.parse({ key: '' })).toThrow();
  });

  it('parses a sub/unsub payload and refuses an empty topic', () => {
    expect(BusTopicsSchema.parse({ topics: ['platform/control', 'platform/replies/i-1'] }).topics).toHaveLength(2);
    expect(() => BusTopicsSchema.parse({ topics: [''] })).toThrow();
    expect(() => BusTopicsSchema.parse({})).toThrow();
  });

  it('parses a client→hub env and a hub→client env with its sender', () => {
    const envelope = {
      v: 1,
      id: 'e-1',
      kind: 'publish',
      topic: 'platform/control',
      source: { appId: 'fx-trader', instanceId: 'i-1' },
      ts: 1,
      payload: { type: 'heartbeat' },
    };
    expect(BusSendSchema.parse({ envelope }).envelope.id).toBe('e-1');
    const delivery = BusDeliverySchema.parse({ envelope, sender: { uuid: 'interop-router', name: 'fx-trader' } });
    expect(delivery.sender).toEqual({ uuid: 'interop-router', name: 'fx-trader' });
    expect(() => BusDeliverySchema.parse({ envelope })).toThrow();
    // The hub also says what KIND of entity sent, and which platform role it holds, when it has one.
    const full = BusDeliverySchema.parse({
      envelope,
      sender: { uuid: 'interop-router', name: 'interop-router', entityType: 'window', role: 'router' },
    });
    expect(full.sender).toEqual({ uuid: 'interop-router', name: 'interop-router', entityType: 'window', role: 'router' });
    expect(() => BusDeliverySchema.parse({ envelope, sender: { uuid: 'a', name: 'a', role: 'admin' } })).toThrow();
  });

  it('a delivery cannot smuggle an attestation through the envelope', () => {
    const envelope = {
      v: 1,
      id: 'e-1',
      kind: 'publish',
      topic: 'platform/control',
      source: { appId: 'fx-sales', instanceId: 'i-2' },
      ts: 1,
      payload: null,
      attested: { uuid: 'fx-trader', name: 'fx-trader' },
    };
    expect(BusDeliverySchema.parse({ envelope, sender: { uuid: 'fx-sales', name: 'fx-sales' } }).envelope).not.toHaveProperty(
      'attested',
    );
  });

  it('round-trips a refusal through the text the runtime carries, wherever it is embedded', () => {
    const text = encodeBusRefusal(ErrorCodes.Unauthorized, 'subscribe to platform/replies/i-1 refused');
    expect(text).toBe('UNAUTHORIZED: subscribe to platform/replies/i-1 refused');
    expect(decodeBusRefusal(text)).toEqual({ code: 'UNAUTHORIZED', message: 'subscribe to platform/replies/i-1 refused' });
    // The .NET adapter prefixes its own words; the JS client may too. The code is found anyway.
    expect(decodeBusRefusal(`SendActionAsync exception: ${text}`)).toEqual({
      code: 'UNAUTHORIZED',
      message: 'subscribe to platform/replies/i-1 refused',
    });
    expect(decodeBusRefusal('No channel found for channelName: platform-bus')).toBeUndefined();
    // Every code the hub can throw is recovered — an INTERNAL that read as a transport fault would
    // be re-queued for a reconnect that never comes.
    expect(decodeBusRefusal(encodeBusRefusal(ErrorCodes.Internal, 'hub fault'))).toEqual({ code: 'INTERNAL', message: 'hub fault' });
    expect(decodeBusRefusal(encodeBusRefusal(ErrorCodes.ProtocolError, 'malformed env payload'))?.code).toBe('PROTOCOL_ERROR');
  });
});
