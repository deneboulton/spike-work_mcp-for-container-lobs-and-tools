using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The kernel↔bridge remote-intent link: the CONTAINER as the asker.
//
// Every other message in this assembly is a vendored FDC3 bridging shape. These are not —
// they are OUR platform-bus contract, mirrored in TypeScript by
// packages/interop/src/protocol/fdc3Remote.ts, and they exist because the container's own
// Desktop Agent (the kernel's interop broker) has no socket to the bridge: it is the bridge's
// process-local twin, reached over the platform bus like everything else in the container.
//
// Why a dedicated topic rather than growing `platform/kernel/bridge`: that link is the neutral
// ControlPlane's registration channel, and Platform.Core must never learn FDC3 vocabulary. A
// separate topic keeps the FDC3 dialect inside the assembly that owns it — the same reason the
// records below live here and not in Platform.Core/Protocol.
//
// The vocabulary is deliberately FDC3's own (AppIntent, AppMetadata, IntentResolution,
// IntentResult, AppIdentifier with `desktopAgent`, the ResolveError/ResultError literals), so a
// reader who knows the standard recognises the payloads even though the envelope is ours. What
// is NOT FDC3 is `route` and the responses' provenance trio — see the notes on each.
// ============================================================================

/// <summary>Bus topics the FDC3 surface owns. Not an FDC3 concept — our fabric's addressing.</summary>
public static class Fdc3RemoteTopics
{
    /// <summary>
    /// Container → bridge remote-intent requests (kernel asks, the FDC3 surface answers).
    /// One topic, three message types, discriminated by the payload's <c>type</c> — the
    /// established shared-topic pattern (see <c>SamplingCoordinator</c>).
    /// </summary>
    public const string Remote = "platform/fdc3/remote";
}

/// <summary>The <c>type</c> discriminators on <see cref="Fdc3RemoteTopics.Remote"/>.</summary>
public static class RemoteIntentMessageTypes
{
    public const string FindIntent = "fdc3.remote.findIntent";
    public const string FindIntentsByContext = "fdc3.remote.findIntentsByContext";
    public const string RaiseIntent = "fdc3.remote.raiseIntent";

    public static bool IsRemoteRequest([NotNullWhen(true)] string? type) =>
        type is FindIntent or FindIntentsByContext or RaiseIntent;
}

/// <summary>Which phase of the two-phase raise a remote failure belongs to.</summary>
public static class RemoteRaisePhase
{
    /// <summary>The target was never resolved — the error is a <c>ResolveError</c> literal.</summary>
    public const string Resolution = "resolution";

    /// <summary>A provider took the intent and then failed — the error is a <c>ResultError</c> literal.</summary>
    public const string Result = "result";
}

/// <summary>
/// <c>fdc3.remote.findIntent</c> — fan this <c>findIntent</c> out to every connected peer agent.
///
/// Deliberately peers ONLY: the container's own apps are answered by the kernel from its own
/// registry, natively, and merged with this answer. Asking the bridge for them too would
/// double-count every container app in the merged <c>AppIntent</c>.
/// </summary>
public sealed record RemoteFindIntentRequest
{
    [JsonPropertyName("type")] public string Type => RemoteIntentMessageTypes.FindIntent;
    [JsonPropertyName("intent")] public required string Intent { get; init; }
    [JsonPropertyName("context")] public JsonElement? Context { get; init; }
    [JsonPropertyName("resultType")] public string? ResultType { get; init; }
    [JsonPropertyName("route")] public IReadOnlyList<string>? Route { get; init; }
}

/// <summary><c>fdc3.remote.findIntentsByContext</c> — the context-first fan-out. Peers only, for the same reason.</summary>
public sealed record RemoteFindIntentsByContextRequest
{
    [JsonPropertyName("type")] public string Type => RemoteIntentMessageTypes.FindIntentsByContext;
    [JsonPropertyName("context")] public required JsonElement Context { get; init; }
    [JsonPropertyName("resultType")] public string? ResultType { get; init; }
    [JsonPropertyName("route")] public IReadOnlyList<string>? Route { get; init; }
}

