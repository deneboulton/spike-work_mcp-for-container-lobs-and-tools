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

/** Payloads carried on `platform/broadcast/<contextType>`. */
export const BroadcastSchema = z.object({
  type: z.literal('broadcast'),
  context: ContextSchema,
});
export type Broadcast = z.infer<typeof BroadcastSchema>;
