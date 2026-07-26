using System.Text.Json;
using Fdc3.Core.Connection;
using Mcp.Core.Bridge;
using McpBridge.Server.Fdc3;
using McpBridge.Server.Mcp;
using McpBridge.Server.OpenFin;
using McpBridge.Server.Workers;
using McpBridge.Server.WsHub;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Registry;
using Serilog;

// ============================================================================
// McpBridge.Server — composition root.
//
// The bridge is two faces glued by the core libraries (Platform.Core + Mcp.Core):
//
//   MCP face (this file, bottom half): a streamable-HTTP MCP server built on the
//   official Microsoft C# SDK (ModelContextProtocol.AspNetCore). All handlers are
//   *dynamic* — list/call/read/subscribe delegate to the live registry rather than
//   attribute-discovered static tools, because the tool surface is owned by
//   frontend apps and changes at runtime (listChanged notifications close the loop).
//
//   Platform face (Platform.Core + transports): a peer on the container's message fabric.
//   In dev mode the bridge *hosts* the fabric (BusHub + /bus WebSocket endpoint)
//   and takes an in-process seat on it; in container mode it joins the OpenFin
//   InterApplicationBus via OpenFin.Net.Adapter. Same wire protocol either way —
//   the transport is the only thing that changes (IBusTransport).
//
// Everything is singletons by design: the bridge is one logical participant with
// one registry, one bus seat, and one MCP surface. Per-session state (which MCP
// client subscribed to what) lives in McpSessionRegistry/ResourceCoordinator keyed
// by MCP session id, wired up in RunSessionHandler below.
// ============================================================================

// Serilog in two stages (the canonical bootstrap): a minimal logger exists from the
// very first line so configuration/DI failures — the ones ValidateOnStart throws —
// are captured somewhere, then the real config-driven logger replaces it once the
// host is built. Serilog rather than bare MEL providers because a desktop-installed
// bridge needs what MEL deliberately doesn't ship: a rolling file sink support can
// pull, and sink/level configuration ops can change in appsettings.json without a
// recompile. Note what did NOT change: every class in Core still takes ILogger<T> —
// the provider swap is invisible outside this file, which is the entire argument
// for logging against the abstraction.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSerilog((services, lc) => lc
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services));

// Options pattern with eager validation: a bad Bridge section (unknown transport,
// nonsensical timeouts) kills the process at startup instead of surfacing as a
// mysterious runtime failure. Core services receive the unwrapped BridgeOptions —
// the domain layer stays free of the options framework (see BridgeOptions docs).
builder.Services.AddOptions<BridgeOptions>()
    .BindConfiguration(BridgeOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<BridgeOptions>>().Value);
// The FDC3 surface gets its own options section rather than growing the Bridge one: it is a
// second, independent front end whose knobs (agent TTL, queue depth, auth) answer to an
// external standard, and conflating them would imply a shared fate they do not have.
builder.Services.AddOptions<Fdc3BridgeOptions>()
    .BindConfiguration(Fdc3BridgeOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<Fdc3BridgeOptions>>().Value);
builder.Services.TryAddSingleton(TimeProvider.System);

// One identity for the bridge's seat on the platform bus; the transport needs it
// for loopback filtering, the connection for envelope sourcing.
var bridgeInstanceId = Guid.NewGuid().ToString();

builder.Services.AddSingleton<BusHub>();
builder.Services.AddSingleton<IBusTransport>(sp => sp.GetRequiredService<BridgeOptions>().Transport.ToLowerInvariant() switch
{
    // Container mode: join the OpenFin InterApplicationBus via the .NET adapter.
    "openfin" => new OpenFinTransport(sp.GetRequiredService<BridgeOptions>(), bridgeInstanceId, sp.GetRequiredService<ILogger<OpenFinTransport>>()),
    // Dev mode: the bridge hosts the fabric itself and takes an in-process seat on it.
    _ => new LocalHubTransport(sp.GetRequiredService<BusHub>()),
});
// Services are registered against their interfaces (the seams Core is written to);
// the container still owns each concrete's lifetime and disposes the IDisposable /
// IAsyncDisposable singletons it built when the host shuts down.
builder.Services.AddSingleton<IBusConnection>(sp => new BusConnection(
    "mcp-bridge",
    sp.GetRequiredService<IBusTransport>(),
    sp.GetRequiredService<ILogger<BusConnection>>(),
    instanceId: bridgeInstanceId));
