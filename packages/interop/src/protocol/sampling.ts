import { z } from 'zod';

/**
 * Sampling wire contracts (MCP 2025-11-25 `sampling/createMessage`, the arrow INVERTED).
 * Keep in sync with dotnet/src/McpBridge.Core/Protocol/SamplingMessages.cs.
 *
 * Every other request in this repo flows toward an app (the bridge/kernel raises intents,
 * routes reads, asks the human). Sampling is the one request an APP initiates and the
 * BRIDGE answers: a desk asks the connected MCP client's LLM to complete some messages
 * (e.g. "summarise this blotter"), and the completion travels back as the correlated
 * response. It rides `platform/sampling` — a request topic the bridge owns in app-direct
 * and the kernel owns (and forwards to the bridge link) in kernel topology.
 *
 * Deliberately TEXT-ONLY. SEP-1577 optionally allows a sampling request to carry `tools`
 * (and the C# SDK 1.4.1 surface even models `CreateMessageRequestParams.Tools` /
 * `ToolChoice`), but the blotter-summary use case is a pure text→text completion with no
 * tool-calling need, and client support for sampling-with-tools is still nascent — so this
 * wire carries plain messages plus the two knobs a summary needs (`systemPrompt`,
 * `maxTokens`). The gap is documented (ARCHITECTURE "Sampling: the inverted arrow"), and
 * the seam (`ISamplingBroker` in Core) is where a tools-carrying request would grow.
 */

/** Discriminator for the app→bridge sampling request. */
export const SAMPLING_CREATE_MESSAGE_TYPE = 'sampling.createMessage';

/**
 * One chat message in a sampling request. `role` is the MCP sampling role
 * (`user`/`assistant`); `text` is the plain-text content (the text-only decision above).
 */
export const SamplingMessageSchema = z.object({
  role: z.enum(['user', 'assistant']),
  text: z.string(),
});
export type SamplingMessage = z.infer<typeof SamplingMessageSchema>;

/**
 * The app→bridge request payload. `appId` is explicit (like `task.complete`) so the bridge
 * can log/attribute the call even when the kernel forwarded it (in kernel topology the
 * envelope source is the kernel, not the originating desk).
 */
export const SamplingCreateMessageSchema = z.object({
  type: z.literal(SAMPLING_CREATE_MESSAGE_TYPE),
  appId: z.string().min(1),
  messages: z.array(SamplingMessageSchema).min(1),
  /** Optional system prompt the desk wants the model to use. */
  systemPrompt: z.string().optional(),
  /** Optional cap on the completion length (the bridge defaults it if omitted). */
  maxTokens: z.number().int().positive().optional(),
});
export type SamplingCreateMessage = z.infer<typeof SamplingCreateMessageSchema>;

/**
 * The correlated response the bridge sends back after the client's LLM answers. No `type`
 * discriminator — like `RegistrationAck` and the channel snapshot response, it is a reply
 * routed by correlation on the requester's private inbox, not a topic-routed message.
 */
export const SamplingResultSchema = z.object({
  /** The assistant's completion text. */
  text: z.string(),
  /** The model that produced it, if the client reported one. */
  model: z.string().optional(),
  /** Why generation stopped (e.g. "endTurn", "maxTokens"), if reported. */
  stopReason: z.string().optional(),
});
export type SamplingResult = z.infer<typeof SamplingResultSchema>;
