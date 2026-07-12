import { z } from 'zod';

/**
 * Published demo-domain order contract — deliberately NOT app-local.
 *
 * Apps in this container own their *capability schemas*: each desk keeps its own
 * `CreateFxOrderInput` (Desk 7 books to DEMO-DESK-7, Desk 4 to SALES-DESK-4), and
 * the platform carries those opaquely as JSON Schema. The status *vocabulary* and
 * the *output contract* of a shared tool name, however, are domain contracts that
 * must be published in one place, for two reasons:
 *
 *   (a) Skills and agent guidance need ONE order lifecycle to reason about. If the
 *       four statuses live in three unrelated files (trader output schema, blotter
 *       rows, sales bare result), no consumer can enumerate the lifecycle reliably.
 *
 *   (b) The bridge merges same-named tools from multiple providers into one MCP
 *       tool. For that merged tool, tools/list advertises the PRIMARY provider's
 *       outputSchema, but each call is validated against the ANSWERING provider's
 *       schema. So both desks that provide `create-fx-order` must register the SAME
 *       output shape — otherwise the advertised schema can disagree with the result
 *       a given desk actually returns.
 *
 * This package is the pattern: a published domain vocabulary, distinct from the
 * app-local input schemas that stay duplicated on purpose.
 */

/**
 * The full order status lifecycle across both desks:
 *   - PENDING_APPROVAL — Desk 7 parked the order on a ticket for trader approval.
 *   - QUOTED           — Desk 4 auto-quoted and booked an RFQ immediately.
 *   - FILLED           — a booked order settled (trader approved, or sim flow).
 *   - REJECTED         — the trader declined a parked ticket.
 */
export const OrderStatus = z.enum(['PENDING_APPROVAL', 'QUOTED', 'FILLED', 'REJECTED']);
export type OrderStatus = z.infer<typeof OrderStatus>;

/**
 * The ONE output contract both desks register for `create-fx-order`. `rate` is
 * optional because the sales desk quotes a rate up front while the trader desk has
 * none until the ticket is approved.
 */
export const CreateFxOrderResult = z.object({
  orderId: z.string(),
  status: OrderStatus,
  deskMessage: z.string(),
  rate: z.number().positive().optional(),
});
export type CreateFxOrderResult = z.infer<typeof CreateFxOrderResult>;
