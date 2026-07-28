using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Platform.Core.Bridge;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Mcp.Core.Bridge;

/// <summary>A resource template as the MCP surface exposes it (see resources/templates/list).</summary>
public sealed record CatalogResourceTemplate
{
    public required string UriTemplate { get; init; }
    public required string Name { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? MimeType { get; init; }
    public IReadOnlyList<IconDefinition> Icons { get; init; } = [];
}

/// <summary>A capped completion answer: the values to show, plus the true total and whether more exist.</summary>
public sealed record CompletionOutcome
{
    public IReadOnlyList<string> Values { get; init; } = [];
    /// <summary>Total the app reported (may exceed <see cref="Values"/> once capped at 100).</summary>
    public int Total { get; init; }
    public bool HasMore { get; init; }

    public static readonly CompletionOutcome Empty = new();
}

/// <summary>
/// The MCP resource-template surface: <c>resources/templates/list</c>, reads of concrete
/// expansions (<c>resources/read fx://orders/ORD-1</c>), and <c>completion/complete</c> for
/// a template variable. Everything a template does that reaches an app — a read, a
/// completion — is an INVOCATION, dispatched through <see cref="IInvocationDispatcher"/> so
/// it works in both topologies (app-direct raises directly; kernel routes through ingress →
/// router). The templates themselves are registration METADATA, listed straight off the
/// live registry; only the reads and completions touch the app. The app's blotter is the
/// source of truth for both — the bridge never caches order state.
///
/// Offline semantics mirror resource reads: a template's provider that isn't live simply
/// isn't in the registry, so a read or completion for it fails fast with a clean structured
/// error instead of hanging.
/// </summary>
public interface IResourceTemplateCatalog
{
    IReadOnlyList<CatalogResourceTemplate> List();

    /// <summary>True when some live template's pattern matches this concrete URI.</summary>
    bool Handles(string uri);

    /// <summary>Read a concrete expansion by routing the read to the providing app.</summary>
    Task<ResourceReadResult> ReadAsync(string uri, CancellationToken ct);

