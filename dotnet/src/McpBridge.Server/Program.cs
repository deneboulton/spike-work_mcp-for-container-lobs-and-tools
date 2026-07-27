using Fdc3.Server;
using Mcp.Server;
using McpBridge.Server.OpenFin;
using McpBridge.Server.Workers;
using McpBridge.Server.WsHub;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Registry;
using Platform.Hosting;
using Serilog;

// ============================================================================
// McpBridge.Server — the composition root, and now ONLY that.
//
// The bridge speaks two protocols to the outside world, and each is its own server
// library that owns its wiring: Mcp.Server (streamable-HTTP MCP on /mcp) and
// Fdc3.Server (FDC3 Desktop Agent Bridging on /fdc3). This file no longer knows how
// either is built — it calls AddMcpSurface()/AddFdc3Surface(), then asks every
// registered IProtocolSurface to map its own endpoints. What remains here is the
// genuinely host-level concern set:
//
//   Kestrel + Serilog (process hosting and logging),
//   the platform bus (transport selection, the dev /bus hub, the bridge's own seat),
//   the neutral core services both surfaces project (registry, dispatcher, resolver,
//     resource coordinator, control plane, sampling coordinator),
//   and the runtime loops that belong to none of them (BridgeWorker).
//
// Everything is singletons by design: the bridge is one logical participant with one
// registry, one bus seat, and the surfaces layered on top. Per-surface session state
// lives inside each surface library.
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
// The FDC3 surface owns its own Fdc3BridgeOptions section (inside AddFdc3Surface).
builder.Services.AddOptions<BridgeOptions>()
    .BindConfiguration(BridgeOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<BridgeOptions>>().Value);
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
// set in its own right, kept apart from the projections that consume it — one singleton
// so every front end resolves identically.
builder.Services.AddSingleton<IProviderResolver, ProviderResolver>();
builder.Services.AddSingleton<IResourceCoordinator, ResourceCoordinator>();
// The deferral correlation table is neutral: it is injected into ControlPlane (resolves)
// here and into the MCP surface's ToolCatalog (awaits). In-memory by design.
builder.Services.AddSingleton<IDeferredInvocationRegistry, DeferredInvocationRegistry>();
builder.Services.AddSingleton<IControlPlane, ControlPlane>();
// Sampling (the inverted arrow): the SDK-free coordinator that receives the app→bridge
// request lives here in the neutral core; the SDK-facing broker that answers it is the
// MCP surface's (registered by AddMcpSurface, resolved through the ISamplingBroker seam).
builder.Services.AddSingleton<ISamplingCoordinator, SamplingCoordinator>();
builder.Services.AddSingleton<WebSocketHubHandler>();

// The two protocol front ends. The composition root is the only place that may know both
// exist; each owns its own services, endpoints and lifecycle behind these calls. Registered
// BEFORE the bus worker so their lifecycle hooks (the MCP listChanged/logging forwarders)
// attach to the core seams before the bus starts delivering.
builder.Services.AddMcpSurface();
builder.Services.AddFdc3Surface();

// The neutral runtime loops that belong to no single surface: connect the bus, announce
// bridge.hello, sweep stale registrations. Registered last so the surfaces attach first.
builder.Services.AddHostedService<BridgeWorker>();

var app = builder.Build();

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

// Dev-mode platform bus: frontend apps connect here when not running under OpenFin. This is
// the bus transport, not a protocol surface — it stays a host concern alongside the seat.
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

// Let every registered protocol surface map its own endpoints (MCP → /mcp, FDC3 → /fdc3).
// The host maps none of them by name: adding a third protocol is one more AddXSurface() call.
foreach (var surface in app.Services.GetServices<IProtocolSurface>())
{
    surface.MapEndpoints(app);
}

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/readyz", (IBusConnection bus, ICapabilityRegistry registry, ILaunchDirectory launchables, IEnumerable<IProtocolSurface> surfaces, BridgeOptions options) =>
{
    if (!bus.IsConnected)
    {
        return Results.Json(new { status = "bus disconnected" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    // Host owns the neutral keys; each surface contributes its own (mcpSessions, fdc3Agents)
    // so the readiness report stays complete without the host naming a surface's registries.
    var readiness = new Dictionary<string, object?>
    {
        ["status"] = "ready",
        ["transport"] = options.Transport,
        ["topology"] = options.Topology,
        ["apps"] = registry.LiveByApp().Select(a => new { a.AppId, tools = a.Tools.Count, resources = a.Resources.Count }),
        ["launchable"] = launchables.All().Select(l => new { l.AppId, l.Intents }),
    };
    foreach (var surface in surfaces)
    {
        surface.ContributeReadiness(readiness);
    }
    return Results.Ok(readiness);
});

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
