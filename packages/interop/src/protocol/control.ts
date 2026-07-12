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

export const ControlMessageSchema = z.discriminatedUnion('type', [
  BridgeHelloSchema,
  HeartbeatSchema,
  RegisterCapabilitiesSchema,
  UnregisterCapabilitiesSchema,
  BridgeResyncSchema,
]);
export type ControlMessage = z.infer<typeof ControlMessageSchema>;
