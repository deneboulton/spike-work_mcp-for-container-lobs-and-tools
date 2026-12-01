using System.Text.Json;
using System.Text.Json.Serialization;

namespace Platform.Core.Protocol;

/// <summary>
/// Kernel-topology wire contracts — the bridge's half of them.
/// Keep in sync with packages/interop/src/protocol/kernel.ts.
///
/// The bridge speaks only the kernel-topology messages it is a party to: it SENDS
/// <c>kernel.ingress</c> (submitting an invocation through the validated satellite
/// entry point) and <c>kernel.query.apiKeyVerify</c> (asking the provider whether a key an
/// MCP client presented is live), and RECEIVES <c>kernel.registry</c> (launchable-app
/// metadata pushed on the kernel↔bridge link) and <c>kernel.apiKeyRevoked</c>. The
/// router-facing messages (router.route, kernel.query.handlers, the bus key, launch reports,
/// and API-key create/list/revoke) are container-internal — TypeScript only — so they are
/// deliberately not modelled here.
/// </summary>
public static class KernelMessageTypes
{
    public const string Ingress = "kernel.ingress";
    public const string Registry = "kernel.registry";
    public const string InvocationProgress = "invocation.progress";
    public const string ApiKeyVerify = "kernel.query.apiKeyVerify";
    public const string ApiKeyRevoked = "kernel.apiKeyRevoked";
}

/// <summary>
/// Request on <c>platform/kernel/query</c>: is this the SHA-256 of a live API key? Sent by the
/// bridge (the container bus hub admits it from the bridge role only) for a key an MCP client
/// presented as <c>Authorization: Bearer</c>. The hash travels, never the key, so the secret goes
/// no further than the process it was presented to. <see cref="Sha256"/> is 64 lower-case hex
/// characters, the form the provider stored. Mirrors the TS <c>KernelQueryApiKeyVerifySchema</c>.
/// </summary>
public sealed record KernelQueryApiKeyVerify
{
    [JsonPropertyName("type")] public string Type => KernelMessageTypes.ApiKeyVerify;
    public required string Sha256 { get; init; }
}

/// <summary>
/// The provider's verdict on a <see cref="KernelQueryApiKeyVerify"/>: <c>{ valid: true, keyId,
/// label, scope }</c> or <c>{ valid: false }</c>. One record with nullable members, the same
/// modelling as <see cref="Invocation"/>; a refusal carries no reason, so it is no oracle.
/// <see cref="Scope"/> is <c>"read"</c> or <c>"read-write"</c>. Mirrors the TS
/// <c>KernelQueryApiKeyVerifyResponseSchema</c>.
/// </summary>
public sealed record KernelQueryApiKeyVerifyResponse
{
    public required bool Valid { get; init; }
    public string? KeyId { get; init; }
    public string? Label { get; init; }
    public string? Scope { get; init; }
}

/// <summary>
/// Published by the provider on <c>platform/kernel/bridge</c> when the user revokes a key, so the
/// bridge drops its cached verdict for that key at once rather than when the entry expires. The
/// expiry stays as the backstop for a push that is lost. Mirrors the TS <c>ApiKeyRevokedSchema</c>.
/// </summary>
public sealed record ApiKeyRevokedMessage
{
    [JsonPropertyName("type")] public string Type => KernelMessageTypes.ApiKeyRevoked;
    public required string KeyId { get; init; }
}

/// <summary>
/// Interim progress for an in-flight invocation — the upstream "hop narration" of a
/// multi-second call (launch-on-intent is the showcase). It arrives on a
/// <see cref="MessageKind.Progress"/> envelope correlated to the bridge's own ingress
/// request, having flowed router → kernel → bridge back along the SAME correlation the
/// eventual response takes, without settling it. Fields map straight onto MCP's
/// <c>notifications/progress</c>.
///
/// The bridge only ever CONSUMES this (it originates ingress; the kernel/router emit),
/// so it is never a discriminator hot path here — but the type property IS serialized
/// (expression-bodied, per house rule) and mirrored for the golden-JSON tests, and it
/// is ignored on the deserialize path. Mirrors the TS <c>InvocationProgressSchema</c>.
/// </summary>
public sealed record InvocationProgress
{
    [JsonPropertyName("type")] public string Type => KernelMessageTypes.InvocationProgress;

    /// <summary>Monotonically increasing progress counter (MCP requires it increase).</summary>
    public required double Progress { get; init; }

    /// <summary>Optional known total; omitted for open-ended narration.</summary>
    public double? Total { get; init; }

    /// <summary>Human-readable stage description, e.g. "launching fx-sales…".</summary>
    public string? Message { get; init; }
}

/// <summary>
/// What the bridge wants executed inside the container — the ingress equivalent of a
/// tool binding. Mirrors the TS discriminated union with the same single-record,
/// nullable-fields modelling as <see cref="ToolBinding"/>.
/// </summary>
public sealed record Invocation
{
    /// <summary>"intent" or "request".</summary>
    public required string Type { get; init; }

    // intent invocation
    public string? Intent { get; init; }
    public string? ContextType { get; init; }

    // request invocation
    public string? Topic { get; init; }

    /// <summary>Tool arguments (context body for intents, request body otherwise).</summary>
    public JsonElement Payload { get; init; }

    public IntentTarget? Target { get; init; }

    /// <summary>
    /// Overall deadline the bridge is holding the caller to. The router subtracts its
    /// own routing/launch overhead from this so the app-side timeout surfaces as a
    /// structured error rather than an opaque hop timeout.
    /// </summary>
    public int? TimeoutMs { get; init; }
}

/// <summary>
/// Request payload on platform/kernel/ingress. The correlated response carries the
/// handler's result verbatim — the kernel adds validation and routing, never a
/// different contract. No api-key field on the wire by design: in production, ingress
/// credentials ride the transport/session, not the message body (see the TS side for
/// the full discussion).
/// </summary>
public sealed record KernelIngressMessage
{
    [JsonPropertyName("type")] public string Type => KernelMessageTypes.Ingress;
    public required Invocation Invocation { get; init; }
}

/// <summary>One hostable app as declared by the hosted app registry.</summary>
public sealed record LaunchableApp
{
    public required string AppId { get; init; }
    public string? Title { get; init; }
    public List<string> Intents { get; init; } = [];

    /// <summary>
    /// Desk branding (SEP-973), pushed from the app registry. Carried so a merged tool
    /// can show a launchable desk's icon before that desk is running — the icon follows
    /// the capability, not the live window.
    /// </summary>
    public List<IconDefinition>? Icons { get; init; }
}

/// <summary>
/// Pushed by the kernel on the bridge link: apps the container COULD launch and which
/// named intents each declares. Launch metadata, not registration — no schemas travel
/// here because schemas belong to the running app (a registry copy would drift from
/// the deployed code). The bridge uses this only to annotate targetAppId enums with
/// launchable candidates; full-fidelity tools appear exclusively via live registration.
/// </summary>
public sealed record KernelRegistryMessage
{
    [JsonPropertyName("type")] public string Type => KernelMessageTypes.Registry;
    public List<LaunchableApp> Apps { get; init; } = [];
}