builder.Services.AddSingleton<ICapabilityRegistry>(sp => new CapabilityRegistry(
    sp.GetRequiredService<ILogger<CapabilityRegistry>>(),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<ILaunchDirectory, LaunchDirectory>();
// Delivery is the only thing the topology changes (see InvocationDispatcher docs):
// app-direct raises intents itself; kernel submits through the validated ingress.
builder.Services.AddSingleton<IInvocationDispatcher>(sp => sp.GetRequiredService<BridgeOptions>().Topology switch
{
    "kernel" => new KernelIngressDispatcher(sp.GetRequiredService<IBusConnection>()),
    _ => new DirectInvocationDispatcher(sp.GetRequiredService<IBusConnection>()),
});
// Routing (which app answers a call, and does it satisfy that app's contract) is a rule
// set in its own right, kept apart from the MCP projection that consumes it — one
// singleton so every front end resolves identically.
builder.Services.AddSingleton<IProviderResolver, ProviderResolver>();
builder.Services.AddSingleton<IToolCatalog, ToolCatalog>();
builder.Services.AddSingleton<IResourceCoordinator, ResourceCoordinator>();
// Resource templates + completions. Reads of an expansion and completion/complete are
// INVOCATIONS, so the catalog routes both through the same IInvocationDispatcher the tool
// catalog uses — one seam, both topologies.
builder.Services.AddSingleton<IResourceTemplateCatalog, ResourceTemplateCatalog>();
// Durable task state (SDK-free) + the deferral correlation table. Both are shared: the
// deferral registry is injected into ToolCatalog (awaits) AND ControlPlane (resolves) via
// their optional ctor params, and the task store is fronted to the MCP SDK by the adapter
// while the executor drives it directly. In-memory by design — a restart loses pending
// tasks; the ITaskStore seam is where a durable implementation would slot in.
builder.Services.AddSingleton<ITaskStore>(sp => new InMemoryTaskStore(
    sp.GetRequiredService<TimeProvider>(),
    TimeSpan.FromMilliseconds(sp.GetRequiredService<BridgeOptions>().TaskRetentionMs)));
builder.Services.AddSingleton<IDeferredInvocationRegistry, DeferredInvocationRegistry>();
builder.Services.AddSingleton<McpTaskStoreAdapter>();
builder.Services.AddSingleton<McpTaskExecutor>();
builder.Services.AddSingleton<IControlPlane, ControlPlane>();
// Sampling (the inverted arrow): a desk asks the connected client's LLM to complete some
// messages. The broker (SDK-facing, session selection + SampleAsync) lives here; the
// coordinator (Core, SDK-free bus wiring) receives the app→bridge request and answers.
// The 2026-07-28 RC (SEP-2322 MRTR) reshapes only McpSamplingBroker.
builder.Services.AddSingleton<ISamplingBroker, McpSamplingBroker>();
builder.Services.AddSingleton<ISamplingCoordinator, SamplingCoordinator>();
builder.Services.AddSingleton<McpSessionRegistry>();
builder.Services.AddSingleton<BridgeNotifier>();
builder.Services.AddSingleton<McpLogForwarder>();
builder.Services.AddSingleton<WebSocketHubHandler>();
builder.Services.AddHostedService<BridgeWorker>();

// FDC3 Desktop Agent Bridging (@experimental — see docs/FDC3-COVERAGE.md). The second front
// end onto the same neutral core: registered here, alongside the MCP surface, because the
// composition root is the only place that may know both exist. Authentication is a seam, and
// the default implementation is dev-open — read its docs before shipping anything.
builder.Services.AddSingleton<IAgentAuthenticator, DevOpenAgentAuthenticator>();
builder.Services.AddSingleton<IAgentSessionRegistry, AgentSessionRegistry>();
builder.Services.AddSingleton<Fdc3SocketHandler>();
builder.Services.AddHostedService<Fdc3SweepWorker>();

builder.Services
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
            // Declaring completions lets clients call completion/complete against a resource
            // template's variables (the demo autocompletes fx://orders/{orderId} order ids
            // live from the desk's blotter). Templates themselves ride the resources capability.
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
            var log = context.RequestServices.GetRequiredService<ILogger<Program>>();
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
        // McpServer so the elicitation round trip rides the same session (see McpElicitationGate).
        var gate = new McpElicitationGate(ctx.Server);

        // Map a catalog outcome onto the MCP CallToolResult: text block first, then any
        // resource_link blocks the handler attached (so an agent can subscribe for the fill
        // without knowing the URI a priori).
        static CallToolResult ToCallToolResult(Mcp.Core.Bridge.ToolCallOutcome outcome)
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

// Hand the SDK our task store (through the adapter) so it advertises the tasks capability
// and serves tasks/get|result|list|cancel automatically. Done as a DI-aware options
// configure — the adapter is a resolved service, not something the AddMcpServer lambda can
// reach. This is the only place SDK task types meet our Core task store.
builder.Services.AddOptions<ModelContextProtocol.Server.McpServerOptions>()
    .Configure<McpTaskStoreAdapter>((mcp, adapter) => mcp.TaskStore = adapter);

var app = builder.Build();

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

// Dev-mode platform bus: frontend apps connect here when not running under OpenFin.
app.Map("/bus", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsync("expected a websocket upgrade");
        return;
    }
    var handler = context.RequestServices.GetRequiredService<WebSocketHubHandler>();
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    await handler.HandleAsync(socket, context.RequestAborted);
});

