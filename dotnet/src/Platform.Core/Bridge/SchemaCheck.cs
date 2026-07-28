using System.Text.Json;
using Json.Schema;

namespace Platform.Core.Bridge;

/// <summary>
/// The single place a registered JSON Schema is evaluated. Both directions of a tool
/// contract run through it — arguments on the way in (<see cref="ProviderResolver"/>)
/// and structured results on the way out (the front end's catalog) — so an unusable
/// schema, and the shape of a failure detail, read identically whichever half of the
/// contract was broken.
///
/// The five-failure cap is deliberate: the detail is destined for an LLM's error text,
/// where the first few violations are what gets the retry right and a full evaluation
/// tree is just tokens.
/// </summary>
public static class SchemaCheck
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
        // A failed evaluation is not obliged to explain itself per-node: `Details` is only
        // populated for the structured output formats, and even under List a keyword that
        // fails by *succeeding* — `not` is the plain case — leaves every node error-free.
        // So the breakdown is a best effort, and the verdict has to survive without it.
        var details = (result.Details ?? [])
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation}: {e.Value}"))
            .Take(5);
        var detail = string.Join("; ", details);
        // Callers splice this into an LLM-facing error, so an empty string would report a
        // rejection with no reason and a dangling colon. Falling back to `null` is worse
        // still: that is this method's "valid" answer, and would let the instance through.
        return detail.Length > 0 ? detail : "does not match the registered schema";
    }
}
