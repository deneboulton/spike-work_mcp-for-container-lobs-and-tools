using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using McpBridge.Core.Bus;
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
}

public sealed record ToolCallOutcome
{
    public required bool IsError { get; init; }
    public required string Text { get; init; }
    public JsonElement? Structured { get; init; }
}

/// <summary>
/// Maps registered tool definitions onto the MCP tool surface and executes calls:
/// validate against the registered JSON Schema, resolve the providing app, translate
/// to an intent raise or a direct request, await the correlated reply with a deadline.
///
/// When several apps register the same tool name, the exposed tool gains an optional
/// <c>targetAppId</c> argument and ambiguous calls fail fast with the candidate list,
/// so the MCP client (agent or human) chooses the resolver.
/// </summary>
public sealed class ToolCatalog(
    CapabilityRegistry registry,
    BusConnection bus,
    BridgeOptions options,
    ILogger<ToolCatalog> log)
{
    public const string TargetAppIdArg = "targetAppId";

    private sealed record Provider(CapabilityRegistration App, ToolDefinition Tool);

    public IReadOnlyList<CatalogTool> List()
    {
        return GroupByName().Select(group =>
        {
            var (name, providers) = group;
            var primary = providers[0];
            if (providers.Count == 1)
            {
                return new CatalogTool
                {
                    Name = name,
                    Title = primary.Tool.Title,
                    Description = primary.Tool.Description,
                    InputSchema = primary.Tool.InputSchema,
                    OutputSchema = primary.Tool.OutputSchema,
                };
            }

            var appIds = providers.Select(p => p.App.AppId).ToList();
            var described = string.Join(", ", providers.Select(p => $"{p.App.AppId} ({p.App.AppTitle ?? p.App.AppId})"));
            return new CatalogTool
            {
                Name = name,
                Title = primary.Tool.Title,
                Description =
                    $"{primary.Tool.Description}\n\nMultiple apps provide this tool: {described}. " +
                    $"Pass '{TargetAppIdArg}' to choose which app handles the call.",
                InputSchema = InjectTargetAppId(primary.Tool.InputSchema, appIds),
                OutputSchema = primary.Tool.OutputSchema,
            };
        }).ToList();
    }

    public async Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, JsonElement>? arguments, CancellationToken ct)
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

        Provider provider;
        if (targetAppId is not null)
        {
            var match = providers.FirstOrDefault(p => p.App.AppId == targetAppId);
            if (match is null)
            {
                return Error($"no live app '{targetAppId}' provides tool '{name}'; candidates: {string.Join(", ", providers.Select(p => p.App.AppId))}");
            }
            provider = match;
        }
        else if (providers.Count == 1)
        {
            provider = providers[0];
        }
        else
        {
            return Error(
                $"multiple apps provide '{name}': {string.Join(", ", providers.Select(p => p.App.AppId))}. " +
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
            var result = provider.Tool.Binding.Type switch
            {
                "intent" => await RaiseIntentAsync(provider, args, timeout, ct).ConfigureAwait(false),
                "request" => await bus.RequestAsync(provider.Tool.Binding.Topic!, args, timeout, ct).ConfigureAwait(false),
                _ => throw new PlatformBusException(ErrorCodes.Internal, $"unsupported binding '{provider.Tool.Binding.Type}'"),
            };

            // Outputs are a contract too: when the app registered an outputSchema, the
            // correlated response must honour it. Enforcing here (not just in the app)
            // means an MCP client can trust structuredContent regardless of which app —
            // or which version of it — happens to be answering today.
            if (provider.Tool.OutputSchema is { } outputSchema)
            {
                var outputError = ValidateElement(outputSchema, result);
                if (outputError is not null)
                {
                    log.LogWarning("tool {Tool} → {AppId} returned a result violating its outputSchema: {Error}",
                        name, provider.App.AppId, outputError);
                    return Error(
                        $"the app '{provider.App.AppId}' answered, but its response violates the tool's registered outputSchema: {outputError}");
                }
            }

            return new ToolCallOutcome
            {
                IsError = false,
                Text = JsonSerializer.Serialize(result, PlatformJson.Options),
                Structured = result,
            };
        }
        catch (PlatformBusException ex)
        {
            log.LogWarning("tool call {Tool} → {AppId} failed: {Code} {Message}", name, provider.App.AppId, ex.Code, ex.Message);
            return Error(ex.Code switch
            {
                ErrorCodes.Timeout =>
                    $"the app '{provider.App.AppId}' did not answer within {timeout.TotalSeconds:F0}s — it may be busy or awaiting user input",
                ErrorCodes.Disconnected =>
                    "the platform bus is currently disconnected; try again shortly",
                _ => $"{ex.Code}: {ex.Message}",
            });
        }
    }

    private Task<JsonElement> RaiseIntentAsync(Provider provider, JsonObject args, TimeSpan timeout, CancellationToken ct)
    {
        // Tool arguments become the FDC3-style context, stamped with the registered type.
        var context = args.DeepClone().AsObject();
        context["type"] = provider.Tool.Binding.ContextType;
        var payload = new IntentRaiseMessage
        {
            Intent = provider.Tool.Binding.Intent!,
            Context = JsonSerializer.SerializeToElement(context, PlatformJson.Options),
            Target = new IntentTarget { AppId = provider.App.AppId, InstanceId = provider.App.InstanceId },
        };
        return bus.RequestAsync(Topics.Intent(provider.Tool.Binding.Intent!), payload, timeout, ct);
    }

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
