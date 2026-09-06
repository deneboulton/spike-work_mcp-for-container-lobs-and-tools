using System.Text.Json;
using Mcp.Core.Bridge;
using Mcp.Core.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Platform.Core.Bridge;
using Platform.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Mcp.Server;

// ============================================================================
// Mcp.Server — the MCP front end as a self-contained server library.
//
// Everything the MCP surface needs — its services, its dynamic MCP server, its
// /mcp endpoint and its runtime lifecycle — lives behind AddMcpSurface(). The host
// composes it through the IProtocolSurface seam and never names an MCP type. The
// surface is a *projection* of the neutral core: the registry/dispatcher/resolver
// it reads (Platform.Core) are registered by the host and resolved here, so this
// library owns the MCP dialect and nothing else.
//
// All handlers are DYNAMIC — list/call/read/subscribe delegate to the live registry
// rather than attribute-discovered static tools, because the tool surface is owned by
// frontend apps and changes at runtime (listChanged notifications close the loop).
// ============================================================================
public static class McpSurfaceExtensions
{
    /// <summary>
    /// Register the MCP surface: its projection services, the dynamic MCP server, the
    /// per-session lifecycle worker, and the <see cref="IProtocolSurface"/> the host maps.
    /// Neutral machinery (registry, dispatcher, resolver, resource coordinator, control
    /// plane, sampling coordinator) is the host's to register — this only adds the MCP half.
    /// </summary>
    public static IServiceCollection AddMcpSurface(this IServiceCollection services)
    {
        // This surface's instruments, created on the bridge's single Meter/ActivitySource (the
        // host registers BridgeDiagnostics). Registered by the surface, not the host, for the
        // same reason its options section is: a front end owns what it publishes about itself.
        services.AddSingleton<McpDiagnostics>();
        services.AddSingleton<IToolCatalog, ToolCatalog>();
        // Resource templates + completions. Reads of an expansion and completion/complete are
        // INVOCATIONS, so the catalog routes both through the same IInvocationDispatcher the
        // tool catalog uses — one seam, both topologies.
        services.AddSingleton<IResourceTemplateCatalog, ResourceTemplateCatalog>();
        // Durable task state (SDK-free). In-memory by design — a restart loses pending tasks;
        // the ITaskStore seam is where a durable implementation would slot in. The adapter
        // fronts it to the MCP SDK; the executor drives it directly.
        services.AddSingleton<ITaskStore>(sp => new InMemoryTaskStore(
            sp.GetRequiredService<TimeProvider>(),
            TimeSpan.FromMilliseconds(sp.GetRequiredService<BridgeOptions>().TaskRetentionMs)));
        services.AddSingleton<McpTaskStoreAdapter>();
        services.AddSingleton<McpTaskExecutor>();
        // Sampling (the inverted arrow): the SDK-facing broker (session selection + SampleAsync)
        // is the MCP half; the SDK-free SamplingCoordinator that wires the app→bridge request is
        // the host's. The final 2026-07-28 revision deprecates sampling and leaves this flow no
        // stateless shape (see McpSamplingBroker); it is served to 2025-11-25 sessions only.
        services.AddSingleton<ISamplingBroker, McpSamplingBroker>();
        services.AddSingleton<McpSessionRegistry>();
        services.AddSingleton<BridgeNotifier>();
        services.AddSingleton<McpLogForwarder>();

        AddDynamicMcpServer(services);

        // Hand the SDK our task store (through the adapter) so it advertises the tasks
        // capability and serves tasks/get|result|list|cancel automatically. Done as a
        // DI-aware options configure — the adapter is a resolved service, not something the
        // AddMcpServer lambda can reach. This is the only place SDK task types meet our store.
        services.AddOptions<McpServerOptions>()
            .Configure<McpTaskStoreAdapter>((mcp, adapter) => mcp.TaskStore = adapter);

        // The MCP surface's own runtime lifecycle: attach the client-facing event forwarders
        // and sweep expired tasks. Registered as a hosted service so shutdown is the host's
        // lifecycle, not a bespoke one — and so the surface owns its lifecycle, not the host.
        services.AddHostedService<McpSurfaceWorker>();

        // The seam the host composes through. Registered as IProtocolSurface so the host maps
        // /mcp and gathers readiness without naming a single MCP type.
        services.AddSingleton<IProtocolSurface, McpProtocolSurface>();
        return services;
    }

