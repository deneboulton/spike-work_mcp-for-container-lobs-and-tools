using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using McpBridge.Core.Protocol;
using McpBridge.Core.Registry;
using Microsoft.Extensions.Logging;

namespace McpBridge.Core.Bridge;

public sealed record CatalogTool
{
    public required string Name { get; init; }
    public string? Title { get; init; }
    public required string Description { get; init; }
    public required JsonElement InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public ToolAnnotations? Annotations { get; init; }
    public IReadOnlyList<IconDefinition> Icons { get; init; } = [];
}

public sealed record ToolCallOutcome
{
    public required bool IsError { get; init; }
    public required string Text { get; init; }
    public JsonElement? Structured { get; init; }
    /// <summary>Resource links the handler attached, surfaced as resource_link content blocks.</summary>
    public IReadOnlyList<ResourceLink> ResourceLinks { get; init; } = [];
    /// <summary>
    /// Which app (or launch target) the catalog resolved the call to, when it got far
    /// enough to pick one. Null for a pre-dispatch failure (unknown/ambiguous tool).
    /// Carried purely so the Server layer can name the target in its MCP log narration —
    /// it is NOT part of the MCP result surface.
    /// </summary>
    public string? AnsweredBy { get; init; }
}

/// <summary>
/// Maps registered tool definitions onto the MCP tool surface and executes calls:
/// validate against the registered JSON Schema, resolve the providing app, hand the
/// resolved invocation to the topology's dispatcher, await the correlated reply.
///
/// When several apps register the same tool name, the exposed tool gains an optional
/// <c>targetAppId</c> argument and ambiguous calls fail fast with the candidate list,
/// so the MCP client (agent or human) chooses the resolver.
///
/// Launchable (latent) candidates: in kernel topology the <see cref="LaunchDirectory"/>
/// may declare apps that COULD handle a tool's intent but aren't running. Those appIds
/// join the targetAppId enum (marked "launch on demand"), and calls addressed to one
/// dispatch with a null instance — the Interop Router starts the app and waits for its
/// live registration before raising. The tool's schema always comes from a live
/// provider; latents never define surface, only extra resolution targets.
/// </summary>
public interface IToolCatalog
{
    IReadOnlyList<CatalogTool> List();

    /// <summary>Execute a tool call (no progress narration — the pre-Stage-3 behaviour).</summary>
    Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, JsonElement>? arguments, CancellationToken ct);

    /// <summary>
    /// Execute a tool call, additionally surfacing interim hop narration through
    /// <paramref name="progress"/> (see <see cref="IInvocationDispatcher"/>): the Server
    /// layer supplies a sink so it can relay <c>notifications/progress</c> and MCP log
    /// lines, and only the kernel topology ever reports through it. A null sink is exactly
    /// the other overload.
    /// </summary>
    Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, JsonElement>? arguments, IProgress<InvocationProgress>? progress, CancellationToken ct);
}

