using System.Text.Json;
using Json.Schema;

namespace Platform.Core.Bridge;

/// <summary>
/// The single place a JSON Schema is evaluated. Both directions of a tool contract run
/// through it — arguments on the way in (<see cref="ProviderResolver"/>) and structured
/// results on the way out (the front end's catalog) — as does any front end validating
/// against a schema of its own, so an unusable schema, and the shape of a failure detail,
/// read identically whichever contract was broken.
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
        return Validate(schema, instance);
    }

    /// <summary>
    /// The same verdict against an ALREADY-PARSED schema, and optionally against caller-supplied
    /// evaluation options.
    ///
    /// <para>Both exist for a schema set that is fixed rather than registered per app: parsing a
    /// standard vocabulary on every message would be waste, and a set whose documents
    /// <c>$ref</c> each other needs its own populated <see cref="EvaluationOptions.SchemaRegistry"/>
    /// to resolve them. Keeping that behind this method rather than letting a caller reach for
    /// <c>Evaluate</c> directly is what stops a second style of violation message appearing —
    /// this repo has one evaluator and one failure vocabulary, whichever contract failed.</para>
    /// </summary>
    public static string? Validate(JsonSchema schema, JsonElement instance, EvaluationOptions? options = null)
    {
        var result = schema.Evaluate(instance, options ?? new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
        if (result.IsValid) return null;
        // A failed evaluation is not obliged to explain itself per-node: `Details` is only
        // populated for the structured output formats, and even then a keyword that fails by
        // *succeeding* — `not` is the plain case — leaves every node error-free. So the
        // breakdown is a best effort, and the verdict has to survive without it.
        //
        // Hierarchical rather than List, and walked through INVALID nodes only. The flat list
        // reports every node that recorded an error, including the losing branch of an `anyOf`
        // that passed on another branch — so a frame whose `meta.source` was a perfectly good
        // AppIdentifier came back complaining that it lacked a DesktopAgentIdentifier's
        // `desktopAgent`. An integrator reading that would "fix" a member that was never wrong.
        // Following only failed nodes keeps the passed alternative's noise out. Distinct, because
        // two `allOf` branches that reach the same node report the same error twice.
        var details = Errors(result).Distinct(StringComparer.Ordinal).Take(5);
        var detail = string.Join("; ", details);
        // Callers splice this into an LLM-facing error, so an empty string would report a
        // rejection with no reason and a dangling colon. Falling back to `null` is worse
        // still: that is this method's "valid" answer, and would let the instance through.
        return detail.Length > 0 ? detail : "does not match the schema";
    }

    private static IEnumerable<string> Errors(EvaluationResults node)
    {
        if (node.IsValid) yield break;
        if (node.Errors is { Count: > 0 })
        {
            foreach (var error in node.Errors) yield return $"{node.InstanceLocation}: {error.Value}";
        }
        foreach (var child in node.Details ?? [])
        {
            foreach (var error in Errors(child)) yield return error;
        }
    }
}
