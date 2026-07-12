import { z } from 'zod';

/**
 * Wire contracts for MCP capability registration. These are what travels over
 * `platform/control` — the ergonomic registration API lives in @platform/platform.
 * Keep in sync with dotnet/src/McpBridge.Core/Protocol/Capabilities.cs.
 */

/** MCP tool name rules (letters, digits, `_`, `-`; must not be empty). */
export const TOOL_NAME_PATTERN = /^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$/;

/** A JSON Schema document (already serialized — the TS side authors these from zod). */
export const JsonSchemaSchema = z.record(z.string(), z.unknown());
export type JsonSchema = z.infer<typeof JsonSchemaSchema>;

export const ToolBindingSchema = z.discriminatedUnion('type', [
  z.object({
    type: z.literal('intent'),
    /** Intent name; the bridge raises this intent with the tool arguments as context. */
    intent: z.string().min(1),
    /** Context type stamped onto the payload (FDC3-style `type` discriminator). */
    contextType: z.string().min(1),
  }),
  z.object({
    type: z.literal('request'),
    /** Direct request/response topic the app is listening on. */
    topic: z.string().min(1),
  }),
]);
export type ToolBinding = z.infer<typeof ToolBindingSchema>;

export const ToolDefinitionSchema = z.object({
  name: z.string().regex(TOOL_NAME_PATTERN),
  title: z.string().min(1).optional(),
  description: z.string().min(1),
  inputSchema: JsonSchemaSchema,
  outputSchema: JsonSchemaSchema.optional(),
  /** Bridge-enforced invocation deadline. */
  timeoutMs: z.number().int().positive().max(120_000).optional(),
  binding: ToolBindingSchema,
});
export type ToolDefinition = z.infer<typeof ToolDefinitionSchema>;

export const ResourceBindingSchema = z.object({
  type: z.literal('channel'),
  channelId: z.string().min(1),
});
export type ResourceBinding = z.infer<typeof ResourceBindingSchema>;

export const ResourceDefinitionSchema = z.object({
  uri: z.string().min(1),
  name: z.string().min(1),
  description: z.string().optional(),
  mimeType: z.string().optional(),
  binding: ResourceBindingSchema,
});
export type ResourceDefinition = z.infer<typeof ResourceDefinitionSchema>;

export const CapabilityRegistrationSchema = z.object({
  appId: z.string().min(1),
  instanceId: z.string().min(1),
  /** Human-readable app title, surfaced in tool metadata for multi-app resolution. */
  appTitle: z.string().optional(),
  tools: z.array(ToolDefinitionSchema),
  resources: z.array(ResourceDefinitionSchema),
});
export type CapabilityRegistration = z.infer<typeof CapabilityRegistrationSchema>;

export const RegistrationItemResultSchema = z.object({
  name: z.string(),
  accepted: z.boolean(),
  error: z.string().optional(),
});

export const RegistrationAckSchema = z.object({
  accepted: z.boolean(),
  bridgeSessionId: z.string(),
  tools: z.array(RegistrationItemResultSchema),
  resources: z.array(RegistrationItemResultSchema),
});
export type RegistrationAck = z.infer<typeof RegistrationAckSchema>;
