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

/** Payloads carried on `platform/broadcast/<contextType>`. */
export const BroadcastSchema = z.object({
  type: z.literal('broadcast'),
  context: ContextSchema,
});
export type Broadcast = z.infer<typeof BroadcastSchema>;
