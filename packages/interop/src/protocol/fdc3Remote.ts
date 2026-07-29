import { z } from 'zod';

/**
 * The kernel↔bridge remote-intent link: the CONTAINER as the asker.
 * Keep in sync with dotnet/src/Fdc3.Core/Protocol/RemoteIntentMessages.cs.
 *
 * FDC3 Desktop Agent Bridging is spoken on a WebSocket, by external Desktop Agents, to the
 * bridge. The container's own Desktop Agent — the kernel's interop broker — has no such socket:
 * it is the bridge's process-local twin, and it reaches the bridge the way everything else in
 * the container does, over the platform bus. These are the three requests it makes:
 *
 *   fdc3.remote.findIntent            — fan a findIntent out to every connected PEER agent
 *   fdc3.remote.findIntentsByContext  — the same, context-first
 *   fdc3.remote.raiseIntent           — raise at an app fronted by another agent
 *
 * Two things to notice, because they are where this stops being a copy of FDC3.
 *
 * **Peers only.** Discovery here deliberately excludes the container's own apps: the kernel
 * already holds the container registry and merges its own answer with this one (that is what
 * makes a container app's `fdc3.findIntent` see both worlds). Asking the bridge for container
 * apps as well would list every desk twice.
 *
 * **The two-phase raise collapses into one response.** On the FDC3 socket a raise answers twice
 * — `raiseIntentResponse` (the IntentResolution: who took it) then `raiseIntentResultResponse`
 * (the IntentResult). The platform bus is single-settling request/response, and its only
 * non-terminal frame, `invocation.progress`, is explicitly ADVISORY: it is dropped rather than
 * queued under back-pressure. An IntentResolution is load-bearing, so it must not ride an
 * advisory frame — hence one response carrying both. Recorded as a knowing deviation in
 * docs/FDC3-COVERAGE.md.
 */

/** Bus topic the FDC3 surface serves. Not an FDC3 concept — our fabric's addressing. */
export const Fdc3RemoteTopics = {
  /** Container → bridge remote-intent requests, discriminated by the payload `type`. */
  remote: 'platform/fdc3/remote',
} as const;

export const RemoteIntentMessageTypes = {
  findIntent: 'fdc3.remote.findIntent',
  findIntentsByContext: 'fdc3.remote.findIntentsByContext',
  raiseIntent: 'fdc3.remote.raiseIntent',
} as const;

/**
 * `api/common.schema.json#/$defs/ErrorMessages` — the `oneOf` over ChannelError | OpenError |
 * ResolveError | ResultError | BridgingError, which the spec's own generator flattens into
 * `bridging/BridgingTypes.ts#ResponseErrorDetail`.
 *
 * This link is not itself FDC3 bridging, but the fields below that MIRROR bridging fields carry
 * bridging's vocabulary: a container app is an FDC3 client and branches on the same literals a
 * remote agent does. Restated here rather than imported from the reference agent because that
 * agent is deliberately independent of everything in the container — see packages/fdc3-agent.
 *
 * The `ResponseToBridgeTimedOut` spelling is the WIRE VALUE; the spec's TypeScript names the key
 * `ResponseTimedOut`, and the bridging prose cites the key.
 */
