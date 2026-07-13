import { z } from 'zod';

/** Payloads carried on `platform/intents/<IntentName>` (kind: request). */
export const ContextSchema = z
  .object({ type: z.string().min(1) })
  .catchall(z.unknown());
export type Context = z.infer<typeof ContextSchema>;

export const IntentRaiseSchema = z.object({
  type: z.literal('intent.raise'),
  intent: z.string().min(1),
  context: ContextSchema,
  /** When set, only the addressed app instance handles the raise. */
  target: z.object({ appId: z.string().min(1), instanceId: z.string().optional() }).optional(),
});
export type IntentRaise = z.infer<typeof IntentRaiseSchema>;

/** Payloads carried on `platform/channels/<channelId>`. */
export const ChannelDataSchema = z.object({
  type: z.literal('channel.data'),
  channelId: z.string().min(1),
  data: z.unknown(),
  publishedAt: z.number(),
});
export type ChannelData = z.infer<typeof ChannelDataSchema>;

/**
 * Listener-count lifecycle, emitted by the bridge as MCP resource subscribers come
 * and go. Producers start on 0→1 and stop on →0.
 */
export const ChannelListenersSchema = z.object({
  type: z.literal('channel.listeners'),
  channelId: z.string().min(1),
  count: z.number().int().nonnegative(),
});
export type ChannelListeners = z.infer<typeof ChannelListenersSchema>;

/** Request (kind: request) for the current snapshot of a channel-backed resource. */
export const ChannelSnapshotRequestSchema = z.object({
  type: z.literal('channel.snapshot'),
  channelId: z.string().min(1),
});
export type ChannelSnapshotRequest = z.infer<typeof ChannelSnapshotRequestSchema>;

export const ChannelSnapshotResponseSchema = z.object({
  data: z.unknown(),
  asOf: z.number(),
});
export type ChannelSnapshotResponse = z.infer<typeof ChannelSnapshotResponseSchema>;

export const ChannelMessageSchema = z.discriminatedUnion('type', [
  ChannelDataSchema,
  ChannelListenersSchema,
  ChannelSnapshotRequestSchema,
]);
export type ChannelMessage = z.infer<typeof ChannelMessageSchema>;

// ---------------------------------------------------------------------------
// Tool results that carry resource links (MCP resource_link content blocks)
// ---------------------------------------------------------------------------

/**
 * A resource_link a tool result can carry: a pointer to an MCP resource the agent may
 * read or subscribe to next. `name` is required by the MCP content block; the rest are
 * optional display metadata. This is how a `create-fx-order` result hands back the desk
 * blotter/RFQ URI so the caller can subscribe for the fill without knowing URIs a priori.
 */
export const ResourceLinkSchema = z.object({
  uri: z.string().min(1),
  name: z.string().min(1),
  title: z.string().optional(),
  description: z.string().optional(),
  mimeType: z.string().optional(),
});
export type ResourceLink = z.infer<typeof ResourceLinkSchema>;

/** Discriminator for the tool-result wrapper — namespaced so it can't collide with a domain result's own `type`. */
export const TOOL_RESULT_TYPE = 'platform.toolResult';

/**
 * Optional wrapper a tool handler may return INSTEAD of a bare result, so a tool call
 * can attach resource_link content blocks alongside its structured result.
 *
 * Two shapes exist for a real reason, not for versioning: a handler with no links
 * returns a plain value (ergonomics), and links cannot ride inside an
 * outputSchema-validated result (they would collide with `additionalProperties:false`
 * and pollute `structuredContent`) — so the wrapper is the only place they can travel.
 * The bridge unwraps a payload carrying this exact `type` discriminator and validates
 * `structured` (not the wrapper) against the tool's registered outputSchema. The wrapper
 * is a pure wire convention; the kernel forwards the correlated response verbatim, so no
 * kernel-topology change is needed to carry it.
 */
export const ToolResultEnvelopeSchema = z.object({
  type: z.literal(TOOL_RESULT_TYPE),
  /** The structured result the client sees (validated against outputSchema by the bridge). */
  structured: z.unknown().optional(),
  /** Resource links appended to the MCP tool result as resource_link content blocks. */
  resourceLinks: z.array(ResourceLinkSchema).optional(),
});
export type ToolResultEnvelope = z.infer<typeof ToolResultEnvelopeSchema>;

// ---------------------------------------------------------------------------
// Deferred (task-augmented) tool results
// ---------------------------------------------------------------------------

/** Discriminator for the deferred-result wrapper — namespaced like the tool-result wrapper. */
export const DEFERRED_RESULT_TYPE = 'platform.deferredResult';

/**
 * Optional wrapper an intent listener / request handler returns to say "this call
 * resolves in two stages": an `immediate` value the caller sees NOW (e.g. the
 * `PENDING_APPROVAL` ticket), and a promise that the TRUE terminal result will
 * arrive later out-of-band via a `task.complete` control frame keyed by `deferralId`.
 *
 * The bridge interprets it by whether the call was task-augmented:
 *  - NOT task-augmented (today's clients): the bridge returns `immediate` (plus any
 *    `resourceLinks`) synchronously — byte-for-byte the pre-tasks behaviour, which is
 *    the single most important compatibility invariant. The deferral is dropped.
 *  - task-augmented (the client opted into MCP tasks on this call): the bridge holds
 *    the invocation open, registers the deferral under `appId:deferralId`, and settles
 *    the task with the terminal result when `task.complete` arrives (or fails it when
 *    the approval window lapses).
 *
 * `immediate` and the terminal result both use the app's ordinary output vocabulary
 * (the demo reuses `CreateFxOrderResult`) — deferral adds no new domain shapes.
 */
export const DeferredResultEnvelopeSchema = z.object({
  type: z.literal(DEFERRED_RESULT_TYPE),
  /** App-minted correlation id for the eventual `task.complete` (the demo uses the orderId). */
  deferralId: z.string().min(1),
  /** The value non-task-augmented callers see immediately (e.g. PENDING_APPROVAL). */
  immediate: z.unknown().optional(),
  /** Resource links surfaced on the immediate result (e.g. the blotter to watch for the fill). */
  resourceLinks: z.array(ResourceLinkSchema).optional(),
});
export type DeferredResultEnvelope = z.infer<typeof DeferredResultEnvelopeSchema>;

/** Payloads carried on `platform/broadcast/<contextType>`. */
export const BroadcastSchema = z.object({
  type: z.literal('broadcast'),
  context: ContextSchema,
});
export type Broadcast = z.infer<typeof BroadcastSchema>;