    private static void AddDynamicMcpServer(IServiceCollection services)
    {
        services
            .AddMcpServer(mcp =>
            {
                mcp.ServerInfo = new Implementation
                {
                    Name = "mcp-bridge",
                    Title = "OpenFin container MCP bridge",
                    Version = "0.1.0",
                };
                mcp.Capabilities = new ServerCapabilities
                {
                    Tools = new ToolsCapability { ListChanged = true },
                    Resources = new ResourcesCapability { Subscribe = true, ListChanged = true },
                    // Declaring completions lets clients call completion/complete against a
                    // resource template's variables (the demo autocompletes fx://orders/{orderId}
                    // order ids live from the desk's blotter). Templates ride the resources capability.
                    Completions = new CompletionsCapability(),
                    // Declaring logging lets clients call logging/setLevel; the bridge then
                    // narrates its registration/invocation lifecycle as notifications/message,
                    // filtered per session by the level each client asked for (McpLogForwarder).
                    Logging = new LoggingCapability(),
                };
                mcp.ServerInstructions =
                    "Tools and resources on this server are provided dynamically by frontend apps " +
                    "running in an OpenFin container on this desktop. The surface changes as apps " +
                    "start and stop (listChanged notifications are sent). Intent-backed tools (like " +
                    "create-fx-order) drive real UI a human is watching — results such as " +
                    "PENDING_APPROVAL mean a person must approve in the app. Subscribe to resources " +
                    "(like fx://blotter) to stream live updates.";
            })
            .WithHttpTransport(http =>
            {
                http.RunSessionHandler = async (context, server, ct) =>
                {
                    var sessions = context.RequestServices.GetRequiredService<McpSessionRegistry>();
                    var coordinator = context.RequestServices.GetRequiredService<IResourceCoordinator>();
                    var logForwarder = context.RequestServices.GetRequiredService<McpLogForwarder>();
                    var bridgeOptions = context.RequestServices.GetRequiredService<BridgeOptions>();
                    var log = context.RequestServices.GetRequiredService<ILogger<McpProtocolSurface>>();
                    var sessionId = sessions.Add(server);
                    // Register the session with the log forwarder and hand it the session-start
                    // facts (topology/transport) — the first entry in the hop story a client sees
                    // once it turns logging up.
                    logForwarder.OnSessionStarted(sessionId, bridgeOptions.Transport, bridgeOptions.Topology);
                    log.LogInformation("mcp session {Session} started ({ClientHost})", sessionId, context.Connection.RemoteIpAddress);
                    try
                    {
                        await server.RunAsync(ct);
                    }
                    finally
                    {
                        sessions.Remove(sessionId);
                        logForwarder.OnSessionEnded(sessionId);
                        // Never leak channel listener counts when a client vanishes mid-subscription.
                        coordinator.DropSession(sessionId);
                        log.LogInformation("mcp session {Session} ended", sessionId);
                    }
                };
            })
            .WithListToolsHandler((ctx, ct) =>
            {
                var catalog = ctx.Services!.GetRequiredService<IToolCatalog>();
                return ValueTask.FromResult(new ListToolsResult
                {
                    Tools = catalog.List().Select(t => new Tool
                    {
                        Name = t.Name,
                        Title = t.Title,
                        Description = t.Description,
                        InputSchema = t.InputSchema,
                        OutputSchema = t.OutputSchema,
                        // Our wire records map onto the SDK's 1.4.1 surfaces (Tool.Annotations,
                        // Tool.Icons) — both full 2025-11-25 spec support, no gap to work around.
                        Annotations = McpSurfaceMap.ToAnnotations(t.Annotations),
                        Icons = McpSurfaceMap.ToIcons(t.Icons),
                    }).ToList(),
                });
            })
            .WithCallToolHandler(async (ctx, ct) =>
            {
                var catalog = ctx.Services!.GetRequiredService<IToolCatalog>();
                var logForwarder = ctx.Services!.GetRequiredService<McpLogForwarder>();
                var bridgeOptions = ctx.Services!.GetRequiredService<BridgeOptions>();
                var relayLog = ctx.Services!.GetRequiredService<ILogger<McpProgressRelay>>();

                // Relay interim hop narration two ways: notifications/progress when the client
                // sent a progressToken, and the MCP logging channel always (see McpProgressRelay).
                // We always pass a sink to the catalog — the kernel narrates unconditionally and
                // the relay decides per-lens what to surface. Progress never extends the deadline.
                var progress = new McpProgressRelay(
                    ctx.Server,
                    ctx.Params!.ProgressToken,
                    logForwarder,
                    TimeSpan.FromMilliseconds(bridgeOptions.ProgressThrottleMs),
                    relayLog);

                // Human-in-the-loop seam for this call: multi-provider disambiguation and
                // launch consent. The gate self-gates on the client's declared elicitation
                // capability, so a headless client transparently falls back to fail-fast /
                // auto-launch — the catalog never learns which happened. Bound to THIS call's
                // McpServer so the elicitation round trip rides the same session.
                var gate = new McpElicitationGate(ctx.Server);

                // Map a catalog outcome onto the MCP CallToolResult: text block first, then any
                // resource_link blocks the handler attached (so an agent can subscribe for the fill
                // without knowing the URI a priori).
                static CallToolResult ToCallToolResult(ToolCallOutcome outcome)
                {
                    var content = new List<ContentBlock> { new TextContentBlock { Text = outcome.Text } };
                    foreach (var link in outcome.ResourceLinks)
                    {
                        content.Add(new ResourceLinkBlock
                        {
                            Uri = link.Uri,
                            Name = link.Name,
                            Title = link.Title,
                            Description = link.Description,
                            MimeType = link.MimeType,
                        });
                    }
                    return new CallToolResult
                    {
                        Content = content,
                        // The spec types structuredContent as a JSON OBJECT and strict clients
                        // (the TS SDK among them) reject anything else. A handler returning a
                        // scalar or array still reaches the agent through the text block above —
                        // it just doesn't claim to be structured.
                        StructuredContent = outcome.Structured is { ValueKind: JsonValueKind.Object } structured
                            ? structured
                            : null,
                        IsError = outcome.IsError,
                    };
                }

                logForwarder.ToolDispatched(ctx.Params.Name);

                // Task-augmented call (the client opted into MCP tasks for THIS call). The SDK's
                // own augmentation only fires for statically-registered McpServerTools, which our
                // fully-dynamic surface has none of — so we drive the task lifecycle ourselves
                // (McpTaskExecutor) against the same TaskStore, returning CreateTaskResult now and
                // completing the task with the true terminal result later. The catalog runs with
                // taskAugmented:true, so a create-fx-order that answers PENDING_APPROVAL is held
                // open until the trader approves (or the window lapses). Non-augmented calls skip
                // all of this and take the byte-identical synchronous path below.
                if (ctx.Params.Task is { } taskMeta)
                {
                    var executor = ctx.Services!.GetRequiredService<McpTaskExecutor>();
                    var name = ctx.Params.Name;
                    var args = ctx.Params.Arguments;
                    return executor.Begin(ctx, taskMeta, async token =>
                    {
                        var started = System.Diagnostics.Stopwatch.GetTimestamp();
                        var outcome = await catalog.CallAsync(name, args, progress, gate, token, taskAugmented: true);
                        var durationMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        logForwarder.ToolCompleted(name, outcome.AnsweredBy, durationMs, outcome.IsError);
                        return ToCallToolResult(outcome);
                    });
                }

                var startedSync = System.Diagnostics.Stopwatch.GetTimestamp();
                var syncOutcome = await catalog.CallAsync(ctx.Params.Name, ctx.Params.Arguments, progress, gate, ct);
                var syncDurationMs = System.Diagnostics.Stopwatch.GetElapsedTime(startedSync).TotalMilliseconds;
                logForwarder.ToolCompleted(ctx.Params.Name, syncOutcome.AnsweredBy, syncDurationMs, syncOutcome.IsError);
                return ToCallToolResult(syncOutcome);
            })
            .WithListResourcesHandler((ctx, ct) =>
            {
                var coordinator = ctx.Services!.GetRequiredService<IResourceCoordinator>();
                return ValueTask.FromResult(new ListResourcesResult
                {
                    Resources = coordinator.List().Select(r => new Resource
                    {
                        Uri = r.Uri,
                        Name = r.Name,
                        Description = r.Description,
                        MimeType = r.MimeType,
                        Icons = McpSurfaceMap.ToIcons(r.Icons),
                    }).ToList(),
                });
            })
            .WithListResourceTemplatesHandler((ctx, ct) =>
            {
                var templates = ctx.Services!.GetRequiredService<IResourceTemplateCatalog>();
                return ValueTask.FromResult(new ListResourceTemplatesResult
                {
                    ResourceTemplates = templates.List().Select(t => new ResourceTemplate
                    {
                        UriTemplate = t.UriTemplate,
                        Name = t.Name,
                        Title = t.Title,
                        Description = t.Description,
                        MimeType = t.MimeType,
                        Icons = McpSurfaceMap.ToIcons(t.Icons),
                    }).ToList(),
                });
            })
            .WithReadResourceHandler(async (ctx, ct) =>
            {
                var coordinator = ctx.Services!.GetRequiredService<IResourceCoordinator>();
                var templates = ctx.Services!.GetRequiredService<IResourceTemplateCatalog>();
                var uri = ctx.Params!.Uri!;
                try
                {
                    // A concrete template expansion (fx://orders/ORD-1) routes to the providing app;
                    // an exact channel resource (fx://blotter) goes through the coordinator. The two
                    // URI spaces don't overlap, so a template match is the specific case, checked first.
                    var read = templates.Handles(uri)
                        ? await templates.ReadAsync(uri, ct)
                        : await coordinator.ReadAsync(uri, ct);
                    return new ReadResourceResult
                    {
                        Contents = [new TextResourceContents { Uri = read.Uri, MimeType = read.MimeType, Text = read.Text }],
                    };
                }
                catch (Platform.Core.Protocol.PlatformBusException ex)
                {
                    throw new McpException($"{ex.Code}: {ex.Message}");
                }
            })
            .WithCompleteHandler(async (ctx, ct) =>
            {
                // completion/complete for a resource template's variable. Only resource-template refs
                // are handled (the demo has no promptable completions); anything else yields an empty
                // completion. The values are answered live by the app and capped at 100 by the catalog.
                var templates = ctx.Services!.GetRequiredService<IResourceTemplateCatalog>();
                var reference = ctx.Params!.Ref;
                var argument = ctx.Params.Argument;
                if (reference is ResourceTemplateReference templateRef && templateRef.Uri is { } uriTemplate && argument is not null)
                {
                    var outcome = await templates.CompleteAsync(uriTemplate, argument.Name, argument.Value ?? string.Empty, ct);
                    return new CompleteResult
                    {
                        Completion = new Completion
                        {
                            Values = [.. outcome.Values],
                            Total = outcome.Total,
                            HasMore = outcome.HasMore,
                        },
                    };
                }
                return new CompleteResult { Completion = new Completion() };
            })
            .WithSubscribeToResourcesHandler((ctx, ct) =>
            {
                var coordinator = ctx.Services!.GetRequiredService<IResourceCoordinator>();
                var logForwarder = ctx.Services!.GetRequiredService<McpLogForwarder>();
                var sessionId = ctx.Server.SessionId ?? "unknown";
                try
                {
                    coordinator.Subscribe(ctx.Params!.Uri!, sessionId);
                    logForwarder.ResourceSubscribed(ctx.Params.Uri!, sessionId);
                }
                catch (Platform.Core.Protocol.PlatformBusException ex)
                {
                    throw new McpException($"{ex.Code}: {ex.Message}");
                }
                return ValueTask.FromResult(new EmptyResult());
            })
            .WithUnsubscribeFromResourcesHandler((ctx, ct) =>
            {
                var coordinator = ctx.Services!.GetRequiredService<IResourceCoordinator>();
                var logForwarder = ctx.Services!.GetRequiredService<McpLogForwarder>();
                var sessionId = ctx.Server.SessionId ?? "unknown";
                coordinator.Unsubscribe(ctx.Params!.Uri!, sessionId);
                logForwarder.ResourceUnsubscribed(ctx.Params.Uri!, sessionId);
                return ValueTask.FromResult(new EmptyResult());
            })
            .WithSetLoggingLevelHandler((ctx, ct) =>
            {
                // Honour the client's requested minimum level for its session. The SDK also
                // tracks this on McpServer.LoggingLevel; we keep our own per-session copy in the
                // forwarder so filtering stays a pure Core decision (SessionLogRouter).
                var logForwarder = ctx.Services!.GetRequiredService<McpLogForwarder>();
                var sessionId = ctx.Server.SessionId ?? "unknown";
                logForwarder.SetLevel(sessionId, ctx.Params!.Level);
                return ValueTask.FromResult(new EmptyResult());
            });
    }
}

