import { z } from 'zod';
import { CapabilityRegistrationSchema } from './capabilities.js';

/**
 * Messages carried on `platform/control`.
 * Keep in sync with dotnet/src/McpBridge.Core/Protocol/ControlMessages.cs.
 */

/** Published by the bridge on startup and periodically; apps re-register when `sessionId` changes. */
export const BridgeHelloSchema = z.object({
  type: z.literal('bridge.hello'),
  sessionId: z.string().min(1),
  /** Heartbeat interval the bridge expects from apps, in ms. */
  heartbeatIntervalMs: z.number().int().positive(),
});
export type BridgeHello = z.infer<typeof BridgeHelloSchema>;

/** Published by apps at `heartbeatIntervalMs`; the bridge evicts on TTL lapse. */
export const HeartbeatSchema = z.object({
  type: z.literal('heartbeat'),
  appId: z.string().min(1),
  instanceId: z.string().min(1),
  seq: z.number().int().nonnegative(),
});
export type Heartbeat = z.infer<typeof HeartbeatSchema>;

/** Request → RegistrationAck. Idempotent per (appId, instanceId). */
export const RegisterCapabilitiesSchema = z.object({
  type: z.literal('capabilities.register'),
  registration: CapabilityRegistrationSchema,
});
export type RegisterCapabilities = z.infer<typeof RegisterCapabilitiesSchema>;

/** Fire-and-forget; the bridge drops all state for the instance. */
export const UnregisterCapabilitiesSchema = z.object({
  type: z.literal('capabilities.unregister'),
  appId: z.string().min(1),
  instanceId: z.string().min(1),
});
export type UnregisterCapabilities = z.infer<typeof UnregisterCapabilitiesSchema>;

/**
 * Directed "who are you?" from the bridge: it received a heartbeat from an instance
 * it doesn't know. Happens when an app was TTL-evicted while actually still alive
 * (frozen background tab, long GC pause, network partition) — `bridge.hello` can't
 * fix that case because its sessionId hasn't changed and the app believes it is
 * still registered. The addressed instance must re-send its registration.
 */
export const BridgeResyncSchema = z.object({
  type: z.literal('bridge.resync'),
  instanceId: z.string().min(1),
});
export type BridgeResync = z.infer<typeof BridgeResyncSchema>;

/**
 * Late completion of a deferred (task-augmented) invocation. The original bus
 * correlation for a deferred call settles immediately with the "pending" result
 * (e.g. `PENDING_APPROVAL`), so the TRUE terminal result cannot reuse it — a
 * response-after-response is not a shape the correlated request/response model
 * allows. Instead the app publishes this best-effort control frame when the human
 * finally decides; the bridge correlates it to the still-awaiting invocation by
 * `deferralId` (an app-minted id, in the demo the orderId) and completes the task.
 *
 * `appId` is explicit rather than read from the envelope source because in kernel
 * topology the frame is forwarded by the kernel, so the envelope source is the
 * kernel, not the originating app. The bridge keys deferrals on `appId:deferralId`.
 *
 * Best-effort by design: a frame lost while the bus is down simply means the
 * approval window expires and the task fails — the production hardening (ack +
 * resend) is noted in ARCHITECTURE but deliberately not built.
 */
export const TaskCompleteSchema = z.object({
  type: z.literal('task.complete'),
  appId: z.string().min(1),
  deferralId: z.string().min(1),
  /** The terminal result; may itself be a `platform.toolResult` wrapper carrying links. */
  result: z.unknown(),
});
export type TaskComplete = z.infer<typeof TaskCompleteSchema>;

export const ControlMessageSchema = z.discriminatedUnion('type', [
  BridgeHelloSchema,
  HeartbeatSchema,
  RegisterCapabilitiesSchema,
  UnregisterCapabilitiesSchema,
  BridgeResyncSchema,
  TaskCompleteSchema,
]);
export type ControlMessage = z.infer<typeof ControlMessageSchema>;
