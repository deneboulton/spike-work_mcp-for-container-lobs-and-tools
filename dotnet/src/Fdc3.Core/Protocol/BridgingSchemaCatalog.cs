using System.Collections.Frozen;
using System.Text.Json;
using Json.Schema;
using Platform.Core.Bridge;

namespace Fdc3.Core.Protocol;

// ============================================================================
// BridgingSchemaCatalog — the Desktop Agent Bridging message set, as a validator for BOTH
// directions of the socket.
//
// "It is the Bridge's responsibility to validate all messages that flow to and from Desktop
// Agents" (agent-bridging/spec.md). The vendored `bridging/*.schema.json` files are that
// obligation in machine-readable form, and this class evaluates them rather than transcribing
// them: a frame is checked against the schema whose `type` const it carries, for the direction
// it travelled. Every bridging message exists twice in the schema set — an `*Agent*` shape for
// what an agent sends the bridge and a `*Bridge*` shape for what the bridge sends an agent —
// and the difference between the two is exactly the bridge's authority over identity
// (`meta.source.desktopAgent` MUST be set by the bridge), so a frame is never checked against
// the wrong twin.
//
// The maps below are keyed by the `type` literal each schema pins with a `const`, and they are
// written out by hand rather than discovered by scanning the schema tree, because a map is a
// statement of which exchanges the PROTOCOL defines in each direction — every vendored
// `*Agent*` and `*Bridge*` schema, not only the exchanges this bridge implements — so that a
// `type` absent from a map is exactly "not a bridging message in that direction", and never
// "not something we happen to send".
//
// Evaluation is strict on the one `format` the wire uses (`date-time` on every timestamp) —
// JsonSchema.Net treats `format` as an annotation unless asked, and a timestamp an agent cannot
// parse is as much a defect as a missing member. Three vendored constructs are normalised at
// load by Fdc3SchemaDialect; of what that leaves open, the three identity nodes this bridge
// routes on are re-closed by hand in Validate.
// ============================================================================

/// <summary>Which way a bridging frame travelled — the axis that selects an `*Agent*` or `*Bridge*` schema.</summary>
public enum FrameDirection
{
    /// <summary>An agent's frame arriving at the bridge: the <c>*Agent{Request,Response,ErrorResponse}</c> and <c>handshake</c> schemas.</summary>
    AgentToBridge,

    /// <summary>The bridge's frame leaving for an agent: the <c>*Bridge{Request,Response,ErrorResponse}</c> and the other connection steps.</summary>
    BridgeToAgent,
}

/// <summary>
/// Validates a bridging frame against the vendored v2.2.3 schema for its <c>type</c> and
/// direction. Concrete, like <see cref="ContextSchemaCatalog"/>, and for the same reason: a
/// lookup table over immutable spec files is not a behavioural seam.
/// </summary>
public sealed class BridgingSchemaCatalog
{
    private const string B = "bridging/";

    /// <summary>What the bridge sends. Response types list the success shape then the error shape.</summary>
    private static readonly FrozenDictionary<string, string[]> BridgeToAgent = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        [ConnectionStepTypes.Hello] = [B + "connectionStep2Hello.schema.json"],
        [ConnectionStepTypes.AuthenticationFailed] = [B + "connectionStep4AuthenticationFailed.schema.json"],
        [ConnectionStepTypes.ConnectedAgentsUpdate] = [B + "connectionStep6ConnectedAgentsUpdate.schema.json"],

        [IntentMessageTypes.FindIntentRequest] = [B + "findIntentBridgeRequest.schema.json"],
        [IntentMessageTypes.FindIntentsByContextRequest] = [B + "findIntentsByContextBridgeRequest.schema.json"],
        [IntentMessageTypes.RaiseIntentRequest] = [B + "raiseIntentBridgeRequest.schema.json"],

        [IntentMessageTypes.FindIntentResponse] = [B + "findIntentBridgeResponse.schema.json", B + "findIntentBridgeErrorResponse.schema.json"],
        [IntentMessageTypes.FindIntentsByContextResponse] = [B + "findIntentsByContextBridgeResponse.schema.json", B + "findIntentsByContextBridgeErrorResponse.schema.json"],
        [IntentMessageTypes.RaiseIntentResponse] = [B + "raiseIntentBridgeResponse.schema.json", B + "raiseIntentBridgeErrorResponse.schema.json"],
        [IntentMessageTypes.RaiseIntentResultResponse] = [B + "raiseIntentResultBridgeResponse.schema.json", B + "raiseIntentResultBridgeErrorResponse.schema.json"],

        // The three exchanges the bridge refuses rather than implements (UnsupportedExchanges): it
        // sends only the error shape, but the protocol defines both.
        ["openResponse"] = [B + "openBridgeResponse.schema.json", B + "openBridgeErrorResponse.schema.json"],
        ["findInstancesResponse"] = [B + "findInstancesBridgeResponse.schema.json", B + "findInstancesBridgeErrorResponse.schema.json"],
        ["getAppMetadataResponse"] = [B + "getAppMetadataBridgeResponse.schema.json", B + "getAppMetadataBridgeErrorResponse.schema.json"],

