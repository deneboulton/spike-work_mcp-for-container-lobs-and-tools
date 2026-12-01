import { z } from 'zod';
import { IconSchema } from './capabilities.js';

/**
 * Kernel-topology wire contracts.
 * Keep in sync with dotnet/src/Platform.Core/Protocol/KernelMessages.cs.
 *
 * In the kernel topology the app-facing protocol (`platform/control`,
 * `platform/intents/*`, `platform/channels/*`) is UNCHANGED — apps only ever see
 * the platform API. What changes is who sits behind it: the kernel answers on
 * `platform/control` instead of the bridge, and three new topics carry the
 * container-internal plumbing:
 *
 *   platform/kernel/bridge   — the single kernel↔bridge control link. The kernel
 *                              forwards apps' register/heartbeat/unregister messages
 *                              here (same message types, delegated identity); the
 *                              bridge announces bridge.hello / bridge.resync here;
 *                              the kernel pushes `kernel.registry` (launchable apps).
 *   platform/kernel/ingress  — validated entry point for satellite .NET apps (the
 *                              MCP bridge is one). Requests carry an Invocation; the
 *                              kernel checks the caller's credentials, then hands the
 *                              invocation to the Interop Router for delivery.
 *   platform/router/route    — kernel → Interop Router delivery requests
 *                              (post-validation).
 *   platform/kernel/query    — questions for the provider, role-only: the router asks
 *                              the kernel (the registration authority) which live
 *                              instances handle an intent, rather than keeping its own
 *                              shadow registry; it also reports launches and manages
 *                              API keys here, and the bridge verifies a presented key.
 *
 * Data-plane traffic (channel data, snapshots, listener counts) has no topic here: it never
 * passes the kernel's control plane. On the bus plane it is point-to-point between app and
 * bridge on `platform/channels/<id>`. Under OpenFin's native plane a stream is a
 * PrivateChannel, and the runtime runs its provider inside the kernel's interop broker, so
 * there every datum crosses the kernel window (not its code) on the way to the router.
 */

export const KernelTopics = {
  /** Kernel↔bridge control link (forwarded registrations, hello/resync, registry push). */
  kernelBridge: 'platform/kernel/bridge',
  /** Validated satellite ingress (the bridge submits invocations here). */
  kernelIngress: 'platform/kernel/ingress',
  /** Kernel → Interop Router delivery requests. */
  routerRoute: 'platform/router/route',
  /** Liveness queries answered by the kernel. */
  kernelQuery: 'platform/kernel/query',
} as const;

/** Address a specific app (and optionally a specific instance of it). */
export const InvocationTargetSchema = z.object({
  appId: z.string().min(1),
  instanceId: z.string().min(1).optional(),
});
export type InvocationTarget = z.infer<typeof InvocationTargetSchema>;

/**
 * What a satellite wants executed inside the container — the ingress equivalent of a
 * tool binding. `payload` is the tool arguments (context body for intents, request
 * body for request bindings); the router stamps FDC3 context `type` for intents.
 */
export const InvocationSchema = z.discriminatedUnion('type', [
  z.object({
    type: z.literal('intent'),
    intent: z.string().min(1),
    contextType: z.string().min(1),
    payload: z.unknown(),
    target: InvocationTargetSchema.optional(),
    timeoutMs: z.number().int().positive().optional(),
  }),
  z.object({
    type: z.literal('request'),
    topic: z.string().min(1),
    payload: z.unknown(),
    target: InvocationTargetSchema.optional(),
    timeoutMs: z.number().int().positive().optional(),
  }),
]);
export type Invocation = z.infer<typeof InvocationSchema>;

/**
 * Request payload on `platform/kernel/ingress`. The response envelope carries the
 * handler's result verbatim (correlated request/response, same as a direct raise) —
 * going through the kernel adds validation and routing, never a different contract.
 *
 * Note there is deliberately NO api-key field on the wire. In production, ingress
 * credentials ride the transport/session (the kernel knows which satellite connection
 * a message arrived on), not the message body — a key in every payload would be
 * logged, replayed, and eventually copy-pasted somewhere it shouldn't be. The demo
 * stubs the check entirely (see IngressGate).
 */
export const KernelIngressSchema = z.object({
  type: z.literal('kernel.ingress'),
  invocation: InvocationSchema,
});
export type KernelIngress = z.infer<typeof KernelIngressSchema>;