/// <summary>
/// <c>fdc3.remote.raiseIntent</c> — a container app raising at an app fronted by ANOTHER agent.
///
/// <para><c>app.desktopAgent</c> is what makes this remote and is required in practice: the
/// bridge refuses a raise that names no agent, or names the container's own
/// (<c>Fdc3BridgeOptions.ContainerAgentName</c>), rather than sending it on a round trip back to
/// where it started. It is typed optional only because <see cref="AppIdentifier"/> is the FDC3
/// shape and the schema makes it optional there.</para>
///
/// <para><see cref="Source"/> is the container app doing the raising, as the kernel's broker
/// learnt it from the runtime's client identity. It is not addressing — nothing is sent back to
/// it — it is what lets the bridge refuse the one cycle it can actually see: app X raising at
/// agent A while A's raise INTO X is still being handled (see <c>IRaiseLoopGuard</c>).</para>
///
/// <para><see cref="Route"/> is the bounded hop history, and its limit is honest: FDC3 bridging
/// frames are spec-fixed, so a route can never be carried ACROSS the socket to a peer agent —
/// adding a field to a bridging frame would break conformance and every conforming agent. It
/// therefore bounds the chain this bridge can see (container → bridge → …), and exists so that a
/// future relay path cannot recurse unboundedly. <c>Fdc3BridgeOptions.MaxRemoteHops</c> is the
/// ceiling; a target already in the route is refused outright. What it cannot bound — a cycle
/// through two cooperating peer agents — is recorded in docs/PRODUCTION-READINESS.md.</para>
/// </summary>
public sealed record RemoteRaiseIntentRequest
{
    [JsonPropertyName("type")] public string Type => RemoteIntentMessageTypes.RaiseIntent;
    [JsonPropertyName("intent")] public required string Intent { get; init; }
    [JsonPropertyName("context")] public required JsonElement Context { get; init; }
    [JsonPropertyName("app")] public required AppIdentifier App { get; init; }
    [JsonPropertyName("source")] public AppIdentifier? Source { get; init; }
    [JsonPropertyName("route")] public IReadOnlyList<string>? Route { get; init; }
}

/// <summary>
/// The collated answer to <see cref="RemoteFindIntentRequest"/>.
///
/// The provenance trio is the same partial-result disclosure the spec defines for a bridged
/// response (<c>bridging/common.schema.json#/$defs/BridgeResponseSources</c>: "Array of
/// DesktopAgentIdentifiers for the sources that generated responses to the request… multiple
/// values for responses that were collated by the bridge"). A container app deserves it for
/// exactly the reason a remote agent does: "no apps" and "we could not ask everyone" are
/// different answers, and only one of them means nobody can help.
///
/// Because it MIRRORS the spec's trio it carries the spec's vocabulary too: these are the same
/// <see cref="ResponseErrorDetail"/> values the collated bridging response carries, from the
/// same collation, rather than a container-only dialect. Prose about a peer failure reaches the
/// container over the raise's own <c>errorDetail</c> field (below) and the bridge's log — not
/// by loosening a field the spec has closed.
///
/// An empty <c>apps</c> list is a valid answer here rather than a <c>NoAppsFound</c> error —
/// the kernel merges this with the container's own hits, so "no PEER has one" is a normal
/// intermediate result, not a failure.
/// </summary>
public sealed record RemoteFindIntentResponse
{
    [JsonPropertyName("appIntent")] public required AppIntent AppIntent { get; init; }
    [JsonPropertyName("sources")] public IReadOnlyList<DesktopAgentIdentifier>? Sources { get; init; }
    [JsonPropertyName("errorSources")] public IReadOnlyList<DesktopAgentIdentifier>? ErrorSources { get; init; }
    [JsonPropertyName("errorDetails")] public IReadOnlyList<ResponseErrorDetail>? ErrorDetails { get; init; }
}

