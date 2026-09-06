using System.Reflection;
using System.Text.Json;
using Json.Schema;

namespace Fdc3.Core.Protocol;

/// <summary>
/// A fixed set of vendored JSON Schema documents whose <c>$ref</c>s resolve only onto each
/// other — the machinery under <see cref="ContextSchemaCatalog"/>, and the same machinery the
/// bridging schemas need, so it lives once.
///
/// <para>Two properties carry the weight. The registry is PRIVATE, not
/// <c>SchemaRegistry.Global</c>: publishing ~100 spec <c>$id</c>s process-wide would let an
/// unrelated caller's <c>$ref</c> resolve against them by accident, and would make a second set in
/// the same process collide with the first. And the fetcher REFUSES THE NETWORK: JsonSchema.Net
/// downloads an unresolved <c>$id</c> when handed a fetcher, and every id in the FDC3 set is a
/// live https URL on fdc3.finos.org, so a missing document could quietly become a network call
/// validating a frame against whatever the website serves today. Here it resolves out of the
/// supplied documents and throws for anything else — the vendored copy is the only source.</para>
///
/// <para>Documents are built on demand, because JsonSchema.Net resolves <c>$ref</c> eagerly at
/// BUILD time: a document built before its dependency would send the registry looking for an id
/// nobody has yet, and demand-driven building through the fetcher is exactly the order that
/// avoids it.</para>
/// </summary>
public sealed class SpecSchemaSet
{
    private readonly IReadOnlyDictionary<string, string> _texts;
    private readonly Dictionary<string, string> _byId;
    private readonly Dictionary<string, JsonSchema> _built = new(StringComparer.Ordinal);
    private readonly HashSet<string> _building = new(StringComparer.Ordinal);
    private readonly BuildOptions _build;
    private readonly string _origin;
    private readonly Lock _gate = new();

    /// <summary>
    /// <paramref name="documents"/> maps a caller-chosen name (a resource name, a file name) to the
    /// VERBATIM schema text; <paramref name="origin"/> describes where they came from, for error
    /// messages only ("embedded in Fdc3.Core.dll", "spec/fdc3/v2.2.3/…"). Every document is
    /// passed through <see cref="Fdc3SchemaDialect.Normalise"/> here, so the set holds the form
    /// the evaluator can honour while the source stays untouched.
    /// </summary>
    public SpecSchemaSet(IReadOnlyDictionary<string, string> documents, string origin)
    {
        _texts = documents.ToDictionary(d => d.Key, d => Fdc3SchemaDialect.Normalise(d.Value), StringComparer.Ordinal);
        _origin = origin;
        _byId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, text) in documents)
        {
            if (IdOf(text) is { } id && !_byId.TryAdd(id, name))
            {
                throw new InvalidOperationException($"two FDC3 schemas {origin} both declare `$id` '{id}' ('{name}' and '{_byId[id]}')");
            }
        }

        _build = new BuildOptions { SchemaRegistry = new SchemaRegistry() };
        _build.SchemaRegistry.Fetch = (uri, _) =>
        {
            // The registry asks by absolute id; a fragment (`context.schema.json#/definitions/
            // BaseContext`) addresses a location INSIDE the document, so the document is keyed by
            // the id without it.
            var id = uri.GetLeftPart(UriPartial.Query);
            if (_byId.TryGetValue(id, out var name)) return LoadLocked(name);
            throw new InvalidOperationException(
                $"FDC3 schema '{uri}' is referenced by the schemas {origin} but is not among them, and this set does not fetch schemas over the network");
        };
    }

    /// <summary>Every document name this set was given.</summary>
    public IReadOnlyCollection<string> Names => _texts.Keys.ToArray();

    /// <summary>Where the documents came from, as given to the constructor — for messages.</summary>
    public string Origin => _origin;

    /// <summary>The raw text of one document, by name.</summary>
    public string Text(string name) => _texts.TryGetValue(name, out var text)
        ? text
        : throw new InvalidOperationException($"no FDC3 schema named '{name}' {_origin}");

    /// <summary>
    /// The built schema for <paramref name="name"/>, with every <c>$ref</c> it reaches already
    /// resolved within the set. Throws when the name is absent or the document (or anything it
    /// references) cannot be built — a set that silently validated nothing is the one outcome worse
    /// than refusing.
    /// </summary>
    public JsonSchema Get(string name)
    {
        if (!_texts.ContainsKey(name)) throw new InvalidOperationException($"no FDC3 schema named '{name}' {_origin}");
        lock (_gate) return LoadLocked(name);
    }

    /// <summary>
    /// Every document in an assembly's manifest under <paramref name="resourcePrefix"/>, keyed by
    /// the resource name with the prefix removed — so the keys read as the spec's own
    /// <c>directory/file</c> names.
    /// </summary>
    public static SpecSchemaSet FromEmbedded(Assembly assembly, string resourcePrefix)
    {
        var texts = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(resourcePrefix, StringComparison.Ordinal))
            .ToDictionary(n => n[resourcePrefix.Length..], n => ReadResource(assembly, n), StringComparer.Ordinal);
        return new SpecSchemaSet(texts, $"embedded in {assembly.GetName().Name}");
    }

    /// <summary>
    /// Every document in a directory tree, keyed <c>directory/file</c> from <paramref name="root"/>
    /// — the same key shape as <see cref="FromEmbedded"/>, so a set built from a checkout and a
    /// set built from the assembly answer to the same names.
    /// </summary>
    public static SpecSchemaSet FromDirectory(string root, params string[] directories)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dir in directories)
        {
            foreach (var file in Directory.GetFiles(Path.Combine(root, dir), "*.schema.json"))
            {
                texts[$"{Path.GetFileName(dir)}/{Path.GetFileName(file)}"] = File.ReadAllText(file);
            }
        }
        return new SpecSchemaSet(texts, $"under {root}");
    }

    // Callers hold _gate, or are the fetcher — which only ever runs inside a LoadLocked frame
    // that already holds it (JsonSchema.Net resolves on the building thread).
    private JsonSchema LoadLocked(string name)
    {
        if (_built.TryGetValue(name, out var already)) return already;
        if (!_building.Add(name))
        {
            // Unreachable for the vendored set (its reference graph is acyclic), and a deliberate
            // throw rather than a stack overflow if a future spec revision makes it otherwise.
            throw new InvalidOperationException($"circular `$ref` while building FDC3 schema '{name}' {_origin}");
        }
        try
        {
            var schema = JsonSchema.FromText(_texts[name], _build);
            _built[name] = schema;
            return schema;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"FDC3 schema '{name}' {_origin} could not be built", ex);
        }
        finally
        {
            _building.Remove(name);
        }
    }

    /// <summary>The document's absolute <c>$id</c> — the key every cross-file <c>$ref</c> resolves onto.</summary>
    private static string? IdOf(string schemaText)
    {
        using var doc = JsonDocument.Parse(schemaText);
        return doc.RootElement.TryGetProperty("$id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
    }

    private static string ReadResource(Assembly assembly, string resource)
    {
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"embedded resource '{resource}' disappeared between enumeration and read");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