// FDC3 Desktop Agent Bridging endpoint. Mapped only when enabled — a surface that speaks an
// `@experimental` protocol to any process on the desktop deserves an off switch that removes
// the route rather than one that merely answers it rudely.
//
// TRANSPORT NOTE, and a deviation worth stating out loud: the spec requires the bridge
// websocket to be "bound to the loopback adapter IP address (127.0.0.1), ensuring that the
// websocket is not exposed to wider networks", and RECOMMENDS a port in the range 4475-4575 so
// agents can find it by scanning. We satisfy the first (the bridge binds localhost — see
// appsettings.json "Urls") and knowingly deviate on the second by co-hosting /fdc3 on the
// bridge's existing listener: one process, one port, one lifecycle. Agents must therefore be
// pointed at the URL rather than discovering it. Recorded in docs/FDC3-COVERAGE.md.
var fdc3Options = app.Services.GetRequiredService<Fdc3BridgeOptions>();
if (fdc3Options.Enabled)
{
    app.Map("/fdc3", async context =>
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("expected a websocket upgrade");
            return;
        }
        var handler = context.RequestServices.GetRequiredService<Fdc3SocketHandler>();
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await handler.HandleAsync(socket, context.RequestAborted);
    });
}

app.MapMcp("/mcp");

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/readyz", (IBusConnection bus, ICapabilityRegistry registry, ILaunchDirectory launchables, McpSessionRegistry sessions, IAgentSessionRegistry agents, BridgeOptions options) =>
    bus.IsConnected
        ? Results.Ok(new
        {
            status = "ready",
            transport = options.Transport,
            topology = options.Topology,
            apps = registry.LiveByApp().Select(a => new { a.AppId, tools = a.Tools.Count, resources = a.Resources.Count }),
            launchable = launchables.All().Select(l => new { l.AppId, l.Intents }),
            mcpSessions = sessions.Count,
            // Per-agent state, not just a count: "three connected" and "three connected, one
            // degraded" are different operational situations and only one of them is fine.
            fdc3Agents = agents.Connected.Select(a => new { a.Name, state = a.State.ToString(), a.LastSeen }),
        })
        : Results.Json(new { status = "bus disconnected" }, statusCode: StatusCodes.Status503ServiceUnavailable));

try
{
    app.Run();
}
catch (Exception ex)
{
    // Startup failures (bad Bridge section, port in use) land in the bootstrap
    // logger — a process that dies before logging anything is a support nightmare.
    Log.Fatal(ex, "bridge terminated unexpectedly");
    throw;
}
finally
{
    // Flush the file sink; buffered tail-of-life events are exactly the ones that
    // explain why the process exited.
    Log.CloseAndFlush();
}

public partial class Program;

/// <summary>
/// Maps our wire records (Platform.Core.Protocol) onto the official SDK's protocol
/// types when building the MCP surface. Kept in the composition-root project on purpose:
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
