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

/**
 * An icon for a tool, resource, or launchable app (MCP SEP-973). `src` is any URL the
 * client can render — for the self-contained demo these are inline `data:` SVG URIs, so
 * branding travels with the capability and needs no asset server. Optional `sizes` is a
 * single descriptor like "48x48" (the MCP client may hold several icons and pick one).
 * Kept deliberately minimal — the fields the C# SDK's `Icon` actually surfaces.
 */
export const IconSchema = z.object({
  src: z.string().min(1),
  mimeType: z.string().optional(),
  sizes: z.string().optional(),
});
export type Icon = z.infer<typeof IconSchema>;

/**
 * MCP tool behaviour hints (2025-11-25 `ToolAnnotations`). Every field is an OPTIONAL
 * hint, never a guarantee — a client uses them to shape its UX (e.g. auto-run a
 * read-only/idempotent tool, but confirm before a non-read-only one). They are advisory
 * metadata, so they simply ride the registration wire and surface on `Tool.annotations`;
 * nothing in the bridge's dispatch path branches on them.
 */
export const ToolAnnotationsSchema = z.object({
  /** Human-friendly display title (distinct from the programmatic tool name). */
  title: z.string().optional(),
  /** The tool does not modify its environment. */
  readOnlyHint: z.boolean().optional(),
  /** The tool may perform destructive updates (only meaningful when not read-only). */
  destructiveHint: z.boolean().optional(),
  /** Repeated calls with the same args have no additional effect. */
  idempotentHint: z.boolean().optional(),
  /** The tool interacts with an open/unpredictable world (e.g. the web). */
  openWorldHint: z.boolean().optional(),
});
export type ToolAnnotations = z.infer<typeof ToolAnnotationsSchema>;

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
  /** Optional MCP behaviour hints, surfaced on the built Tool for client UX. */
  annotations: ToolAnnotationsSchema.optional(),
  /** Optional branding icons, surfaced on the built Tool (SEP-973). */
  icons: z.array(IconSchema).optional(),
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
  /** Optional branding icons, surfaced on the built Resource (SEP-973). */
  icons: z.array(IconSchema).optional(),
  binding: ResourceBindingSchema,
});
export type ResourceDefinition = z.infer<typeof ResourceDefinitionSchema>;

/**
 * One completable variable of a resource template. The bridge answers
 * `completion/complete` for this variable by dispatching a request to `topic` (an app
 * request handler, wired exactly like a request tool) — completions are INVOCATIONS, not
 * control traffic, so they ride the standard invocation path (`IInvocationDispatcher`) and
 * work in both topologies. A variable with no entry here simply offers no completions.
 */
export const ResourceTemplateCompletionSchema = z.object({
  /** Template variable name, e.g. `orderId` in `fx://orders/{orderId}`. */
  variable: z.string().min(1),
  /** Request/response topic the app serves completions for this variable on. */
  topic: z.string().min(1),
});
export type ResourceTemplateCompletion = z.infer<typeof ResourceTemplateCompletionSchema>;

/**
 * A resource TEMPLATE (MCP 2025-11-25 `resources/templates/list`): a parameterised URI
 * like `fx://orders/{orderId}` whose concrete expansions are read live from the providing
 * app. Unlike a channel-backed {@link ResourceDefinitionSchema} (subscribe/stream), a
 * template has no listener lifecycle — reading an expansion is a REQUEST answered by the
 * app, so it carries a `readTopic` (a request handler) rather than a channel binding, and
 * an optional set of per-variable completion topics. Both reads and completions travel the
 * ordinary invocation path, which is why the wire carries request topics here just like a
 * request tool's binding does.
 */
export const ResourceTemplateDefinitionSchema = z.object({
  /** RFC 6570 level-1 URI template (single `{var}` path segments), e.g. `fx://orders/{orderId}`. */
  uriTemplate: z.string().min(1),
  name: z.string().min(1),
  title: z.string().min(1).optional(),
  description: z.string().optional(),
  mimeType: z.string().optional(),
  /** Optional branding icons, surfaced on the built ResourceTemplate (SEP-973). */
  icons: z.array(IconSchema).optional(),
  /** Bridge-enforced deadline for a read/completion round-trip to the app. */
  timeoutMs: z.number().int().positive().max(120_000).optional(),
  /** Request/response topic an expansion read (`resources/read fx://orders/ORD-1`) dispatches to. */
  readTopic: z.string().min(1),
  /** Per-variable completion handlers; absence means the template offers no completions. */
  completions: z.array(ResourceTemplateCompletionSchema).optional(),
});
export type ResourceTemplateDefinition = z.infer<typeof ResourceTemplateDefinitionSchema>;

export const CapabilityRegistrationSchema = z.object({
  appId: z.string().min(1),
  instanceId: z.string().min(1),
  /** Human-readable app title, surfaced in tool metadata for multi-app resolution. */
  appTitle: z.string().optional(),
  tools: z.array(ToolDefinitionSchema),
  resources: z.array(ResourceDefinitionSchema),
  /**
   * Resource templates (optional — absence means none). Extending the bulk+idempotent
   * registration with an optional field is ordinary API design, not versioning; the
   * kernel forwards the whole registration verbatim, so templates reach the bridge in
   * kernel topology with no kernel change.
   */
  resourceTemplates: z.array(ResourceTemplateDefinitionSchema).optional(),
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
