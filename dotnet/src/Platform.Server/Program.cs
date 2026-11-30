using Fdc3.Core.Diagnostics;
using Fdc3.Server;
using Mcp.Core.Diagnostics;
using Mcp.Server;
using Platform.Server.Observability;
using Platform.Server.OpenFin;
using Platform.Server.Workers;
using Platform.Server.WsHub;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Diagnostics;
using Platform.Core.Registry;
using Platform.Hosting;
using Serilog;

// ============================================================================
// Platform.Server — the composition root, and now ONLY that.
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

// ---------------------------------------------------------------------------
// Observability. The instruments live in the core (BridgeDiagnostics, and the two
// surface-owned types created on ITS meter); the SDK that subscribes to them lives only
// here. Note what the core does NOT reference: no OpenTelemetry package appears below
// Platform.Core, which is why the pipeline is swappable and the instrumented classes are
// testable with a plain MeterListener.
//
// The Telemetry section is read directly as well as bound, because whether to build the
// pipeline is a decision that has to be made while the service collection is still open —
// ValidateOnStart proves it well-formed either way.
// ---------------------------------------------------------------------------
builder.Services.AddOptions<TelemetryOptions>()
    .BindConfiguration(TelemetryOptions.SectionName)
    .ValidateDataAnnotations()
    .ValidateOnStart();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<TelemetryOptions>>().Value);
builder.Services.AddSingleton<BridgeDiagnostics>();

// The streams tagged by a name rather than by a vocabulary constant, and therefore the ones a
// cardinality budget is about. Each name is a constant on the type that owns the instrument —
// this list is the deployment's view of them, and the XML docs at each constant say what bounds
// the tag (registrations, for the tool and capability names; nothing, for the agent name).
string[] callerTaggedMetrics =
[
    BridgeDiagnostics.ResolutionCountMetricName,
    McpDiagnostics.ToolCallsMetricName,
    McpDiagnostics.ToolCallDurationMetricName,
    Fdc3Diagnostics.RaiseDurationMetricName,
    Fdc3Diagnostics.PeerAnswerDurationMetricName,
    Fdc3Diagnostics.PeerFailuresMetricName,
    Fdc3Diagnostics.OutboundDropsMetricName,
];

// Polled forever by any deployment that has a probe, and describing no work done for a caller.
// Only consulted when ASP.NET instrumentation is switched on.
//
// Matched with PathString's own segment semantics rather than by string equality, because that is
// how ASP.NET decides what these endpoints ARE: routing matches `MapGet("/healthz")`
// case-insensitively and ignores a trailing slash, so `/Healthz` and `/healthz/` are both served
// by the probe. An exact-ordinal filter would let a Kubernetes `httpGet.path` written either way
// through, and the failure would be silent — a trace bill full of the one thing this excludes.
PathString[] healthEndpoints = ["/healthz", "/readyz"];

