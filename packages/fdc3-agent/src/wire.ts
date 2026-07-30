import { z } from 'zod';

/**
 * FDC3 Desktop Agent Bridging wire shapes — the TypeScript mirror of the C# records in
 * dotnet/src/Fdc3.Core/Protocol/*.cs, and the independent second implementation the house
 * wire-discipline rule asks for. This is what makes the golden-JSON parity tests bite for
 * this protocol: if the C# codec and these zod schemas drift, one of the two suites fails.
 *
 * Every field name is quoted verbatim from the vendored v2.2.3 schemas
 * (spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/{api,bridging}/). A reader who knows FDC3
 * recognises everything — no parallel vocabulary. Keep in sync with:
 *   - BridgingEnvelopes.cs (envelopes + metas)
 *   - BridgingIdentity.cs  (AppIdentifier, DesktopAgentIdentifier, BridgingError)
 *   - IntentApiTypes.cs     (AppIntent, IntentMetadata, AppMetadata, IntentResolution,
 *                            IntentResult, Channel, ResolveError, ResultError)
 *   - IntentMessages.cs     (findIntent / findIntentsByContext / raiseIntent payloads)
 *   - PrivateChannelMessages.cs (the PrivateChannel.* exchanges a result channel carries)
 */

// --- message type literals ---------------------------------------------------

export const IntentMessageTypes = {
  findIntentRequest: 'findIntentRequest',
  findIntentsByContextRequest: 'findIntentsByContextRequest',
  raiseIntentRequest: 'raiseIntentRequest',
  findIntentResponse: 'findIntentResponse',
  findIntentsByContextResponse: 'findIntentsByContextResponse',
  raiseIntentResponse: 'raiseIntentResponse',
  raiseIntentResultResponse: 'raiseIntentResultResponse',
} as const;

export const ConnectionStepTypes = {
  hello: 'hello',
  handshake: 'handshake',
  authenticationFailed: 'authenticationFailed',
  connectedAgentsUpdate: 'connectedAgentsUpdate',
} as const;

/** api.schema.json#/definitions/ResolveError — verbatim, complete. */
export const ResolveError = {
  DesktopAgentNotFound: 'DesktopAgentNotFound',
  IntentDeliveryFailed: 'IntentDeliveryFailed',
  MalformedContext: 'MalformedContext',
  NoAppsFound: 'NoAppsFound',
  ResolverTimeout: 'ResolverTimeout',
  ResolverUnavailable: 'ResolverUnavailable',
  TargetAppUnavailable: 'TargetAppUnavailable',
  TargetInstanceUnavailable: 'TargetInstanceUnavailable',
  UserCancelledResolution: 'UserCancelledResolution',
  ApiTimeout: 'ApiTimeout',
  InvalidArguments: 'InvalidArguments',
  IntentListenerConflict: 'IntentListenerConflict',
} as const;

/** api.schema.json#/definitions/ResultError — verbatim, complete. */
export const ResultError = {
  IntentHandlerRejected: 'IntentHandlerRejected',
  NoResultReturned: 'NoResultReturned',
  ApiTimeout: 'ApiTimeout',
} as const;

/**
 * api.schema.json#/definitions/BridgingError — verbatim, complete.
 *
 * `ResponseToBridgeTimedOut` is the WIRE VALUE. The spec's own binding names the key
 * differently (`ResponseTimedOut = 'ResponseToBridgeTimedOut'`, agent-bridging/spec.md) and the
 * bridging prose in ref/findIntent.md and ref/raiseIntent.md cites the key, so transcribing
 * from the prose puts a string on the wire that no schema admits.
 */
export const BridgingError = {
  AgentDisconnected: 'AgentDisconnected',
  NotConnectedToBridge: 'NotConnectedToBridge',
  ResponseToBridgeTimedOut: 'ResponseToBridgeTimedOut',
  MalformedMessage: 'MalformedMessage',
} as const;

