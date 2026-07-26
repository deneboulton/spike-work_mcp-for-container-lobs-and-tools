using System.Text.Json;

namespace McpBridge.Core.Protocol;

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

    public static Envelope Create(string kind, string topic, Participant source, object? payload, string? correlationId = null) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Kind = kind,
        Topic = topic,
        CorrelationId = correlationId,
        Source = source,
        Ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        Payload = PlatformJson.ToElement(payload),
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

    public static PlatformBusException From(ErrorPayload payload) =>
        new(payload.Code, payload.Message, payload.Retryable);
}