        // Every Request-only type has TWO bridge → agent shapes: the forwarded request, and the
        // generic `bridgeErrorResponse` carrying the request's own type — the spec's refusal for a
        // malformed Request-only message ("the generic Bridge Error Response Message schema should
        // be used for such messages (with the type set to match the request message type)",
        // agent-bridging/spec.md), and why that schema leaves `type` a free string.
        [PrivateChannelMessageTypes.Broadcast] = [B + "privateChannelBroadcastBridgeRequest.schema.json", GenericError],
        [PrivateChannelMessageTypes.OnAddContextListener] = [B + "privateChannelOnAddContextListenerBridgeRequest.schema.json", GenericError],
        [PrivateChannelMessageTypes.OnUnsubscribe] = [B + "privateChannelOnUnsubscribeBridgeRequest.schema.json", GenericError],
        [PrivateChannelMessageTypes.OnDisconnect] = [B + "privateChannelOnDisconnectBridgeRequest.schema.json", GenericError],

        // Defined by the protocol in this direction, never forwarded by this bridge. Mapped so the
        // verdict on such a frame is the schema's, not a false "the protocol has no such message".
        ["broadcastRequest"] = [B + "broadcastBridgeRequest.schema.json", GenericError],
        ["openRequest"] = [B + "openBridgeRequest.schema.json"],
        ["findInstancesRequest"] = [B + "findInstancesBridgeRequest.schema.json"],
        ["getAppMetadataRequest"] = [B + "getAppMetadataBridgeRequest.schema.json"],
        ["PrivateChannel.eventListenerAdded"] = [B + "privateChannelEventListenerAddedBridgeRequest.schema.json", GenericError],
        ["PrivateChannel.eventListenerRemoved"] = [B + "privateChannelEventListenerRemovedBridgeRequest.schema.json", GenericError],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary><c>bridgeErrorResponse.schema.json</c>: the refusal shape for a Request-only exchange, typed as the request.</summary>
    private const string GenericError = B + "bridgeErrorResponse.schema.json";

    /// <summary>
    /// What an agent sends. Wider than what this bridge implements on purpose: a frame of an
    /// exchange the bridge drops or refuses is still either well-formed or not, and an agent
    /// asking <c>/fdc3/validate</c> deserves the schema's answer rather than "not implemented".
    /// </summary>
    private static readonly FrozenDictionary<string, string[]> AgentToBridge = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        [ConnectionStepTypes.Handshake] = [B + "connectionStep3Handshake.schema.json"],

        [IntentMessageTypes.FindIntentRequest] = [B + "findIntentAgentRequest.schema.json"],
        [IntentMessageTypes.FindIntentsByContextRequest] = [B + "findIntentsByContextAgentRequest.schema.json"],
        [IntentMessageTypes.RaiseIntentRequest] = [B + "raiseIntentAgentRequest.schema.json"],
        ["openRequest"] = [B + "openAgentRequest.schema.json"],
        ["findInstancesRequest"] = [B + "findInstancesAgentRequest.schema.json"],
        ["getAppMetadataRequest"] = [B + "getAppMetadataAgentRequest.schema.json"],
        ["broadcastRequest"] = [B + "broadcastAgentRequest.schema.json"],

        [IntentMessageTypes.FindIntentResponse] = [B + "findIntentAgentResponse.schema.json", B + "findIntentAgentErrorResponse.schema.json"],
        [IntentMessageTypes.FindIntentsByContextResponse] = [B + "findIntentsByContextAgentResponse.schema.json", B + "findIntentsByContextAgentErrorResponse.schema.json"],
        [IntentMessageTypes.RaiseIntentResponse] = [B + "raiseIntentAgentResponse.schema.json", B + "raiseIntentAgentErrorResponse.schema.json"],
        [IntentMessageTypes.RaiseIntentResultResponse] = [B + "raiseIntentResultAgentResponse.schema.json", B + "raiseIntentResultAgentErrorResponse.schema.json"],
        ["openResponse"] = [B + "openAgentResponse.schema.json", B + "openAgentErrorResponse.schema.json"],
        ["findInstancesResponse"] = [B + "findInstancesAgentResponse.schema.json", B + "findInstancesAgentErrorResponse.schema.json"],
        ["getAppMetadataResponse"] = [B + "getAppMetadataAgentResponse.schema.json", B + "getAppMetadataAgentErrorResponse.schema.json"],

