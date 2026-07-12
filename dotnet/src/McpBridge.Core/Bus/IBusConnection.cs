using System.Text.Json;
using McpBridge.Core.Protocol;

namespace McpBridge.Core.Bus;

/// <summary>
/// The bridge's seat on the platform bus, as its consumers see it. Everything in
/// Core programs against this seam rather than <see cref="BusConnection"/> itself:
/// the concrete class owns connection *policy* (reconnect, queueing, correlation),
/// none of which its consumers should know exists — a control plane that could
/// observe "reconnecting" would be tempted to special-case it, and that coupling
/// is how retry logic metastasizes across a codebase.
/// </summary>
public interface IBusConnection : IAsyncDisposable
{
    Participant Identity { get; }
    bool IsConnected { get; }

    /// <summary>Raised after every successful (re)connect; argument is true on recovery.</summary>
    event Action<bool>? Connected;

    /// <summary>Connects, retrying forever; resolves once the first session is up.</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>Subscribe to a topic. Dispose the token to detach.</summary>
    IDisposable Subscribe(string topic, Func<Envelope, ValueTask> handler);

    /// <summary>
    /// Serve requests on a topic. Return <see cref="IgnoreRequest.Instance"/> to stay
    /// silent; thrown exceptions travel back as structured error envelopes.
    /// </summary>
    IDisposable HandleRequests(string topic, Func<Envelope, CancellationToken, ValueTask<object?>> handler);

    /// <summary>Fire-and-forget publish; buffered (bounded) while reconnecting.</summary>
    void Publish(string topic, object? payload);

    /// <summary>
    /// Convenience overload for the common case with no progress sink — most callers
    /// (intent raises, request tools, snapshot reads) never narrate. Forwards to the
    /// full overload with a null sink.
    /// </summary>
    Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, CancellationToken ct);

    /// <summary>
    /// Request/response with a hard deadline (fails fast when disconnected), plus an
    /// optional sink for interim <see cref="MessageKind.Progress"/> frames correlated to
    /// this request. The sink fires zero or more times before the request settles and
    /// never after; a null <paramref name="onProgress"/> means no narration, and progress
    /// frames for a request no one is tracking are dropped harmlessly (progress is
    /// advisory — see BusConnection).
    /// </summary>
    Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, Action<JsonElement>? onProgress, CancellationToken ct);
}
