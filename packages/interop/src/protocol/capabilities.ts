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
 * Whether a result type names a CHANNEL result — FDC3 spells those `"channel"` or
 * `"channel<contextType>"`: *"A channel may be requested by passing the string `"channel"`
 * or a channel that returns a specific type via the syntax `"channel<contextType>"`, e.g.
 * `"channel<fdc3.instrument>"`"* (`spec/fdc3/v2.2.3/website/docs/api/spec.md`).
 *
 * The syntax is load-bearing in two places: {@link resultTypeMatches} widens a bare
 * `"channel"` request onto typed declarations, and the platform reads the inner type out
 * (see {@link channelResultContextType}) to stamp it on every context a result channel
 * broadcasts, so a subscriber's typed `addContextListener` matches.
 */
export const isChannelResultType = (resultType: string): boolean =>
  resultType === 'channel' || (resultType.startsWith('channel<') && resultType.endsWith('>'));

/**
 * The `X` inside a `channel<X>` result type, or `undefined` for a bare `"channel"` (or any
 * non-channel type). A typed result channel is a promise about the contexts it carries, so
 * this is what the app-side host stamps on a published datum that has no `type` of its own —
 * the same "the binding owns the context type" rule the inbound dispatcher applies, applied
 * to the outbound stream.
 */
export const channelResultContextType = (resultType: string | undefined): string | undefined =>
  resultType !== undefined && isChannelResultType(resultType) && resultType !== 'channel'
    ? resultType.slice('channel<'.length, -1) || undefined
    : undefined;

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
 * **Channels are the one non-exact rule, and it is one-way.** *"If intent resolution to an
 * app returning a channel is requested without a specified context type, the desktop agent
 * MUST include both apps that are registered as returning a channel and those registered as
 * returning a channel with a specific type in the response"* (`api/ref/DesktopAgent.md`). So
 * a bare `"channel"` request widens onto `channel<anything>`; a `"channel<X>"` request does
 * NOT narrow back onto a bare `"channel"` declaration, because an app that only promised
 * "some channel" has not promised one carrying `X`. The conformance suite pins both halves:
 * `findIntent("sharedTestingIntent2", testContextY, "channel")` returns apps **E**
 * (`=> channel`) and **F** (`=> channel<testContextZ>`), while
 * `findIntent("sharedTestingIntent2", testContextY, "channel<testContextZ>")` returns **F**
 * alone (`api/conformance/Intents-Tests.md`).
 */
export const resultTypeMatches = (declared: string | undefined, requested: string | undefined): boolean => {
  if (requested === undefined || requested === '') return true;
  if (declared === requested) return true;
  return requested === 'channel' && declared !== undefined && isChannelResultType(declared);
};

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
     * {@link resultTypeMatches}).
     *
     * A CHANNEL result type (`channel`, `channel<fdc3.instrument>` — see
     * {@link isChannelResultType}) declares that a raise answers with a live stream rather
     * than a value, and is only honoured when the binding also carries
     * {@link ToolBindingSchema} `resultChannelId`: that field is the app's own bus channel,
     * so the declaration is checked against a channel the app demonstrably hosts instead of
     * being taken on trust.
     */
    resultType: z.string().min(1).optional(),
    /**
     * The app-hosted channel a `channel`/`channel<X>` result is served from — the same bus
     * channel id a channel-backed resource uses, and the same demand-driven producer
     * contract (0→1 starts, →0 stops). Present exactly when `resultType` names a channel:
     * the registry refuses a channel result type without it, and this field without one.
     *
     * It is what makes `channel<X>` VERIFIABLE at registration rather than a claim: the
     * bridge answers the `Channel` arm of `IntentResult` by minting a per-raise
     * PrivateChannel id over this channel, so a binding that names one is a binding whose
     * handler cannot fail to return a channel — the platform returns it, not the handler.
     */
    resultChannelId: z.string().min(1).optional(),
  }).refine((b) => isChannelResultType(b.resultType ?? '') === (b.resultChannelId !== undefined), {
    message:
      'a channel result type requires resultChannelId (the app-hosted channel it streams over), and resultChannelId requires a channel result type',
    path: ['resultChannelId'],
  }),
  z.object({
    type: z.literal('request'),
    /** Direct request/response topic the app is listening on. */
    topic: z.string().min(1),
  }),
]);
export type ToolBinding = z.infer<typeof ToolBindingSchema>;

/**
 * WHO may call a tool. These are the two members of MCP Apps' `McpUiToolMeta.visibility`: *"model":
 * Tool visible to and callable by the agent* and *"app": Tool callable by the app from this
 * server only* (`spec/mcp-apps/v2.0.3/specification/2026-01-26/apps.mdx`, *Resource Discovery*).
 * Mirrors `ToolVisibility` in Capabilities.cs.
 */
export const TOOL_VISIBILITY = ['model', 'app'] as const;
export type ToolVisibility = (typeof TOOL_VISIBILITY)[number];

