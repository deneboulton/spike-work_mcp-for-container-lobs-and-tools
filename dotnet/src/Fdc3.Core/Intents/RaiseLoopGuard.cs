namespace Fdc3.Core.Intents;

// ============================================================================
// RaiseLoopGuard — the one intent cycle a single-bridge star can actually form, and the only
// place we can see it.
//
// Once BOTH directions exist (an agent raising into the container, and a container app raising
// out at an agent) a raise can come back to where it started: agent A raises at container app X;
// X's handler, while running, raises at an app fronted by A; A routes that back to X. Nothing on
// the FDC3 wire can stop this — a bridging frame's shape is fixed by the spec, so we cannot
// stamp a hop count or a route onto one without breaking conformance and every conforming agent.
// So the state lives HERE, inside the bridge, where both legs are visible: the inbound leg is
// registered for as long as the container is handling A's raise, and the outbound leg is refused
// while it overlaps.
//
// The key is (container app, remote agent), not just the agent — narrow on purpose. A guard keyed
// on the agent alone would refuse the perfectly ordinary case of some OTHER container app raising
// at A while A happens to be raising at X. Keyed on the pair, the only thing refused is X→A while
// A→X is in flight, which IS the cycle. The remaining false positive — X legitimately raising at A
// while separately handling something from A — is accepted deliberately: a refusal names itself
// loudly, and a livelock does not.
//
// Reentrancy, not depth: this bounds a cycle through the container. There is no chain-length bound
// on remote raises: only the provider sends them and bridging frames cannot carry a hop list
// across a peer, so a cycle through two cooperating peer agents is bounded by per-agent quotas.
// ============================================================================

/// <summary>Tracks in-flight inbound raises so the outbound path can refuse to close the loop.</summary>
public interface IRaiseLoopGuard
{
    /// <summary>
    /// Register that <paramref name="originAgent"/>'s raise is being handled by container app
    /// <paramref name="targetAppId"/>. Dispose when the raise settles.
    /// </summary>
    IDisposable EnterInboundRaise(string originAgent, string targetAppId);

    /// <summary>
    /// True when container app <paramref name="containerAppId"/> raising at
    /// <paramref name="targetAgent"/> would close a cycle that agent opened. A null app id
    /// (an origin the kernel could not attest) can never match — an unidentifiable raiser is
    /// let through rather than blocked on a guess.
    /// </summary>
    bool WouldReenter(string? containerAppId, string targetAgent);
}

/// <inheritdoc cref="IRaiseLoopGuard"/>
public sealed class RaiseLoopGuard : IRaiseLoopGuard
{
    // Counted rather than a set: the same (agent, app) pair can be in flight more than once —
    // two raises from A at X concurrently — and the first to finish must not clear the guard the
    // second still needs.
    private readonly Dictionary<(string Agent, string App), int> _inFlight = [];
    private readonly Lock _gate = new();

    public IDisposable EnterInboundRaise(string originAgent, string targetAppId)
    {
        var key = (originAgent, targetAppId);
        lock (_gate) _inFlight[key] = _inFlight.TryGetValue(key, out var n) ? n + 1 : 1;
        return new Leave(this, key);
    }

    public bool WouldReenter(string? containerAppId, string targetAgent)
    {
        if (containerAppId is null) return false;
        lock (_gate) return _inFlight.ContainsKey((targetAgent, containerAppId));
    }

    private sealed class Leave(RaiseLoopGuard guard, (string Agent, string App) key) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (guard._gate)
            {
                if (!guard._inFlight.TryGetValue(key, out var n)) return;
                if (n <= 1) guard._inFlight.Remove(key);
                else guard._inFlight[key] = n - 1;
            }
        }
    }
}