/**
 * `api/common.schema.json#/$defs/ErrorMessages` — the `oneOf` over ChannelError | OpenError |
 * ResolveError | ResultError | BridgingError, which the spec's own generator flattens into the
 * closed union `bridging/BridgingTypes.ts#ResponseErrorDetail`. Reproduced here in the same
 * order, from the same source.
 *
 * This agent shares NO code with the bridge, so validating against this union is the repo's
 * independent evidence that what the bridge writes into `payload.error` and `meta.errorDetails`
 * is really schema-legal — not merely consistent with a C# type that could be wrong in the same
 * way. Keeping it permissive (`z.string()`) is what let the bridge emit prose there unnoticed;
 * a reference agent that accepts anything is not evidence of anything.
 */
export const ResponseErrorDetailSchema = z.enum([
  // ChannelError
  'AccessDenied',
  'CreationFailed',
  'MalformedContext',
  'NoChannelFound',
  'ApiTimeout',
  'InvalidArguments',
  // OpenError
  'AppNotFound',
  'AppTimeout',
  'DesktopAgentNotFound',
  'ErrorOnLaunch',
  'ResolverUnavailable',
  // ResolveError
  'IntentDeliveryFailed',
  'NoAppsFound',
  'ResolverTimeout',
  'TargetAppUnavailable',
  'TargetInstanceUnavailable',
  'UserCancelledResolution',
  'IntentListenerConflict',
  // ResultError
  'IntentHandlerRejected',
  'NoResultReturned',
  // BridgingError
  'AgentDisconnected',
  'NotConnectedToBridge',
  'ResponseToBridgeTimedOut',
  'MalformedMessage',
]);
export type ResponseErrorDetail = z.infer<typeof ResponseErrorDetailSchema>;

// --- identity (BridgingIdentity.cs) ------------------------------------------

/** api.schema.json#/definitions/AppIdentifier. Required: ["appId"]. */
export const AppIdentifierSchema = z.object({
  appId: z.string().min(1),
  instanceId: z.string().optional(),
  desktopAgent: z.string().optional(),
});
export type AppIdentifier = z.infer<typeof AppIdentifierSchema>;

/** api.schema.json#/definitions/DesktopAgentIdentifier. Required: ["desktopAgent"]. */
export const DesktopAgentIdentifierSchema = z.object({
  desktopAgent: z.string().min(1),
});

// --- api types (IntentApiTypes.cs) -------------------------------------------

/** An FDC3 context: loosely typed, but with a mandatory string `type` (context.schema.json). */
export const ContextSchema = z.looseObject({ type: z.string().min(1) });
export type Context = z.infer<typeof ContextSchema>;

/** api.schema.json#/definitions/IntentMetadata. Required: ["name"]. */
export const IntentMetadataSchema = z.object({
  name: z.string(),
  displayName: z.string().optional(),
});

/** api.schema.json#/definitions/AppMetadata (the subset the bridge populates). Required: ["appId"]. */
export const AppMetadataSchema = z.object({
  appId: z.string(),
  instanceId: z.string().optional(),
  desktopAgent: z.string().optional(),
  title: z.string().optional(),
  description: z.string().optional(),
  resultType: z.string().optional(),
});
export type AppMetadata = z.infer<typeof AppMetadataSchema>;

/** api.schema.json#/definitions/AppIntent. Required: ["apps", "intent"]. */
export const AppIntentSchema = z.object({
  intent: IntentMetadataSchema,
  apps: z.array(AppMetadataSchema),
});
export type AppIntent = z.infer<typeof AppIntentSchema>;

/** api.schema.json#/definitions/IntentResolution. Required: ["intent", "source"]; source.instanceId MUST be set. */
export const IntentResolutionSchema = z.object({
  intent: z.string(),
  source: AppIdentifierSchema,
});
export type IntentResolution = z.infer<typeof IntentResolutionSchema>;

/**
 * api.schema.json#/definitions/Channel — required `["id", "type"]`, `type` one of
 * `["app", "private", "user"]`, and `additionalProperties: false`.
 *
 * The closed shape is the reason a channel is usable at all across a bridge: it travels as an id
 * and nothing else, so both agents must resolve that id through the bridge rather than through
 * anything carried on the frame. `strictObject` here rather than a loose one on purpose — this
 * schema's job in the parity suite is to fail if the C# record ever grows a field the spec has
 * closed off.
 */