/** Request payload on `platform/router/route`: a validated invocation to deliver. */
export const RouterRouteSchema = z.object({
  type: z.literal('router.route'),
  invocation: InvocationSchema,
});
export type RouterRoute = z.infer<typeof RouterRouteSchema>;

/** Payload `type` discriminator of an interim progress update. */
export const INVOCATION_PROGRESS_TYPE = 'invocation.progress';

/**
 * Interim progress for an in-flight invocation — the "upstream hop narration" of a
 * multi-second call (launch-on-intent is the showcase: "launching fx-sales… waiting
 * for live registration… raising intent…"). It rides a {@link MessageKind.Progress}
 * envelope correlated to the invocation's request id, flowing router → kernel → bridge
 * back along the SAME ingress correlation the eventual response takes, but without
 * settling it. The fields map straight onto MCP's `notifications/progress`
 * (`progress`, `total?`, `message?`).
 *
 * Progress is deliberately ADVISORY, never load-bearing: emitters bound and throttle
 * it (see ProgressReporter), the bus drops it rather than queueing under back-pressure,
 * and a client that sent no `progressToken` gets no narration because the bridge simply
 * never relays it. It rides its own non-terminal envelope kind, emitted and relayed only
 * by the router/kernel/bridge.
 */
export const InvocationProgressSchema = z.object({
  type: z.literal(INVOCATION_PROGRESS_TYPE),
  /** Monotonically increasing progress counter (MCP requires it strictly increase). */
  progress: z.number(),
  /** Optional known total; omitted for open-ended narration. */
  total: z.number().optional(),
  /** Human-readable stage description, e.g. "launching fx-sales…". */
  message: z.string().optional(),
});
export type InvocationProgress = z.infer<typeof InvocationProgressSchema>;

/** Request on `platform/kernel/query`: which live instances handle this intent? */
export const KernelQueryHandlersSchema = z.object({
  type: z.literal('kernel.query.handlers'),
  intent: z.string().min(1),
});
export type KernelQueryHandlers = z.infer<typeof KernelQueryHandlersSchema>;

export const KernelQueryHandlersResponseSchema = z.object({
  handlers: z.array(z.object({ appId: z.string(), instanceId: z.string() })),
});
export type KernelQueryHandlersResponse = z.infer<typeof KernelQueryHandlersResponseSchema>;

/**
 * Request on `platform/kernel/query`: the bus key the provider issued at start, so the router
 * window can show it to the operator who configures the bridge (`Bridge:BusKey`). Safe to answer
 * on this topic only because, under the container, the bus hub admits `platform/kernel/query` to
 * platform roles alone; on the dev WebSocket hub there is no key to give.
 */
export const KernelQueryBusKeySchema = z.object({
  type: z.literal('kernel.query.busKey'),
});
export type KernelQueryBusKey = z.infer<typeof KernelQueryBusKeySchema>;

export const KernelQueryBusKeyResponseSchema = z.object({
  key: z.string().min(1),
});
export type KernelQueryBusKeyResponse = z.infer<typeof KernelQueryBusKeyResponseSchema>;

/**
 * Request on `platform/kernel/query`: the Interop Router is about to create a window named `name`
 * for `appId` under its own application. Sent BEFORE the window exists, so the kernel's launch
 * ledger already vouches for the name when the window first connects. Accepted only from the router
 * role; recorded under the reporter's attested uuid; refused if a live connection already holds the
 * name; never replaces an existing entry. Role-only on the container bus.
 */
export const KernelQueryLaunchSchema = z.object({
  type: z.literal('kernel.query.launch'),
  name: z.string().min(1),
  appId: z.string().min(1),
  /** Generated by the router per launch; an abort names it, and removes only what it created. */
  launchId: z.string().min(1),
});
export type KernelQueryLaunch = z.infer<typeof KernelQueryLaunchSchema>;

/**
 * Request on `platform/kernel/query`: the launch `launchId` reported for `name` did not happen.
 * Removes the ledger entry only if that launch created it, so a failed relaunch beside a live
 * window leaves the live window's entry alone.
 */
export const KernelQueryLaunchAbortedSchema = z.object({
  type: z.literal('kernel.query.launchAborted'),
  name: z.string().min(1),
  launchId: z.string().min(1),
});
export type KernelQueryLaunchAborted = z.infer<typeof KernelQueryLaunchAbortedSchema>;

