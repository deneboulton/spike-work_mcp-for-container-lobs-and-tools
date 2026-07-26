using System.Text.Json;
using Json.Schema;

namespace McpBridge.Core.Bridge;

/// <summary>
/// The single place a registered JSON Schema is evaluated. Both directions of a tool
/// contract run through it — arguments on the way in (<see cref="ProviderResolver"/>)
/// and structured results on the way out (<see cref="ToolCatalog"/>) — so an unusable
/// schema, and the shape of a failure detail, read identically whichever half of the
/// contract was broken.
///
/// The five-failure cap is deliberate: the detail is destined for an LLM's error text,
/// where the first few violations are what gets the retry right and a full evaluation
/// tree is just tokens.
/// </summary>
internal static class SchemaCheck
{
    /// <summary>Null when <paramref name="instance"/> satisfies the schema, else the detail.</summary>
    public static string? Validate(JsonElement schemaElement, JsonElement instance)
    {
        JsonSchema schema;
        try
        {
            schema = JsonSchema.FromText(schemaElement.GetRawText());
        }
        catch (Exception ex)
        {
            return $"registered schema is unusable: {ex.Message}";
        }
        var result = schema.Evaluate(instance, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid) return null;
        var details = result.Details
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation}: {e.Value}"))
            .Take(5);
        return string.Join("; ", details);
    }
}