export const ChannelSchema = z.strictObject({
  id: z.string().min(1),
  type: z.enum(['app', 'private', 'user']),
  displayMetadata: z
    .object({ name: z.string().optional(), color: z.string().optional(), glyph: z.string().optional() })
    .optional(),
});
export type Channel = z.infer<typeof ChannelSchema>;

/**
 * api.schema.json#/definitions/IntentResult — all three arms: `{ context }`, `{ channel }`, and
 * `{}` (void). Modelled as one object with two optional members because the arms are exclusive by
 * schema (each is `additionalProperties: false`), so at most one is ever present on the wire.
 *
 * The result context is deliberately LENIENT (any object, `type` not required) where the input
 * ContextSchema is strict: a container app's intent result is its own structured domain output,
 * and this bridge delivers it as-is rather than forcing every desk to reshape its output into a
 * formally-typed FDC3 context — which keeps "raising at a container app needs no app change"
 * true for the result leg too. Recorded in docs/FDC3-COVERAGE.md.
 */
export const IntentResultSchema = z.object({
  context: z.record(z.string(), z.unknown()).optional(),
  channel: ChannelSchema.optional(),
});
export type IntentResult = z.infer<typeof IntentResultSchema>;

// --- PrivateChannel exchanges (PrivateChannelMessages.cs) --------------------
// The traffic a result channel carries once it has crossed a socket. All four are "Request only"
// exchanges — fire and forget, no response (agent-bridging/spec.md, "Individual message
// exchanges") — which is why nothing below has a response schema.

export const PrivateChannelMessageTypes = {
  broadcast: 'PrivateChannel.broadcast',
  onAddContextListener: 'PrivateChannel.onAddContextListener',
  onUnsubscribe: 'PrivateChannel.onUnsubscribe',
  onDisconnect: 'PrivateChannel.onDisconnect',
} as const;

/**
 * privateChannelBroadcastAgentRequest payload. Required: `["channelId", "context"]`.
 *
 * `.strict()`, and that is the point rather than tidiness: the schema closes this payload with
 * `"additionalProperties": false`, so an extra key is a conformance fault — and a permissive
 * `z.object` silently STRIPS one, which is exactly how a stray `type` inside this payload survived
 * unnoticed on the bridge side. A reference client that quietly launders a malformed frame is not
 * evidence of anything, so this one rejects.
 */
export const PrivateChannelBroadcastPayloadSchema = z
  .object({
    channelId: z.string().min(1),
    context: ContextSchema,
  })
  .strict();

/**
 * The payload shared by `PrivateChannel.onAddContextListener` and `PrivateChannel.onUnsubscribe`:
 * required `["channelId", "contextType"]`, `contextType` a `oneOf [string, null]` — "Should be
 * null for an untyped listener."
 *
 * Required AND nullable, which is not the same as optional: an untyped listener must send an
 * explicit `null`, so `.nullable()` without `.optional()` is the faithful transcription and a
 * frame that omits the member fails here.
 */
export const PrivateChannelListenerPayloadSchema = z.object({
  channelId: z.string().min(1),
  contextType: z.string().nullable(),
});

/** privateChannelOnDisconnectAgentRequest payload. Required: `["channelId"]` — its only member. */
export const PrivateChannelDisconnectPayloadSchema = z.object({
  channelId: z.string().min(1),
});

// --- envelope metas (BridgingEnvelopes.cs) -----------------------------------

/** agentRequest.schema.json#/$defs/AgentRequestMeta. Required: ["requestUuid", "timestamp"]. */
export const AgentRequestMetaSchema = z.object({
  requestUuid: z.string(),
  timestamp: z.string(),
  source: z.unknown().optional(),
  destination: z.unknown().optional(),
});