var telemetry = builder.Configuration.GetSection(TelemetryOptions.SectionName).Get<TelemetryOptions>() ?? new TelemetryOptions();
if (telemetry.Enabled)
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService(telemetry.ServiceName))
        // Subscribed BY NAME, not by object: the SDK never sees BridgeDiagnostics, and a
        // surface that adds an instrument to the shared meter is exported without touching
        // this file. That indirection is the whole reason the names are constants in the core.
        .WithMetrics(metrics =>
        {
            metrics.AddMeter(BridgeDiagnostics.MeterName);
            // An explicit cardinality budget on exactly the streams tagged by a name — a tool name,
            // a capability name, an agent name — and on no others.
            // The bounded streams (outcomes, reasons, topologies) are bounded by the vocabulary
            // constants beside them, so giving them a budget would only be ceremony.
            //
            // Views are the right layer for this and the reason is the same boundary the rest of
            // this block keeps: the core decides WHAT is measured and under which name, and takes
            // no OpenTelemetry dependency; how much of it this deployment is willing to hold is a
            // fact about the collector. Subscribed by name for the same reason the meter is.
            foreach (var stream in callerTaggedMetrics)
            {
                metrics.AddView(stream, new MetricStreamConfiguration { CardinalityLimit = telemetry.MetricCardinalityLimit });
            }
            if (telemetry.ConsoleMetrics)
            {
                metrics.AddConsoleExporter((_, reader) =>
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = telemetry.ConsoleMetricIntervalMs);
            }
            if (telemetry.Otlp) metrics.AddOtlpExporter(ConfigureOtlpEndpoint);
        })
        .WithTracing(tracing =>
        {
            tracing.AddSource(BridgeDiagnostics.ActivitySourceName);
            if (telemetry.AspNetCoreInstrumentation)
            {
                // Opt-in, because two of this bridge's endpoints are long-lived streams whose
                // request spans would stay open for hours (see TelemetryOptions). The filter is
                // the part that makes it usable when it IS on: a deployment polls the health
                // endpoints forever, and none of that traffic describes work done for a caller.
                tracing.AddAspNetCoreInstrumentation(options =>
                    options.Filter = context => !Array.Exists(
                        healthEndpoints,
                        probe => context.Request.Path.StartsWithSegments(probe, StringComparison.OrdinalIgnoreCase)));
            }
            // WHY THIS SAMPLER IS STATED RATHER THAN DEFAULTED, and it is not a preference.
            //
            // ASP.NET Core opens its own `Microsoft.AspNetCore.Hosting.HttpRequestIn` activity
            // around every request. This process does not instrument ASP.NET, so nothing samples
            // that activity and it is never recorded — but it is still the ambient parent of every
            // span the bridge starts while serving a request. The SDK's default sampler is
            // ParentBased(AlwaysOn), and ParentBased drops any child of an unsampled parent, so
            // the default silently discarded EVERY mcpbridge span before it reached an exporter:
            // `Telemetry:ConsoleTraces` printed nothing while `ConsoleMetrics` printed happily,
            // because metrics have no parent to inherit a verdict from.
            //
            // The distinction that fixes it is the one the default cannot make: an unsampled
            // LOCAL parent here is an artefact of hosting, not a decision anybody took, so it
            // must not veto our spans; an unsampled REMOTE parent IS a decision — an upstream
            // caller that put `-00` on its `traceparent` asked not to be traced — and that we
            // honour. Roots behave as before.
            tracing.SetSampler(new ParentBasedSampler(
                rootSampler: new AlwaysOnSampler(),
                remoteParentSampled: new AlwaysOnSampler(),
                remoteParentNotSampled: new AlwaysOffSampler(),
                localParentSampled: new AlwaysOnSampler(),
                localParentNotSampled: new AlwaysOnSampler()));
            if (telemetry.ConsoleTraces) tracing.AddConsoleExporter();
            if (telemetry.Otlp) tracing.AddOtlpExporter(ConfigureOtlpEndpoint);
        });
}

// A null endpoint leaves the exporter on its own default, which is also what lets the
// standard OTEL_EXPORTER_OTLP_* environment variables win — a machine that already has a
// collector configured needs nothing in appsettings.json.
void ConfigureOtlpEndpoint(OpenTelemetry.Exporter.OtlpExporterOptions otlp)
{
    if (telemetry.OtlpEndpoint is { Length: > 0 } endpoint) otlp.Endpoint = new Uri(endpoint);
}

// One identity for the bridge's seat on the platform bus; the transport needs it
// for loopback filtering, the connection for envelope sourcing.
var bridgeInstanceId = Guid.NewGuid().ToString();

