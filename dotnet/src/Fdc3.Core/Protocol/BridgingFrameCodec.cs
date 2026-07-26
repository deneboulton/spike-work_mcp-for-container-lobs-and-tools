using System.Text.Json;

namespace Fdc3.Core.Protocol;

/// <summary>
/// Why a frame was refused. A closed set, because every member is a distinct operational
/// story — an oversized frame is a limit breach worth alerting on, a missing discriminator
/// is a peer implementing a different revision, unparseable bytes are a peer that is not a
/// Desktop Agent at all. Folding them into one "bad frame" would throw that away at exactly
/// the moment someone is debugging a connection that will not form.
/// </summary>
public enum FrameRejection
{
    /// <summary>Exceeded the configured byte budget. Nothing legitimate on this wire is that large.</summary>
    TooLarge,
    /// <summary>Not well-formed JSON.</summary>
    NotJson,
    /// <summary>Well-formed JSON, but not an object — every bridging message is `{ type, payload, meta }`.</summary>
    NotAnObject,
    /// <summary>No `type`, or a `type` that is not a non-empty string.</summary>
    MissingType,
    /// <summary>No `payload` object. Required by every message schema, including the empty-ish ones.</summary>
    MissingPayload,
    /// <summary>No `meta` object.</summary>
    MissingMeta,
    /// <summary>Shape was right, but the typed payload/meta for this `type` would not bind.</summary>
    PayloadMismatch,
}

/// <summary>
/// A structurally valid bridging frame: the discriminator, plus the two objects still in
/// their unparsed form. Decoding stops here on purpose — routing decides *which* typed shape
/// applies from <see cref="Type"/> and the connection state, and a codec that guessed would
/// have to know the whole message set.
/// </summary>
public sealed record BridgingFrame(string Type, JsonElement Payload, JsonElement Meta, JsonDocument Document) : IDisposable
{
    /// <summary>
    /// Bind this frame to one of the typed message records. Returns null rather than throwing:
    /// a peer sending a well-formed frame with the wrong body is a protocol event to answer,
    /// not an exception to unwind a receive loop with.
    /// </summary>
    public T? Bind<T>() where T : class
    {
        try
        {
            return Document.RootElement.Deserialize<T>(Fdc3Json.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose() => Document.Dispose();
}

/// <summary>The outcome of <see cref="BridgingFrameCodec.Decode"/>. Exactly one arm is populated.</summary>
public readonly record struct FrameDecodeResult(BridgingFrame? Frame, FrameRejection? Rejection, string? Reason)
{
    public bool IsOk => Frame is not null;

    public static FrameDecodeResult Ok(BridgingFrame frame) => new(frame, null, null);
    public static FrameDecodeResult Rejected(FrameRejection rejection, string reason) => new(null, rejection, reason);
}

/// <summary>
/// Parse and serialize Desktop Agent Bridging frames.
///
/// Two design commitments, both about what a hostile or broken local process can do to us:
///
///   BOUNDED. A frame is refused above <see cref="DefaultMaxFrameBytes"/> — 1 MiB, the same
///   ceiling the dev platform hub already sets in `WebSocketHubHandler`. Loopback is not an
///   authorisation boundary ("any local process can reach the socket"), so the memory budget
///   cannot be left to the peer's good manners.
///
///   NO ESCAPING EXCEPTIONS. Malformed input yields a <see cref="FrameRejection"/>, never a
///   throw. A receive loop that has to catch JsonException to stay alive is one refactor away
///   from a bridge that a single bad byte can take down, and the caller needs the *reason*
///   anyway to decide between answering and closing.
/// </summary>
public static class BridgingFrameCodec
{
    /// <summary>1 MiB. Matches the platform WebSocket hub's existing ceiling.</summary>
    public const int DefaultMaxFrameBytes = 1024 * 1024;

    public static byte[] Encode<T>(T message) => Fdc3Json.ToUtf8Bytes(message);

    /// <summary>
    /// Validate the envelope shape of one UTF-8 frame. The returned <see cref="BridgingFrame"/>
    /// owns a <see cref="JsonDocument"/> and must be disposed by the caller.
    /// </summary>
    public static FrameDecodeResult Decode(ReadOnlySpan<byte> utf8, int maxFrameBytes = DefaultMaxFrameBytes)
    {
        if (utf8.Length > maxFrameBytes)
        {
            return FrameDecodeResult.Rejected(
                FrameRejection.TooLarge, $"frame of {utf8.Length} bytes exceeds the {maxFrameBytes} byte limit");
        }

        JsonDocument document;
        try
        {
            var reader = new Utf8JsonReader(utf8);
            document = JsonDocument.ParseValue(ref reader);
            // ParseValue stops at the end of the first value, so trailing junk after a valid
            // object would otherwise pass silently. One frame is one message.
            if (reader.BytesConsumed != utf8.Length)
            {
                document.Dispose();
                return FrameDecodeResult.Rejected(FrameRejection.NotJson, "trailing content after the JSON value");
            }
        }
        catch (JsonException ex)
        {
            return FrameDecodeResult.Rejected(FrameRejection.NotJson, ex.Message);
        }

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            // Read the kind before disposing: every JsonElement is a view onto the document,
            // so it is dead the instant the document is.
            var kind = root.ValueKind;
            document.Dispose();
            return FrameDecodeResult.Rejected(FrameRejection.NotAnObject, $"root is {kind}, expected an object");
        }

        if (!root.TryGetProperty("type", out var typeElement)
            || typeElement.ValueKind != JsonValueKind.String
            || typeElement.GetString() is not { Length: > 0 } type)
        {
            document.Dispose();
            return FrameDecodeResult.Rejected(FrameRejection.MissingType, "no non-empty string `type`");
        }

        if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            return FrameDecodeResult.Rejected(FrameRejection.MissingPayload, "no `payload` object");
        }

        if (!root.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            return FrameDecodeResult.Rejected(FrameRejection.MissingMeta, "no `meta` object");
        }

        return FrameDecodeResult.Ok(new BridgingFrame(type, payload, meta, document));
    }
}
