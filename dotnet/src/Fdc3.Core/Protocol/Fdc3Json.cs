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
}
