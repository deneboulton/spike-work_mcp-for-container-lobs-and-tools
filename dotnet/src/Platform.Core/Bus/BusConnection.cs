using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;

namespace Platform.Core.Bus;

public sealed record BusConnectionOptions
{
    public TimeSpan DefaultRequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ReconnectBase { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan ReconnectCap { get; init; } = TimeSpan.FromSeconds(15);
    public int OutboundQueueLimit { get; init; } = 500;
}

/// <summary>
/// Sentinel a request handler can return to decline a request without replying
/// (someone else on the shared topic will answer).
/// </summary>
public sealed class IgnoreRequest
{
    public static readonly IgnoreRequest Instance = new();
    private IgnoreRequest() { }
}

/// <summary>
/// The bridge's participant on the platform bus. Mirrors the TS PlatformBus:
/// infinite reconnect with jittered backoff, re-subscription after reconnect,
/// correlation-id request/response with deadlines, pending requests failed fast on
/// disconnect, bounded buffering of fire-and-forget publishes.
///
/// <para>A request or a publish minted here carries the ambient span as its
/// <c>traceparent</c> (<see cref="TraceContext.Current"/>). The caller never passes a
/// context; it runs its send inside its span, the way an outgoing <c>HttpClient</c> request
/// is stamped — so a dispatch made under the <c>mcpbridge.dispatch</c> span hands the
/// container that span to parent its own under. Those are the two kinds that START work at
/// the receiver, and they are the only ones stamped. A reply, an error or a progress frame
/// travels back along a correlation the receiver already holds the context for, and W3C
/// defines no response-side propagation; more to the point, what is ambient on the RECEIVE
/// path is not ours to hand on: on an ASP.NET-hosted transport it is the peer's own socket
/// request activity — a connection-lifetime span in a trace of its own, unsampled — and
/// stamping that would tell the peer to parent under a span nobody exports and to obey a
/// "do not trace" flag nobody decided. The field stays legal on every kind (a relay may set
/// it on anything); the bridge simply has nothing truthful to put there on the way back.</para>
/// </summary>
public sealed class BusConnection : IBusConnection
{
    private readonly IBusTransport _transport;
    private readonly ILogger _log;
    private readonly BusConnectionOptions _options;

    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new();
    private readonly ConcurrentDictionary<string, List<Func<Envelope, ValueTask>>> _handlers = new();
    private readonly ConcurrentQueue<Envelope> _outboundQueue = new();
    // Deliberately never disposed: this SemaphoreSlim's AvailableWaitHandle is never
    // touched, so no kernel handle exists and Dispose would reclaim nothing — while
    // introducing a real shutdown race against a reconnect loop still in its finally.
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    // Captured once: a token stays usable after its (cancelled) source is disposed,
    // while `_lifetimeToken` on a disposed source throws. All internal code uses this.
    private readonly CancellationToken _lifetimeToken;

    private int _sessionEpoch;
    private int _disposed;
    private volatile bool _connected;
    private bool _everConnected;

    public Participant Identity { get; }
    public bool IsConnected => _connected;

    /// <summary>Raised after every successful (re)connect; argument is true on recovery.</summary>
    public event Action<bool>? Connected;

    public BusConnection(string appId, IBusTransport transport, ILogger<BusConnection> log, BusConnectionOptions? options = null, string? instanceId = null)
    {
        Identity = new Participant(appId, instanceId ?? Guid.NewGuid().ToString());
        _transport = transport;
        _log = log;
        _options = options ?? new BusConnectionOptions();
        _lifetimeToken = _lifetime.Token;
    }

    /// <summary>Connects, retrying forever; resolves once the first session is up.</summary>
    public async Task StartAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
        await ConnectLoopAsync(linked.Token).ConfigureAwait(false);
    }

    public IDisposable Subscribe(string topic, Func<Envelope, ValueTask> handler)
    {
        var list = _handlers.GetOrAdd(topic, _ => []);
        bool isNewTopic;
        lock (list)
        {
            isNewTopic = list.Count == 0;
            list.Add(handler);
        }
        if (isNewTopic && _connected)
        {
            _ = SafeSubscribeAsync(topic);
        }
        return new Subscription(this, topic, handler);
    }