        [PrivateChannelMessageTypes.Broadcast] = [B + "privateChannelBroadcastAgentRequest.schema.json"],
        [PrivateChannelMessageTypes.OnAddContextListener] = [B + "privateChannelOnAddContextListenerAgentRequest.schema.json"],
        [PrivateChannelMessageTypes.OnUnsubscribe] = [B + "privateChannelOnUnsubscribeAgentRequest.schema.json"],
        [PrivateChannelMessageTypes.OnDisconnect] = [B + "privateChannelOnDisconnectAgentRequest.schema.json"],
        ["PrivateChannel.eventListenerAdded"] = [B + "privateChannelEventListenerAddedAgentRequest.schema.json"],
        ["PrivateChannel.eventListenerRemoved"] = [B + "privateChannelEventListenerRemovedAgentRequest.schema.json"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// The members <c>api.schema.json#/definitions/AppIdentifier</c> declares — the superset of
    /// <c>DesktopAgentIdentifier</c>'s one. Both close themselves with <c>unevaluatedProperties:
    /// false</c>, which <see cref="Fdc3SchemaDialect"/> drops; this is that closedness restored by
    /// hand on the three nodes this bridge routes on. Other places the pair appears
    /// (<c>payload.appIdentifiers[]</c>, an <c>AppIntent</c>'s <c>apps</c>) stay open.
    /// </summary>
    private static readonly FrozenSet<string> IdentifierMembers = new[] { "appId", "instanceId", "desktopAgent" }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly (string Parent, string Member)[] IdentityNodes = [("meta", "source"), ("meta", "destination"), ("payload", "app")];

    private readonly SpecSchemaSet _set;
    private readonly EvaluationOptions _options = new() { OutputFormat = OutputFormat.Hierarchical, RequireFormatValidation = true };

    /// <summary>Over the embedded set. Throws if any mapped schema is absent or will not build — a startup failure by design.</summary>
    public BridgingSchemaCatalog() : this(Fdc3SpecSchemas.Embedded) { }

    /// <summary>The same catalog over a caller-supplied set.</summary>
    public BridgingSchemaCatalog(SpecSchemaSet set)
    {
        _set = set;
        // Build AND evaluate every mapped schema now. Building resolves the whole `$ref` graph
        // and the first evaluation JIT-compiles the keyword handlers it reaches; both are costs a
        // receive loop or a send pump must never pay under a timer. A hello-shaped probe is enough
        // to touch the evaluator — the verdicts are irrelevant, most will be "not this type".
        var probe = JsonDocument.Parse("""
            { "type": "hello", "payload": { "desktopAgentBridgeVersion": "0", "supportedFDC3Versions": ["2.2"], "authRequired": false },
              "meta": { "timestamp": "2026-01-01T00:00:00Z" } }
            """).RootElement;
        foreach (var name in BridgeToAgent.Values.Concat(AgentToBridge.Values).SelectMany(n => n).Distinct())
        {
            _ = SchemaCheck.Validate(_set.Get(name), probe, _options);
        }
    }

    /// <summary>The <c>type</c> → schema-name map for one direction, for documentation and the validate endpoint.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> SchemasFor(FrameDirection direction) =>
        (direction == FrameDirection.BridgeToAgent ? BridgeToAgent : AgentToBridge)
            .ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.Ordinal);

    /// <summary>Does the protocol define a frame of this <c>type</c> in this direction at all?</summary>
    public bool Defines(string type, FrameDirection direction) =>
        (direction == FrameDirection.BridgeToAgent ? BridgeToAgent : AgentToBridge).ContainsKey(type);

    /// <summary>
    /// Null when <paramref name="frame"/> satisfies a schema for its <c>type</c> in
    /// <paramref name="direction"/>, else a detail naming the type, every schema it failed and the
    /// first violations of each. A <c>type</c> the protocol does not define for that direction is
    /// itself a violation.
    /// </summary>
    public string? Validate(JsonElement frame, FrameDirection direction)
    {
        if (frame.ValueKind != JsonValueKind.Object
            || !frame.TryGetProperty("type", out var t)
            || t.ValueKind != JsonValueKind.String)
        {
            return "frame is not an object with a string `type`";
        }
        var type = t.GetString()!;
        var map = direction == FrameDirection.BridgeToAgent ? BridgeToAgent : AgentToBridge;
        if (!map.TryGetValue(type, out var candidates))
        {
            return $"`{type}` is not a type the bridging protocol defines for {Describe(direction)}";
        }

        var failures = new List<string>(candidates.Length);
        foreach (var name in candidates)
        {
            var detail = SchemaCheck.Validate(_set.Get(name), frame, _options);
            if (detail is null) return IdentityNodesAreClosed(frame, type);
            failures.Add($"{name}: {detail}");
        }
        return $"`{type}` frame failed " + string.Join(" | ", failures);
    }

    private static string? IdentityNodesAreClosed(JsonElement frame, string type)
    {
        foreach (var (parent, member) in IdentityNodes)
        {
            if (!frame.TryGetProperty(parent, out var p) || p.ValueKind != JsonValueKind.Object) continue;
            if (!p.TryGetProperty(member, out var node) || node.ValueKind != JsonValueKind.Object) continue;
            var stray = node.EnumerateObject().Select(x => x.Name).Where(n => !IdentifierMembers.Contains(n)).ToList();
            if (stray.Count > 0)
            {
                return $"`{type}` frame carries undeclared member(s) [{string.Join(", ", stray)}] in `{parent}.{member}`, " +
                       "which the schema closes with unevaluatedProperties: false";
            }
        }
        return null;
    }

    private static string Describe(FrameDirection direction) =>
        direction == FrameDirection.BridgeToAgent ? "bridge → agent" : "agent → bridge";
}
