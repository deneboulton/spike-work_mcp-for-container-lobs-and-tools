namespace Fdc3.Core.Connection;

/// <summary>
/// Why a request was refused admission, or <see cref="None"/> when it was admitted. A closed
/// vocabulary rather than a bool, because "the bridge is shedding this agent's work" and "which
/// control decided that" are different operational facts and only the second one tells an
/// operator which knob to turn.
/// </summary>
public enum QuotaRejection
{
    None,

    /// <summary>The agent already has <c>MaxInFlightRequestsPerAgent</c> requests being answered.</summary>
    InFlight,

    /// <summary>The agent has spent its <c>MaxRequestsPerSecondPerAgent</c> allowance for this second.</summary>
    Rate,
}

/// <summary>
/// One agent session's admission control: a concurrency ceiling and a rate ceiling, both
/// per-session.
///
/// **Why per-session and not per-name.** A quota keyed on the assigned agent name would survive a
/// reconnect, and the bridge's own duplicate-name policy already derives fresh names — so a
/// hostile agent could reset its allowance by dialling in again, and a *healthy* agent that
/// reconnected after a network blip would inherit the allowance its dead session was still
/// holding. The session is the thing that is admitted, so the session is the thing that is
/// bounded; the socket dying is what returns the capacity.
///
/// **Why a lease and not a counter pair.** The in-flight ceiling is only a bulkhead while every
/// admitted request eventually gives its slot back — including the ones that throw, time out, or
/// are abandoned at shutdown. A matched <c>Increment()</c>/<c>Decrement()</c> pair is the shape
/// that loses one on an early return, and a leaked slot is strictly worse than the denial-of-
/// service it was meant to prevent: it permanently shrinks a healthy agent's capacity, silently,
/// with nothing to observe but a bridge that gets slower every day. So admission hands back an
/// <see cref="IDisposable"/> that the call site releases in a <c>finally</c>, and disposing it
/// twice is harmless.
///
/// **The generation counter** exists for the one case a lease cannot cover: teardown. When a
/// session is disposed, background tasks may still be finishing requests that were admitted on
/// it, and their leases will be disposed later — after <see cref="ReleaseAll"/> has already
/// zeroed the counter. Bumping a generation on release makes those late disposals no-ops rather
/// than decrements into negative territory, which is the shape that would let a reconnecting
/// agent's fresh session start with more capacity than it is entitled to.
/// </summary>
public sealed class AgentQuota(int maxInFlight, int maxRequestsPerSecond, TimeProvider time)
{
    private readonly Lock _gate = new();

    private int _inFlight;
    private int _generation;

    // A FIXED one-second window, not a sliding one. A sliding window needs a timestamp per
    // request — per agent, per second, retained for a second — which is itself an allocation an
    // abusive agent controls the size of. The fixed window's known weakness is that an agent can
    // send 2× the ceiling across a window boundary; for a control whose stated purpose is BLUNT
    // abuse control that burst is irrelevant, and the memory bound is not.
    private DateTimeOffset _windowStart = time.GetUtcNow();
    private int _windowCount;

    /// <summary>Requests currently admitted and not yet released. For <c>/readyz</c> and tests.</summary>
    public int InFlight { get { lock (_gate) return _inFlight; } }

    /// <summary>
    /// Admit one request, or say which ceiling refused it. The rate ceiling is tested FIRST and,
    /// when it refuses, no in-flight slot is consumed — a rejected request never started, so
    /// charging it concurrency would make a rate-limited agent look like a monopolising one and
    /// send an operator after the wrong knob.
    /// </summary>
    public QuotaRejection TryAdmit(out IDisposable? lease)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (now - _windowStart >= TimeSpan.FromSeconds(1))
            {
                _windowStart = now;
                _windowCount = 0;
            }
            if (_windowCount >= maxRequestsPerSecond)
            {
                lease = null;
                return QuotaRejection.Rate;
            }
            if (_inFlight >= maxInFlight)
            {
                lease = null;
                return QuotaRejection.InFlight;
            }

            _windowCount++;
            _inFlight++;
            lease = new Slot(this, _generation);
            return QuotaRejection.None;
        }
    }

    /// <summary>
    /// Drop every outstanding slot — session teardown's half of the contract. Called from
    /// <see cref="AgentSession.DisposeAsync"/> so that a session whose background work is still
    /// unwinding cannot hold capacity that nothing will ever return.
    /// </summary>
    internal void ReleaseAll()
    {
        lock (_gate)
        {
            _inFlight = 0;
            _generation++;
        }
    }

    private void Release(int generation)
    {
        lock (_gate)
        {
            if (generation != _generation || _inFlight == 0) return;
            _inFlight--;
        }
    }

    private sealed class Slot(AgentQuota quota, int generation) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            quota.Release(generation);
        }
    }
}