    private sealed class Subscription(BusConnection owner, string topic, Func<Envelope, ValueTask> handler) : IDisposable
    {
        public void Dispose()
        {
            if (!owner._handlers.TryGetValue(topic, out var list)) return;
            bool empty;
            lock (list)
            {
                list.Remove(handler);
                empty = list.Count == 0;
            }
            if (empty && owner._connected)
            {
                _ = owner._transport.UnsubscribeAsync(topic, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Serve requests on a topic. Return <see cref="IgnoreRequest.Instance"/> to stay
    /// silent; thrown exceptions travel back as structured error envelopes.
    /// </summary>
    public IDisposable HandleRequests(string topic, Func<Envelope, CancellationToken, ValueTask<object?>> handler)
    {
        return Subscribe(topic, async env =>
        {
            if (env.Kind != MessageKind.Request) return;
            var replyTopic = Topics.Replies(env.Source.InstanceId);
            Envelope reply;
            try
            {
                var result = await handler(env, _lifetimeToken).ConfigureAwait(false);
                if (ReferenceEquals(result, IgnoreRequest.Instance)) return;
                reply = Envelope.Create(MessageKind.Response, replyTopic, Identity, result, env.Id);
            }
            catch (Exception ex)
            {
                var payload = ex is PlatformBusException pbe
                    ? pbe.ToPayload()
                    : new ErrorPayload { Code = ErrorCodes.HandlerError, Message = ex.Message };
                _log.LogWarning("request handler on {Topic} failed: {Code} {Message}", env.Topic, payload.Code, payload.Message);
                reply = Envelope.Create(MessageKind.Error, replyTopic, Identity, payload, env.Id);
            }
            try
            {
                await _transport.SendAsync(reply, _lifetimeToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "failed to send reply for {Topic}", env.Topic);
            }
        });
    }

    /// <summary>Fire-and-forget publish; buffered (bounded) while reconnecting.</summary>
    public void Publish(string topic, object? payload)
    {
        var env = Envelope.Create(MessageKind.Publish, topic, Identity, payload, traceparent: TraceContext.Current());
        if (_connected)
        {
            _ = SendOrQueueAsync(env);
        }
        else
        {
            Enqueue(env);
        }
    }

    /// <summary>
    /// A pending request's completion source plus an optional interim-progress sink.
    /// The sink is invoked (never on the completion path) for every <see
    /// cref="MessageKind.Progress"/> envelope correlated to this request, and is dropped
    /// silently once the request settles and its entry leaves the pending map.
    /// </summary>
    private sealed record PendingRequest(TaskCompletionSource<Envelope> Tcs, Action<JsonElement>? OnProgress);

    /// <summary>Request/response with a hard deadline. Fails fast when disconnected.</summary>
    public Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, CancellationToken ct) =>
        RequestAsync(topic, payload, timeout, onProgress: null, ct);

    /// <inheritdoc />
    public async Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, Action<JsonElement>? onProgress, CancellationToken ct)
    {
        if (!_connected)
        {
            throw new PlatformBusException(ErrorCodes.Disconnected, "bus is not connected", retryable: true);
        }
        var env = Envelope.Create(MessageKind.Request, topic, Identity, payload, traceparent: TraceContext.Current());
        var tcs = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[env.Id] = new PendingRequest(tcs, onProgress);

        try
        {
            await _transport.SendAsync(env, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(env.Id, out _);
            throw new PlatformBusException(ErrorCodes.Disconnected, $"send failed: {ex.Message}", retryable: true, inner: ex);
        }

        var deadline = timeout ?? _options.DefaultRequestTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
        timeoutCts.CancelAfter(deadline);
        try
        {
            var reply = await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            if (reply.Kind == MessageKind.Error)
            {
                var error = PlatformJson.Deserialize<ErrorPayload>(reply.Payload)
                            ?? new ErrorPayload { Code = ErrorCodes.Internal, Message = "malformed error payload" };
                throw PlatformBusException.From(error);
            }
            // A TypeScript handler that returns nothing replies with no `payload` member at all.
            // Every reply passes this one seam, so "no payload" becomes JSON null here once.
            return PlatformJson.NullIfAbsent(reply.Payload);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            throw new PlatformBusException(ErrorCodes.Timeout, $"request {topic} timed out after {deadline.TotalMilliseconds:F0}ms");
        }
        finally
        {
            _pending.TryRemove(env.Id, out _);
        }
    }

    /// <summary>
    /// Emit an interim, non-terminal progress frame for a request currently being served,
    /// addressed to that requester's reply inbox and correlated to its id — the exact
    /// path the eventual response takes, so the requester's <c>onProgress</c> fires and
    /// its pending entry is untouched. Mirrors the TS <c>PlatformBus.reportProgress</c>.
    ///
    /// The bridge itself never calls this in production (it is always the CONSUMER of
    /// progress, entering the container as a satellite), but the method completes the
    /// symmetric wire contract — a C# participant CAN narrate — and is exercised by the
    /// receive-path tests. Deliberately NOT queued: if the bus is mid-reconnect the frame
    /// is dropped, never buffered. Progress is advisory; a stale frame delivered after a
    /// blip recovers is worse than a missing one.
    /// </summary>
    public void ReportProgress(Envelope request, object? payload)
    {
        if (!_connected) return;
        var env = Envelope.Create(
            MessageKind.Progress,
            Topics.Replies(request.Source.InstanceId),
            Identity,
            payload,
            correlationId: request.Id);
        _ = SafeSendProgressAsync(env);
    }

    private async Task SafeSendProgressAsync(Envelope env)
    {
        try
        {
            await _transport.SendAsync(env, _lifetimeToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogDebug("progress frame dropped: {Error}", ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Idempotent: DI containers, tests and `await using` blocks may all reach here.
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        // Flip _connected first so any racing Publish/RequestAsync fails fast at the
        // gate instead of reaching a cancelled token or a closing transport.
        _connected = false;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        FailAllPending(new PlatformBusException(ErrorCodes.Disconnected, "bus closed"));
        await _transport.CloseAsync().ConfigureAwait(false);
        // Safe only after CancelAsync has unwound everyone holding _lifetimeToken;
        // the CTS (unlike the semaphore above) can root timer state worth reclaiming.
        _lifetime.Dispose();
    }

    // ---- connection management ------------------------------------------------

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await OpenSessionAsync(ct).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var delay = Backoff.Delay(attempt, _options.ReconnectBase, _options.ReconnectCap);
                    _log.LogWarning("bus connect attempt {Attempt} failed ({Error}); retrying in {Delay}ms",
                        attempt, ex.Message, (int)delay.TotalMilliseconds);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task OpenSessionAsync(CancellationToken ct)
    {
        var epoch = Interlocked.Increment(ref _sessionEpoch);
        var session = new TransportSession(this, epoch);
        await _transport.ConnectAsync(session, ct).ConfigureAwait(false);

        await _transport.SubscribeAsync(Topics.Replies(Identity.InstanceId), ct).ConfigureAwait(false);
        foreach (var topic in _handlers.Keys)
        {
            await _transport.SubscribeAsync(topic, ct).ConfigureAwait(false);
        }

        var reconnected = _everConnected;
        _everConnected = true;
        _connected = true;
        FlushQueue();
        _log.LogInformation("bus {State} via {Transport}", reconnected ? "reconnected" : "connected", _transport.Name);
        Connected?.Invoke(reconnected);
    }

    private sealed class TransportSession(BusConnection owner, int epoch) : IBusTransportSession
    {
        public void OnEnvelope(Envelope envelope) => owner.OnEnvelope(envelope);

        public void OnDown(string reason)
        {
            if (epoch != owner._sessionEpoch) return; // stale session callback
            owner.OnSessionDown(reason);
        }
    }

    private void OnSessionDown(string reason)
    {
        if (_lifetime.IsCancellationRequested) return;
        _connected = false;
        _log.LogWarning("bus session down ({Reason}); reconnecting", reason);
        FailAllPending(new PlatformBusException(ErrorCodes.Disconnected, $"session down: {reason}", retryable: true));
        _ = Task.Run(async () =>
        {
            try
            {
                await ConnectLoopAsync(_lifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // shutting down
            }
        });
    }

    private void FailAllPending(PlatformBusException error)
    {
        foreach (var key in _pending.Keys)
        {
            if (_pending.TryRemove(key, out var pending))
            {
                pending.Tcs.TrySetException(error);
            }
        }
    }

    // ---- outbound ----------------------------------------------------------------

    private async Task SendOrQueueAsync(Envelope env)
    {
        try
        {
            await _transport.SendAsync(env, _lifetimeToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning("publish to {Topic} failed ({Error}); queued for retry", env.Topic, ex.Message);
            Enqueue(env);
        }
    }

    private void Enqueue(Envelope env)
    {
        _outboundQueue.Enqueue(env);
        while (_outboundQueue.Count > _options.OutboundQueueLimit && _outboundQueue.TryDequeue(out var dropped))
        {
            _log.LogWarning("outbound queue full; dropped oldest publish to {Topic}", dropped.Topic);
        }
    }

    private void FlushQueue()
    {
        while (_outboundQueue.TryDequeue(out var env))
        {
            _ = SendOrQueueAsync(env);
        }
    }

    private async Task SafeSubscribeAsync(string topic)
    {
        try
        {
            await _transport.SubscribeAsync(topic, _lifetimeToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning("subscribe to {Topic} failed ({Error}); will retry on reconnect", topic, ex.Message);
        }
    }

    // ---- inbound ------------------------------------------------------------------

    private void OnEnvelope(Envelope env)
    {
        if (env.Kind is MessageKind.Response or MessageKind.Error)
        {
            SettleResponse(env);
            return;
        }
        if (env.Kind == MessageKind.Progress)
        {
            DeliverProgress(env);
            return;
        }
        if (!_handlers.TryGetValue(env.Topic, out var list)) return;
        Func<Envelope, ValueTask>[] snapshot;
        lock (list)
        {
            snapshot = [.. list];
        }
        foreach (var handler in snapshot)
        {
            _ = InvokeHandlerAsync(handler, env);
        }
    }

    private async Task InvokeHandlerAsync(Func<Envelope, ValueTask> handler, Envelope env)
    {
        try
        {
            await handler(env).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "topic handler for {Topic} threw", env.Topic);
        }
    }

    private void SettleResponse(Envelope env)
    {
        if (env.CorrelationId is null)
        {
            _log.LogWarning("response without correlationId on {Topic} dropped", env.Topic);
            return;
        }
        if (_pending.TryRemove(env.CorrelationId, out var pending))
        {
            pending.Tcs.TrySetResult(env);
        }
        // Uncorrelated responses (late after timeout) are expected under churn — drop silently.
    }

    /// <summary>
    /// Route an interim progress envelope to the still-pending request it correlates to,
    /// WITHOUT removing it from the pending map — progress is non-terminal, so the
    /// request keeps waiting for its real response/error. A frame whose request is
    /// unknown (never tracked) or already settled (removed) is dropped harmlessly, and a
    /// caller that passed no <c>onProgress</c> ignores whatever arrives — progress is
    /// advisory, never load-bearing. The sink runs on the transport's receive path, so
    /// its own exceptions are swallowed rather than tearing down delivery — advisory
    /// progress must never break the call it narrates.
    /// </summary>
    private void DeliverProgress(Envelope env)
    {
        if (env.CorrelationId is null) return;
        if (!_pending.TryGetValue(env.CorrelationId, out var pending) || pending.OnProgress is null) return;
        try
        {
            pending.OnProgress(env.Payload);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "onProgress sink threw for correlation {Correlation}", env.CorrelationId);
        }
    }
}
