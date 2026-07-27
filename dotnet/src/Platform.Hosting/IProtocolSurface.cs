using Microsoft.AspNetCore.Routing;

namespace Platform.Hosting;

/// <summary>
/// A protocol front end the host mounts onto its single Kestrel listener.
///
/// The bridge now speaks two protocols to the outside world — MCP (streamable HTTP)
/// and FDC3 Desktop Agent Bridging (WebSocket) — and each is its own server library
/// (<c>Mcp.Server</c>, <c>Fdc3.Server</c>) that owns its endpoint mapping, its DI
/// registration (via an <c>AddXSurface()</c> extension) and its own runtime lifecycle.
/// This interface is the one contract the host composes them through: it registers each
/// surface's services, then — knowing nothing of MCP or FDC3 specifics — asks every
/// registered <see cref="IProtocolSurface"/> to map its routes and contribute to the
/// readiness report.
///
/// Registering surfaces as this interface (rather than the host naming each concrete)
/// is what keeps the composition root honest: adding a third protocol is a new
/// <c>AddXSurface()</c> call and nothing else in the host changes. The two surface
/// libraries never reference each other — this abstraction lives in a neutral assembly
/// they both depend on, so that separation is enforced by the assembly graph.
/// </summary>
public interface IProtocolSurface
{
    /// <summary>Stable short name for logs and diagnostics (e.g. "mcp", "fdc3").</summary>
    string Name { get; }

    /// <summary>
    /// Map this surface's HTTP/WebSocket endpoints onto the shared listener. Called once
    /// at startup. A surface that is configured off (the FDC3 endpoint has an off switch)
    /// simply maps nothing.
    /// </summary>
    void MapEndpoints(IEndpointRouteBuilder endpoints);

    /// <summary>
    /// Add this surface's slice of the <c>/readyz</c> report to the shared dictionary the
    /// host serializes (e.g. MCP contributes its session count, FDC3 its per-agent state).
    /// The host owns the neutral keys (bus/transport/topology/apps); each surface owns its
    /// own so the host never has to name a surface's internal registries.
    /// </summary>
    void ContributeReadiness(IDictionary<string, object?> readiness);
}
