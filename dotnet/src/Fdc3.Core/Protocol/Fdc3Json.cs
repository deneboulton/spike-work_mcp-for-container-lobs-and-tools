using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

/// <summary>
/// JSON conventions for the FDC3 Desktop Agent Bridging wire.
///
/// Deliberately its own options instance rather than a reuse of
/// <c>Platform.Core.Protocol.PlatformJson</c>: that one is a contract with our own
/// TypeScript packages and is free to change with them, whereas this one answers to an
/// external standard. Two wires, two sets of conventions, no shared fate.
///
/// Note what is NOT relied on here: the camelCase naming policy. Every field on every
/// bridging record carries an explicit <see cref="JsonPropertyNameAttribute"/> taken
/// verbatim from the vendored schema, because names like <c>supportedFDC3Versions</c>
/// are not derivable from a C# identifier by any policy. The policy is still set as a
/// backstop for anything (like a dictionary key) that never sees an attribute.
/// </summary>
public static class Fdc3Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // The bridging schemas set "additionalProperties": false / "unevaluatedProperties":
        // false almost everywhere, so an unknown field is a genuine mismatch. We do not fail
        // on it (a peer implementing a later experimental revision would be rejected wholesale
        // for one extra key), but we never round-trip it either — the bridge re-emits only
        // what it understands.
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] ToUtf8Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>
    /// Bind an untrusted payload, answering "is this the shape it claims to be?" with a bool
    /// rather than an exception. The ONLY way this bridge should bind a frame that came off a
    /// socket.
    ///
    /// This exists because the obvious spelling is quietly wrong. <c>Deserialize&lt;T&gt;</c>
    /// returns null for the JSON literal <c>null</c>, so a `payload is null` check reads like
    /// full coverage — but every bridging payload record marks its schema-required members
    /// <c>required</c>, and System.Text.Json enforces those by THROWING
    /// <see cref="JsonException"/>, not by returning null. So the one malformation that actually
    /// matters (a member the schema demands is absent) took the exception path instead of the
    /// null path, and the null check it flowed past was near-dead code.
    ///
    /// Where that escaped to is the point. On the request side the throw unwound through the
    /// receive loop and killed the socket, so an agent that omitted a required member got a dead
    /// connection instead of the <c>MalformedMessage</c> the spec asks for — the bridge's own
    /// conformance failure, in the branch written to answer someone else's. On the response side
    /// it escaped a collation callback, letting one malformed peer answer fail a fan-out that had
    /// other peers' good answers in hand. Both are the same bug, and both are why binding
    /// defensively is a protocol-layer default rather than a call-site precaution.
    ///
    /// Only <see cref="JsonException"/> is caught: that is "the bytes are not this shape", which
    /// is a verdict about the peer. Anything else is a fault in us and must not be swallowed.
    /// </summary>
    public static bool TryBind<T>(JsonElement payload, out T bound) where T : class
    {
        try
        {
            bound = payload.Deserialize<T>(Options)!;
            return bound is not null;
        }
        catch (JsonException)
        {
            bound = null!;
            return false;
        }
    }
}