/// <summary>The collated answer to <see cref="RemoteFindIntentsByContextRequest"/>, one AppIntent per intent name.</summary>
public sealed record RemoteFindIntentsByContextResponse
{
    [JsonPropertyName("appIntents")] public required IReadOnlyList<AppIntent> AppIntents { get; init; }
    [JsonPropertyName("sources")] public IReadOnlyList<DesktopAgentIdentifier>? Sources { get; init; }
    [JsonPropertyName("errorSources")] public IReadOnlyList<DesktopAgentIdentifier>? ErrorSources { get; init; }
    [JsonPropertyName("errorDetails")] public IReadOnlyList<ResponseErrorDetail>? ErrorDetails { get; init; }
}

/// <summary>
/// The answer to <see cref="RemoteRaiseIntentRequest"/> — and the one place this link knowingly
/// departs from the FDC3 shape it otherwise mirrors.
///
/// <b>The two-phase raise collapses into ONE response.</b> On the socket, a raise answers twice:
/// <c>raiseIntentResponse</c> (the <see cref="IntentResolution"/> — who took it) then
/// <c>raiseIntentResultResponse</c> (the <see cref="IntentResult"/>). The platform bus is
/// single-settling request/response, and its only non-terminal frame — <c>invocation.progress</c>
/// — is documented as advisory and is DROPPED rather than queued under back-pressure. Putting a
/// load-bearing IntentResolution on an advisory frame would make the raise's first phase
/// silently loss-prone, so both phases ride the settled response instead. The container app
/// therefore learns who took its intent at the same moment it learns the answer. Recorded in
/// docs/FDC3-COVERAGE.md.
///
/// <b>Success and failure in one record.</b> A failure carries the FDC3 error LITERAL
/// (<c>ResolveError</c>/<c>ResultError</c>) rather than being flattened into a bus error, because
/// that literal is what an FDC3 caller branches on — losing it at the container edge would make
/// the container app the only FDC3 client in the system that cannot tell
/// <c>NoAppsFound</c> from <c>IntentHandlerRejected</c>. <see cref="ErrorPhase"/> says which
/// error space the literal came from (see <see cref="RemoteRaisePhase"/>).
///
/// <b><see cref="ErrorDetail"/> is where the human explanation lives.</b> On a bridging socket
/// there is nowhere to put one — <c>payload.error</c> and every item of
/// <c>meta.errorDetails</c> are the closed <see cref="ResponseErrorDetail"/> vocabulary — but
/// "why" is the half an operator actually reads, so on OUR link, whose shape we own, it gets a
/// field of its own next to the literal rather than being smuggled into the literal's. Prose
/// here and a literal there is the same split the bridge applies to a peer socket, where the
/// prose half goes to the log instead.
/// </summary>
public sealed record RemoteRaiseIntentResponse
{
    [JsonPropertyName("resolution")] public IntentResolution? Resolution { get; init; }
    [JsonPropertyName("result")] public IntentResult? Result { get; init; }
    [JsonPropertyName("error")] public ResponseErrorDetail? Error { get; init; }
    [JsonPropertyName("errorDetail")] public string? ErrorDetail { get; init; }
    [JsonPropertyName("errorPhase")] public string? ErrorPhase { get; init; }

    /// <summary>The agent that answered (or was blamed) — provenance, same as the discovery trio.</summary>
    [JsonPropertyName("source")] public DesktopAgentIdentifier? Source { get; init; }

    public static RemoteRaiseIntentResponse Failed(ResponseErrorDetail error, string detail, string phase, DesktopAgentIdentifier? source = null) =>
        new() { Error = error, ErrorDetail = detail, ErrorPhase = phase, Source = source };
}
