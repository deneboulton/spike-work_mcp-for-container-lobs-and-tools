import { z } from 'zod';

/**
 * Wire contracts for MCP capability registration. These are what travels over
 * `platform/control` — the ergonomic registration API lives in @platform/platform.
 * Keep in sync with dotnet/src/Platform.Core/Protocol/Capabilities.cs.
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

/**
 * Whether a declared result type names a CHANNEL result — FDC3 spells those `"channel"`
 * or `"channel<contextType>"`: *"A channel may be requested by passing the string
 * `"channel"` or a channel that returns a specific type via the syntax
 * `"channel<contextType>"`, e.g. `"channel<fdc3.instrument>"`"*
 * (`spec/fdc3/v2.2.3/website/docs/api/spec.md`).
 *
 * This platform answers the `Channel` arm of `IntentResult` as unsupported, so a binding
 * may not declare one: a handler here returns a context or nothing, never a channel. The
 * check exists so that an app team is refused at registration — the alternative, accepting
 * the declaration and then never matching it, would leave a desk believing it is
 * discoverable when it is not.
 */
export const isChannelResultType = (resultType: string): boolean =>
  resultType === 'channel' || resultType.startsWith('channel<');

/**
 * Does an app whose intent binding declares `declared` satisfy a `findIntent` asking for
 * `requested`? The spec's filter is a MUST — *"An optional input context object and/or
 * `resultType` argument may be specified, which the resolver MUST use to filter the
 * returned applications such that each supports the specified input and result types"*
 * (`api/ref/DesktopAgent.md`) — and the conformance suite pins it to an exact type name:
 * `findIntent("cTestingIntent", testContextX, "testContextZ")` returns *only* the app whose
 * listener is written `cTestingIntent(testContextX) => testContextZ`
 * (`api/conformance/Intents-Tests.md`).
 *
 * An app that declared NOTHING never matches a result-typed query. That is the same
 * conformance table's answer — app **G**, registered `sharedTestingIntent2(testContextY)`
 * with no result, is excluded from every result-typed search of that intent — and it is
 * the honest one here too: silence is "we do not know what this returns", and a caller who
 * asked for a chart back should not be handed an app that may never produce one.
 *
 * The one non-exact rule the spec defines is for channels — a request for `"channel"` MUST
 * also match apps registered as returning `channel<someType>`. It is deliberately absent
 * here because {@link isChannelResultType} makes a channel declaration unregisterable, so
 * the widening would have no declaration to widen onto. It becomes reachable, and required,
 * the day the `Channel` result arm ships.
 */
export const resultTypeMatches = (declared: string | undefined, requested: string | undefined): boolean =>
  requested === undefined || requested === '' ? true : declared === requested;

export const ToolBindingSchema = z.discriminatedUnion('type', [
  z.object({
    type: z.literal('intent'),
    /** Intent name; the bridge raises this intent with the tool arguments as context. */
    intent: z.string().min(1),
    /** Context type stamped onto the payload (FDC3-style `type` discriminator). */
    contextType: z.string().min(1),
    /**
     * What a raise of this intent RETURNS, as an FDC3 result type — *"The type of output
     * returned for any intent specified during resolution"* (`api.schema.json`). It rides
     * the BINDING rather than the tool because it is the FDC3 half of the contract, beside
     * the `intent` and input `contextType` it completes; a request-bound tool has no
     * `AppMetadata` to surface it on and no `findIntent` to be filtered by.
     *
     * Optional, and its absence is meaningful: an app that does not declare one is excluded
     * from result-typed discovery rather than assumed to match (see
     * {@link resultTypeMatches}). Channel result types are refused — see
     * {@link isChannelResultType}.
     */
    resultType: z
      .string()
      .min(1)
      .refine((t) => !isChannelResultType(t), {
        message: 'channel result types are not supported (the Channel arm of IntentResult is unimplemented)',
      })
      .optional(),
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
