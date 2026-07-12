using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpBridge.Core.Protocol;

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

    public static T? Deserialize<T>(JsonElement element) =>
        element.Deserialize<T>(Options);
}
