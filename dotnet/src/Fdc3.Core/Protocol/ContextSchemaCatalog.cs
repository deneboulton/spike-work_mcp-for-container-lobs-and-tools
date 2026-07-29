using System.Reflection;
using System.Text.Json;
using Json.Schema;
using Platform.Core.Bridge;

namespace Fdc3.Core.Protocol;

// ============================================================================
// ContextSchemaCatalog — the FDC3 STANDARD context vocabulary, as a validator.
//
// The spec asks a Desktop Agent to do this: "Intents represent a contract with expected
// behavior if an app asserts that it supports the intent. Where this contract is
// enforceable by schema (for example, return object types), the FDC3 API implementation
// SHOULD enforce compliance and return an error if the interface is not met."
// (website/docs/api/spec.md). The machine-readable half of that contract is the standard
// context schemas, which is why this class exists rather than a hand-written rule set: the
// vendored `*.schema.json` files ARE the check, loaded and evaluated, never transcribed.
//
// TWO PROPERTIES DECIDE THE STRICTNESS, and both come from the schemas themselves.
//
//   EXTRA FIELDS ARE LEGAL, ALWAYS. context.schema.json's BaseContext sets
//   `"additionalProperties": true`, and the standard's prose says why: "The FDC3 context
//   type, and all derived types, define the minimum set of fields a context data object of
//   a particular type can be expected to have, but this can always be extended with custom
//   fields as appropriate" (website/docs/context/spec.md). A validator that rejected a
//   fdc3.instrument carrying a desk's own annotations would break traffic the standard
//   explicitly blesses — so the rule enforced here is a floor, never a ceiling.
//
//   AN UNKNOWN TYPE IS NOT AN ERROR. The vocabulary is open by design: "For non-standard
//   types, e.g. those defined and used by a particular organization, the convention is to
//   prefix them with an organization-specific namespace, e.g. `blackrock.fund`"
//   (website/docs/context/spec.md). This container's own desks trade in `demo.fx.order`
//   and `gallery.banner`. So a type with no standard schema degrades to the BASE context
//   schema — the one rule every context obeys — and passes.
//
// WHERE THE FILES COME FROM. They are embedded resources, taken straight out of the
// vendored spec tree by Fdc3.Core.csproj (see the comment there). A missing set is a
// startup failure, deliberately: silently validating nothing is the one outcome worse than
// refusing to start, because every raise would then be waved through by a bridge still
// claiming in its docs to check them.
// ============================================================================

/// <summary>
/// Validates an FDC3 context against the standard context schemas vendored in
/// <c>spec/fdc3/v2.2.3/packages/fdc3-context/schemas/context/</c>.
///
/// <para>Concrete rather than an interface on purpose: this is a lookup table over immutable
/// spec files, not a behavioural seam. There is no second implementation to compose — a
/// deployment that validated against a different set of context schemas would not be speaking
/// FDC3 — so an interface here would buy a test double for a class whose whole content is the
/// data it loads.</para>
/// </summary>
public sealed class ContextSchemaCatalog
{
    /// <summary>The manifest-resource prefix set by <c>Fdc3.Core.csproj</c>'s <c>LogicalName</c>.</summary>
    private const string ResourcePrefix = "Fdc3.Core.SpecSchemas.";
    private const string BaseSchemaResource = ResourcePrefix + "context.schema.json";

    private readonly JsonSchema _base;
    private readonly Dictionary<string, JsonSchema> _byType;
    private readonly EvaluationOptions _options;