public sealed class ToolCatalog(
    ICapabilityRegistry registry,
    ILaunchDirectory launchables,
    IInvocationDispatcher dispatcher,
    BridgeOptions options,
    ILogger<ToolCatalog> log) : IToolCatalog
{
    public const string TargetAppIdArg = "targetAppId";

    private sealed record Provider(CapabilityRegistration App, ToolDefinition Tool);

    public IReadOnlyList<CatalogTool> List()
    {
        return GroupByName().Select(group =>
        {
            var (name, providers) = group;
            var primary = providers[0];
            var latents = LatentsFor(providers);
            if (providers.Count == 1 && latents.Count == 0)
            {
                return new CatalogTool
                {
                    Name = name,
                    Title = primary.Tool.Title,
                    Description = primary.Tool.Description,
                    InputSchema = primary.Tool.InputSchema,
                    OutputSchema = primary.Tool.OutputSchema,
                    // Annotations/icons are the primary provider's — hints and branding
                    // are properties of the capability, and a single provider owns it.
                    Annotations = primary.Tool.Annotations,
                    Icons = primary.Tool.Icons ?? [],
                };
            }

            var appIds = providers.Select(p => p.App.AppId).Concat(latents.Select(l => l.AppId)).ToList();
            var described = string.Join(", ", providers
                .Select(p => $"{p.App.AppId} ({p.App.AppTitle ?? p.App.AppId}, running)")
                .Concat(latents.Select(l => $"{l.AppId} ({l.Title ?? l.AppId}, not running — will be launched on demand)")));
            return new CatalogTool
            {
                Name = name,
                Title = primary.Tool.Title,
                Description =
                    $"{primary.Tool.Description}\n\nMultiple apps can handle this tool: {described}. " +
                    $"Pass '{TargetAppIdArg}' to choose which app handles the call.",
                InputSchema = InjectTargetAppId(primary.Tool.InputSchema, appIds),
                OutputSchema = primary.Tool.OutputSchema,
                Annotations = primary.Tool.Annotations,
                // Branding follows the capability, so the merged tool carries every
                // desk's icons — live providers AND launchable latents. That is the
                // point of pushing app-registry icons into the LaunchDirectory: a
                // launchable desk's monogram appears on the shared tool before its
                // window ever opens.
                Icons = MergeIcons(providers, latents),
            };
        }).ToList();
    }

    public Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, JsonElement>? arguments, CancellationToken ct) =>
        CallAsync(name, arguments, progress: null, ct);

    public async Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, JsonElement>? arguments, IProgress<InvocationProgress>? progress, CancellationToken ct)
    {
        var providers = GroupByName().FirstOrDefault(g => g.Name == name).Providers;
        if (providers is null || providers.Count == 0)
        {
            return Error($"unknown tool '{name}' — it may have been unregistered (app closed?)");
        }

        var args = new JsonObject();
        string? targetAppId = null;
        if (arguments is not null)
        {
            foreach (var (key, value) in arguments)
            {
                if (key == TargetAppIdArg)
                {
                    targetAppId = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    continue;
                }
                args[key] = JsonNode.Parse(value.GetRawText());
            }
        }

        var latents = LatentsFor(providers);
        Provider provider;
        string? targetInstanceId;
        if (targetAppId is not null)
        {
            var match = providers.FirstOrDefault(p => p.App.AppId == targetAppId);
            if (match is not null)
            {
                provider = match;
                targetInstanceId = match.App.InstanceId;
            }
            else if (latents.Any(l => l.AppId == targetAppId))
            {
                // Launch target: contract (schema, binding, timeout) borrows from the
                // live primary provider — the same merged surface the client saw in
                // tools/list. A null instance tells the dispatcher "not running yet";
                // only the kernel topology's Interop Router can honour that.
                provider = providers[0];
                targetInstanceId = null;
            }
            else
            {
                return Error(
                    $"no app '{targetAppId}' can handle tool '{name}'; " +
                    $"candidates: {DescribeCandidates(providers, latents)}");
            }
        }
        else if (providers.Count == 1)
        {
            provider = providers[0];
            targetInstanceId = provider.App.InstanceId;
        }
        else
        {
            return Error(
                $"multiple apps can handle '{name}': {DescribeCandidates(providers, latents)}. " +
                $"Call again with '{TargetAppIdArg}' set to one of them.");
        }

        var validationError = Validate(provider.Tool.InputSchema, args);
        if (validationError is not null)
        {
            return Error($"arguments failed the tool's registered schema: {validationError}");
        }

        var timeout = TimeSpan.FromMilliseconds(provider.Tool.TimeoutMs ?? options.DefaultToolTimeoutMs);
        try
        {
            var raw = await dispatcher.DispatchAsync(new ResolvedInvocation
            {
                Binding = provider.Tool.Binding,
                Arguments = JsonSerializer.SerializeToElement(args, PlatformJson.Options),
                TargetAppId = targetAppId ?? provider.App.AppId,
                TargetInstanceId = targetInstanceId,
                Timeout = timeout,
            }, progress, ct).ConfigureAwait(false);

            // A handler may wrap its result to attach resource_link content blocks (e.g.
            // create-fx-order pointing the agent at the desk blotter). Unwrap first, so
            // outputSchema validation and structuredContent see the STRUCTURED result,
            // not the envelope. A bare (unwrapped) result is NOT deprecated — it is the
            // permanent wire-compat path for apps that attach no links (both shapes are
            // current MCP 2025-11-25); everything below treats them identically once
            // unwrapped.
            var (result, resourceLinks) = UnwrapResult(raw);

            // Outputs are a contract too: when the app registered an outputSchema, the
            // correlated response must honour it. Enforcing here (not just in the app)
            // means an MCP client can trust structuredContent regardless of which app —
            // or which version of it — happens to be answering today.
            var answeredBy = targetAppId ?? provider.App.AppId;
            if (provider.Tool.OutputSchema is { } outputSchema)
            {
                var outputError = ValidateElement(outputSchema, result);
                if (outputError is not null)
                {
                    log.LogWarning("tool {Tool} → {AppId} returned a result violating its outputSchema: {Error}",
                        name, answeredBy, outputError);
                    return Error(
                        $"the app '{answeredBy}' answered, but its response violates the tool's registered outputSchema: {outputError}");
                }
            }

            return new ToolCallOutcome
            {
                IsError = false,
                Text = JsonSerializer.Serialize(result, PlatformJson.Options),
                Structured = result,
                ResourceLinks = resourceLinks,
                AnsweredBy = answeredBy,
            };
        }
        catch (PlatformBusException ex)
        {
            var target = targetAppId ?? provider.App.AppId;
            log.LogWarning("tool call {Tool} → {AppId} failed: {Code} {Message}", name, target, ex.Code, ex.Message);
            return Error(ex.Code switch
            {
                ErrorCodes.Timeout =>
                    $"the app '{target}' did not answer within {timeout.TotalSeconds:F0}s — it may be busy or awaiting user input",
                ErrorCodes.Disconnected =>
                    "the platform bus is currently disconnected; try again shortly",
                _ => $"{ex.Code}: {ex.Message}",
            }) with { AnsweredBy = target };
        }
    }

    /// <summary>
    /// Launchable apps declaring this tool's intent that are NOT already live
    /// providers. Only intent bindings can be launched into — a request binding's
    /// topic exists solely while its owner runs. Empty in app-direct topology
    /// (nothing populates the directory), so the merge logic is topology-blind.
    /// </summary>
    private List<LaunchableApp> LatentsFor(List<Provider> providers)
    {
        var binding = providers[0].Tool.Binding;
        if (binding.Type != "intent") return [];
        var liveAppIds = providers.Select(p => p.App.AppId).ToHashSet();
        return [.. launchables.DeclaringIntent(binding.Intent!).Where(l => !liveAppIds.Contains(l.AppId))];
    }

    /// <summary>
    /// Splits a dispatch result into (structured result, resource links). If the payload
    /// carries the <see cref="ToolResultEnvelope.TypeName"/> discriminator it is a wrapper:
    /// return its <c>structured</c> (or an empty object if it only carried links) plus its
    /// links. Otherwise the payload IS the structured result and there are no links — the
    /// backward-compatible path every pre-Stage-3 app takes.
    /// </summary>
    private static (JsonElement Result, IReadOnlyList<ResourceLink> Links) UnwrapResult(JsonElement raw)
    {
        if (PayloadType.Of(raw) != ToolResultEnvelope.TypeName)
        {
            return (raw, []);
        }
        var envelope = PlatformJson.Deserialize<ToolResultEnvelope>(raw);
        var structured = envelope?.Structured ?? EmptyObject;
        return (structured, envelope?.ResourceLinks ?? []);
    }

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>
    /// Icons for a merged tool: every live provider's tool icons followed by each
    /// launchable candidate's registry icons, de-duplicated by <c>Src</c> (first wins)
    /// so the same desk listed twice doesn't double up. Order is providers-then-latents
    /// to match the targetAppId enum's ordering.
    /// </summary>
    private static IReadOnlyList<IconDefinition> MergeIcons(List<Provider> providers, List<LaunchableApp> latents)
    {
        var merged = new List<IconDefinition>();
        var seen = new HashSet<string>();
        void Add(IconDefinition? icon)
        {
            if (icon is not null && seen.Add(icon.Src)) merged.Add(icon);
        }
        foreach (var p in providers)
            foreach (var icon in p.Tool.Icons ?? []) Add(icon);
        foreach (var l in latents)
            foreach (var icon in l.Icons ?? []) Add(icon);
        return merged;
    }

    private static string DescribeCandidates(List<Provider> providers, List<LaunchableApp> latents) =>
        string.Join(", ", providers.Select(p => $"{p.App.AppId} (running)")
            .Concat(latents.Select(l => $"{l.AppId} (launchable)")));

    private static string? Validate(JsonElement schemaElement, JsonObject args) =>
        ValidateElement(schemaElement, JsonSerializer.SerializeToElement(args, PlatformJson.Options));

    private static string? ValidateElement(JsonElement schemaElement, JsonElement instance)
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

    private static JsonElement InjectTargetAppId(JsonElement schema, List<string> appIds)
    {
        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        var properties = node["properties"]?.AsObject();
        if (properties is null)
        {
            properties = [];
            node["properties"] = properties;
        }
        properties[TargetAppIdArg] = new JsonObject
        {
            ["type"] = "string",
            ["enum"] = new JsonArray([.. appIds.Select(id => JsonValue.Create(id))]),
            ["description"] = "Which app should handle this call (required when several apps provide the tool).",
        };
        return JsonSerializer.SerializeToElement(node, PlatformJson.Options);
    }

    private List<(string Name, List<Provider> Providers)> GroupByName()
    {
        return registry.LiveByApp()
            .SelectMany(app => app.Tools.Select(tool => new Provider(app, tool)))
            .GroupBy(p => p.Tool.Name)
            .Select(g => (g.Key, g.OrderBy(p => p.App.AppId).ToList()))
            .OrderBy(g => g.Key)
            .ToList();
    }

    private static ToolCallOutcome Error(string message) => new()
    {
        IsError = true,
        Text = message,
        Structured = null,
    };
}
