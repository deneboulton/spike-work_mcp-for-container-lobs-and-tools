using System.Collections.Frozen;

namespace Fdc3.Core.Protocol;

// ============================================================================
// SchemaRefusals — the frames a bridge sends when it REFUSES an inbound message on the
// strength of the vendored schema (Fdc3BridgeOptions.InboundSchemaCheck = "refuse").
//
// The spec's instruction, verbatim (agent-bridging/spec.md, "Handling Malformed Messages"):
//
//   "When a request message is malformed the bridge MUST send a bridge error response message
//    with `BridgingError.MalformedMessage` error to the sender. For 'request only' message
//    exchanges, no specific error response schema is provided. Hence, the generic Bridge Error
//    Response Message schema should be used for such messages (with the type set to match the
//    request message type)."
//
// So there are two shapes of refusal and one rule for which applies. An exchange WITH a
// response frame is refused on that frame's type — a malformed `findIntentRequest` gets a
// `findIntentResponse`, because a response quotes its request's exchange. A Request-only
// exchange (`broadcastRequest`, every `PrivateChannel.*`) is refused on the generic
// `bridgeErrorResponse` shape carrying the REQUEST's own type — the spec's explicit answer to
// "there is no response type", and the reason `bridgeErrorResponse.schema.json` types `type` as
// a free string rather than an enum.
//
// Not in scope here: the handshake, refused by the connection protocol's own means (a close —
// before an agent is named there is nothing to correlate a response to); and responses an agent
// sends to the bridge's OWN requests, which are judged by the bind-or-MalformedMessage rule at
// the waiter that asked for them.
// ============================================================================

/// <summary>The <c>MalformedMessage</c> refusal for an inbound request, in whichever of the spec's two shapes applies.</summary>
public static class SchemaRefusals
{
    /// <summary>
    /// Request type → the type its refusal carries. For the six Request/Response exchanges that
    /// is the exchange's response type (the three from <see cref="IntentMessageTypes"/>, the three
    /// this bridge otherwise refuses as unimplemented in <see cref="UnsupportedExchanges"/>); for
    /// the seven Request-only exchanges it is the request type itself, on the generic error shape.
    /// Every literal is a schema's own <c>const</c>.
    /// </summary>
    private static readonly FrozenDictionary<string, string> RefusalType = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [IntentMessageTypes.FindIntentRequest] = IntentMessageTypes.FindIntentResponse,
        [IntentMessageTypes.FindIntentsByContextRequest] = IntentMessageTypes.FindIntentsByContextResponse,
        [IntentMessageTypes.RaiseIntentRequest] = IntentMessageTypes.RaiseIntentResponse,
        ["openRequest"] = "openResponse",
        ["findInstancesRequest"] = "findInstancesResponse",
        ["getAppMetadataRequest"] = "getAppMetadataResponse",

        ["broadcastRequest"] = "broadcastRequest",
        [PrivateChannelMessageTypes.Broadcast] = PrivateChannelMessageTypes.Broadcast,
        [PrivateChannelMessageTypes.OnAddContextListener] = PrivateChannelMessageTypes.OnAddContextListener,
        [PrivateChannelMessageTypes.OnUnsubscribe] = PrivateChannelMessageTypes.OnUnsubscribe,
        [PrivateChannelMessageTypes.OnDisconnect] = PrivateChannelMessageTypes.OnDisconnect,
        ["PrivateChannel.eventListenerAdded"] = "PrivateChannel.eventListenerAdded",
        ["PrivateChannel.eventListenerRemoved"] = "PrivateChannel.eventListenerRemoved",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Can a schema-invalid <paramref name="requestType"/> be ANSWERED with a refusal, and under
    /// which <c>type</c>? False only for a type the bridging protocol does not define as a request.
    /// </summary>
    public static bool TryRefusalType(string requestType, out string refusalType) =>
        RefusalType.TryGetValue(requestType, out refusalType!);

    /// <summary>
    /// The refusal frame: <c>bridgeErrorResponse</c> shape, <c>payload.error</c> and the single
    /// <c>errorDetails</c> item both <c>MalformedMessage</c>, this bridge as the single
    /// <c>errorSource</c> — the same shape <see cref="UnsupportedExchanges.Refusal"/> uses, because
    /// in both cases the refusal is the bridge's own and no peer was asked.
    /// </summary>
    public static BridgeErrorResponseMessage MalformedMessage(string refusalType, string requestUuid, string containerAgentName, DateTimeOffset timestamp) => new()
    {
        Type = refusalType,
        Payload = new ErrorResponsePayload { Error = BridgingError.MalformedMessage },
        Meta = new BridgeErrorResponseMeta
        {
            RequestUuid = requestUuid,
            ResponseUuid = Guid.NewGuid().ToString(),
            Timestamp = timestamp,
            ErrorSources = [new DesktopAgentIdentifier { DesktopAgent = containerAgentName }],
            ErrorDetails = [BridgingError.MalformedMessage],
        },
    };
}