builder.Services.AddSingleton<BusHub>();
builder.Services.AddSingleton<IBusTransport>(sp => sp.GetRequiredService<BridgeOptions>().Transport.ToLowerInvariant() switch
{
    // Container mode: a client of the platform provider's bus hub (the OpenFin Channel
    // `platform-bus`), through the .NET adapter's Channel API, presenting Bridge:BusKey.
    "openfin" => new OpenFinTransport(
        sp.GetRequiredService<BridgeOptions>(),
        bridgeInstanceId,
        new AdapterBusChannelConnector(sp.GetRequiredService<BridgeOptions>(), sp.GetRequiredService<ILogger<AdapterBusChannelConnector>>()),
        sp.GetRequiredService<ILogger<OpenFinTransport>>()),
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
    // Both dispatchers are hand-built here, so both must be handed the diagnostics explicitly —
    // the topology tag they report under is the thing that makes "did the kernel hop cost us
    // anything?" a query rather than an argument.
    "kernel" => new KernelIngressDispatcher(sp.GetRequiredService<IBusConnection>(), sp.GetRequiredService<BridgeDiagnostics>()),
    _ => new DirectInvocationDispatcher(sp.GetRequiredService<IBusConnection>(), sp.GetRequiredService<BridgeDiagnostics>()),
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
// The host's own readiness input, behind a seam so it is answerable (and assertable) without
// reaching into the ASP.NET lifetime at the endpoint — see IHostDrainSignal.
builder.Services.TryAddSingleton<IHostDrainSignal, HostLifetimeDrainSignal>();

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

// One WebSocket policy for every socket this host accepts (the dev bus hub and /fdc3 alike) —
// it is a Kestrel-level setting, so it cannot be per-surface even if it wanted to be.
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromMilliseconds(app.Services.GetRequiredService<BridgeOptions>().WebSocketKeepAliveMs),
});

// Dev-mode platform bus: frontend apps connect here when not running under OpenFin. This is
// the bus transport, not a protocol surface — it stays a host concern alongside the seat.
// Mapped only with the development transport: the hub accepts any local WebSocket client and
// checks no Origin, and on the container's fabric nothing should join it and the bridge is not
// on it either, so leaving it mapped there would be attack surface with no user.
if (app.Services.GetRequiredService<BridgeOptions>().Transport.Equals("wshub", StringComparison.OrdinalIgnoreCase))
{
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
}

// Let every registered protocol surface map its own endpoints (MCP → /mcp, FDC3 → /fdc3).
// The host maps none of them by name: adding a third protocol is one more AddXSurface() call.
foreach (var surface in app.Services.GetServices<IProtocolSurface>())
{
    surface.MapEndpoints(app);
}

// Liveness stays pure: "this process is running and its request pipeline answers". It must NOT
// consult the bus, the surfaces or anything that can be legitimately not-ready, or a supervisor
// would restart a bridge that is merely waiting for the container to come up.
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