export const Fdc3ResponseErrorDetailSchema = z.enum([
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
export type Fdc3ResponseErrorDetail = z.infer<typeof Fdc3ResponseErrorDetailSchema>;

/** Which FDC3 error space a failed remote raise's literal came from. */
export const RemoteRaisePhase = {
  /** No provider was ever resolved — a `ResolveError`. */
  resolution: 'resolution',
  /** A provider took the intent and then failed — a `ResultError`. */
  result: 'result',
} as const;
export type RemoteRaisePhase = (typeof RemoteRaisePhase)[keyof typeof RemoteRaisePhase];

// --- FDC3 shapes this link speaks -------------------------------------------
// Field names are verbatim from the vendored v2.2.3 API schemas
// (spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/api/api.schema.json). They are restated here
// rather than imported from @demo/fdc3-agent on purpose: that package is the INDEPENDENT
// reference agent, and the whole value of it is that it shares no code with the platform.

/** `api.schema.json#/definitions/AppIdentifier`. Required: ["appId"]. */
export const Fdc3AppIdentifierSchema = z.object({
  appId: z.string().min(1),
  instanceId: z.string().optional(),
  /** "The Desktop Agent that the app is available on. Used in Desktop Agent Bridging to identify the Desktop Agent to target." */
  desktopAgent: z.string().optional(),
});
export type Fdc3AppIdentifier = z.infer<typeof Fdc3AppIdentifierSchema>;

/** `api.schema.json#/definitions/DesktopAgentIdentifier`. Required: ["desktopAgent"]. */
export const Fdc3DesktopAgentIdentifierSchema = z.object({ desktopAgent: z.string().min(1) });
export type Fdc3DesktopAgentIdentifier = z.infer<typeof Fdc3DesktopAgentIdentifierSchema>;

/** An FDC3 context: loosely typed, with a mandatory string `type` (base context.schema.json). */
export const Fdc3ContextSchema = z.looseObject({ type: z.string().min(1) });
export type Fdc3Context = z.infer<typeof Fdc3ContextSchema>;

/** `api.schema.json#/definitions/AppMetadata` (the subset the bridge populates). Required: ["appId"]. */
export const Fdc3AppMetadataSchema = z.object({
  appId: z.string(),
  /** A live provider has one; a launchable latent does not, because it is not running. */
  instanceId: z.string().optional(),
  desktopAgent: z.string().optional(),
  title: z.string().optional(),
  description: z.string().optional(),
  resultType: z.string().optional(),
});
export type Fdc3AppMetadata = z.infer<typeof Fdc3AppMetadataSchema>;

/** `api.schema.json#/definitions/AppIntent`. Required: ["apps", "intent"]. */
export const Fdc3AppIntentSchema = z.object({
  intent: z.object({ name: z.string(), displayName: z.string().optional() }),
  apps: z.array(Fdc3AppMetadataSchema),
});
export type Fdc3AppIntent = z.infer<typeof Fdc3AppIntentSchema>;

/** `api.schema.json#/definitions/IntentResolution`. Required: ["intent", "source"]; `source.instanceId` MUST be set. */
export const Fdc3IntentResolutionSchema = z.object({
  intent: z.string(),
  source: Fdc3AppIdentifierSchema,
});
export type Fdc3IntentResolution = z.infer<typeof Fdc3IntentResolutionSchema>;

/**
 * `api.schema.json#/definitions/Channel` — required `["id", "type"]` with `type` one of
 * `["app", "private", "user"]`, and `additionalProperties: false`. A result channel is always
 * `private`: it is minted for one raise and handed to one holder, which is what a PrivateChannel
 * is for.
 */
export const Fdc3ChannelSchema = z.object({
  id: z.string().min(1),
  type: z.enum(['app', 'private', 'user']),
  displayMetadata: z
    .object({ name: z.string().optional(), color: z.string().optional(), glyph: z.string().optional() })
    .optional(),
});
export type Fdc3Channel = z.infer<typeof Fdc3ChannelSchema>;

/**
 * `api.schema.json#/definitions/IntentResult` — all three arms: `{ context }`, `{ channel }` and
 * `{}` (void). The arms are exclusive by schema, so at most one member is ever present.
 *
 * A `channel` here is a stream a REMOTE agent's handler created, relayed to the container. What
 * the container can do with it is the one asymmetry on this link and it is deliberate — see
 * docs/FDC3-COVERAGE.md, "a remote agent's result channel is relayed, not yet consumable".
 */
export const Fdc3IntentResultSchema = z.object({
  context: Fdc3ContextSchema.optional(),
  channel: Fdc3ChannelSchema.optional(),
});
export type Fdc3IntentResult = z.infer<typeof Fdc3IntentResultSchema>;

// --- requests ----------------------------------------------------------------

/**
 * Hop history for a chain of remote raises, oldest first. Bounded by the bridge's
 * `Fdc3:MaxRemoteHops`; a target already on the route is refused outright.
 *
 * Its limit is worth stating: a bridging frame's shape is fixed by the spec, so a route can never
 * be carried ACROSS the socket to a peer agent — adding a field to a conformant frame would break
 * every agent that validates one. It therefore bounds the chain THIS bridge can see. The cycle a
 * route cannot see (an app raising back at the agent whose raise it is currently handling) is
 * caught by bridge-internal in-flight state instead.
 */
export const RemoteRouteSchema = z.array(z.string()).optional();

export const RemoteFindIntentSchema = z.object({
  type: z.literal(RemoteIntentMessageTypes.findIntent),
  intent: z.string().min(1),
  context: Fdc3ContextSchema.optional(),
  resultType: z.string().optional(),
  route: RemoteRouteSchema,
});
export type RemoteFindIntent = z.infer<typeof RemoteFindIntentSchema>;

export const RemoteFindIntentsByContextSchema = z.object({
  type: z.literal(RemoteIntentMessageTypes.findIntentsByContext),
  context: Fdc3ContextSchema,
  resultType: z.string().optional(),
  route: RemoteRouteSchema,
});
export type RemoteFindIntentsByContext = z.infer<typeof RemoteFindIntentsByContextSchema>;

export const RemoteRaiseIntentSchema = z.object({
  type: z.literal(RemoteIntentMessageTypes.raiseIntent),
  intent: z.string().min(1),
  context: Fdc3ContextSchema,
  /**
   * The target. `desktopAgent` is what makes the raise remote: the bridge refuses one that names
   * no agent, or names the container's own, rather than sending it on a round trip back to where
   * it started.
   */
  app: Fdc3AppIdentifierSchema,
  /**
   * The container app doing the raising, as the kernel's broker learnt it from the runtime's
   * client identity. Not addressing — nothing is sent back to it — it is what lets the bridge
   * refuse the one cycle it can see: this app raising at an agent whose raise INTO it is still
   * being handled.
   */
  source: Fdc3AppIdentifierSchema.optional(),
  route: RemoteRouteSchema,
});
export type RemoteRaiseIntent = z.infer<typeof RemoteRaiseIntentSchema>;

// --- responses ---------------------------------------------------------------

/**
 * The spec's partial-result disclosure, as the container gets to see it:
 * `bridging/common.schema.json#/$defs/BridgeResponseSources` — "Array of DesktopAgentIdentifiers
 * for the sources that generated responses to the request… multiple values for responses that
 * were collated by the bridge" — plus the matching errorSources/errorDetails pair, which is
 * "ordered the same". A container app deserves it for the reason a remote agent does: "no apps"
 * and "we could not ask everyone" are different answers.
 *
 * Mirroring the trio means mirroring its vocabulary: `errorDetails` items are `ErrorMessages`,
 * one machine-readable verdict per error source, not a place for an explanation. The narrative
 * half of a failure reaches the container on a raise's own `errorDetail` (below) and the
 * bridge's log.
 */
const provenance = {
  sources: z.array(Fdc3DesktopAgentIdentifierSchema).optional(),
  errorSources: z.array(Fdc3DesktopAgentIdentifierSchema).optional(),
  errorDetails: z.array(Fdc3ResponseErrorDetailSchema).optional(),
};

/** An empty `apps` list is a normal answer, not an error: the kernel merges it with the container's own hits. */
export const RemoteFindIntentResponseSchema = z.object({
  appIntent: Fdc3AppIntentSchema,
  ...provenance,
});
export type RemoteFindIntentResponse = z.infer<typeof RemoteFindIntentResponseSchema>;

export const RemoteFindIntentsByContextResponseSchema = z.object({
  appIntents: z.array(Fdc3AppIntentSchema),
  ...provenance,
});
export type RemoteFindIntentsByContextResponse = z.infer<typeof RemoteFindIntentsByContextResponseSchema>;

/**
 * Both phases of the raise, or the failure — see the collapse note at the top of this file.
 *
 * A failure carries the FDC3 error LITERAL (`ResolveError`/`ResultError`) rather than being
 * flattened into a bus error, because that literal is what an FDC3 caller branches on; losing it
 * here would make the container app the only FDC3 client in the system that cannot tell
 * `NoAppsFound` from `IntentHandlerRejected`.
 *
 * `errorDetail` is the one free-text field on this link, and deliberately so: an FDC3 bridging
 * frame has nowhere to put "why" (both of its error fields are the closed vocabulary), but the
 * shape of THIS message is ours, and an explanation next to the literal is worth more to a desk
 * developer than an explanation smuggled into it. Prose here, literal in `error` — the same
 * split the bridge makes on a socket, where the prose half goes to its log instead.
 */
export const RemoteRaiseIntentResponseSchema = z.object({
  resolution: Fdc3IntentResolutionSchema.optional(),
  result: Fdc3IntentResultSchema.optional(),
  error: Fdc3ResponseErrorDetailSchema.optional(),
  errorDetail: z.string().optional(),
  errorPhase: z.enum([RemoteRaisePhase.resolution, RemoteRaisePhase.result]).optional(),
  /** The agent that answered (or was blamed) — provenance, same as the discovery trio. */
  source: Fdc3DesktopAgentIdentifierSchema.optional(),
});
export type RemoteRaiseIntentResponse = z.infer<typeof RemoteRaiseIntentResponseSchema>;
