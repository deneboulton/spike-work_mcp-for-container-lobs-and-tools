import { describe, expect, it } from 'vitest';
import { CreateFxOrderResult, OrderStatus } from '../src/index.js';

describe('OrderStatus vocabulary', () => {
  it('accepts every status either desk can emit', () => {
    for (const status of ['PENDING_APPROVAL', 'QUOTED', 'FILLED', 'REJECTED'] as const) {
      expect(OrderStatus.parse(status)).toBe(status);
    }
  });

  it('rejects a status outside the published lifecycle', () => {
    // A desk inventing its own convention (e.g. "BOOKED") is exactly what this
    // contract exists to prevent — the bridge would advertise one enum and receive
    // another.
    expect(OrderStatus.safeParse('BOOKED').success).toBe(false);
  });
});

describe('CreateFxOrderResult', () => {
  it('accepts the trader desk shape (no rate until approval)', () => {
    const parsed = CreateFxOrderResult.parse({
      orderId: 'ORD-1',
      status: 'PENDING_APPROVAL',
      deskMessage: 'awaiting approval',
    });
    expect(parsed.rate).toBeUndefined();
  });

  it('accepts the sales desk shape (quoted with a rate)', () => {
    const parsed = CreateFxOrderResult.parse({
      orderId: 'RFQ-1',
      status: 'QUOTED',
      deskMessage: 'quoted',
      rate: 1.0842,
    });
    expect(parsed.rate).toBe(1.0842);
  });

  it('rejects a non-positive rate', () => {
    expect(
      CreateFxOrderResult.safeParse({
        orderId: 'RFQ-2',
        status: 'QUOTED',
        deskMessage: 'quoted',
        rate: 0,
      }).success,
    ).toBe(false);
  });

  it('rejects a result missing required fields', () => {
    expect(CreateFxOrderResult.safeParse({ status: 'FILLED' }).success).toBe(false);
  });
});