/// <summary>
/// The MCP surface's <see cref="IProtocolSurface"/>: maps /mcp and contributes the MCP
/// slice of /readyz. The host composes the surface through this and never names an MCP type.
/// </summary>
internal sealed class McpProtocolSurface(McpSessionRegistry sessions, BridgeOptions options) : IProtocolSurface
{
    public string Name => "mcp";

    public void MapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapMcp("/mcp");

    public SurfaceReadiness ContributeReadiness(IDictionary<string, object?> readiness)
    {
        readiness["mcpSessions"] = sessions.Count;
        // The limits an operator can actually change, reported as the process is RUNNING with
        // them rather than as the file they believe they deployed says. Deadlines first, because
        // every support question about this surface is eventually a question about which clock
        // ran out.
        readiness["mcpLimits"] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["defaultToolTimeoutMs"] = options.DefaultToolTimeoutMs,
            ["snapshotTimeoutMs"] = options.SnapshotTimeoutMs,
            ["samplingTimeoutMs"] = options.SamplingTimeoutMs,
            ["defaultSamplingMaxTokens"] = options.DefaultSamplingMaxTokens,
            ["taskApprovalTimeoutMs"] = options.TaskApprovalTimeoutMs,
            ["taskRetentionMs"] = options.TaskRetentionMs,
            ["progressThrottleMs"] = options.ProgressThrottleMs,
            ["logLevel"] = options.McpLogLevel,
            // Reported so the number is visible, and flagged so nobody goes looking for the knob:
            // MCP fixes it at 100 (schema.ts CompleteResult: "Must not exceed 100 items").
            ["maxCompletionValues (spec-fixed)"] = ResourceTemplateCatalog.MaxCompletionValues,
        };