    /// <summary>
    /// Load and index every embedded standard context schema. Throws if the set is absent or
    /// unusable — see the class remarks for why that is a startup failure rather than a
    /// degradation.
    /// </summary>
    public ContextSchemaCatalog()
    {
        var assembly = typeof(ContextSchemaCatalog).Assembly;
        _options = new EvaluationOptions { OutputFormat = OutputFormat.List };

        // Text and `$id` for every embedded document, indexed BEFORE anything is built. The
        // ordering matters: JsonSchema.Net resolves `$ref` eagerly at BUILD time, so a document
        // built before its dependency would send the registry looking for an id nobody has yet.
        var texts = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .ToDictionary(n => n, n => ReadResource(assembly, n), StringComparer.Ordinal);
        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (resource, text) in texts)
        {
            if (IdOf(text) is { } id && !byId.TryAdd(id, resource))
            {
                throw new InvalidOperationException($"two embedded FDC3 schemas both declare `$id` '{id}' ('{resource}' and '{byId[id]}')");
            }
        }

        // A private schema registry, not SchemaRegistry.Global: these documents are this
        // catalog's business, and publishing ~30 spec `$id`s process-wide would let an unrelated
        // caller's `$ref` resolve against them by accident — and would make a second catalog in
        // the same process collide with the first.
        //
        // `Fetch` carries the load-bearing part. The registry DOWNLOADS an unresolved `$id` when
        // given a fetcher, and every id in this set is a live https URL on fdc3.finos.org — so a
        // missing document could quietly become a network call validating a raise against
        // whatever the website serves today. Instead the fetcher resolves out of the embedded set
        // and refuses everything else: the vendored copy is the only source, and this is also
        // exactly the demand-driven build order the eager `$ref` resolution needs, since a
        // reference to a not-yet-built sibling arrives here and builds it on the spot.
        var build = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        var built = new Dictionary<string, JsonSchema>(StringComparer.Ordinal);
        var building = new HashSet<string>(StringComparer.Ordinal);

        JsonSchema Load(string resource)
        {
            if (built.TryGetValue(resource, out var already)) return already;
            if (!building.Add(resource))
            {
                // Unreachable for the vendored set (its reference graph is acyclic), and a
                // deliberate throw rather than a stack overflow if a future spec revision makes
                // it otherwise.
                throw new InvalidOperationException($"circular `$ref` while building embedded FDC3 schema '{resource}'");
            }
            try
            {
                var schema = JsonSchema.FromText(texts[resource], build);
                built[resource] = schema;
                return schema;
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException($"embedded FDC3 schema '{resource}' could not be built", ex);
            }
            finally
            {
                building.Remove(resource);
            }
        }

        build.SchemaRegistry.Fetch = (uri, _) =>
        {
            // The registry asks by absolute id; a fragment (`context.schema.json#/definitions/
            // BaseContext`) addresses a location INSIDE the document, so the document is keyed by
            // the id without it.
            var id = uri.GetLeftPart(UriPartial.Query);
            if (byId.TryGetValue(id, out var resource)) return Load(resource);
            throw new InvalidOperationException(
                $"FDC3 schema '{uri}' is referenced by the vendored context schemas but is not embedded in {assembly.GetName().Name}, " +
                "and this catalog does not fetch schemas over the network");
        };

        if (!texts.ContainsKey(BaseSchemaResource))
        {
            throw new InvalidOperationException(
                $"the FDC3 standard context schemas are missing from {assembly.GetName().Name}: no embedded resource '{BaseSchemaResource}'. " +
                "They are embedded from spec/fdc3/v2.2.3/packages/fdc3-context/schemas/context/ — check that tree exists in the build.");
        }
        _base = Load(BaseSchemaResource);

