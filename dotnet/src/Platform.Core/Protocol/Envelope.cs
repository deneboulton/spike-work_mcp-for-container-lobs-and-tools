using System.Text.Json;

namespace Platform.Core.Protocol;

/// <summary>
/// The platform wire envelope. Keep in sync with
/// packages/interop/src/protocol/envelope.ts.
/// </summary>
public sealed record Envelope
{
    public const int ProtocolVersion = 1;

    public int V { get; init; } = ProtocolVersion;
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Topic { get; init; }
    public string? CorrelationId { get; init; }
    public required Participant Source { get; init; }
    public long Ts { get; init; }
    public JsonElement Payload { get; init; }

    /// <summary>
    /// W3C trace context, as the <c>traceparent</c> header string, so a hop on the other side
    /// of this envelope can record its span under the sender's rather than starting a trace of
    /// its own. Spelled exactly like the header, lower-case, in both languages: a reader who
    /// knows the field from an HTTP request should recognise it here, and the two twins must
    /// not be left to a casing policy to agree on.
    ///
    /// <para>Optional, and absent is the normal case — a producer with no ambient span sends
    /// the envelope it always sent. It rides every <see cref="MessageKind"/>, a publish
    /// included: a broadcast is a hop too, and a tree that silently lost its fan-out legs
    /// would read as complete when it is not. Carried as the string rather than parsed
    /// (see <c>Diagnostics/TraceContext</c>) because a malformed value is treated as absent,
    /// never as a protocol error: trace context is an operator's convenience riding on a
    /// caller's message, and must never cost the caller its call.</para>
    ///
    /// <para><c>tracestate</c> deliberately does not travel. It is vendor-routing state whose
    /// value means nothing without the vendor that wrote it, and nothing in this platform reads
    /// it; an unread field on every envelope would be cargo. Revisit if a real backend asks.</para>
    /// </summary>
    public string? Traceparent { get; init; }

    /// <summary>
    /// <paramref name="traceparent"/> is a trailing optional rather than a second overload so
    /// that every existing call site compiles unchanged and the record stays immutable — the
    /// context is decided at the moment the envelope is minted, never patched on afterwards.
    /// </summary>
    public static Envelope Create(string kind, string topic, Participant source, object? payload, string? correlationId = null, string? traceparent = null) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Kind = kind,
        Topic = topic,
        CorrelationId = correlationId,
        Source = source,
        Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Payload = PlatformJson.ToElement(payload),
        Traceparent = traceparent,
    };
}

public sealed record Participant(string AppId, string InstanceId);

public static class MessageKind
{
    public const string Publish = "publish";
    public const string Request = "request";
    public const string Response = "response";
    public const string Error = "error";

    /// <summary>
    /// Interim, NON-terminal update for an in-flight request. Correlated exactly like a
    /// response (CorrelationId = the request Id) and delivered to the requester's reply
    /// inbox, but it does not settle the pending request. Progress narration rides this
    /// kind. It is optional by design because it is advisory: zero or more frames may
    /// precede the one terminal reply, and a call that wants no narration simply receives
    /// none. Only the router/kernel/bridge emit and relay it; the bridge only ever
    /// RECEIVES it (see BusConnection).
    /// </summary>
    public const string Progress = "progress";
}

/// <summary>Well-known topic space. Keep in sync with envelope.ts (+ kernel.ts).</summary>
public static class Topics
{
    public const string Control = "platform/control";

    /// <summary>
    /// App→bridge sampling requests (<c>sampling/createMessage</c>, the inverted arrow). A
    /// desk asks the connected MCP client's LLM to complete some messages; the bridge answers
    /// on the requester's reply inbox. Bridge-owned in app-direct; kernel-owned (and forwarded
    /// to <see cref="KernelBridge"/>) in kernel topology.
    /// </summary>
    public const string Sampling = "platform/sampling";

    // Kernel topology (see KernelMessages.cs): the bridge's control link to the
    // kernel, and the validated satellite ingress it submits invocations through.
    public const string KernelBridge = "platform/kernel/bridge";
    public const string KernelIngress = "platform/kernel/ingress";

    /// <summary>
    /// Questions for the platform provider. The bridge asks only one here: whether an API key an
    /// MCP client presented is live (<see cref="KernelQueryApiKeyVerify"/>).
    /// </summary>
    public const string KernelQuery = "platform/kernel/query";

    public static string Intent(string intentName) => $"platform/intents/{intentName}";
    public static string Channel(string channelId) => $"platform/channels/{channelId}";
    public static string Broadcast(string contextType) => $"platform/broadcast/{contextType}";
    public static string Replies(string instanceId) => $"platform/replies/{instanceId}";
}

/// <summary>Wire shape of a structured error (payload of kind "error" envelopes).</summary>
public sealed record ErrorPayload
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public Dictionary<string, JsonElement>? Details { get; init; }
    public bool Retryable { get; init; }
}

/// <summary>Stable machine-readable error codes, mirrored from errors.ts.</summary>
public static class ErrorCodes
{
    public const string Timeout = "TIMEOUT";
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string NoHandler = "NO_HANDLER";
    public const string AmbiguousHandler = "AMBIGUOUS_HANDLER";
    public const string Disconnected = "DISCONNECTED";
    public const string HandlerError = "HANDLER_ERROR";
    public const string Aborted = "ABORTED";
    public const string ProtocolError = "PROTOCOL_ERROR";

    /// <summary>
    /// The caller is who it says it is (or cannot prove otherwise) but is not permitted to do
    /// this. Distinct from <see cref="ValidationFailed"/> on purpose: a malformed message is the
    /// sender's mistake and can be fixed by sending a better one, whereas this is a policy
    /// refusal. The kernel raises it (attested registration, satellite ingress); the bridge only
    /// ever receives it, and passes the code through untranslated.
    /// </summary>
    public const string Unauthorized = "UNAUTHORIZED";

    public const string Internal = "INTERNAL";

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        Timeout, ValidationFailed, NoHandler, AmbiguousHandler, Disconnected, HandlerError, Aborted, ProtocolError,
        Unauthorized, Internal,
    };

    /// <summary>
    /// A code this build knows, or <see cref="Internal"/> for one it does not. The same rule as
    /// <c>fromSerialized</c> in errors.ts, so both languages read one wire the same way: a newer
    /// peer's new code degrades to the generic one instead of reaching a switch that cannot name it.
    /// </summary>
    public static string Normalize(string code) => Known.Contains(code) ? code : Internal;
}

/// <summary>An error that crossed the platform bus (or should be sent across it).</summary>
public sealed class PlatformBusException : Exception
{
    public string Code { get; }
    public bool Retryable { get; }

    public PlatformBusException(string code, string message, bool retryable = false, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
        Retryable = retryable;
    }

    public ErrorPayload ToPayload() => new() { Code = Code, Message = Message, Retryable = Retryable };

    /// <summary>Read an error received from a peer; an unknown code reads as <see cref="ErrorCodes.Internal"/>.</summary>
    public static PlatformBusException From(ErrorPayload payload) =>
        new(ErrorCodes.Normalize(payload.Code), payload.Message, payload.Retryable);
}