        // Always ready, and the reasoning matters more than the verdict: zero connected sessions
        // is the NORMAL state of this surface — the bridge exists to be dialled into, and a
        // readiness gate that went red whenever no agent happened to be attached would take the
        // process out of rotation for the exact condition it is waiting to serve. Nothing else in
        // the MCP surface can be structurally unable to answer: the route is mapped
        // unconditionally, and an empty capability registry is an honest empty tools/list.
        return SurfaceReadiness.Ready;
    }
}

/// <summary>
/// The MCP surface's runtime lifecycle. Attaches the client-facing event forwarders (the
/// listChanged notifier and the logging-channel forwarder) before any bus traffic can flow,
/// then owns the task-store sweep. The listChanged/logging attach must happen before the bus
/// connects (the host's BridgeWorker) — registering this surface ahead of that worker in the
/// composition root gives that ordering, since hosted services start in registration order and
/// each Attach runs in this service's synchronous prelude.
///
/// The task sweep lives here, not in the host's neutral worker, because tasks are an MCP
/// concept (ITaskStore is Mcp.Core): the surface that owns the store owns its housekeeping.
/// </summary>
internal sealed class McpSurfaceWorker(
    BridgeNotifier notifier,
    McpLogForwarder logForwarder,
    ITaskStore tasks,
    BridgeOptions options,
    ILogger<McpSurfaceWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Synchronous prelude (runs during StartAsync, before the host's bus worker starts):
        // subscribe the client-facing forwarders so no registration/lifecycle event is missed.
        // The forwarders are singletons; the container disposes them (detaching) on shutdown.
        notifier.Attach();
        logForwarder.Attach();

        // The task retention sweep is a pure function of the clock, so it only needs a tick.
        using var sweepTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.SweepIntervalMs));
        try
        {
            while (await sweepTimer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    tasks.SweepExpired();
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "task sweep failed; continuing");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }
}

