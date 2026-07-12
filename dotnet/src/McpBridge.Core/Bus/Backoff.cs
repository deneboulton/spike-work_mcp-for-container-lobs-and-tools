namespace McpBridge.Core.Bus;

/// <summary>Exponential backoff with full jitter — same policy as the TS side.</summary>
public static class Backoff
{
    public static TimeSpan Delay(int attempt, TimeSpan baseDelay, TimeSpan cap, Random? random = null)
    {
        var exp = Math.Min(cap.TotalMilliseconds, baseDelay.TotalMilliseconds * Math.Pow(2, Math.Min(attempt, 30)));
        var rnd = random ?? Random.Shared;
        return TimeSpan.FromMilliseconds(rnd.NextDouble() * exp);
    }
}
