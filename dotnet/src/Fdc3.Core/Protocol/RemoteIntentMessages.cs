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

    /// <summary>
    /// Bridge → container pushes for a result channel a remote agent created. A second topic
    /// rather than a second message type on <see cref="Remote"/>, because the DIRECTION is
    /// different: <see cref="Remote"/> is request/response with the kernel asking, and this is
    /// publish/subscribe with the bridge telling.
    /// </summary>
    public const string RemoteChannel = "platform/fdc3/remote/channel";
}

/// <summary>The <c>type</c> discriminators on <see cref="Fdc3RemoteTopics.Remote"/>.</summary>
public static class RemoteIntentMessageTypes
{
    public const string FindIntent = "fdc3.remote.findIntent";
    public const string FindIntentsByContext = "fdc3.remote.findIntentsByContext";
    public const string RaiseIntent = "fdc3.remote.raiseIntent";
    public const string ChannelEvent = "fdc3.remote.channelEvent";

    public static bool IsRemoteRequest([NotNullWhen(true)] string? type) =>
        type is FindIntent or FindIntentsByContext or RaiseIntent or ChannelEvent;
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
///
/// <para><see cref="Source"/> is the container app asking, as the kernel's broker learnt it from
/// the runtime's client identity. It becomes the app half of <c>meta.source</c> on the request
/// the bridge fans out — the bridging schemas type that field as an <c>AppIdentifier</c> on
/// <c>findIntentsByContext</c> (and merely permit one on <c>findIntent</c>), and a peer that
/// validates strictly refuses a fan-out that names only an agent.</para>
/// </summary>
public sealed record RemoteFindIntentRequest
{
    [JsonPropertyName("type")] public string Type => RemoteIntentMessageTypes.FindIntent;
    [JsonPropertyName("intent")] public required string Intent { get; init; }
    [JsonPropertyName("context")] public JsonElement? Context { get; init; }
    [JsonPropertyName("resultType")] public string? ResultType { get; init; }
    [JsonPropertyName("source")] public AppIdentifier? Source { get; init; }
    [JsonPropertyName("route")] public IReadOnlyList<string>? Route { get; init; }
}

/// <summary>
/// <c>fdc3.remote.findIntentsByContext</c> — the context-first fan-out. Peers only, and
/// <see cref="Source"/> carried, for the same reasons as <see cref="RemoteFindIntentRequest"/>.
/// </summary>
public sealed record RemoteFindIntentsByContextRequest
{
    [JsonPropertyName("type")] public string Type => RemoteIntentMessageTypes.FindIntentsByContext;
    [JsonPropertyName("context")] public required JsonElement Context { get; init; }
    [JsonPropertyName("resultType")] public string? ResultType { get; init; }
    [JsonPropertyName("source")] public AppIdentifier? Source { get; init; }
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

// ============================================================================
// A remote agent's result channel, held by a container app.
//
// FDC3 gives the HOLDER of a private channel three things to say and the creator one, in four
// "Request only" bridging exchanges (see PrivateChannelMessages.cs, which speaks them verbatim on a
// socket). This leg is the container's, so it is ours — and it makes two deliberate departures from
// the socket shape, both properties of the bus rather than opinions about FDC3:
//
//   ONE MESSAGE, AN `event` MEMBER. The three holder-side exchanges differ only in which event
//   happened, so one type gives this link one ack contract instead of three — the same instinct
//   that collapsed the two-phase raise. The spec's frames are unaffected: the bridge re-expands
//   each event into the exchange the creating agent expects.
//
//   THE HOLDER GETS AN ANSWER. On a socket a "Request only" exchange has no response frame, so an
//   unroutable channel frame is dropped in silence — the spec has nowhere to put the refusal. Here
//   there is somewhere, so a frame naming a channel the bridge no longer tracks comes back
//   `{ accepted: false }` and the kernel retires its proxy instead of streaming into a void.
// ============================================================================

/// <summary>Which of the holder's three FDC3 acts a <see cref="RemoteChannelEventRequest"/> reports.</summary>
public static class RemoteChannelEvents
{
    /// <summary>The holder added a context listener — the creator's cue to start producing.</summary>
    public const string AddContextListener = "addContextListener";

    /// <summary>The holder removed a context listener. The channel survives and may be listened on again.</summary>
    public const string Unsubscribe = "unsubscribe";

    /// <summary>The holder is done for good — the end of the spec's retention rule.</summary>
    public const string Disconnect = "disconnect";

