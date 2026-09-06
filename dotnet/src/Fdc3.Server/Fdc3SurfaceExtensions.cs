using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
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
        // The FDC3 standard context schemas, loaded EAGERLY — the instance is built here, at
        // registration, not lazily on the first raise. That is the whole failure story for a
        // validator whose rules ship inside the assembly: if the vendored schemas did not make
        // it into Fdc3.Core.dll, the constructor throws and this process does not start. The
        // alternative — a lazy singleton — would surface the same fault as a single failed raise
        // in the middle of a working day, or worse, as a silent decision to validate nothing.
        services.AddSingleton(new ContextSchemaCatalog());
        // The bridging message schemas, built the same eager way and for the same reason. Both
        // catalogs index the one embedded set (Fdc3SpecSchemas.Embedded), so this is one load;
        // the constructor also evaluates every mapped schema once, so the receive loop never
        // pays for a first evaluation. Applied to the socket per Fdc3:InboundSchemaCheck (warn by
        // default, refuse when chosen) and the engine behind POST /fdc3/validate.
        services.AddSingleton(new BridgingSchemaCatalog());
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
        // The Channel arm of IntentResult: the bookkeeping FDC3 requires for a PrivateChannel handed
        // back as an intent result, and the translation between a container app's bus channel and
        // the spec's PrivateChannel.* frames. Registered with an explicit factory for one reason —
        // routing a frame to a channel's CREATING agent needs the peer set, and the peer set is the
        // AgentSessionRegistry, which takes this registry. Resolving IAgentPeers inside the lookup
        // closure (at call time, not construction time) is what keeps that a collaboration rather
        // than a container cycle.
        services.AddSingleton<IResultChannelRegistry>(sp =>
        {
            var channels = ActivatorUtilities.CreateInstance<ResultChannelRegistry>(sp);
            channels.PeerLookup = name => sp.GetRequiredService<IAgentPeers>().ByAssignedName(name);
            return channels;
        });
        services.AddSingleton<IIntentRequestRouter, IntentRequestRouter>();
        // One registry instance behind two seams: the connection layer's (IAgentSessionRegistry)
        // and the peer set the outbound direction resolves against (IAgentPeers). Naming the
        // concrete here is exactly what a composition root is for.
        services.AddSingleton<AgentSessionRegistry>();
        services.AddSingleton<IAgentSessionRegistry>(sp => sp.GetRequiredService<AgentSessionRegistry>());
        services.AddSingleton<IAgentPeers>(sp => sp.GetRequiredService<AgentSessionRegistry>());
        services.AddSingleton<IRemoteIntentGateway, RemoteIntentGateway>();
        services.AddSingleton<IRemoteIntentCoordinator, RemoteIntentCoordinator>();
        // TryAdd, like the host's TimeProvider: the composition root states a default, and the
        // assembled-host suite replaces it with a channel that can be made to stop draining — the
        // one behaviour an in-memory test socket cannot produce on its own.
        services.TryAddSingleton<IAgentChannelFactory, WebSocketAgentChannelFactory>();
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
internal sealed class Fdc3ProtocolSurface(
    Fdc3BridgeOptions options,
    IAgentSessionRegistry agents,
    IAgentAuthenticator auth,
    BridgingSchemaCatalog schemas,
    ILogger<Fdc3ProtocolSurface> logger) : IProtocolSurface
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

            // Origin admission runs BEFORE the upgrade, so a refused browser gets an HTTP status
            // it can actually read. Rejecting after accepting would spend `hello` on the caller
            // and then close, which a browser surfaces only as an opaque socket error.
            //
            // This is deliberately not ASP.NET's own WebSocketOptions.AllowedOrigins: that is a
            // Kestrel-level setting shared with the dev platform bus on /bus (see Program.cs), and
            // the two surfaces have different client populations. FDC3 also needs the refusal to
            // be visible in the log with the origin attached, because the first symptom operators
            // will meet is a portal that silently fails to connect after a deployment moved it.
            if (!OriginPolicy.IsAllowed(context.Request.Headers.Origin, options.AllowedOrigins))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("origin not allowed");
                logger.LogWarning(
                    "FDC3 connection refused: origin {Origin} is not in Fdc3:AllowedOrigins",
                    context.Request.Headers.Origin.ToString());
                return;
            }

            var handler = context.RequestServices.GetRequiredService<Fdc3SocketHandler>();
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await handler.HandleAsync(socket, context.RequestAborted);
        });

        // The one piece of HTTP on this surface that is FOR the integrator: hand it a frame, get
        // the vendored schema's verdict back, before ever opening a socket. Nothing here touches
        // bridge state — it is the same catalog the receive loop reports against, answering a
        // question a team building an agent otherwise answers by reading 2,000 lines of wire doc
        // and guessing. Read-only, unauthenticated, bounded by the same frame ceiling as the
        // socket; the only thing it discloses is the spec.
        endpoints.MapPost("/fdc3/validate", async context =>
        {
            var direction = context.Request.Query["direction"].ToString() switch
            {
                "" or "agent-to-bridge" => FrameDirection.AgentToBridge,
                "bridge-to-agent" => FrameDirection.BridgeToAgent,
                _ => (FrameDirection?)null,
            };
            if (direction is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("direction must be agent-to-bridge (default) or bridge-to-agent");
                return;
            }

            var sizeLimit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (sizeLimit is { IsReadOnly: false }) sizeLimit.MaxRequestBodySize = options.MaxFrameBytes;

            JsonDocument frame;
            try
            {
                frame = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            }
            catch (JsonException ex)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync($"body is not JSON: {ex.Message}");
                return;
            }
            using (frame)
            {
                if (frame.RootElement.ValueKind != JsonValueKind.Object)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsync("body must be one bridging frame: a JSON object { type, payload, meta }");
                    return;
                }
                var type = frame.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                var detail = schemas.Validate(frame.RootElement, direction.Value);
                var against = type is not null && schemas.SchemasFor(direction.Value).TryGetValue(type, out var names) ? names : [];
                await context.Response.WriteAsJsonAsync(new
                {
                    valid = detail is null,
                    direction = direction.Value == FrameDirection.AgentToBridge ? "agent-to-bridge" : "bridge-to-agent",
                    type,
                    schemas = against,
                    detail,
                });
            }
        });
    }

    public SurfaceReadiness ContributeReadiness(IDictionary<string, object?> readiness)
    {
        // Per-agent state, not just a count: "three connected" and "three connected, one
        // degraded" are different operational situations and only one of them is fine.
        readiness["fdc3Agents"] = agents.Connected
            .Select(a => new { a.Name, state = a.State.ToString(), a.LastSeen })
            .ToList();

        // The per-agent bulkheads this process is ACTUALLY enforcing. An operator reading a
        // rejected raise or a closed socket needs the live numbers, not the ones in the
        // appsettings.json they think they shipped — every one of these is overridable on the
        // command line, which is exactly how the numbers and the belief come apart.
        //
        // Nothing secret goes in here. `authRequired` is a boolean posture, not a credential;
        // the authenticator's keys (when a real one replaces the dev-open default) are its own
        // and never surface on an unauthenticated endpoint.
        readiness["fdc3Limits"] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["enabled"] = options.Enabled,
            ["authRequired"] = options.AuthRequired,
            // The origin policy in force, not merely whether one exists. An empty list is the
            // operationally interesting answer — it means browser clients are unrestricted — and
            // an operator debugging a portal that cannot connect needs to compare the exact
            // strings this process bound against the origin their browser is actually sending.
            // Origins are public by construction (the browser puts them on the wire), so this
            // discloses nothing the caller does not already know about itself.
            ["allowedOrigins"] = options.AllowedOrigins,
            ["duplicateNamePolicy"] = options.DuplicateNamePolicy,
            ["inboundSchemaCheck"] = options.InboundSchemaCheck,
            ["maxFrameBytes"] = options.MaxFrameBytes,
            ["outboundQueueDepth"] = options.OutboundQueueDepth,
            ["maxInFlightRequestsPerAgent"] = options.MaxInFlightRequestsPerAgent,
            ["maxRequestsPerSecondPerAgent"] = options.MaxRequestsPerSecondPerAgent,
            ["maxRemoteHops"] = options.MaxRemoteHops,
            ["handshakeTimeoutMs"] = options.HandshakeTimeoutMs,
            ["agentTtlMs"] = options.AgentTtlMs,
            ["degradedGraceMs"] = options.DegradedGraceMs,
            // The sweep interval belongs here with the three deadlines above rather than being
            // treated as an internal detail: it is the granularity at which all of them actually
            // fire, so it is the difference between "my TTL is 60s" and "I was closed at 63s". Its
            // absence was found by checking docs/FDC3-WIRE-SPEC.md against this body — the doc
            // promised every bound in its limits table, and this was the one missing.
            ["sweepIntervalMs"] = options.SweepIntervalMs,
            ["peerRequestTimeoutMs"] = options.PeerRequestTimeoutMs,
            ["forwardRaiseTimeoutMs"] = options.ForwardRaiseTimeoutMs,
            ["drainTimeoutMs"] = options.DrainTimeoutMs,
        };

        // THE ONE STATE THIS SURFACE CALLS NOT-READY: auth demanded, and nothing that can grant
        // it. DevOpenAgentAuthenticator fails closed by design when `Fdc3:AuthRequired=true` with
        // no verifier composed in, so the endpoint is mapped, accepts sockets, sends `hello` with
        // `authRequired: true` — and refuses every single handshake. That is the configuration
        // that "looks secure and is not", and it is worth a 503 precisely because every other
        // signal about it looks healthy: the port answers, the process is up, and the agents that
        // cannot connect are somebody else's logs.
        //
        // What is deliberately NOT here: degraded agents. A degraded agent is one this bridge is
        // still serving — it stays in fan-out, its grace period is running, and it recovers on
        // its next frame. Gating readiness on it would flap the whole process out of rotation
        // every time one peer had a slow second, which is a worse outcome than the condition.
        // The per-agent states above are the report; they are not the verdict.
        // The reason names the condition, never this surface: the host prefixes every
        // not-ready reason with the surface's own Name, so naming ourselves here would put
        // "fdc3" on the wire twice.
        if (options.Enabled && options.AuthRequired && !auth.CanVerify)
        {
            return SurfaceReadiness.NotReady(
                "requires authentication but no verifier is configured — every agent handshake will be refused");
        }
        return SurfaceReadiness.Ready;
    }
}