/// <summary>
/// Maps our wire records (Platform.Core.Protocol) onto the official SDK's protocol
/// types when building the MCP surface. Kept in the MCP surface library on purpose:
/// Core stays free of any dependency on the MCP SDK, so the two contracts (our bus wire
/// vs. the client-facing MCP wire) meet in exactly one place. All three SDK surfaces
/// used here — ToolAnnotations, Icon, ResourceLinkBlock — exist in 1.4.1 with full
/// 2025-11-25 support, so nothing here is a stopgap.
/// </summary>
internal static class McpSurfaceMap
{
    public static List<Icon>? ToIcons(IReadOnlyList<Platform.Core.Protocol.IconDefinition> icons) =>
        icons.Count == 0
            ? null
            : icons.Select(i => new Icon
            {
                Source = i.Src,
                MimeType = i.MimeType,
                // Our wire carries a single size descriptor (e.g. "48x48"); the SDK models
                // sizes as a list, so promote it to a one-element list when present.
                Sizes = i.Sizes is null ? null : [i.Sizes],
            }).ToList();

    public static ToolAnnotations? ToAnnotations(Platform.Core.Protocol.ToolAnnotations? a) =>
        a is null
            ? null
            : new ToolAnnotations
            {
                Title = a.Title,
                ReadOnlyHint = a.ReadOnlyHint,
                DestructiveHint = a.DestructiveHint,
                IdempotentHint = a.IdempotentHint,
                OpenWorldHint = a.OpenWorldHint,
            };
}