/**
 * Answer to either launch report: whether the ledger now holds the name. `false` for an aborted
 * launch, and for a report the kernel could not bind to a container identity (an unattested plane:
 * nothing there is ever judged by the ledger).
 */
export const KernelQueryLaunchResponseSchema = z.object({
  recorded: z.boolean(),
});
export type KernelQueryLaunchResponse = z.infer<typeof KernelQueryLaunchResponseSchema>;

// ---------------------------------------------------------------------------------------------
// User-issued API keys for the bridge's `/mcp` endpoint.
//
// The provider (the kernel window) is the authority: it mints keys, stores only their SHA-256, and
// answers whether a presented hash belongs to a live key. The bridge never holds the key list; it
// hashes what a client presented and asks. Two of these messages cross the language boundary —
// verify (bridge → provider) and the revocation push (provider → bridge) — and are twinned in
// dotnet/src/Platform.Core/Protocol/KernelMessages.cs. Create, list and revoke are spoken only
// between the router window and the provider, so they are TypeScript-only, like the bus key.
//
// Who may send which is decided by the container bus hub's policy (`busPolicy.ts`): verify only
// from the bridge role, the other three only from the router role.
// ---------------------------------------------------------------------------------------------

/**
 * What a key may do on `/mcp`. `read` sees and calls only tools whose annotations say
 * `readOnlyHint: true`, and reads resources; `read-write` may call every tool. The scope is only as
 * strict as the apps' own annotations, which is stated wherever it is shown to a person.
 */
export const ApiKeyScopeSchema = z.enum(['read', 'read-write']);
export type ApiKeyScope = z.infer<typeof ApiKeyScopeSchema>;

/** A key's public id: 8 lower-case hex characters, independent of the secret. */
export const ApiKeyIdSchema = z.string().regex(/^[0-9a-f]{8}$/);

/** A SHA-256 digest as the wire carries it: 64 lower-case hex characters. */
export const Sha256HexSchema = z.string().regex(/^[0-9a-f]{64}$/);

/** The label a person gives a key so they can tell it apart in the list (shown, never secret). */
export const ApiKeyLabelSchema = z.string().trim().min(1).max(64);

/**
 * Request on `platform/kernel/query`, bridge role only: is this the hash of a live key? The bridge
 * sends the hash, never the key, so the secret a client presented does not travel past the
 * process it was presented to.
 */
export const KernelQueryApiKeyVerifySchema = z.object({
  type: z.literal('kernel.query.apiKeyVerify'),
  sha256: Sha256HexSchema,
});
export type KernelQueryApiKeyVerify = z.infer<typeof KernelQueryApiKeyVerifySchema>;

/** The provider's verdict. A refusal says nothing else: no reason, so no oracle. */
export const KernelQueryApiKeyVerifyResponseSchema = z.discriminatedUnion('valid', [
  z.object({ valid: z.literal(true), keyId: ApiKeyIdSchema, label: z.string(), scope: ApiKeyScopeSchema }),
  z.object({ valid: z.literal(false) }),
]);
export type KernelQueryApiKeyVerifyResponse = z.infer<typeof KernelQueryApiKeyVerifyResponseSchema>;

/** Request on `platform/kernel/query`, router role only: mint a key. */
export const KernelQueryApiKeyCreateSchema = z.object({
  type: z.literal('kernel.query.apiKeyCreate'),
  label: ApiKeyLabelSchema,
  scope: ApiKeyScopeSchema,
});
export type KernelQueryApiKeyCreate = z.infer<typeof KernelQueryApiKeyCreateSchema>;

/** The one and only time the full key exists outside the client it is pasted into. */
export const KernelQueryApiKeyCreateResponseSchema = z.object({
  keyId: ApiKeyIdSchema,
  key: z.string().min(1),
});
export type KernelQueryApiKeyCreateResponse = z.infer<typeof KernelQueryApiKeyCreateResponseSchema>;

/** Request on `platform/kernel/query`, router role only: the keys, for the router window's list. */
export const KernelQueryApiKeyListSchema = z.object({
  type: z.literal('kernel.query.apiKeyList'),
});
export type KernelQueryApiKeyList = z.infer<typeof KernelQueryApiKeyListSchema>;

