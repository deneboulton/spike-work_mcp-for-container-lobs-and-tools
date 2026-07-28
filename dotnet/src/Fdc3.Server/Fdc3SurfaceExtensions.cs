using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Intents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Platform.Hosting;

namespace Fdc3.Server;

// ============================================================================
// Fdc3.Server — the FDC3 Desktop Agent Bridging front end as a self-contained
// server library (@experimental — see docs/FDC3-COVERAGE.md).
//
// The second projection of the same neutral core, sibling to Mcp.Server and never
// referencing it. Everything the FDC3 surface needs — its options, its connection
// registry and authenticator, its /fdc3 WebSocket and its idle-sweep worker — lives
// behind AddFdc3Surface(); the host composes it through the IProtocolSurface seam.
// ============================================================================
public static class Fdc3SurfaceExtensions
{
    /// <summary>
    /// Register the FDC3 surface: its own options section, the connection registry and
    /// (dev-open) authenticator, the socket handler, the idle-sweep worker, and the
    /// <see cref="IProtocolSurface"/> the host maps.
    /// </summary>
    public static IServiceCollection AddFdc3Surface(this IServiceCollection services)
    {
        // The FDC3 surface gets its own options section rather than growing the Bridge one: it
        // is a second, independent front end whose knobs (agent TTL, queue depth, auth) answer
        // to an external standard, and conflating them would imply a shared fate they do not have.
        services.AddOptions<Fdc3BridgeOptions>()
            .BindConfiguration(Fdc3BridgeOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<Fdc3BridgeOptions>>().Value);

        // This surface's instruments, created on the bridge's single Meter/ActivitySource (the
        // host registers BridgeDiagnostics). The connection layer, the peer broker and both
        // intent entry points pick it up through their optional constructor parameter — optional
        // so the FDC3 core still stands up, and still tests, with no telemetry at all.
        services.AddSingleton<Fdc3Diagnostics>();
        // Authentication is a seam, and the default implementation is dev-open — read its docs
        // before shipping anything (docs/PRODUCTION-READINESS.md tracks the JWT switch).
        services.AddSingleton<IAgentAuthenticator, DevOpenAgentAuthenticator>();
        // The intent surface (outside → in): the FDC3 projection over the same neutral registry
        // (IntentCatalog) and its wire face (IntentRequestRouter). The catalog resolves and
        // dispatches through the host-registered IProviderResolver / IInvocationDispatcher — one
        // resolution policy, one dispatcher, shared with the MCP surface. The registry picks the
        // router up through its optional ctor param, so Active agents' intent frames are answered.
        services.AddSingleton<IIntentCatalog, IntentCatalog>();
        // The outbound half, shared by both origins: the peer machinery (fan-out, forwarded raise)
        // and the cycle guard that spans them. IntentRequestRouter answers socket-origin requests;
        // RemoteIntentGateway answers container-origin ones off the bus — same broker underneath,
        // so neither direction carries a private copy of the fan-out.
        services.AddSingleton<IPeerIntentBroker, PeerIntentBroker>();
        services.AddSingleton<IRaiseLoopGuard, RaiseLoopGuard>();
        services.AddSingleton<IIntentRequestRouter, IntentRequestRouter>();
        // One registry instance behind two seams: the connection layer's (IAgentSessionRegistry)
        // and the peer set the outbound direction resolves against (IAgentPeers). Naming the
        // concrete here is exactly what a composition root is for.
        services.AddSingleton<AgentSessionRegistry>();
        services.AddSingleton<IAgentSessionRegistry>(sp => sp.GetRequiredService<AgentSessionRegistry>());
        services.AddSingleton<IAgentPeers>(sp => sp.GetRequiredService<AgentSessionRegistry>());
        services.AddSingleton<IRemoteIntentGateway, RemoteIntentGateway>();
        services.AddSingleton<IRemoteIntentCoordinator, RemoteIntentCoordinator>();
        services.AddSingleton<Fdc3SocketHandler>();
        services.AddHostedService<Fdc3SweepWorker>();
        services.AddHostedService<Fdc3RemoteIntentWorker>();

        services.AddSingleton<IProtocolSurface, Fdc3ProtocolSurface>();
        return services;
    }
}

/// <summary>
/// The FDC3 surface's <see cref="IProtocolSurface"/>: maps /fdc3 (when enabled) and
/// contributes the per-agent slice of /readyz.
/// </summary>
internal sealed class Fdc3ProtocolSurface(Fdc3BridgeOptions options, IAgentSessionRegistry agents) : IProtocolSurface
{
    public string Name => "fdc3";

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        // Mapped only when enabled — a surface that speaks an `@experimental` protocol to any
        // process on the desktop deserves an off switch that removes the route rather than one
        // that merely answers it rudely.
        //
        // TRANSPORT NOTE, and a deviation worth stating out loud: the spec requires the bridge
        // websocket to be "bound to the loopback adapter IP address (127.0.0.1), ensuring that the
        // websocket is not exposed to wider networks", and RECOMMENDS a port in the range 4475-4575
        // so agents can find it by scanning. We satisfy the first (the bridge binds localhost — see
        // appsettings.json "Urls") and knowingly deviate on the second by co-hosting /fdc3 on the
        // bridge's existing listener: one process, one port, one lifecycle. Agents must therefore be
        // pointed at the URL rather than discovering it. Recorded in docs/FDC3-COVERAGE.md.
        if (!options.Enabled)
        {
            return;
        }

        endpoints.Map("/fdc3", async context =>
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

    public void ContributeReadiness(IDictionary<string, object?> readiness) =>
        // Per-agent state, not just a count: "three connected" and "three connected, one
        // degraded" are different operational situations and only one of them is fine.
        readiness["fdc3Agents"] = agents.Connected
            .Select(a => new { a.Name, state = a.State.ToString(), a.LastSeen })
            .ToList();
}