// ---------------------------------------------------------------------------
// /readyz — a VERDICT with its cause, plus the configuration the process is actually running.
//
// Three things this endpoint is deliberately shaped by:
//
//   Every not-ready answer NAMES ITS CAUSE. A 503 whose body is a bare status turns a
//   diagnosis into a search, and the two failure modes here look identical from outside
//   (nothing works) while needing opposite responses — "wait, the container is not up yet"
//   versus "your auth configuration cannot admit anyone".
//
//   The BODY IS THE SAME whether ready or not. An operator hitting a 503 needs the effective
//   limits and the transport more than one hitting a 200 does, so the report is built first
//   and the verdict decorates it.
//
//   The host still names no surface's internals. Surfaces write their own keys and return
//   their own verdict (IProtocolSurface.ContributeReadiness); the host aggregates. Adding a
//   third protocol remains one AddXSurface() call.
// ---------------------------------------------------------------------------
app.MapGet("/readyz", (
    IBusConnection bus,
    ICapabilityRegistry registry,
    ILaunchDirectory launchables,
    IEnumerable<IProtocolSurface> surfaces,
    IHostDrainSignal drain,
    BridgeOptions options) =>
{
    var readiness = new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["status"] = "ready",
        ["transport"] = options.Transport,
        ["topology"] = options.Topology,
        ["apps"] = registry.LiveByApp().Select(a => new { a.AppId, tools = a.Tools.Count, resources = a.Resources.Count }),
        ["launchable"] = launchables.All().Select(l => new { l.AppId, l.Intents }),
        // Host-level knobs only; each surface reports its own under its own key. Booleans and
        // bounds, never key material — the OpenFin licence key is reported as "is one set?".
        ["limits"] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["heartbeatIntervalMs"] = options.HeartbeatIntervalMs,
            ["appTtlMs"] = options.AppTtlMs,
            ["sweepIntervalMs"] = options.SweepIntervalMs,
            ["helloIntervalMs"] = options.HelloIntervalMs,
            ["hubMaxFrameBytes"] = options.HubMaxFrameBytes,
            ["webSocketKeepAliveMs"] = options.WebSocketKeepAliveMs,
            ["openFinRuntimeVersion"] = options.OpenFinRuntimeVersion,
            ["openFinSecurityRealm"] = options.OpenFinSecurityRealm,
            ["openFinLicenseKeyConfigured"] = !string.IsNullOrEmpty(options.OpenFinLicenseKey),
            ["busKeyConfigured"] = !string.IsNullOrEmpty(options.BusKey),
        },
    };

    // Surfaces contribute detail even when the host has already decided against readiness: the
    // report is a diagnosis aid, and withholding the FDC3 limits from the very 503 caused by an
    // FDC3 limit would be perverse.
    var notReady = new List<string>();
    foreach (var surface in surfaces)
    {
        var verdict = surface.ContributeReadiness(readiness);
        if (!verdict.IsReady) notReady.Add($"{surface.Name}: {verdict.Reason}");
    }

    // Draining outranks everything. Once ApplicationStopping has fired the process is on its way
    // out — the FDC3 drain is closing agent sockets and the MCP sessions are going with it — so
    // continuing to answer "ready" is how a rolling restart drops the requests it was supposed to
    // shift elsewhere. Reported before the bus check because a draining host's bus going down is
    // the CONSEQUENCE, and naming a consequence as the cause is a wasted investigation.
    if (drain.IsDraining)
    {
        return NotReady(readiness, "draining", "the host is shutting down; connections are being closed");
    }

    // The bus is the bridge's only route to the container: endpoints up and a seat on nothing is
    // the failure this verdict exists for.
    //
    // Under Transport=openfin "connected" means the platform provider's bus hub (the channel
    // `platform-bus`) admitted this bridge. The bridge waits for that channel to exist, so it is
    // down while the provider is not running, while the runtime or the security realm is wrong,
    // and when the hub refused Bridge:BusKey (the reconnect log names the refusal). It says nothing
    // about whether apps have registered: that is `apps` and `launchable` in the body below.
    if (!bus.IsConnected)
    {
        return NotReady(readiness, "bus disconnected", options.Transport.Equals("openfin", StringComparison.OrdinalIgnoreCase)
            ? "not admitted to the container's bus hub (platform-bus) — is the platform provider running in the configured security realm, and is Bridge:BusKey the key the router window shows?"
            : "the platform bus seat is not connected");
    }

    if (notReady.Count > 0)
    {
        return NotReady(readiness, "surface not ready", string.Join("; ", notReady));
    }

    return Results.Ok(readiness);
});

// Stamp the verdict onto the already-built report. `status` is the machine's half (a stable
// short literal a script can branch on) and `reason` the human's — the same split the FDC3
// error path draws, and for the same reason: one of them is an API and the other is prose.
static IResult NotReady(Dictionary<string, object?> readiness, string status, string reason)
{
    readiness["status"] = status;
    readiness["reason"] = reason;
    return Results.Json(readiness, statusCode: StatusCodes.Status503ServiceUnavailable);
}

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
