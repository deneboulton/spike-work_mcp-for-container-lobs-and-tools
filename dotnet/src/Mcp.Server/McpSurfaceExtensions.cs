using System.Text.Json;
using Mcp.Core.Bridge;
using Mcp.Core.Diagnostics;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Platform.Core.Admission;
using Platform.Core.Bridge;
using Platform.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Extensions.Tasks;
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
//
// TWO REVISIONS, ONE ENDPOINT. The transport runs in StatefulForInitializeClients mode, so
// /mcp serves 2025-11-25 clients as sessions and 2026-07-28 clients statelessly, per request.
// Almost nothing below cares: the catalogs, the dispatch and the mapping are the same code for
// both. What does care is labelled by era. `[MCP 2025-11-25]`: the session-keyed lifecycle
// in RunSessionHandler, resources/subscribe, the logging channel, and (in McpSamplingBroker)
// the inverted arrow — surfaces the newer revision removed or reshaped and a stateless
// request cannot reach. `[MCP 2026-07-28]`: subscriptions/listen (McpListenStreams), the
// stream a modern client holds open to receive what a session is pushed. Resource
// subscriptions and change notifications therefore reach BOTH eras by two mechanisms over
// one demand count, and a `traceparent` in `_meta` parents the tool-call span on either era.
// What a modern client does not get is a log channel, by decision: the per-request lens
// belongs to the Deprecated Logging feature (ARCHITECTURE "Progress narration and the MCP
// logging channel").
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
        // MCP Apps views as ui:// resources. A read is an invocation on the app's own topic, so it
        // takes the same dispatcher and therefore both topologies, exactly like a template read.
        services.AddSingleton<IViewCatalog, ViewCatalog>();
        // Durable task state (SDK-free). In-memory by design — a restart loses pending tasks;
        // the ITaskStore seam is where a durable implementation would slot in. The adapter
        // below fronts it to the tasks extension, which owns the lifecycle.
        services.AddSingleton<ITaskStore>(sp => new InMemoryTaskStore(
            sp.GetRequiredService<TimeProvider>(),
            TimeSpan.FromMilliseconds(sp.GetRequiredService<BridgeOptions>().TaskRetentionMs)));
        // Sampling (the inverted arrow): the SDK-facing broker (session selection + SampleAsync)
        // is the MCP half; the SDK-free SamplingCoordinator that wires the app→bridge request is
        // the host's. [MCP 2025-11-25] The 2026-07-28 revision deprecates sampling and leaves this
        // flow no stateless shape at all (see McpSamplingBroker); sessions only.
        services.AddSingleton<ISamplingBroker, McpSamplingBroker>();
        services.AddSingleton<McpSessionRegistry>();
        // [MCP 2026-07-28] The open subscriptions/listen streams — the notifier's second audience.
        services.AddSingleton<McpListenStreams>();
        services.AddSingleton<BridgeNotifier>();
        services.AddSingleton<McpLogForwarder>();

        // The tasks extension's store must exist as an INSTANCE at composition time — WithTasks
        // takes it by value, below — while ours is a DI singleton whose retention window comes
        // from options that are not bound yet. So the adapter is created here and handed its
        // dependencies through a DI-aware options configure, which the container runs while
        // building McpServerOptions: strictly before the first McpServer exists, and therefore
        // strictly before any tasks/* request can reach it.
        var taskStore = new McpTaskStoreAdapter();
        services.AddHttpContextAccessor();
        services.AddOptions<McpServerOptions>()
            .Configure<ITaskStore, BridgeOptions, IHttpContextAccessor>((_, store, options, http) => taskStore.Bind(store, options, http));

        // [MCP 2026-07-28] User-issued API keys (Bridge:McpAuth=ApiKey). The scheme is registered
        // whatever the mode, because whether it applies is an options decision and options are not
        // bound yet; the handler and the /mcp wrapper both read the mode and stand aside under None.
        // The verifier is the provider-backed one; tests replace it through this seam.
        services.AddAuthentication()
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, McpApiKeyAuthenticationHandler>(
                McpApiKeyDefaults.AuthenticationScheme, configureOptions: null);
        // One instance behind both seams: the verifier that caches verdicts is the one that hears
        // the provider's revocation push, so the cache drop and the "close what is open" signal
        // come from the same event.
        services.AddSingleton<BusApiKeyVerifier>();
        services.AddSingleton<IApiKeyVerifier>(sp => sp.GetRequiredService<BusApiKeyVerifier>());
        services.AddSingleton<IApiKeyRevocations>(sp => sp.GetRequiredService<BusApiKeyVerifier>());

        AddDynamicMcpServer(services, taskStore);

        // The MCP surface's own runtime lifecycle: attach the client-facing event forwarders
        // and sweep expired tasks. Registered as a hosted service so shutdown is the host's
        // lifecycle, not a bespoke one — and so the surface owns its lifecycle, not the host.
        services.AddHostedService<McpSurfaceWorker>();

        // The seam the host composes through. Registered as IProtocolSurface so the host maps
        // /mcp and gathers readiness without naming a single MCP type.
        services.AddSingleton<IProtocolSurface, McpProtocolSurface>();
        return services;
    }

    private static void AddDynamicMcpServer(IServiceCollection services, McpTaskStoreAdapter taskStore)
    {
        // MCP9005 covers the two 2025-11-25-only members composed below — the `logging`
        // capability and WithSetLoggingLevelHandler — which are deprecated by SEP-2577 and
        // unreachable for a 2026-07-28 client, but are still exactly right for the sessions this
        // bridge serves today (see McpLogForwarder for the full quotation). The suppression is
        // the whole builder chain only because the compiler reports a fluent chain as a single
        // expression; nothing else in it is deprecated, and the sampling half lives behind its
        // own file-scoped suppression rather than this one.
#pragma warning disable MCP9005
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
                    // [MCP 2025-11-25] Declaring logging lets a SESSION call logging/setLevel; the
                    // bridge then narrates its registration/invocation lifecycle as
                    // notifications/message, filtered per session by the level each client asked
                    // for (McpLogForwarder). Deprecated by SEP-2577 and unreachable for a modern
                    // client, whose per-request lens is deliberately not built — the
                    // composition is era-bound (the suppression is on the whole builder chain
                    // below, which the compiler reports as one expression).
                    Logging = new LoggingCapability(),
                    // MCP Apps. "Servers advertise extension support in the `server/discover`
                    // response" as `"extensions": { "io.modelcontextprotocol/ui": {} }`, and "an empty
                    // object indicates no settings" (spec/mcp/2026-07-28 docs/extensions/overview.mdx).
                    // One declaration reaches both eras: a session client reads it from initialize.
                    // A mutable Dictionary because WithTasks adds its own entry to this same map.
                    Extensions = new Dictionary<string, object>
                    {
                        [McpAppsProtocol.ExtensionId] = new System.Text.Json.Nodes.JsonObject(),
                    },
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
                // Both revisions on one endpoint. StatefulForInitializeClients "tracks a
                // long-lived session for clients that use the `initialize` handshake and serves
                // clients using the `2026-07-28` or later protocol revision statelessly on the
                // same endpoint" — which is what lets this bridge keep serving sampling, the
                // logging channel and resource subscriptions to the clients that still negotiate
                // a session while modern clients are served per request beside them.
                http.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
                http.RunSessionHandler = async (context, server, ct) =>
                {
                    // In hybrid mode this callback runs "once per session for
                    // `initialize`-handshake clients and once per request for `2026-07-28` and
                    // later clients", and a per-request run has no SessionId. Everything below is
                    // session-keyed — the notification fan-out's audience, the log forwarder's
                    // per-session level, the coordinator's subscription owner, the session count
                    // /readyz reports — so a per-request run must create NONE of it. Registering
                    // one would invent a session per call that nothing ever removes: a readiness
                    // count that only climbs, and a log forwarder that accumulates a level per
                    // request forever.
                    if (server.SessionId is not { } sessionId)
                    {
                        await server.RunAsync(ct);
                        return;
                    }

                    var sessions = context.RequestServices.GetRequiredService<McpSessionRegistry>();
                    var coordinator = context.RequestServices.GetRequiredService<IResourceCoordinator>();
                    var logForwarder = context.RequestServices.GetRequiredService<McpLogForwarder>();
                    var bridgeOptions = context.RequestServices.GetRequiredService<BridgeOptions>();
                    var log = context.RequestServices.GetRequiredService<ILogger<McpProtocolSurface>>();
                    // [MCP 2026-07-28 keys] The session belongs to the key that opened it, and a
                    // revocation of that key ends the run through this linked source (see
                    // McpSessionRegistry.CloseKey); the finally below then releases what it held.
                    var keyId = McpApiKeyDefaults.KeyIdOf(context.User);
                    using var revoked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sessions.Add(server, keyId, () =>
                    {
                        try { revoked.Cancel(); }
                        catch (ObjectDisposedException) { /* the session already ended on its own */ }
                    });
                    // Register the session with the log forwarder and hand it the session-start
                    // facts (topology/transport) — the first entry in the hop story a client sees
                    // once it turns logging up.
                    logForwarder.OnSessionStarted(sessionId, bridgeOptions.Transport, bridgeOptions.Topology);
                    // The key id and label, when keys are on: never the key or its hash.
                    log.LogInformation(
                        "mcp session {Session} started ({ClientHost}, API key {KeyId} {KeyLabel})",
                        sessionId, context.Connection.RemoteIpAddress,
                        keyId ?? "none",
                        context.User.FindFirst(McpApiKeyDefaults.LabelClaim)?.Value ?? "");
                    try
                    {
                        await server.RunAsync(revoked.Token);
                    }
                    catch (OperationCanceledException) when (revoked.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        log.LogInformation("mcp session {Session} closed: API key {KeyId} was revoked", sessionId, keyId);
                    }
                    finally
                    {
                        sessions.Remove(sessionId);
                        logForwarder.OnSessionEnded(sessionId);
                        // Never leak channel listener counts when a client vanishes mid-subscription.
                        coordinator.DropSubscriber(sessionId);
                        log.LogInformation("mcp session {Session} ended", sessionId);
                    }
                };
            })
            .WithListToolsHandler((ctx, ct) =>
            {
                var catalog = ctx.Services!.GetRequiredService<IToolCatalog>();
                var rendersViews = McpSurfaceMap.RendersViews(ctx.Server.ClientCapabilities);
                var tools = catalog.List(rendersViews);
                // [MCP 2026-07-28] A read-only API key sees only what it may call: names every live
                // provider annotates readOnlyHint and no latent could answer (McpScopeGate holds the
                // rule and its caveat). The user is per request on both eras: the SDK copies the authenticated HttpContext.User
                // onto each JSON-RPC message it reads, sessions included.
                var readOnlyKey = McpApiKeyDefaults.IsReadOnly(ctx.User);
                if (readOnlyKey) tools = [.. tools.Where(t => t.ReadOnlyEverywhere)];
                return ValueTask.FromResult(new ListToolsResult
                {
                    // "Servers SHOULD return tools from `tools/list` in a deterministic order to
                    // enable client-side caching and improve LLM prompt cache hit rates"
                    // (spec/mcp/2026-07-28 changelog.mdx). Satisfied by the catalog's own ordinal
                    // ordering (ProviderResolver.Groups) rather than re-sorted here: two sorts
                    // with two comparers is how an order stops being deterministic.
                    Tools = tools.Select(t => new Tool
                    {
                        Name = t.Name,
                        Title = t.Title,
                        Description = t.Description,
                        InputSchema = t.InputSchema,
                        OutputSchema = t.OutputSchema,
                        // Our wire records map onto the SDK's own surfaces (Tool.Annotations,
                        // Tool.Icons), which neither revision reshaped — no gap to work around.
                        Annotations = McpSurfaceMap.ToAnnotations(t.Annotations),
                        Icons = McpSurfaceMap.ToIcons(t.Icons),
                        Meta = McpSurfaceMap.ToToolUiMeta(t),
                    }).ToList(),
                    TimeToLive = McpSurfaceMap.LiveSurfaceTtl,
                    // Does this list differ from what the other kind of client would get? A UI
                    // client's own list answers that: it carries every presentation field there
                    // is. A plain client's list cannot, because app-only tools are absent from it,
                    // so it asks for the UI projection. That second read can race a registration,
                    // but only in the safe direction. The list it marks is the plain one, which
                    // holds nothing a UI client must not see. The dangerous direction would be a
                    // UI list marked public, and that one is never computed from a second read.
                    //
                    // A caller authenticated by key makes the list private outright: what it holds
                    // depends on the key's scope, and "Caches MUST NOT be shared across
                    // authorization contexts" (spec/mcp/2026-07-28 server/utilities/caching.mdx).
                    CacheScope = McpSurfaceMap.ScopeFor(varies: McpApiKeyDefaults.KeyIdOf(ctx.User) is not null || McpSurfaceMap.Presents(
                        rendersViews ? tools : catalog.List(clientRendersViews: true))),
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
                    relayLog,
                    McpApiKeyDefaults.KeyIdOf(ctx.User));

                // Human-in-the-loop seam for this call: multi-provider disambiguation and
                // launch consent. The gate self-gates on the client's declared elicitation
                // capability, so a headless client transparently falls back to fail-fast /
                // auto-launch — the catalog never learns which happened. Bound to THIS call's
                // request, because under MRTR the answer arrives on a retry of it.
                var gate = new McpElicitationGate(ctx);

                // Map a catalog outcome onto the MCP CallToolResult: text block first, then any
                // resource_link blocks the handler attached (so an agent can subscribe for the fill
                // without knowing the URI a priori).
                CallToolResult ToCallToolResult(ToolCallOutcome outcome)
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
                        StructuredContent = McpSurfaceMap.ToStructuredContent(outcome.Structured, ctx.Server),
                        IsError = outcome.IsError,
                    };
                }

                // [MCP 2026-07-28] The read-key rule again, at the handler. McpScopeGate already
                // refused this at HTTP level from the body it parsed; this is the same rule against
                // the params the SDK parsed, so a body that reads one way to the gate and another to
                // the SDK cannot slip a write past it.
                if (McpApiKeyDefaults.IsReadOnly(ctx.User) && !McpScopeGate.ReadKeyMayCall(catalog, ctx.Params.Name))
                {
                    throw new McpProtocolException(
                        $"insufficient_scope: '{ctx.Params.Name}' needs a read-write API key", McpErrorCode.InvalidRequest);
                }

                logForwarder.ToolDispatched(ctx.Params.Name, McpApiKeyDefaults.KeyIdOf(ctx.User));

                // Whether the client opted THIS call into the tasks extension. The extension's own
                // filter has already decided the same thing by the time we get here — it created
                // the task and is running this handler in the background — but it cannot tell us,
                // so we read the same declaration it read. It matters because it is the single
                // switch on the deferral: a create-fx-order that answers PENDING_APPROVAL is held
                // open until the trader approves only when the caller asked for a task, and is
                // answered immediately (byte-identically to before tasks existed) otherwise.
                var taskAugmented = McpSurfaceMap.DeclaresTasksExtension(ctx.Params.Meta);

                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    var outcome = await catalog.CallAsync(
                        ctx.Params.Name, ctx.Params.Arguments, progress, gate, ct, taskAugmented,
                        McpSurfaceMap.TraceContextOf(ctx.Params.Meta),
                        clientRendersViews: McpSurfaceMap.RendersViews(ctx.Server.ClientCapabilities),
                        clientKeyId: McpApiKeyDefaults.KeyIdOf(ctx.User));
                    var durationMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    logForwarder.ToolCompleted(ctx.Params.Name, outcome.AnsweredBy, durationMs, outcome.IsError, McpApiKeyDefaults.KeyIdOf(ctx.User));
                    return ToCallToolResult(outcome);
                }
                catch (Platform.Core.Bridge.InteractionRequiredException required)
                {
                    // The gate needs a human and the client has agreed to come back for the answer.
                    // Converting the neutral signal HERE — at the one frame that may name SDK types
                    // — is what lets the catalog's decision logic stay protocol-free while the wire
                    // shape (SEP-2322's input_required, and the SDK's backward-compatible
                    // elicitation/create for a 2025-11-25 session) is decided in one place.
                    throw gate.ToInputRequired(required);
                }
            })
            .WithListResourcesHandler((ctx, ct) =>
            {
                var coordinator = ctx.Services!.GetRequiredService<IResourceCoordinator>();
                var views = ctx.Services!.GetRequiredService<IViewCatalog>().List();
                // Views are listed only to a client that can render them. The spec permits omitting
                // them entirely ("Servers MAY omit UI-only resources from `resources/list`"), but
                // listing them to a UI host is what lets it "review UI templates during connection
                // setup" and prefetch. To anyone else they are documents it cannot use.
                var listedViews = McpSurfaceMap.RendersViews(ctx.Server.ClientCapabilities) ? views : [];
                return ValueTask.FromResult(new ListResourcesResult
                {
                    Resources = coordinator.List().Select(r => new Resource
                    {
                        Uri = r.Uri,
                        Name = r.Name,
                        Description = r.Description,
                        MimeType = r.MimeType,
                        Icons = McpSurfaceMap.ToIcons(r.Icons),
                    }).Concat(listedViews.Select(v => new Resource
                    {
                        Uri = v.Uri,
                        Name = v.View.Name,
                        Title = v.View.Title,
                        Description = v.View.Description,
                        MimeType = McpAppsProtocol.HtmlMimeType,
                        Meta = McpSurfaceMap.ToViewUiMeta(v.View),
                    })).ToList(),
                    TimeToLive = McpSurfaceMap.LiveSurfaceTtl,
                    CacheScope = McpSurfaceMap.ScopeFor(varies: views.Count > 0),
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
                    TimeToLive = McpSurfaceMap.LiveSurfaceTtl,
                    CacheScope = CacheScope.Public,
                });
            })
            .WithReadResourceHandler(async (ctx, ct) =>
            {
                var coordinator = ctx.Services!.GetRequiredService<IResourceCoordinator>();
                var templates = ctx.Services!.GetRequiredService<IResourceTemplateCatalog>();
                var views = ctx.Services!.GetRequiredService<IViewCatalog>();
                var uri = ctx.Params!.Uri!;
                try
                {
                    // A ui:// view. "Host MUST use `resources/read` to fetch the referenced resource
                    // URI", and the declaration a host enforces at render time travels on the
                    // content's `_meta.ui`. A read is not gated on the client's capability, unlike
                    // the listing: the URI is only learned from a listing or a tool link, and the
                    // document is harmless to a client that cannot render it.
                    if (views.Handles(uri))
                    {
                        var view = await views.ReadAsync(uri, ct);
                        return new ReadResourceResult
                        {
                            Contents =
                            [
                                new TextResourceContents
                                {
                                    Uri = view.Uri,
                                    MimeType = McpAppsProtocol.HtmlMimeType,
                                    Text = view.Html,
                                    Meta = McpSurfaceMap.ToViewUiMeta(view.View),
                                },
                            ],
                            TimeToLive = McpSurfaceMap.LiveSurfaceTtl,
                            // Private for the same reason as every read below: answered live by one
                            // person's desk.
                            CacheScope = CacheScope.Private,
                        };
                    }

                    // A concrete template expansion (fx://orders/ORD-1) routes to the providing app;
                    // an exact channel resource (fx://blotter) goes through the coordinator. The two
                    // URI spaces don't overlap, so a template match is the specific case, checked first.
                    var read = templates.Handles(uri)
                        ? await templates.ReadAsync(uri, ct)
                        : await coordinator.ReadAsync(uri, ct);
                    return new ReadResourceResult
                    {
                        Contents = [new TextResourceContents { Uri = read.Uri, MimeType = read.MimeType, Text = read.Text }],
                        TimeToLive = McpSurfaceMap.LiveSurfaceTtl,
                        // Private, not public: a read is answered live by ONE desk on ONE person's
                        // machine (their blotter, their orders) — "The response contains private
                        // data that is not meant to be shared between callers. Cached responses
                        // MAY be reused for the same authorization context. Caches MUST NOT be
                        // shared across authorization contexts" (spec/mcp/2026-07-28
                        // server/utilities/caching.mdx, which names `resources/read` as the case).
                        CacheScope = CacheScope.Private,
                    };
                }
                catch (Platform.Core.Protocol.PlatformBusException ex)
                {
                    throw McpSurfaceMap.ReadFailure(ex, ctx.Server);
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
            // [MCP 2025-11-25] resources/subscribe, resources/unsubscribe and logging/setLevel are
            // session-only: the SDK refuses all three for a 2026-07-28 request before they reach
            // these handlers, because the revision replaced the first two with `subscriptions/listen`
            // and removed the third ("Remove `ping`, `logging/setLevel`…", changelog.mdx). The
            // METHODS are era-bound, the capability is not: a modern client subscribes by naming
            // the URI in the `subscriptions/listen` filter (the handler registered below), and
            // shares the desk's one demand count with these. The per-request log level has no
            // replacement here by decision (Deprecated feature; see McpLogForwarder).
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
            // [MCP 2026-07-28] subscriptions/listen — the modern replacement for both of the
            // above AND for the unsolicited listChanged push: one held-open request per client,
            // owned end to end by the bridge (see McpListenStreams for why not the SDK's built-in).
            .WithSubscriptionsListenHandler(McpListenHandler.HandleAsync)
            // [MCP 2025-11-25] logging/setLevel: deprecated (SEP-2577) and session-only.
            .WithSetLoggingLevelHandler((ctx, ct) =>
            {
                // Honour the client's requested minimum level for its session. The SDK also
                // tracks this on McpServer.LoggingLevel; we keep our own per-session copy in the
                // forwarder so filtering stays a pure Core decision (SessionLogRouter).
                var logForwarder = ctx.Services!.GetRequiredService<McpLogForwarder>();
                var sessionId = ctx.Server.SessionId ?? "unknown";
                logForwarder.SetLevel(sessionId, ctx.Params!.Level);
                return ValueTask.FromResult(new EmptyResult());
            })
            // Tasks, as the official io.modelcontextprotocol/tasks extension (SEP-2663). This one
            // call buys tasks/get, tasks/update and tasks/cancel against our store AND the
            // augmentation itself: the extension installs an alternate-result call-tool filter
            // that wraps the ordinary pipeline, so the dynamic handler above is augmented like any
            // registered primitive would be — it runs in the background under a token a
            // tasks/cancel trips, and its CallToolResult becomes the task's result.
            .WithTasks(taskStore);
#pragma warning restore MCP9005

        // [MCP 2026-07-28] Accept tasks/* without an Mcp-Name header. The transport page requires
        // `Mcp-Name` only for "`tools/call`, `resources/read`, `prompts/get` requests"
        // (spec/mcp/2026-07-28 docs/specification/2026-07-28/basic/transports/streamable-http.mdx,
        // "Standard Request Headers"), and the tasks extension page
        // (docs/extensions/tasks/overview.mdx) defines no header of its own. The SDK's tasks
        // extension (2.3.0) registers tasks/get, tasks/update and tasks/cancel with a routing
        // parameter of `taskId`, which makes its HTTP layer refuse those requests with -32020
        // "Missing required Mcp-Name header" unless the header is sent. Its own client sends one,
        // so an SDK-to-SDK test never notices; a client written from the spec alone is refused.
        // Clearing the routing parameter keeps every other check (Mcp-Method still must match)
        // and only stops demanding a header the spec does not. PostConfigure, because WithTasks
        // adds its handlers in an ordinary Configure step, which a PostConfigure always follows.
        // Rejected: forwarding the request through our own handler (it would duplicate the
        // extension's task semantics), or leaving it and documenting it (it refuses conformant
        // clients, which is a defect, not a deviation).
        services.PostConfigure<McpServerOptions>(AcceptTasksWithoutMcpName);

        // [MCP 2026-07-28] Keep another key's task out of reach of tasks/cancel. The adapter hides a
        // foreign task from tasks/get and tasks/update itself, but the extension's tasks/cancel
        // handler (2.3.0) calls the store and THEN trips the task's cancellation token by id,
        // whatever the store answered — so a store refusal alone would still cancel the owner's
        // running call. Registered after the PostConfigure above, so it wraps the handler that one
        // installed.
        services.PostConfigure<McpServerOptions>(options => GuardTaskCancel(options, taskStore));
    }

    /// <summary>
    /// Wrap tasks/cancel so a task the caller may not see is cancelled exactly as an unknown one is:
    /// the request's <c>taskId</c> is replaced with an id that names no task, and the extension's own
    /// handler runs as usual. The answer is therefore the extension's own answer for an unknown id
    /// (an empty acknowledgement, which echoes no id), down to the code path that produces it, so a
    /// task's existence never leaks through tasks/cancel. Rejected: answering here (a hand-built
    /// result could drift from the extension's), and refusing (an unknown id is acknowledged, so a
    /// refusal would itself say "this one exists").
    /// </summary>
    private static void GuardTaskCancel(McpServerOptions options, McpTaskStoreAdapter taskStore)
    {
        var handlers = options.RequestHandlers;
        if (handlers is null) return;
        for (var i = 0; i < handlers.Count; i++)
        {
            var handler = handlers[i];
            if (handler.Method != "tasks/cancel" || handler.Handler is not { } inner) continue;
            handlers[i] = new McpServerRequestHandler
            {
                Method = handler.Method,
                RoutingNameParameter = handler.RoutingNameParameter,
                Handler = (request, ct) =>
                {
                    if (request.Params is System.Text.Json.Nodes.JsonObject parameters
                        && parameters["taskId"] is System.Text.Json.Nodes.JsonValue id
                        && id.GetValueKind() == JsonValueKind.String
                        && !taskStore.IsVisibleToCaller(id.GetValue<string>()))
                    {
                        parameters["taskId"] = McpTaskStoreAdapter.NoSuchTaskId();
                    }
                    return inner(request, ct);
                },
            };
        }
    }

    private static readonly HashSet<string> TaskMethods = new(StringComparer.Ordinal) { "tasks/get", "tasks/update", "tasks/cancel" };

    // RoutingNameParameter is init-only, so each tasks handler is replaced by a copy without it.
    // The type has exactly three members (Method, RoutingNameParameter, Handler), so the copy
    // loses nothing; if a later SDK adds one, this is the place a reimplementation must revisit.
    private static void AcceptTasksWithoutMcpName(McpServerOptions options)
    {
        var handlers = options.RequestHandlers;
        if (handlers is null) return;
        for (var i = 0; i < handlers.Count; i++)
        {
            var handler = handlers[i];
            if (handler.Method is { } method && TaskMethods.Contains(method) && handler.RoutingNameParameter is not null)
            {
                handlers[i] = new McpServerRequestHandler { Method = handler.Method, Handler = handler.Handler };
            }
        }
    }
}

/// <summary>
/// The MCP surface's <see cref="IProtocolSurface"/>: maps /mcp and contributes the MCP
/// slice of /readyz. The host composes the surface through this and never names an MCP type.
/// </summary>
internal sealed class McpProtocolSurface(
    McpSessionRegistry sessions,
    McpListenStreams streams,
    IToolCatalog catalog,
    BridgeOptions options,
    ILogger<McpProtocolSurface> log) : IProtocolSurface
{
    public string Name => "mcp";

    /// <summary>
    /// Maps <c>/mcp</c> behind the transport's Origin rule: "Servers **MUST** validate the
    /// <c>Origin</c> header on all incoming connections to prevent DNS rebinding attacks", and "If the
    /// <c>Origin</c> header is present and invalid, servers **MUST** respond with HTTP 403
    /// Forbidden" (spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/transports/
    /// streamable-http.mdx). The SDK does not do it, so every endpoint it maps here (POST, and the
    /// GET and DELETE an initialize-handshake session uses) is wrapped by a convention that runs
    /// the shared <see cref="OriginPolicy"/> first. A native MCP client sends no Origin and is
    /// admitted; a browser origin must be listed in <c>Bridge:McpAllowedOrigins</c>, which is empty
    /// by default. The body is plain text: the spec permits a JSON-RPC error with no id there but
    /// does not require one, and a refused browser reads the status either way.
    ///
    /// <para>[MCP 2026-07-28] With <c>Bridge:McpAuth=ApiKey</c> the same wrapper then authenticates
    /// the caller with the <c>McpApiKey</c> scheme (401, or 503 when the provider cannot be asked)
    /// and applies the read-key scope gate (403), in that order, before the SDK sees the request.
    /// Authentication is invoked here rather than declared with <c>RequireAuthorization</c>, because
    /// the authorization middleware runs before any endpoint code and would put a 401 in front of
    /// the Origin rule's 403 (see McpApiKeyAuthenticationHandler).</para>
    /// </summary>
    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        var keys = options.EffectiveMcpAuth == BridgeOptions.McpAuthApiKey;
        endpoints.MapMcp("/mcp").Add(endpoint =>
        {
            var inner = endpoint.RequestDelegate;
            if (inner is null) return;
            endpoint.RequestDelegate = async context =>
            {
                var origin = context.Request.Headers.Origin.ToString();
                if (!OriginPolicy.IsAllowed(origin, options.McpAllowedOrigins))
                {
                    log.LogWarning("MCP request refused: origin {Origin} is not in Bridge:McpAllowedOrigins", origin);
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("origin not allowed");
                    return;
                }
                if (keys)
                {
                    var auth = await context.AuthenticateAsync(McpApiKeyDefaults.AuthenticationScheme);
                    if (!auth.Succeeded)
                    {
                        await context.ChallengeAsync(McpApiKeyDefaults.AuthenticationScheme);
                        return;
                    }
                    context.User = auth.Principal;
                    if (!await McpScopeGate.AdmitAsync(context, catalog, log)) return;
                    // [MCP 2025-11-25] A GET is a session's standing server-to-client stream. Held
                    // under its key so a revocation can abort it (McpSessionRegistry.CloseKey).
                    if (HttpMethods.IsGet(context.Request.Method) && McpApiKeyDefaults.KeyIdOf(context.User) is { } getKey)
                    {
                        using var tracked = sessions.TrackStream(getKey, context);
                        await inner(context);
                        return;
                    }
                }
                await inner(context);
            };
        });
    }

    public SurfaceReadiness ContributeReadiness(IDictionary<string, object?> readiness)
    {
        // Sessions only, and that is now a narrower claim than it reads: a 2026-07-28 client is
        // served per request and never becomes one, so a bridge busy with modern clients honestly
        // reports zero here. Counting per-request servers instead would make this number climb
        // with traffic and never fall, which is worse than a number an operator has to read
        // alongside "which revision are my clients on?". The modern era's own long-lived thing
        // is the listen stream, counted beside it: a 2026-07-28 client that only ever calls
        // tools appears in neither, by design.
        readiness["mcpSessions"] = sessions.Count;
        readiness["mcpListenStreams"] = streams.Count;
        // How /mcp authenticates, as running: "ApiKey" or "None". Reported because the two fail
        // differently from outside (a 401 is expected under one and impossible under the other).
        readiness["mcpAuth"] = options.EffectiveMcpAuth;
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
            ["taskPollIntervalMs"] = options.TaskPollIntervalMs,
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
/// then owns the task-store sweep.
///
/// <para>The attach must happen before the bus connects (the host's BridgeWorker), because an
/// event raised before a subscriber attaches is never seen by it. The composition root registers
/// this surface ahead of that worker, and the host calls each hosted service's StartAsync in
/// registration order — but that order binds only work done inside StartAsync. Since .NET 10,
/// BackgroundService.StartAsync hands the whole of ExecuteAsync to Task.Run and returns at once
/// (.NET 9 ran the synchronous prelude inline), so an attach written at the top of ExecuteAsync is
/// merely queued first and races the bridge worker's own queued body. Hence the StartAsync
/// override: the attach is complete before the host moves on to the next service.
/// StartOrderTests pins this.</para>
///
/// The task sweep lives here, not in the host's neutral worker, because tasks are an MCP
/// concept (ITaskStore is Mcp.Core): the surface that owns the store owns its housekeeping.
/// </summary>
internal sealed class McpSurfaceWorker(
    BridgeNotifier notifier,
    McpLogForwarder logForwarder,
    ITaskStore tasks,
    McpSessionRegistry sessions,
    McpListenStreams streams,
    IServiceProvider services,
    BridgeOptions options,
    ILogger<McpSurfaceWorker> log) : BackgroundService
{
    private IApiKeyRevocations? _revocations;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // The forwarders are singletons; the container disposes them (detaching) on shutdown.
        notifier.Attach();
        logForwarder.Attach();

        // [MCP 2026-07-28 keys] Listen for revocations from startup, before the bus connects and
        // before any keyed request, so a revocation is never missed for want of a listener: resolving
        // the seam constructs the provider-backed verifier, which subscribes to the bridge link then.
        // Resolved only when keys are on, which is why this takes the provider rather than the seam:
        // a bridge without keys never builds the verifier or subscribes for it.
        if (options.EffectiveMcpAuth == BridgeOptions.McpAuthApiKey)
        {
            _revocations = services.GetRequiredService<IApiKeyRevocations>();
            _revocations.Revoked += OnKeyRevoked;
        }
        return base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// A revoked key loses what it has open, not only its next request: its 2025-11-25 sessions
    /// (their GET streams, their resource subscriptions, their place in the sampling broker's
    /// choice) and its 2026-07-28 listen streams.
    /// </summary>
    private void OnKeyRevoked(string keyId)
    {
        var closedSessions = sessions.CloseKey(keyId);
        var closedStreams = streams.CloseKey(keyId);
        log.LogInformation(
            "API key {KeyId} revoked: closed {Sessions} session(s) and {Streams} listen stream(s) opened under it",
            keyId, closedSessions, closedStreams);
    }

    public override void Dispose()
    {
        if (_revocations is not null) _revocations.Revoked -= OnKeyRevoked;
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
/// vs. the client-facing MCP wire) meet in exactly one place — including the two decisions
/// that differ by protocol revision, so that "which era is this client?" is answered here
/// rather than sprinkled through the handlers.
/// </summary>
internal static class McpSurfaceMap
{
    /// <summary>
    /// The freshness hint on every cacheable result. Zero, and deliberately: this surface is a
    /// live projection of which desks happen to be open, so a client that cached a tool list for
    /// even a minute could offer a tool whose window closed — "If `ttlMs` is `0`, the response
    /// SHOULD be considered immediately stale" (spec/mcp/2026-07-28
    /// server/utilities/caching.mdx). It is stated rather than omitted because "Servers MUST
    /// provide a `ttlMs` value that is `&gt;= 0`", and it coexists with our listChanged
    /// notifications by design: "A server MAY advertise `listChanged: true` AND provide `ttlMs`."
    /// </summary>
    public static readonly TimeSpan LiveSurfaceTtl = TimeSpan.Zero;

    /// <summary>
    /// The caller's trace context, when its request carried one. "The keys `traceparent`,
    /// `tracestate`, and `baggage` are reserved for OpenTelemetry trace context propagation.
    /// When present, their values MUST follow W3C Trace Context and W3C Baggage formats
    /// respectively" (spec/mcp/2026-07-28 basic/index.mdx, SEP-414). A value that does not
    /// parse is treated as absent rather than as an error: trace context is an operator's
    /// convenience riding on a caller's request, and a malformed one must never cost the
    /// caller its call. Revision-neutral — the keys are read whenever they are sent. This
    /// method only locates the keys in <c>_meta</c>; the parse and the leniency rule are
    /// <see cref="Platform.Core.Diagnostics.TraceContext.Parse"/>, shared with the bus
    /// envelope's own <c>traceparent</c>, so the process has one parser rather than two that
    /// could disagree on what "malformed" means.
    /// </summary>
    public static System.Diagnostics.ActivityContext TraceContextOf(System.Text.Json.Nodes.JsonObject? meta)
    {
        if (meta?["traceparent"] is not System.Text.Json.Nodes.JsonValue parentNode || parentNode.GetValueKind() != JsonValueKind.String)
        {
            return default;
        }
        var traceState = meta["tracestate"] is System.Text.Json.Nodes.JsonValue stateNode && stateNode.GetValueKind() == JsonValueKind.String
            ? stateNode.GetValue<string>()
            : null;
        return Platform.Core.Diagnostics.TraceContext.Parse(parentNode.GetValue<string>(), traceState);
    }

    /// <summary>
    /// Whether the caller opted this request into the tasks extension. A 2026-07-28 client
    /// declares it per request under <c>_meta</c>'s client capabilities; a 2025-11-25 session
    /// has no way to declare it at all, which is why a task-augmented call from one of those
    /// clients is simply an ordinary synchronous call.
    /// </summary>
    public static bool DeclaresTasksExtension(System.Text.Json.Nodes.JsonObject? meta) =>
        meta?[MetaKeys.ClientCapabilities]?["extensions"]?[TasksProtocol.ExtensionId] is not null;

    /// <summary>
    /// The one era-dependent thing about a tool result. 2025-11-25's schema types
    /// <c>structuredContent</c> as a JSON object and strict clients (the TS SDK among them)
    /// reject anything else, so a scalar or array answer travels as text only and does not CLAIM
    /// to be structured. SEP-2106 widened it "to allow any JSON value", so from 2026-07-28 the
    /// desk's answer is passed through whatever its shape. Either way the text block already
    /// carries it, so nothing is ever lost — only the claim differs.
    /// </summary>
    public static JsonElement? ToStructuredContent(JsonElement? structured, McpServer server) =>
        structured is { } value && (IsModern(server) || value.ValueKind == JsonValueKind.Object)
            ? value
            : null;

    /// <summary>The first revision that carries version and capabilities per request.</summary>
    private const string ModernRevision = "2026-07-28";

    /// <summary>
    /// Which era this request's client is speaking. The spec's own terminology:
    /// "<b>Modern</b>: protocol versions that convey version, identity, and capabilities as
    /// per-request metadata (revision <c>2026-07-28</c> and later)" (spec/mcp/2026-07-28
    /// basic/versioning.mdx). Every revision is named by its release date, so an ordinal
    /// comparison orders them — the SDK's own equivalent is internal, hence our own.
    /// A request whose version has not been negotiated yet reads as legacy, which is the
    /// conservative direction: the legacy rules are the narrower ones.
    /// </summary>
    private static bool IsModern(McpServer server) =>
        server.NegotiatedProtocolVersion is { } version
        && string.CompareOrdinal(version, ModernRevision) >= 0;

    /// <summary>
    /// The JSON-RPC error for a failed <c>resources/read</c>. A URI that no live app serves
    /// (<c>NO_HANDLER</c>, whether nobody ever provided it or its provider is offline right now) is
    /// the spec's "does not exist" case, and the code for it is the one thing that differs by era:
    /// [MCP 2026-07-28] "If the requested resource does not exist, servers **MUST** return a
    /// JSON-RPC error with code <c>-32602</c> (Invalid Params). Servers **SHOULD** return
    /// <c>-32603</c> for internal errors." (spec/mcp/2026-07-28/docs/specification/2026-07-28/
    /// server/resources.mdx), while [MCP 2025-11-25] lists "Resource not found: <c>-32002</c>"
    /// (the same page in spec/mcp/2025-11-25). The SDK's own fallback read handler makes exactly
    /// this choice by negotiated version; its helper is internal, so the decision is restated here,
    /// where every era decision lives. Everything else (a timeout, a malformed answer) is an
    /// internal error, which the SDK's plain exception already maps to -32603. The message keeps
    /// the platform code either way, so a person reading it learns why.
    /// </summary>
    public static McpException ReadFailure(Platform.Core.Protocol.PlatformBusException failure, McpServer server)
    {
        var message = $"{failure.Code}: {failure.Message}";
        return failure.Code == Platform.Core.Protocol.ErrorCodes.NoHandler
            ? new McpProtocolException(message, IsModern(server) ? McpErrorCode.InvalidParams : McpErrorCode.ResourceNotFound)
            : new McpException(message);
    }

    // ------------------------------------------------------------------------------------------
    // MCP Apps on the wire. Everything a host reads lives here: whether a client renders views,
    // and the two `_meta.ui` objects.
    //
    // WHY THESE ARE HAND-WRITTEN AND NOT THE SDK'S. ModelContextProtocol.Extensions.Apps (2.2.0 and
    // 2.3.0 alike) ships McpUiResourceMeta, but its CSP serializes the base-URI list as `baseUris`
    // and its permissions as `allow: string[]`. The Stable spec and its TypeScript source of
    // truth say `baseUriDomains` and an object of empty objects (spec/mcp-apps/v2.0.3
    // src/spec.types.ts, McpUiResourceCsp and McpUiResourcePermissions). A host built on the
    // reference TS SDK would therefore silently drop both, which means a view loses its base-URI
    // allowance, and its permission requests are ignored. The bridge writes the spec's shape
    // directly from the vendored definitions instead, and the package is not referenced at all.
    // The tool-side meta (resourceUri, visibility) matches the spec in that package. It is
    // hand-written anyway so the two objects are produced the same way.
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the calling client declared it renders views. The rule is the spec's own server
    /// check, transliterated: `uiCap?.mimeTypes?.includes(RESOURCE_MIME_TYPE)` (apps.mdx,
    /// <i>Server Behavior</i>). The extension present without the HTML profile renders nothing the
    /// Stable revision defines.
    ///
    /// <para><b>One code path for both eras.</b> A session client declares
    /// <c>capabilities.extensions</c> in <c>initialize</c>, and a 2026-07-28 client declares the
    /// same object per request under <c>_meta["io.modelcontextprotocol/clientCapabilities"]</c>.
    /// The SDK resolves both onto the REQUEST-scoped <c>ctx.Server.ClientCapabilities</c>, so
    /// reading it here is right for a modern client's every request too. The spec's rule for that
    /// mode is "Servers MUST NOT infer capabilities from prior requests" (spec/mcp/2026-07-28
    /// schema.ts), and reading the request-scoped object is what keeps it.</para>
    ///
    /// <para>The settings value arrives as whatever the deserializer produced (a JsonElement off
    /// the wire, or a JsonNode when set in-process), so both are read.</para>
    /// </summary>
    public static bool RendersViews(ClientCapabilities? capabilities)
    {
        if (capabilities?.Extensions is not { } extensions
            || !extensions.TryGetValue(McpAppsProtocol.ExtensionId, out var settings))
        {
            return false;
        }
        var node = settings switch
        {
            System.Text.Json.Nodes.JsonNode n => n,
            JsonElement e => System.Text.Json.Nodes.JsonNode.Parse(e.GetRawText()),
            _ => null,
        };
        // The settings are the client's to get wrong, so anything but an object reads as "cannot
        // render" rather than as an error. Indexing a JsonValue throws, and an exception here
        // would fail every list and call this client makes, which is a far bigger loss than
        // its views.
        return node is System.Text.Json.Nodes.JsonObject settingsObject
               && settingsObject["mimeTypes"] is System.Text.Json.Nodes.JsonArray mimeTypes
               && mimeTypes.Any(m => m?.GetValueKind() == JsonValueKind.String
                                     && m.GetValue<string>() == McpAppsProtocol.HtmlMimeType);
    }

    /// <summary>
    /// A tool's <c>_meta</c>: <c>{ "ui": { "resourceUri"?, "visibility"? } }</c>, i.e.
    /// <c>McpUiToolMeta</c>. Null when there is nothing to say, which is always the case for a
    /// client that does not render views, because the catalog never fills these fields for one.
    /// Only the nested form is written. The flat <c>_meta["ui/resourceUri"]</c> "is deprecated…
    /// will be removed before GA" (apps.mdx, <i>Resource Discovery</i>), and a new server has no
    /// installed base to keep it for.
    /// </summary>
    public static System.Text.Json.Nodes.JsonObject? ToToolUiMeta(CatalogTool tool)
    {
        if (tool.ViewUri is null && tool.Visibility is null) return null;
        var ui = new System.Text.Json.Nodes.JsonObject();
        if (tool.ViewUri is { } uri) ui["resourceUri"] = uri;
        if (tool.Visibility is { } visibility) ui["visibility"] = new System.Text.Json.Nodes.JsonArray([.. visibility.Select(v => System.Text.Json.Nodes.JsonValue.Create(v))]);
        return new System.Text.Json.Nodes.JsonObject { ["ui"] = ui };
    }

    /// <summary>
    /// A view resource's <c>_meta</c>: <c>{ "ui": { "csp"?, "permissions"?, "prefersBorder"? } }</c>,
    /// i.e. <c>UIResourceMeta</c>, written on BOTH the listing and the read content. The content
    /// is where a host takes it at render time. The listing is what lets a host review the
    /// policy before rendering anything. Absent members are omitted, never written as null or
    /// empty, because absence carries meaning: an omitted <c>csp</c> obliges the host to use the
    /// spec's restrictive default, which is the safest outcome there is. Permissions turn from our
    /// wire's list of names into the spec's object form (<c>clipboardWrite: {}</c>).
    /// </summary>
    public static System.Text.Json.Nodes.JsonObject? ToViewUiMeta(Platform.Core.Protocol.ViewDefinition view)
    {
        var ui = new System.Text.Json.Nodes.JsonObject();
        if (view.Csp is { } csp)
        {
            var policy = new System.Text.Json.Nodes.JsonObject();
            void Add(string member, List<string>? origins)
            {
                if (origins is { Count: > 0 }) policy[member] = new System.Text.Json.Nodes.JsonArray([.. origins.Select(o => System.Text.Json.Nodes.JsonValue.Create(o))]);
            }
            Add("connectDomains", csp.ConnectDomains);
            Add("resourceDomains", csp.ResourceDomains);
            Add("frameDomains", csp.FrameDomains);
            Add("baseUriDomains", csp.BaseUriDomains);
            if (policy.Count > 0) ui["csp"] = policy;
        }
        if (view.Permissions is { Count: > 0 } permissions)
        {
            ui["permissions"] = new System.Text.Json.Nodes.JsonObject(
                permissions.Select(p => KeyValuePair.Create<string, System.Text.Json.Nodes.JsonNode?>(p, new System.Text.Json.Nodes.JsonObject())));
        }
        if (view.PrefersBorder is { } border) ui["prefersBorder"] = border;
        return ui.Count == 0 ? null : new System.Text.Json.Nodes.JsonObject { ["ui"] = ui };
    }

    /// <summary>
    /// The cache scope of a list that may differ by caller. "public" is "appropriate for lists of
    /// tools, prompts, and resource templates when they are identical for all users", and
    /// "private" "for filtered list results that vary per user" (spec/mcp/2026-07-28
    /// server/utilities/caching.mdx). A listing shaped by the caller's declared capabilities is
    /// the second case. It must not reach a shared cache that could serve a UI host's list,
    /// app-only tools included, to a client whose model must never see them. The rule per list:
    /// <c>tools/list</c> is private while any live tool has a view link or a declared visibility
    /// (<see cref="Presents"/>), and <c>resources/list</c> is private while any view is live.
    /// Otherwise every caller gets the same list and it stays public.
    /// </summary>
    public static CacheScope ScopeFor(bool varies) => varies ? CacheScope.Private : CacheScope.Public;

    /// <summary>
    /// Whether a UI client's tool list carries anything a plain client's does not: a view link, or
    /// a declared visibility. A declared visibility counts even with no view, and even when it
    /// says both, because it appears as <c>_meta.ui.visibility</c> only for the UI client.
    /// </summary>
    public static bool Presents(IReadOnlyList<CatalogTool> uiTools) =>
        uiTools.Any(t => t.ViewUri is not null || t.Visibility is not null);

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