    public static bool Is([NotNullWhen(true)] string? value) =>
        value is AddContextListener or Unsubscribe or Disconnect;
}

/// <summary>
/// <c>fdc3.remote.channelEvent</c> — a container app driving a channel a remote agent created.
///
/// <para><see cref="DesktopAgent"/> is not redundant with <see cref="ChannelId"/>, and the reason is
/// worth stating because the spec's own frames cannot carry it. A <c>Channel</c> on the wire is
/// <c>{ id, type }</c> with <c>additionalProperties: false</c>, so an inbound socket frame
/// identifies a channel by id ALONE — and an id is only as unique as the agent that minted it. The
/// PAIR is unique across the desktop: FDC3 requires a Desktop Agent to <i>"Provide an ID for each
/// `PrivateChannel` created via `createPrivateChannel`"</i> (<c>api/spec.md</c>) so one agent's ids
/// do not collide with each other, and agent names are assigned by the bridge
/// (<c>AgentNames.Assign</c>, collisions derived) so they do not collide either. Carrying it lets
/// the bridge refuse a frame for a channel some OTHER agent created under the same id, rather than
/// routing it to the wrong producer.</para>
/// </summary>
public sealed record RemoteChannelEventRequest
{
    [JsonPropertyName("type")] public string Type => RemoteIntentMessageTypes.ChannelEvent;
    [JsonPropertyName("event")] public required string Event { get; init; }
    [JsonPropertyName("channelId")] public required string ChannelId { get; init; }
    [JsonPropertyName("desktopAgent")] public required string DesktopAgent { get; init; }

    /// <summary>
    /// The listener's context type filter. <c>null</c> is the VALUE for an untyped listener — the
    /// spec's own payload makes it required-and-nullable (<i>"Should be null for an untyped
    /// listener"</i>) — and it is absent on a <c>disconnect</c>, which ends every listener the
    /// holder had and so says nothing about types.
    /// </summary>
    [JsonPropertyName("contextType")] public string? ContextType { get; init; }
}

/// <summary>
/// The bridge's answer to a <see cref="RemoteChannelEventRequest"/>. <c>accepted: false</c> is not
/// an error — it is the bridge saying "I no longer track that channel", which is precisely the fact
/// the kernel needs to tear its proxy down. A genuine protocol fault is still a bus error.
/// </summary>
public sealed record RemoteChannelEventAck
{
    [JsonPropertyName("accepted")] public required bool Accepted { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }

    public static RemoteChannelEventAck Ok() => new() { Accepted = true };
    public static RemoteChannelEventAck Refused(string reason) => new() { Accepted = false, Reason = reason };
}

/// <summary>The <c>type</c> discriminators on <see cref="Fdc3RemoteTopics.RemoteChannel"/>.</summary>
public static class RemoteChannelInboundTypes
{
    /// <summary>One datum the creating agent produced, addressed to this container.</summary>
    public const string Broadcast = "fdc3.remote.channel.broadcast";

    /// <summary>The channel is over: the creating agent went away, or the bridge did.</summary>
    public const string Closed = "fdc3.remote.channel.closed";
}

/// <summary>A creating agent's broadcast, relayed inward to the container that holds the channel.</summary>
public sealed record RemoteChannelBroadcastMessage
{
    [JsonPropertyName("type")] public string Type => RemoteChannelInboundTypes.Broadcast;
    [JsonPropertyName("channelId")] public required string ChannelId { get; init; }
    [JsonPropertyName("desktopAgent")] public required string DesktopAgent { get; init; }

    /// <summary>The context the creator broadcast, unchanged — a broadcast payload IS a context.</summary>
    [JsonPropertyName("context")] public required JsonElement Context { get; init; }
}

/// <summary>
/// The creator's end of the channel, pushed inward so the holder learns it from a MESSAGE rather
/// than from data merely stopping — the same commitment the socket side makes by sending a holder
/// <c>PrivateChannel.onDisconnect</c>.
/// </summary>
public sealed record RemoteChannelClosedMessage
{
    [JsonPropertyName("type")] public string Type => RemoteChannelInboundTypes.Closed;
    [JsonPropertyName("channelId")] public required string ChannelId { get; init; }
    [JsonPropertyName("desktopAgent")] public required string DesktopAgent { get; init; }

    /// <summary>Prose for the log and the activity feed. The kernel branches on the type, never on this.</summary>
    [JsonPropertyName("reason")] public string? Reason { get; init; }
}