/** A non-empty list drawn from `members`, each at most once — the shape of both vocabularies below. */
const uniqueSubsetOf = <T extends readonly [string, ...string[]]>(members: T) =>
  z
    .array(z.enum(members))
    .min(1)
    .refine((list) => new Set(list).size === list.length, { message: 'must not repeat a member' });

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
  /**
   * The `name` of a view in the SAME registration through which a front end that can render one
   * presents this tool's results. A name, not a URI, because the address is the serving
   * protocol's: MCP mints `ui://mcp-bridge/{appId}/{name}` in its projection, and an app never writes one.
   * The bridge refuses a tool whose view is not declared beside it.
   */
  view: z.string().regex(TOOL_NAME_PATTERN).optional(),
  /**
   * Who may call the tool. Omitted means both, which is the spec's default: *"`visibility`
   * defaults to `["model", "app"]` if omitted"*. Independent of `view`: an app-only tool is
   * typically a button INSIDE some view and needs no presentation of its own. The host
   * enforces it, and the bridge withholds app-only tools from clients that cannot render views.
   * An empty list is refused rather than read as the default, because it would describe a tool
   * nobody may call.
   */
  visibility: uniqueSubsetOf(TOOL_VISIBILITY).optional(),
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

/**
 * The browser capabilities a view may ask for: exactly the four members of the Stable spec's
 * `McpUiResourcePermissions`, each a Permission Policy feature. Our wire carries them as a list of
 * names; the MCP projection writes the spec's object-of-empty-objects (`{ camera: {} }`), so a
 * host sees the spec's shape. Advisory only: *"Apps SHOULD NOT assume permissions are granted;
 * use JS feature detection as fallback."* Mirrors `ViewPermissions` in Capabilities.cs.
 */
export const VIEW_PERMISSIONS = ['camera', 'microphone', 'geolocation', 'clipboardWrite'] as const;
export type ViewPermission = (typeof VIEW_PERMISSIONS)[number];

/**
 * The external origins a view needs, by CSP directive. Member names are the spec's own
 * (`McpUiResourceCsp`): they are CSP concepts, not MCP ones. Omitting the whole object means
 * none, and the host then applies the spec's restrictive default (`connect-src 'none'`).
 */
/** A CSP origin: any string with a non-blank character. Blank is refused, as the C# registry refuses it. */
const CspOrigin = z.string().regex(/\S/, 'a CSP origin must not be blank');

export const ViewCspSchema = z.object({
  /** fetch/XHR/WebSocket → `connect-src`. */
  connectDomains: z.array(CspOrigin).optional(),
  /** scripts, images, styles, fonts, media; wildcard subdomains allowed. */
  resourceDomains: z.array(CspOrigin).optional(),
  /** nested iframes → `frame-src` (absent = `'none'`). */
  frameDomains: z.array(CspOrigin).optional(),
  /** document base URIs → `base-uri` (absent = `'self'`). */
  baseUriDomains: z.array(CspOrigin).optional(),
});
export type ViewCsp = z.infer<typeof ViewCspSchema>;

/**
 * A renderable HTML view an app serves: the neutral half of MCP Apps (SEP-1865). The section
 * comment above `ViewDefinition` in Capabilities.cs is the long-form reasoning. In short:
 * - **Neutral:** that a capability has a presentation, served from a topic, under a stated
 *   content policy. Any UI-rendering front end needs that.
 * - **MCP's, added in its projection:** the `ui://` URI, `_meta.ui` and the
 *   `text/html;profile=mcp-app` profile.
 * - **No mime type** (the spec admits exactly one).
 * - **No `domain`** (its format is host-specific).
 * Reads are requests answered by the app on `readTopic` with a {@link ViewContentSchema}, the same
 * path a resource-template read takes, so both topologies work unchanged.
 */
export const ViewDefinitionSchema = z.object({
  /** Unique per registration; a path segment of the minted URI, hence the tool-name pattern. */
  name: z.string().regex(TOOL_NAME_PATTERN),
  title: z.string().min(1).optional(),
  description: z.string().optional(),
  /** Request/response topic a read dispatches to. The app answers with `{ html }`. */
  readTopic: z.string().min(1),
  /** Bridge-enforced deadline for one read round trip. */
  timeoutMs: z.number().int().positive().max(120_000).optional(),
  csp: ViewCspSchema.optional(),
  permissions: uniqueSubsetOf(VIEW_PERMISSIONS).optional(),
  /** Ask the host for a border and background; omitted lets the host decide. */
  prefersBorder: z.boolean().optional(),
});
export type ViewDefinition = z.infer<typeof ViewDefinitionSchema>;

/**
 * What the app receives on a view's `readTopic`: the view's name. The topic is already per-view;
 * the name lets one handler serve several views and gives a log line something to say. No
 * `ui://` URI, because that address belongs to the MCP projection and an app keyed on it would be
 * coupled to one front end.
 */
export const ViewReadRequestSchema = z.object({ name: z.string().min(1) });
export type ViewReadRequest = z.infer<typeof ViewReadRequestSchema>;

/**
 * An app's answer to a view read: one complete HTML5 document (*"Content MUST be valid HTML5
 * document"*). An object, not a bare string, so a second encoding (the spec also allows base64
 * `blob`) can arrive as an optional field rather than a new shape.
 */
export const ViewContentSchema = z.object({ html: z.string() });
export type ViewContent = z.infer<typeof ViewContentSchema>;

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
  /**
   * Renderable views (optional; absence means none). They are declared beside the tools rather
   * than inside one, because several tools may present through one view and an app-only tool
   * may have none.
   */
  views: z.array(ViewDefinitionSchema).optional(),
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
