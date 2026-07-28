using Microsoft.Extensions.Hosting;

namespace Platform.Hosting;

/// <summary>
/// Whether the process has begun shutting down — the one readiness input that belongs to the
/// HOST rather than to any protocol surface.
///
/// A seam rather than a direct read of <see cref="IHostApplicationLifetime"/> at the endpoint,
/// for two reasons that point the same way. It keeps the readiness rule expressible by a host
/// that is not ASP.NET (the lifetime type is one host's way of knowing it is stopping, not the
/// fact itself), and — the practical half — it makes the state substitutable, which is the only
/// way the draining verdict gets asserted at all: the generic host explicitly refuses to have
/// <see cref="IHostApplicationLifetime"/> replaced, and signalling the real one on a test host
/// disposes the service provider before a request can reach the endpoint. A verdict nobody can
/// test is a verdict that quietly stops being true.
/// </summary>
public interface IHostDrainSignal
{
    /// <summary>True once shutdown has been requested. Never returns to false.</summary>
    bool IsDraining { get; }
}

/// <summary>The ASP.NET answer: shutdown has begun when <c>ApplicationStopping</c> has fired.</summary>
public sealed class HostLifetimeDrainSignal(IHostApplicationLifetime lifetime) : IHostDrainSignal
{
    public bool IsDraining => lifetime.ApplicationStopping.IsCancellationRequested;
}
