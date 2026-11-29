using System.Text.Json;
using System.Text.Json.Serialization;

namespace Platform.Core.Protocol;

/// <summary>
/// JSON conventions for the platform wire protocol. Must match the TypeScript side
/// (packages/interop/src/protocol): camelCase names, nulls omitted.
/// </summary>
public static class PlatformJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, Options);

    private static readonly JsonElement JsonNull = ParseNull();

    private static JsonElement ParseNull()
    {
        // Clone() copies the element out of the document, so the document can be disposed at once.
        using var document = JsonDocument.Parse("null");
        return document.RootElement.Clone();
    }

    /// <summary>
    /// "No value" read as JSON null. A TypeScript sender that has nothing to send leaves the member
    /// out entirely (JSON drops an undefined value), which binds here as an UNDEFINED element:
    /// neither null nor a value, and unserialisable. A .NET sender with nothing to send writes null.
    /// Applying this wherever a peer's value enters the bridge (a reply's payload, a deferral's
    /// result) makes the two languages mean the same thing by "nothing", and spares every consumer
    /// a case for it.
    /// </summary>
    public static JsonElement NullIfAbsent(JsonElement value) =>
        value.ValueKind == JsonValueKind.Undefined ? JsonNull : value;

    public static T? Deserialize<T>(JsonElement element) =>
        element.Deserialize<T>(Options);
}
