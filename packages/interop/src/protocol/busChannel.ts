import { z } from 'zod';
import { EnvelopeSchema } from './envelope.js';
import { ErrorCodes, type ErrorCode } from '../errors.js';

/**
 * The container bus wire: how a participant talks to the bus HUB that the platform provider window
 * hosts. Keep in sync with dotnet/src/Platform.Core/Protocol/BusChannel.cs (golden-JSON parity
 * tests on both sides).
 *
 * **Why a hub, and why an OpenFin Channel.** The InterApplicationBus is topic fan-out: whoever
 * subscribes to a topic receives what is published on it, so a reply inbox or a resource stream
 * is readable by any participant in the security realm. A Channel is the runtime's point-to-point
 * primitive instead: a client connects to ONE provider by channel name, the provider learns the
 * client's identity from the runtime, and the provider can `dispatch(identity, action, payload)`
 * to one endpoint. So every envelope goes to the provider window, which decides per recipient who
 * gets it (the policy lives in `@platform/kernel`'s `busPolicy.ts`).
 *
 * The identity the provider sees is the runtime's, not the client's (`browser-process.js`,
 * `connectToChannel`: it reads only `channelName`, `payload`, `offer` and `connectionUrl` from the
 * client's message and builds `{ ...<core's record of the sender>, endpointId: generateGUID(),
 * connectionUrl }`). So `uuid`/`name` are unforgeable for a window or view, `endpointId` is minted
 * by the core, and `connectionUrl` is client-supplied and never trusted.
 *
 * **The shapes.** The ACTION NAME is the discriminator (`sub`, `unsub`, `env`), so no payload here
 * carries a `type`: the runtime routes a dispatch to the handler registered for its action, and
 * a `type` member would be a second discriminator that could disagree with the first.
 */
export const BUS_CHANNEL_NAME = 'platform-bus';

export const BusChannelActions = {
  /** client → hub: `{ topics }` to add to this connection's subscriptions. */
  sub: 'sub',
  /** client → hub: `{ topics }` to remove. */
  unsub: 'unsub',
  /** client → hub: `{ envelope }` to route; hub → client: `{ envelope, sender }` to receive. */
  env: 'env',
} as const;

/**
 * The connect payload (`Channel.connect(name, { payload })`). `key` is the platform-issued bus
 * key that gives an OUTSIDE process (the .NET bridge) the bridge role; a view never needs one,
 * because the runtime already vouches for a view's identity. A present-but-empty key is malformed
 * rather than "no key", so a misconfigured empty value is refused instead of silently admitted
 * without a role.
 */
export const BusConnectPayloadSchema = z.object({
  key: z.string().min(1).optional(),
});
export type BusConnectPayload = z.infer<typeof BusConnectPayloadSchema>;

/** `sub` / `unsub` payload. */
export const BusTopicsSchema = z.object({
  topics: z.array(z.string().min(1)),
});
export type BusTopics = z.infer<typeof BusTopicsSchema>;

/** client → hub `env`: an envelope to route. */
export const BusSendSchema = z.object({
  envelope: EnvelopeSchema,
});
export type BusSend = z.infer<typeof BusSendSchema>;

/**
 * The identity the hub recorded for the sending connection at connect time — the runtime's
 * `(uuid, name)` for a window or view, the process's self-chosen uuid for an outside connection.
 * The receiving transport stamps it as the envelope's `attested`, so the attestation input a
 * receiver sees is the same container fact the IAB used to hand its listeners.
 *
 * `entityType` is the runtime's kind of the sending entity (`window`, `view`, `iframe`, or an
 * outside connection's marker) and `role` the platform role the hub gave the connection, when it
 * has one. Both are the hub's own classification, never the sender's claim, and both are optional
 * so a sender record from a plane that cannot know them stays valid. The kernel needs them: it
 * believes a launched window's name only for the entity type the router created (a view the desk
 * minted under the same uuid and name is not that window), and it accepts launch reports only from
 * the router role.
 */
export const BUS_ROLES = ['provider', 'router', 'bridge'] as const;
export const BusSenderSchema = z.object({
  uuid: z.string().min(1),
  name: z.string().min(1),
  entityType: z.string().min(1).optional(),
  role: z.enum(BUS_ROLES).optional(),
});
export type BusSender = z.infer<typeof BusSenderSchema>;

/** hub → client `env`: an envelope plus the hub's record of who sent it. */
export const BusDeliverySchema = z.object({
  envelope: EnvelopeSchema,
  sender: BusSenderSchema,
});
export type BusDelivery = z.infer<typeof BusDeliverySchema>;

/**
 * The codes a hub refusal carries. A Channel handler's rejection reaches the dispatching client
 * as TEXT only: the renderer's provider nacks with `reason = error.message`
 * (`renderer-injectables/out/main.js`, `processServiceMessage`), and the JS client rethrows it as
 * a plain `Error`, while the .NET adapter wraps it as `"SendActionAsync exception: " + reason`. So
 * the code travels inside the message, and {@link decodeBusRefusal} finds it wherever a client
 * library put it.
 */
/**
 * Every code the hub can throw: `UNAUTHORIZED` (a policy refusal), `PROTOCOL_ERROR` (a malformed
 * action payload) and `INTERNAL` (a fault in the hub itself — `PlatformError.from` of anything
 * unexpected). All three are answers about THIS message, never about the connection, so a client
 * must not re-queue the message for a reconnect: none is coming, and the same message would get
 * the same answer. Missing one here would turn it into a retryable DISCONNECTED and do exactly
 * that.
 */
const BUS_REFUSAL_CODES: readonly ErrorCode[] = [ErrorCodes.Unauthorized, ErrorCodes.ProtocolError, ErrorCodes.Internal];
const REFUSAL_PATTERN = new RegExp(`\\b(${BUS_REFUSAL_CODES.join('|')}): ([\\s\\S]*)$`);

/** The message text a hub throws for a refusal: `"<CODE>: <message>"`. */
export function encodeBusRefusal(code: ErrorCode, message: string): string {
  return `${code}: ${message}`;
}

/** Recover a hub refusal from whatever text a client library wrapped it in; `undefined` if none. */
export function decodeBusRefusal(text: string): { code: ErrorCode; message: string } | undefined {
  const match = REFUSAL_PATTERN.exec(text);
  if (!match) return undefined;
  return { code: match[1] as ErrorCode, message: match[2]! };
}
