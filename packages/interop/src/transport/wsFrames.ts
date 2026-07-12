import { z } from 'zod';
import { EnvelopeSchema } from '../protocol/envelope.js';

/**
 * Frames used by the dev-mode WebSocket hub (`/bus` on the bridge).
 * Keep in sync with dotnet/src/McpBridge.Core/Protocol/WsFrames.cs.
 *
 * The hub routes `env` frames to every socket subscribed to the envelope's topic,
 * excluding the sender (no loopback — same rule as the other transports).
 */
export const WsFrameSchema = z.discriminatedUnion('type', [
  z.object({ type: z.literal('sub'), topics: z.array(z.string().min(1)) }),
  z.object({ type: z.literal('unsub'), topics: z.array(z.string().min(1)) }),
  z.object({ type: z.literal('env'), envelope: EnvelopeSchema }),
  z.object({ type: z.literal('ping'), ts: z.number() }),
  z.object({ type: z.literal('pong'), ts: z.number() }),
]);
export type WsFrame = z.infer<typeof WsFrameSchema>;