/** bridgeResponse.schema.json#/$defs/BridgeResponseMeta — adds the collation trio. */
export const BridgeResponseMetaSchema = z.object({
  requestUuid: z.string(),
  responseUuid: z.string(),
  timestamp: z.string(),
  sources: z.array(DesktopAgentIdentifierSchema).optional(),
  errorSources: z.array(DesktopAgentIdentifierSchema).optional(),
  errorDetails: z.array(ResponseErrorDetailSchema).optional(),
});

/** bridgeErrorResponse.schema.json#/$defs/BridgeErrorResponseMeta — total-failure shape. */
export const BridgeErrorResponseMetaSchema = z.object({
  requestUuid: z.string(),
  responseUuid: z.string(),
  timestamp: z.string(),
  errorSources: z.array(DesktopAgentIdentifierSchema),
  errorDetails: z.array(ResponseErrorDetailSchema),
});

// --- request payloads (IntentMessages.cs) ------------------------------------

export const FindIntentRequestPayloadSchema = z.object({
  intent: z.string(),
  context: ContextSchema.optional(),
  resultType: z.string().optional(),
});

export const FindIntentsByContextRequestPayloadSchema = z.object({
  context: ContextSchema,
  resultType: z.string().optional(),
});

/** raiseIntentAgentRequest payload: `app` REQUIRED (bridged raises are pre-targeted). */
export const RaiseIntentRequestPayloadSchema = z.object({
  intent: z.string(),
  context: ContextSchema,
  app: AppIdentifierSchema,
});

// --- response payloads (IntentMessages.cs) -----------------------------------

export const FindIntentSuccessResponsePayloadSchema = z.object({ appIntent: AppIntentSchema });
export const FindIntentsByContextSuccessResponsePayloadSchema = z.object({ appIntents: z.array(AppIntentSchema) });
export const RaiseIntentSuccessResponsePayloadSchema = z.object({ intentResolution: IntentResolutionSchema });
export const RaiseIntentResultSuccessResponsePayloadSchema = z.object({ intentResult: IntentResultSchema });

/** The error payload of any error response, both directions: `{ error }`. */
export const ErrorResponsePayloadSchema = z.object({ error: ResponseErrorDetailSchema });

// --- envelopes ---------------------------------------------------------------

/** A request from an agent to the bridge: `{ type, payload, meta }`. */
export const AgentRequestMessageSchema = z.object({
  type: z.string(),
  payload: z.record(z.string(), z.unknown()),
  meta: AgentRequestMetaSchema,
});

/** A bridge response to the originating agent (success). */
export const BridgeResponseMessageSchema = z.object({
  type: z.string(),
  payload: z.record(z.string(), z.unknown()),
  meta: BridgeResponseMetaSchema,
});

/** A bridge error response. Same `type` as the success message; error payload + meta. */
export const BridgeErrorResponseMessageSchema = z.object({
  type: z.string(),
  payload: ErrorResponsePayloadSchema,
  meta: BridgeErrorResponseMetaSchema,
});

// --- connection messages (enough for the reference agent to handshake) -------

export const HelloMessageSchema = z.object({
  type: z.literal(ConnectionStepTypes.hello),
  payload: z.object({
    desktopAgentBridgeVersion: z.string(),
    supportedFDC3Versions: z.array(z.string()),
    authRequired: z.boolean(),
    authToken: z.string().optional(),
  }),
  meta: z.object({ timestamp: z.string() }),
});

export const ConnectedAgentsUpdateMessageSchema = z.object({
  type: z.literal(ConnectionStepTypes.connectedAgentsUpdate),
  payload: z.object({
    addAgent: z.string().optional(),
    removeAgent: z.string().optional(),
    allAgents: z.array(z.unknown()),
    channelsState: z.unknown().optional(),
  }),
  meta: z.object({ requestUuid: z.string(), responseUuid: z.string(), timestamp: z.string() }),
});

export const AuthenticationFailedMessageSchema = z.object({
  type: z.literal(ConnectionStepTypes.authenticationFailed),
  payload: z.object({ message: z.string() }),
  meta: z.object({ requestUuid: z.string(), responseUuid: z.string(), timestamp: z.string() }),
});
