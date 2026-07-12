using System.Collections.Concurrent;
using System.Text.Json;
using McpBridge.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace McpBridge.Core.Bus;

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
/// </summary>
public sealed class BusConnection : IBusConnection
{
    private readonly IBusTransport _transport;
    private readonly ILogger _log;
    private readonly BusConnectionOptions _options;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _pending = new();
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
        var env = Envelope.Create(MessageKind.Publish, topic, Identity, payload);
        if (_connected)
        {
            _ = SendOrQueueAsync(env);
        }
        else
        {
            Enqueue(env);
        }
    }

    /// <summary>Request/response with a hard deadline. Fails fast when disconnected.</summary>
    public async Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, CancellationToken ct)
    {
        if (!_connected)
        {
            throw new PlatformBusException(ErrorCodes.Disconnected, "bus is not connected", retryable: true);
        }
        var env = Envelope.Create(MessageKind.Request, topic, Identity, payload);
        var tcs = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[env.Id] = tcs;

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
            return reply.Payload;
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
            if (_pending.TryRemove(key, out var tcs))
            {
                tcs.TrySetException(error);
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
        if (_pending.TryRemove(env.CorrelationId, out var tcs))
        {
            tcs.TrySetResult(env);
        }
        // Uncorrelated responses (late after timeout) are expected under churn — drop silently.
    }
}