    /// <summary>
    /// Complete <paramref name="variable"/> of <paramref name="uriTemplate"/> given the
    /// client's partial <paramref name="value"/>, answered live by the providing app. The
    /// result is capped at 100 per the MCP spec (<see cref="CompletionOutcome"/> carries the
    /// true total and hasMore). An unknown template/variable yields an empty completion.
    /// </summary>
    Task<CompletionOutcome> CompleteAsync(string uriTemplate, string variable, string value, CancellationToken ct);
}

public sealed class ResourceTemplateCatalog(
    ICapabilityRegistry registry,
    IInvocationDispatcher dispatcher,
    BridgeOptions options,
    ILogger<ResourceTemplateCatalog> log) : IResourceTemplateCatalog
{
    /// <summary>
    /// SPEC-FIXED, AND DELIBERATELY NOT AN OPTION. MCP states the cap normatively, in both halves
    /// of the specification: <c>CompleteResult.completion.values</c> is "An array of completion
    /// values. Must not exceed 100 items." (spec/mcp/2025-11-25 schema.ts), and the prose repeats
    /// it — "Maximum 100 items per response" (server/utilities/completion.mdx). It is not a
    /// tuning knob this deployment owns; raising it emits a response no conforming client is
    /// obliged to accept, and lowering it silently truncates for no benefit that
    /// <c>Completion.Total</c>/<c>hasMore</c> does not already express.
    ///
    /// Every other limit in this process is options-bound with <c>[Range]</c> and
    /// <c>ValidateOnStart</c>. This one is a <c>const</c> for exactly that contrast: the shape of
    /// the declaration is the argument. If you came here to make it configurable, the change you
    /// actually want is to a different revision of MCP.
    /// </summary>
    public const int MaxCompletionValues = 100;

    private sealed record Provider(CapabilityRegistration App, ResourceTemplateDefinition Template);

    public IReadOnlyList<CatalogResourceTemplate> List() =>
        LiveTemplates()
            .Select(p => new CatalogResourceTemplate
            {
                UriTemplate = p.Template.UriTemplate,
                Name = p.Template.Name,
                Title = p.Template.Title,
                Description = p.Template.Description,
                MimeType = p.Template.MimeType ?? "application/json",
                Icons = p.Template.Icons ?? [],
            })
            .ToList();

    public bool Handles(string uri) => LiveTemplates().Any(p => TryMatch(p.Template.UriTemplate, uri, out _));

    public async Task<ResourceReadResult> ReadAsync(string uri, CancellationToken ct)
    {
        // Find the live template whose pattern matches this concrete URI and extract its
        // variables. A missing provider (app offline) means no match — fail fast, don't hang.
        Provider? provider = null;
        IReadOnlyDictionary<string, string>? variables = null;
        foreach (var candidate in LiveTemplates())
        {
            if (TryMatch(candidate.Template.UriTemplate, uri, out var vars))
            {
                provider = candidate;
                variables = vars;
                break;
            }
        }
        if (provider is null || variables is null)
        {
            throw new PlatformBusException(
                ErrorCodes.NoHandler,
                $"no live app provides a resource template matching {uri}");
        }

        var mimeType = provider.Template.MimeType ?? "application/json";
        // The read is a REQUEST invocation: the app answers the expansion from its blotter
        // store. Routing it through the dispatcher (not a bespoke bus call) is what makes it
        // work identically under app-direct and kernel topologies.
        var payload = JsonSerializer.SerializeToElement(new ReadRequest(uri, variables), PlatformJson.Options);
        var raw = await DispatchAsync(provider, provider.Template.ReadTopic, payload, ct).ConfigureAwait(false);
        return new ResourceReadResult
        {
            Uri = uri,
            MimeType = mimeType,
            Text = JsonSerializer.Serialize(raw, PlatformJson.Options),
            FromCache = false,
        };
    }

    public async Task<CompletionOutcome> CompleteAsync(string uriTemplate, string variable, string value, CancellationToken ct)
    {
        var provider = LiveTemplates().FirstOrDefault(p => p.Template.UriTemplate == uriTemplate);
        var topic = provider?.Template.Completions?.FirstOrDefault(c => c.Variable == variable)?.Topic;
        if (provider is null || topic is null)
        {
            // Unknown template or a variable that offers no completions: an empty completion
            // is the spec-correct answer, not an error (the client just gets no suggestions).
            return CompletionOutcome.Empty;
        }

        JsonElement raw;
        try
        {
            var payload = JsonSerializer.SerializeToElement(new CompleteRequest(variable, value), PlatformJson.Options);
            raw = await DispatchAsync(provider, topic, payload, ct).ConfigureAwait(false);
        }
        catch (PlatformBusException ex)
        {
            // Completion is best-effort UX: a slow/offline app must not surface as a hard
            // error mid-typing. Log and return no suggestions.
            log.LogWarning("completion for {UriTemplate} {Variable} failed ({Code}); returning no suggestions",
                uriTemplate, variable, ex.Code);
            return CompletionOutcome.Empty;
        }

        var all = ExtractValues(raw);
        var total = all.Count;
        var capped = total > MaxCompletionValues ? all.Take(MaxCompletionValues).ToList() : all;
        return new CompletionOutcome
        {
            Values = capped,
            Total = total,
            HasMore = total > MaxCompletionValues,
        };
    }

    private Task<JsonElement> DispatchAsync(Provider provider, string topic, JsonElement payload, CancellationToken ct)
    {
        var timeout = TimeSpan.FromMilliseconds(provider.Template.TimeoutMs ?? options.SnapshotTimeoutMs);
        return dispatcher.DispatchAsync(new ResolvedInvocation
        {
            // A request binding is point-to-point (the app owns the topic), so a read/complete
            // rides the same delivery seam a request tool does — DirectInvocationDispatcher
            // hits the topic; KernelIngressDispatcher wraps it in one kernel.ingress and the
            // router dispatches it to the same topic.
            Binding = new ToolBinding { Type = "request", Topic = topic },
            Arguments = payload,
            TargetAppId = provider.App.AppId,
            TargetInstanceId = provider.App.InstanceId,
            Timeout = timeout,
        }, progress: null, ct);
    }

    /// <summary>Live templates, one provider per uriTemplate (deterministic by appId if duplicated).</summary>
    private IEnumerable<Provider> LiveTemplates() =>
        registry.LiveByApp()
            .SelectMany(app => app.ResourceTemplates.Select(t => new Provider(app, t)))
            .GroupBy(p => p.Template.UriTemplate)
            .Select(g => g.OrderBy(p => p.App.AppId).First());

    /// <summary>The read request payload the app receives: the concrete URI + extracted variables.</summary>
    private sealed record ReadRequest(string Uri, IReadOnlyDictionary<string, string> Variables);

    /// <summary>The completion request payload: the variable being completed + the partial value.</summary>
    private sealed record CompleteRequest(string Variable, string Value);

    /// <summary>
    /// Pull the completion strings out of an app reply. The app answers with either a bare
    /// JSON array of strings or an object <c>{ "values": [...] }</c>; both are accepted so
    /// the app-side ergonomics stay simple. Non-string entries are ignored.
    /// </summary>
    private static List<string> ExtractValues(JsonElement raw)
    {
        var array = raw.ValueKind switch
        {
            JsonValueKind.Array => raw,
            JsonValueKind.Object when raw.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Array => v,
            _ => default,
        };
        if (array.ValueKind != JsonValueKind.Array) return [];
        return [.. array.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!)];
    }

    /// <summary>
    /// Match a concrete URI against a level-1 (RFC 6570) URI template — single
    /// <c>{variable}</c> path segments — and extract the variable values. Level 1 is all the
    /// MCP demo needs (<c>fx://orders/{orderId}</c>); anything richer (query/fragment/
    /// exploded variables) is deliberately out of scope. Literal text is regex-escaped so a
    /// scheme like <c>fx://</c> can't be misread as a pattern.
    /// </summary>
    private static bool TryMatch(string uriTemplate, string uri, out IReadOnlyDictionary<string, string> variables)
    {
        variables = new Dictionary<string, string>();
        var pattern = new StringBuilder("^");
        var names = new List<string>();
        var i = 0;
        while (i < uriTemplate.Length)
        {
            var c = uriTemplate[i];
            if (c == '{')
            {
                var close = uriTemplate.IndexOf('}', i);
                if (close < 0) return false; // malformed template
                names.Add(uriTemplate[(i + 1)..close]);
                pattern.Append("([^/]+)"); // one non-empty, non-slash path segment
                i = close + 1;
            }
            else
            {
                pattern.Append(Regex.Escape(c.ToString()));
                i++;
            }
        }
        pattern.Append('$');

        var match = Regex.Match(uri, pattern.ToString());
        if (!match.Success) return false;
        var extracted = new Dictionary<string, string>(names.Count);
        for (var g = 0; g < names.Count; g++)
        {
            extracted[names[g]] = Uri.UnescapeDataString(match.Groups[g + 1].Value);
        }
        variables = extracted;
        return true;
    }
}
