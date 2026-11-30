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

    /// <summary>
    /// The bound on each subscribe while a session opens. A dispatch to a provider that died can
    /// stay unsettled for good; unbounded, it would hold the connect gate and the bus would never
    /// reconnect. Elapsing fails the open as a retryable DISCONNECTED, and the loop backs off.
    /// </summary>
    public TimeSpan SessionOpenStepTimeout { get; init; } = TimeSpan.FromSeconds(10);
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
        catch (PlatformBusException final) when (IsFinalAnswer(final))
        {
            _pending.TryRemove(env.Id, out _);
            throw;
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

    private async Task ConnectLoopAsync(CancellationToken ct, int loopId = 0)
    {
        if (loopId == 0)
        {
            lock (_openLock) _activeLoop = loopId = ++_loopSeq;
        }
        try
        {
            await ConnectLoopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_openLock) if (_activeLoop == loopId) _activeLoop = 0;
        }
    }

    private async Task ConnectLoopCoreAsync(CancellationToken ct)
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

    /// <summary>
    /// Guards the hand-off between a session open in progress and a down signal for that session:
    /// either the open sees the signal and fails (its loop retries), or the open completed first and
    /// the signal starts a new loop. Never both, never neither.
    /// </summary>
    private readonly Lock _openLock = new();
    /// <summary>The epoch of the session currently opening, or 0.</summary>
    private int _openingEpoch;
    /// <summary>The epoch of the last session that reported itself down.</summary>
    private int _downEpoch;
    /// <summary>
    /// The connect loop currently running (an id), or 0. A down signal while a loop is running starts
    /// no second one: that loop is already going to open a fresh session. Without this, the channel
    /// of a session whose open FAILED reporting itself closed during the backoff would queue a second
    /// loop behind the gate, and the bus would reconnect twice.
    /// </summary>
    private int _activeLoop;
    private int _loopSeq;

    private async Task OpenSessionAsync(CancellationToken ct)
    {
        var epoch = Interlocked.Increment(ref _sessionEpoch);
        lock (_openLock) _openingEpoch = epoch;
        try
        {
            await OpenSessionCoreAsync(epoch, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_openLock) if (_openingEpoch == epoch) _openingEpoch = 0;
        }
    }

    private async Task OpenSessionCoreAsync(int epoch, CancellationToken ct)
    {
        var session = new TransportSession(this, epoch);
        await _transport.ConnectAsync(session, ct).ConfigureAwait(false);

        // The inbox is the one subscription whose failure FAILS the session: without it no reply can
        // reach this participant. The container's bus hub refuses an inbox in two cases. (1) Another
        // live connection holds it — after a reconnect, the hub not yet having processed this
        // bridge's previous connection leaving (the transport disconnects it first, so this resolves
        // within a backoff step or two). (2) The id is BOUND to a different identity: the hub binds
        // an inbox id to its first claimant's identity (for the bridge, its role) and keeps the
        // binding across disconnects, so nothing else can take the inbox over during a drop. That
        // refusal lasts until the binding expires, and the connect loop keeps backing off and
        // logging it — the right signal, since it means two participants share one instance id.
        //
        // Any other topic that gets a FINAL answer (IsFinalAnswer) is logged and skipped: that answer
        // is permanent for the topic, and failing the session over it would throw away the inbox and
        // every topic that did succeed. A RETRYABLE failure is the fabric failing under this session,
        // so it fails the open and the loop tries a fresh session.
        await SubscribeWithinOpenAsync(Topics.Replies(Identity.InstanceId), ct).ConfigureAwait(false);
        foreach (var topic in _handlers.Keys)
        {
            try
            {
                await SubscribeWithinOpenAsync(topic, ct).ConfigureAwait(false);
            }
            catch (PlatformBusException final) when (IsFinalAnswer(final))
            {
                _log.LogError("subscribe to {Topic} refused by the bus and skipped for this session ({Code}): {Reason}", topic, final.Code, final.Message);
            }
        }

        // The last check before declaring connected, under the same lock the down signal takes: a
        // session that reported itself down while opening is dead, and declaring it connected would
        // flush the queue into nothing. Its open fails instead, and this loop retries.
        lock (_openLock)
        {
            if (_downEpoch == epoch || epoch != Volatile.Read(ref _sessionEpoch))
            {
                throw new PlatformBusException(ErrorCodes.Disconnected, "the session went down while opening", retryable: true);
            }
            _openingEpoch = 0;
            _connected = true;
            // This loop has succeeded: from here a down signal must start a new one.
            _activeLoop = 0;
        }
        var reconnected = _everConnected;
        _everConnected = true;
        FlushQueue();
        _log.LogInformation("bus {State} via {Transport}", reconnected ? "reconnected" : "connected", _transport.Name);
        Connected?.Invoke(reconnected);
    }

    /// <summary>
    /// One session-open subscribe, bounded by <see cref="BusConnectionOptions.SessionOpenStepTimeout"/>.
    /// A dispatch to a provider that died may never settle, and an unbounded wait here would hold the
    /// connect gate forever; elapsing is the fabric failing, so it fails the open as retryable.
    /// </summary>
    private async Task SubscribeWithinOpenAsync(string topic, CancellationToken ct)
    {
        try
        {
            await _transport.SubscribeAsync(topic, ct).WaitAsync(_options.SessionOpenStepTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new PlatformBusException(ErrorCodes.Disconnected,
                $"subscribe to {topic} did not settle within {_options.SessionOpenStepTimeout.TotalMilliseconds:F0}ms", retryable: true);
        }
    }

    private sealed class TransportSession(BusConnection owner, int epoch) : IBusTransportSession
    {
        public void OnEnvelope(Envelope envelope) => owner.OnEnvelope(envelope);

        public void OnDown(string reason)
        {
            if (epoch != owner._sessionEpoch) return; // stale session callback
            owner.OnSessionDown(epoch, reason);
        }
    }

    private void OnSessionDown(int epoch, string reason)
    {
        if (_lifetime.IsCancellationRequested) return;
        int loopId;
        lock (_openLock)
        {
            _downEpoch = epoch;
            // Still opening: that open sees the mark, fails, and its loop retries — starting another
            // loop here would only queue a redundant reconnect behind the gate.
            if (_openingEpoch == epoch)
            {
                _log.LogWarning("bus session down while opening ({Reason}); the open will retry", reason);
                return;
            }
            _connected = false;
            if (_activeLoop != 0)
            {
                // A loop is already running (an earlier open of this session failed and it is backing
                // off): it will open a fresh session. Only the requests in flight need failing.
                loopId = 0;
            }
            else
            {
                _activeLoop = loopId = ++_loopSeq;
            }
        }
        FailAllPending(new PlatformBusException(ErrorCodes.Disconnected, $"session down: {reason}", retryable: true));
        if (loopId == 0)
        {
            _log.LogWarning("bus session down ({Reason}); a reconnect is already under way", reason);
            return;
        }
        _log.LogWarning("bus session down ({Reason}); reconnecting", reason);
        _ = Task.Run(async () =>
        {
            try
            {
                await ConnectLoopAsync(_lifetimeToken, loopId).ConfigureAwait(false);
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
        catch (PlatformBusException final) when (IsFinalAnswer(final))
        {
            // Not queued: the session is up, so no reconnect is coming to flush it, and the same
            // publish would get the same answer if one did.
            _log.LogError("publish to {Topic} refused by the bus and dropped ({Code}): {Reason}", env.Topic, final.Code, final.Message);
        }
        catch (Exception ex)
        {
            _log.LogWarning("publish to {Topic} failed ({Error}); queued for retry", env.Topic, ex.Message);
            Enqueue(env);
        }
    }

    /// <summary>
    /// The fabric's answer that this connection may not do this, as distinct from the fabric
    /// failing. Only the container's bus hub gives it (its policy refuses a subscribe or a send),
    /// and it is never worth a retry. The twin of <c>isRefusal</c> in bus.ts.
    /// </summary>
    private static bool IsRefusal(PlatformBusException ex) => ex.Code == ErrorCodes.Unauthorized;

    /// <summary>
    /// A final answer about ONE message: the hub's <c>UNAUTHORIZED</c>, <c>PROTOCOL_ERROR</c> or
    /// <c>INTERNAL</c>, non-retryable. Never re-queued (no reconnect is coming while the session is
    /// up) and never rewrapped as DISCONNECTED. The twin of <c>isFinalAnswer</c> in bus.ts.
    /// </summary>
    private static bool IsFinalAnswer(PlatformBusException ex) =>
        !ex.Retryable && ex.Code is ErrorCodes.Unauthorized or ErrorCodes.ProtocolError or ErrorCodes.Internal;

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
        catch (PlatformBusException refused) when (IsRefusal(refused))
        {
            _log.LogError("subscribe to {Topic} refused by the bus: {Reason}", topic, refused.Message);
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
