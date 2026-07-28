using Microsoft.AspNetCore.Routing;

namespace Platform.Hosting;

/// <summary>
/// A surface's own verdict on whether it can serve — the half of readiness the host cannot
/// compute, because computing it would mean knowing what a surface's internal state means.
///
/// <para><b>Not-ready is a strong claim, deliberately.</b> Readiness gates traffic: a load
/// balancer or a supervisor acts on it, so a surface that flaps between ready and not-ready is
/// worse than one that never reports at all. The rule this contract implies — and which both
/// implementations state at their decision point — is that <b>degraded-but-serving is ready</b>.
/// "Three agents connected, one of them degraded" is a real operational situation worth putting
/// in the report, and it is not a reason to take the process out of rotation. Not-ready is for
/// states where the surface is mounted and structurally cannot do its job.</para>
/// </summary>
/// <param name="IsReady">False takes the whole readiness report to 503.</param>
/// <param name="Reason">
/// Why not, in operator-facing words. Required when not ready: a 503 that does not name its
/// cause turns a diagnosis into a search.
/// </param>
public readonly record struct SurfaceReadiness(bool IsReady, string? Reason)
{
    /// <summary>Serving, whatever the detail in the report says.</summary>
    public static SurfaceReadiness Ready => new(true, null);

    /// <summary>Mounted but unable to serve, for the stated reason.</summary>
    public static SurfaceReadiness NotReady(string reason) => new(false, reason);
}

/// <summary>
/// A protocol front end the host mounts onto its single Kestrel listener.
///
/// The bridge now speaks two protocols to the outside world — MCP (streamable HTTP)
/// and FDC3 Desktop Agent Bridging (WebSocket) — and each is its own server library
/// (<c>Mcp.Server</c>, <c>Fdc3.Server</c>) that owns its endpoint mapping, its DI
/// registration (via an <c>AddXSurface()</c> extension) and its own runtime lifecycle.
/// This interface is the one contract the host composes them through: it registers each
/// surface's services, then — knowing nothing of MCP or FDC3 specifics — asks every
/// registered <see cref="IProtocolSurface"/> to map its routes and report its readiness.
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
    /// Add this surface's slice of the <c>/readyz</c> report to the shared dictionary the host
    /// serializes, and return a verdict on whether the surface can serve.
    ///
    /// Two outputs rather than one, because they answer different questions and only one of them
    /// is the host's business. The <b>dictionary</b> is detail the host forwards without
    /// understanding: each surface owns its own keys (MCP its sessions and limits, FDC3 its
    /// per-agent state and limits), so the host never has to name a surface's internal
    /// registries — the property that lets a third protocol be one <c>AddXSurface()</c> call. The
    /// <b>return value</b> is the verdict, and it exists because the alternative is worse: a host
    /// that inferred readiness from a body it does not understand would be guessing, and the
    /// guess would have to be re-taught every time a surface added a key.
    ///
    /// Called on every <c>/readyz</c> request, so it must be cheap and must not block.
    /// </summary>
    SurfaceReadiness ContributeReadiness(IDictionary<string, object?> readiness);
}