        _byType = new Dictionary<string, JsonSchema>(StringComparer.Ordinal);
        foreach (var (resource, text) in texts)
        {
            if (StandardTypeOf(text) is not { } type) continue;
            if (!_byType.TryAdd(type, Load(resource)))
            {
                throw new InvalidOperationException($"two embedded FDC3 context schemas both declare type '{type}' (second: '{resource}')");
            }
        }
        if (_byType.Count == 0)
        {
            throw new InvalidOperationException(
                $"no typed FDC3 context schemas were embedded in {assembly.GetName().Name} — only the base schema was found");
        }
    }

    /// <summary>The standard context types this catalog can validate, e.g. <c>fdc3.instrument</c>.</summary>
    public IReadOnlyCollection<string> StandardTypes => _byType.Keys;

    /// <summary>True if <paramref name="type"/> has a standard schema (rather than degrading to the base).</summary>
    public bool IsStandardType(string type) => _byType.ContainsKey(type);

    /// <summary>
    /// Null when <paramref name="context"/> is a well-formed FDC3 context, else a detail naming
    /// the schema it failed and the first few violations.
    ///
    /// <para>The returned text says WHICH schema was applied, because the caller pairs this gate
    /// with the target's registered <c>inputSchema</c> and an operator reading a refusal has to
    /// know which contract was broken: "this is not a valid fdc3.instrument" is a fact about the
    /// context, "this app does not accept it" is a fact about the app.</para>
    /// </summary>
    public string? Validate(JsonElement context)
    {
        // The structural rule first, and not by schema. `type` is what SELECTS the schema, so it
        // has to be read before one can be chosen; and the base schema types it merely as a
        // string, which would admit `""` — a type that names nothing, routes nowhere, and would
        // pick the base schema by accident rather than by the open-vocabulary rule below.
        if (context.ValueKind != JsonValueKind.Object
            || !context.TryGetProperty("type", out var t)
            || t.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(t.GetString()))
        {
            return "context must be an object with a non-empty string `type`";
        }

        var type = t.GetString()!;
        if (_byType.TryGetValue(type, out var schema))
        {
            var detail = SchemaCheck.Validate(schema, context, _options);
            return detail is null ? null : $"not a valid `{type}`: {detail}";
        }

        // Open vocabulary: an unrecognised type is an app's or an organisation's own, and the
        // base schema is the only contract it signed up to.
        var baseDetail = SchemaCheck.Validate(_base, context, _options);
        return baseDetail is null ? null : $"`{type}` is not a standard context type and does not satisfy the base FDC3 context schema: {baseDetail}";
    }

    /// <summary>
    /// The <c>type</c> a schema pins itself to, read from the <c>const</c> its first
    /// <c>allOf</c> branch declares (<c>"type": { "const": "fdc3.instrument" }</c>) — the shape
    /// every derived standard schema shares. Null for <c>context.schema.json</c>, which pins
    /// nothing because it is the base.
    ///
    /// <para>Derived from the schema's own content rather than from its file name, because the
    /// two genuinely disagree: <c>transactionresult.schema.json</c> declares
    /// <c>fdc3.transactionResult</c>, and a file-name rule would index it under a type no app
    /// will ever send.</para>
    /// </summary>
    /// <summary>The document's absolute <c>$id</c> — the key every cross-file <c>$ref</c> resolves onto.</summary>
    private static string? IdOf(string schemaText)
    {
        using var doc = JsonDocument.Parse(schemaText);
        return doc.RootElement.TryGetProperty("$id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
    }

    private static string? StandardTypeOf(string schemaText)
    {
        using var doc = JsonDocument.Parse(schemaText);
        if (!doc.RootElement.TryGetProperty("allOf", out var allOf) || allOf.ValueKind != JsonValueKind.Array) return null;
        foreach (var branch in allOf.EnumerateArray())
        {
            if (branch.ValueKind == JsonValueKind.Object
                && branch.TryGetProperty("properties", out var properties)
                && properties.ValueKind == JsonValueKind.Object
                && properties.TryGetProperty("type", out var typeProperty)
                && typeProperty.ValueKind == JsonValueKind.Object
                && typeProperty.TryGetProperty("const", out var constant)
                && constant.ValueKind == JsonValueKind.String)
            {
                return constant.GetString();
            }
        }
        return null;
    }

    private static string ReadResource(Assembly assembly, string resource)
    {
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"embedded resource '{resource}' disappeared between enumeration and read");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