/** One listed key. No hash: the list is for a person, and a hash is no use to one. Times are epoch ms. */
export const ApiKeySummarySchema = z.object({
  keyId: ApiKeyIdSchema,
  label: z.string(),
  scope: ApiKeyScopeSchema,
  createdAt: z.number(),
  lastUsedAt: z.number().optional(),
});
export type ApiKeySummary = z.infer<typeof ApiKeySummarySchema>;

export const KernelQueryApiKeyListResponseSchema = z.object({
  keys: z.array(ApiKeySummarySchema),
});
export type KernelQueryApiKeyListResponse = z.infer<typeof KernelQueryApiKeyListResponseSchema>;

/** Request on `platform/kernel/query`, router role only: revoke a key. */
export const KernelQueryApiKeyRevokeSchema = z.object({
  type: z.literal('kernel.query.apiKeyRevoke'),
  keyId: ApiKeyIdSchema,
});
export type KernelQueryApiKeyRevoke = z.infer<typeof KernelQueryApiKeyRevokeSchema>;

/** `revoked: false` means no such key (already revoked, or never existed). */
export const KernelQueryApiKeyRevokeResponseSchema = z.object({
  revoked: z.boolean(),
});
export type KernelQueryApiKeyRevokeResponse = z.infer<typeof KernelQueryApiKeyRevokeResponseSchema>;

/** Payload `type` of the revocation push. */
export const API_KEY_REVOKED_TYPE = 'kernel.apiKeyRevoked';

/**
 * Published by the provider on `platform/kernel/bridge` when a key is revoked, so the bridge drops
 * its cached verdict at once instead of honouring the key until the cache entry expires. The cache
 * bound remains the backstop for a push that is lost.
 */
export const ApiKeyRevokedSchema = z.object({
  type: z.literal(API_KEY_REVOKED_TYPE),
  keyId: ApiKeyIdSchema,
});
export type ApiKeyRevoked = z.infer<typeof ApiKeyRevokedSchema>;

/** Every request `platform/kernel/query` answers, discriminated by `type`. */
export const KernelQuerySchema = z.discriminatedUnion('type', [
  KernelQueryHandlersSchema,
  KernelQueryBusKeySchema,
  KernelQueryLaunchSchema,
  KernelQueryLaunchAbortedSchema,
  KernelQueryApiKeyVerifySchema,
  KernelQueryApiKeyCreateSchema,
  KernelQueryApiKeyListSchema,
  KernelQueryApiKeyRevokeSchema,
]);
export type KernelQuery = z.infer<typeof KernelQuerySchema>;

/**
 * Published by the kernel on the bridge link: apps the hosted app registry says the
 * container COULD launch, and which named intents each declares. This is launch
 * metadata, not registration — no schemas travel here, because schemas belong to the
 * running app (a registry copy would drift from the deployed code). The bridge uses
 * it only to annotate `targetAppId` enums with launchable candidates; full-fidelity
 * tools still appear exclusively through live registration.
 */
export const KernelRegistrySchema = z.object({
  type: z.literal('kernel.registry'),
  apps: z.array(
    z.object({
      appId: z.string().min(1),
      title: z.string().optional(),
      intents: z.array(z.string()),
      /**
       * Desk branding for the launchable app (SEP-973). Carried so a merged tool shows
       * a launchable desk's icon even before that desk is running — the icon follows the
       * capability, not the live window.
       */
      icons: z.array(IconSchema).optional(),
    }),
  ),
});
export type KernelRegistry = z.infer<typeof KernelRegistrySchema>;

/**
 * The hosted app registry document (fetched over HTTP, not a bus message): every app
 * the container can host, where to load it from, and which named intents it declares.
 */
export const AppRegistryEntrySchema = z.object({
  appId: z.string().min(1),
  title: z.string().optional(),
  /** URL the container loads the app from (dev server in the demo). */
  url: z.string().min(1),
  /** Named intents a view of this app can handle. */
  intents: z.array(z.string()),
  /** Desk branding pushed to the bridge as launchable-tool icons (SEP-973). */
  icons: z.array(IconSchema).optional(),
});
export type AppRegistryEntry = z.infer<typeof AppRegistryEntrySchema>;

export const AppRegistrySchema = z.object({
  apps: z.array(AppRegistryEntrySchema),
});
export type AppRegistry = z.infer<typeof AppRegistrySchema>;
