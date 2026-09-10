import { z } from 'zod';
import { newId } from '../ids.js';

/**
 * The platform wire protocol. Every message on the bus — over OpenFin IAB or the
 * dev WebSocket hub — is an Envelope. The .NET bridge implements the same contract
 * (see dotnet/src/Platform.Core/Protocol).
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
  /**
   * W3C trace context, as the `traceparent` header string — spelled exactly like the header,
   * lower-case, in both languages, so the C# twin and this schema cannot disagree on a casing.
   * Optional, and absent is the normal case. It has to be DECLARED here even though nothing on
   * the TS side parses it: `z.object` strips undeclared keys, so a field left out of the schema
   * would be silently dropped by every transport's parse and never reach a handler.
   *
   * The TS side records no spans yet (that is the follow-on work, see TASKS.md); what it does
   * is what the W3C rules ask of an uninstrumented hop — carry a context it was handed through
   * unchanged, so the bridge's dispatch span reaches the app as the parent it can join. A
   * value is carried verbatim, never validated: trace context is an operator's convenience
   * riding on a caller's message, and a malformed one must never cost the caller its call.
   * `tracestate` deliberately does not travel — vendor-routing state nothing here reads.
   */
  traceparent: z.string().optional(),
});

/**
 * The sender identity the CONTAINER stamps on a message — not a claim the sender wrote.
 * `envelope.source` is honour-system: any participant can put any appId in it. The OpenFin
 * InterApplicationBus, by contrast, hands every listener the runtime's own `(uuid, name)`
 * for the publisher, which no page can forge.
 */
export interface AttestedIdentity {
  /** The runtime's application uuid (our manifests set uuid === appId). */
  uuid: string;
  /** The window/view name within that application (equals uuid for a classic app's primary window). */
  name: string;
}

/**
 * The envelope as it exists IN PROCESS. `attested` is deliberately absent from
 * {@link EnvelopeSchema}, and that absence is the security property: inbound JSON is parsed
 * with the schema, and zod's `z.object` strips keys it does not declare — so a sender that
 * writes `attested` into its own envelope has it thrown away at the boundary. The field can
 * therefore only ever be set by a transport, after parsing, from what the runtime told the
 * transport. Transports that have no attestation to offer (dev WebSocket, in-memory) set
 * nothing, so every consumer must treat it as optional and fall back to heartbeat/TTL
 * liveness. It never travels: {@link stripAttestation} takes it off on the way out.
 */
export type Envelope<T = unknown> = Omit<z.infer<typeof EnvelopeSchema>, 'payload'> & {
  payload: T;
  attested?: AttestedIdentity;
};

/**
 * The wire view of an envelope. Attestation is a local fact about how a message ARRIVED;
 * relaying it would turn a container-enforced fact back into a forgeable claim, so every
 * transport strips it in `send` rather than trusting callers not to pass one on.
 */
export function stripAttestation<T>(env: Envelope<T>): Envelope<T> {
  if (!('attested' in env)) return env;
  const { attested: _attested, ...rest } = env;
  return rest as Envelope<T>;
}

export function createEnvelope<T>(fields: {
  kind: MessageKind;
  topic: string;
  source: Participant;
  payload: T;
  correlationId?: string;
  traceparent?: string;
}): Envelope<T> {
  return {
    v: PROTOCOL_VERSION,
    id: newId(),
    kind: fields.kind,
    topic: fields.topic,
    ...(fields.correlationId !== undefined ? { correlationId: fields.correlationId } : {}),
    source: fields.source,
    ts: Date.now(),
    // Same treatment as correlationId: the key is absent, not `undefined`, so the wire shape
    // of an envelope without context is byte-identical to what it was before the field existed.
    ...(fields.traceparent !== undefined ? { traceparent: fields.traceparent } : {}),
    payload: fields.payload,
  };
}

/** Well-known topic space. Keep in sync with `Topics` in Platform.Core/Protocol/Envelope.cs. */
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
