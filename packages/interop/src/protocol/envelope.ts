import { z } from 'zod';
import { newId } from '../ids.js';

/**
 * The platform wire protocol. Every message on the bus — over OpenFin IAB or the
 * dev WebSocket hub — is an Envelope. The .NET bridge implements the same contract
 * (see dotnet/src/McpBridge.Core/Protocol).
 */
export const PROTOCOL_VERSION = 1;

export const MessageKind = {
  /** Fire-and-forget publication to a topic. */
  Publish: 'publish',
  /** Expects a response envelope (correlated by `correlationId` = request `id`). */
  Request: 'request',
  /** Successful reply to a request. */
  Response: 'response',
  /** Failed reply to a request; payload is a SerializedError. */
  Error: 'error',
  /**
   * Interim, NON-terminal update for an in-flight request. Correlated exactly like a
   * response (`correlationId` = the request `id`) and delivered to the requester's
   * reply inbox, but it does NOT settle the pending request — zero, one or many may
   * arrive before the eventual response/error. Progress narration rides this kind. It
   * is optional by design because it is advisory: a call that wants no narration simply
   * receives none. Only the router/kernel/bridge emit and relay it (see
   * PlatformBus.onEnvelope).
   */
  Progress: 'progress',
} as const;
export type MessageKind = (typeof MessageKind)[keyof typeof MessageKind];

export const ParticipantSchema = z.object({
  appId: z.string().min(1),
  instanceId: z.string().min(1),
});
export type Participant = z.infer<typeof ParticipantSchema>;

export const EnvelopeSchema = z.object({
  v: z.literal(PROTOCOL_VERSION),
  id: z.string().min(1),
  kind: z.enum([
    MessageKind.Publish,
    MessageKind.Request,
    MessageKind.Response,
    MessageKind.Error,
    MessageKind.Progress,
  ]),
  topic: z.string().min(1),
  correlationId: z.string().min(1).optional(),
  source: ParticipantSchema,
  ts: z.number(),
  payload: z.unknown(),
});
export type Envelope<T = unknown> = Omit<z.infer<typeof EnvelopeSchema>, 'payload'> & { payload: T };

export function createEnvelope<T>(fields: {
  kind: MessageKind;
  topic: string;
  source: Participant;
  payload: T;
  correlationId?: string;
}): Envelope<T> {
  return {
    v: PROTOCOL_VERSION,
    id: newId(),
    kind: fields.kind,
    topic: fields.topic,
    ...(fields.correlationId !== undefined ? { correlationId: fields.correlationId } : {}),
    source: fields.source,
    ts: Date.now(),
    payload: fields.payload,
  };
}

/** Well-known topic space. Keep in sync with McpBridge.Core/Protocol/Topics.cs. */
export const Topics = {
  control: 'platform/control',
  /**
   * App→bridge sampling requests (`sampling/createMessage`, the inverted arrow). A desk
   * asks the connected MCP client's LLM to complete some messages; the bridge answers on
   * the requester's reply inbox. The bridge owns this topic in app-direct; in kernel
   * topology the kernel owns it and forwards each request to the bridge link.
   */
  sampling: 'platform/sampling',
  intent: (intentName: string): string => `platform/intents/${intentName}`,
  channel: (channelId: string): string => `platform/channels/${channelId}`,
  broadcast: (contextType: string): string => `platform/broadcast/${contextType}`,
  /** Per-participant reply inbox; responses are routed here, not to the shared topic. */
  replies: (instanceId: string): string => `platform/replies/${instanceId}`,
} as const;
