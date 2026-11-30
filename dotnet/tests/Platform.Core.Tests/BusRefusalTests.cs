using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using static Platform.Core.Tests.TestHelpers;

namespace Platform.Core.Tests;

/// <summary>
/// A fabric that refuses some topics, the way the container's bus hub refuses a subscribe or a
/// send its policy forbids (<c>UNAUTHORIZED</c>). The connection must treat that as a permanent
/// answer about one topic, not as the fabric failing: it must not fail the session over it (a
/// reconnect would be refused again, forever), must not queue a refused publish for a retry that
/// can only be refused again, and must let a refused request say UNAUTHORIZED rather than
/// DISCONNECTED. The twin of packages/interop/test/busRefusal.test.ts.
/// </summary>
public class BusRefusalTests
{
    private sealed class RefusingTransport(params string[] refused) : IBusTransport
    {
        private readonly HashSet<string> _refused = [.. refused];
        public IBusTransportSession? Session;
        public int Connects;
        public readonly List<string> Subscribed = [];
        public readonly List<string> SendAttempts = [];

        public string Name => "refusing";

        public Task ConnectAsync(IBusTransportSession session, CancellationToken ct)
        {
            Session = session;
            Interlocked.Increment(ref Connects);
            return Task.CompletedTask;
        }

        public Task SubscribeAsync(string topic, CancellationToken ct)
        {
            if (_refused.Contains(topic))
            {
                return Task.FromException(new PlatformBusException(ErrorCodes.Unauthorized, $"subscribe to {topic} refused"));
            }
            lock (Subscribed) Subscribed.Add(topic);
            return Task.CompletedTask;
        }

        public Task UnsubscribeAsync(string topic, CancellationToken ct) => Task.CompletedTask;

        public Task SendAsync(Envelope envelope, CancellationToken ct)
        {
            lock (SendAttempts) SendAttempts.Add(envelope.Topic);
            return _refused.Contains(envelope.Topic)
                ? Task.FromException(new PlatformBusException(ErrorCodes.Unauthorized, $"send to {envelope.Topic} refused"))
                : Task.CompletedTask;
        }

        public Task CloseAsync() => Task.CompletedTask;
    }

    private static BusConnection Connection(IBusTransport transport) =>
        new("mcp-bridge", transport, NullLogger<BusConnection>.Instance, new BusConnectionOptions
        {
            DefaultRequestTimeout = TimeSpan.FromMilliseconds(300),
            ReconnectBase = TimeSpan.FromMilliseconds(1),
            ReconnectCap = TimeSpan.FromMilliseconds(5),
        });

    [Fact]
    public async Task A_refused_topic_does_not_fail_the_session_open()
    {
        var transport = new RefusingTransport(Topics.Sampling);
        await using var bus = Connection(transport);
        bus.Subscribe(Topics.Sampling, _ => ValueTask.CompletedTask);
        bus.Subscribe(Topics.Control, _ => ValueTask.CompletedTask);

        await bus.StartAsync(CancellationToken.None);

        Assert.True(bus.IsConnected);
        Assert.Equal(1, transport.Connects);
        lock (transport.Subscribed) Assert.Contains(Topics.Control, transport.Subscribed);
    }

    /// <summary>Fails one topic with a fixed exception (not necessarily a refusal).</summary>
    private sealed class FailingTransport(string topic, PlatformBusException error) : IBusTransport
    {
        public int Connects;
        public readonly List<string> SendAttempts = [];
        public string Name => "failing";
        public Task ConnectAsync(IBusTransportSession session, CancellationToken ct) { Interlocked.Increment(ref Connects); return Task.CompletedTask; }
        public Task SubscribeAsync(string t, CancellationToken ct) => t == topic ? Task.FromException(error) : Task.CompletedTask;
        public Task UnsubscribeAsync(string t, CancellationToken ct) => Task.CompletedTask;
        public Task SendAsync(Envelope envelope, CancellationToken ct)
        {
            lock (SendAttempts) SendAttempts.Add(envelope.Topic);
            return envelope.Topic == topic ? Task.FromException(error) : Task.CompletedTask;
        }
        public Task CloseAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task A_non_inbox_subscribe_with_a_final_answer_is_skipped_at_session_open()
    {
        var transport = new FailingTransport(Topics.Control, new PlatformBusException(ErrorCodes.Internal, "hub fault"));
        await using var bus = Connection(transport);
        bus.Subscribe(Topics.Control, _ => ValueTask.CompletedTask);

        await bus.StartAsync(CancellationToken.None);

        Assert.True(bus.IsConnected);
        Assert.Equal(1, transport.Connects);
    }

    /// <summary>Fails a topic's subscribe the first N times, then lets it through; can down the session mid-open.</summary>
    private sealed class FlakyOpenTransport(string topic, int failures, bool downInstead) : IBusTransport
    {
        private int _remaining = failures;
        private IBusTransportSession? _session;
        public int Connects;
        public string Name => "flaky-open";
        public Task ConnectAsync(IBusTransportSession session, CancellationToken ct) { _session = session; Interlocked.Increment(ref Connects); return Task.CompletedTask; }
        public Task SubscribeAsync(string t, CancellationToken ct)
        {
            if (t != topic || Interlocked.Decrement(ref _remaining) < 0) return Task.CompletedTask;
            if (downInstead)
            {
                _session!.OnDown("hub died mid-open"); // the subscribe itself "succeeds"
                return Task.CompletedTask;
            }
            return Task.FromException(new PlatformBusException(ErrorCodes.Disconnected, "hub gone", retryable: true));
        }
        public Task UnsubscribeAsync(string t, CancellationToken ct) => Task.CompletedTask;
        public Task SendAsync(Envelope envelope, CancellationToken ct) => Task.CompletedTask;
        public Task CloseAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task A_retryable_subscribe_failure_at_session_open_fails_the_open()
    {
        var transport = new FlakyOpenTransport(Topics.Control, failures: 1, downInstead: false);
        await using var bus = Connection(transport);
        bus.Subscribe(Topics.Control, _ => ValueTask.CompletedTask);

        await bus.StartAsync(CancellationToken.None);

        Assert.True(bus.IsConnected);
        Assert.Equal(2, transport.Connects);
    }

    /// <summary>The first open's subscribe never settles (the provider died mid-dispatch).</summary>
    private sealed class HangingOpenTransport : IBusTransport
    {
        private int _hung;
        public int Connects;
        public string Name => "hanging-open";
        public Task ConnectAsync(IBusTransportSession session, CancellationToken ct) { Interlocked.Increment(ref Connects); return Task.CompletedTask; }
        public Task SubscribeAsync(string t, CancellationToken ct) =>
            t == Topics.Control && Interlocked.Exchange(ref _hung, 1) == 0 ? new TaskCompletionSource().Task : Task.CompletedTask;
        public Task UnsubscribeAsync(string t, CancellationToken ct) => Task.CompletedTask;
        public Task SendAsync(Envelope envelope, CancellationToken ct) => Task.CompletedTask;
        public Task CloseAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task A_subscribe_that_never_settles_at_session_open_is_bounded_and_the_open_retries()
    {
        var transport = new HangingOpenTransport();
        await using var bus = new BusConnection("mcp-bridge", transport, NullLogger<BusConnection>.Instance, new BusConnectionOptions
        {
            ReconnectBase = TimeSpan.FromMilliseconds(1),
            ReconnectCap = TimeSpan.FromMilliseconds(5),
            SessionOpenStepTimeout = TimeSpan.FromMilliseconds(30),
        });
        bus.Subscribe(Topics.Control, _ => ValueTask.CompletedTask);

        await bus.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(bus.IsConnected);
        Assert.Equal(2, transport.Connects);
    }

    /// <summary>
    /// The first open fails (its inbox refused, retryably), and that dead session's channel then
    /// reports itself closed while the loop is backing off.
    /// </summary>
    private sealed class FailedOpenThenClosedTransport : IBusTransport
    {
        private int _failed;
        public int Connects;
        public string Name => "failed-open-then-closed";
        public Task ConnectAsync(IBusTransportSession session, CancellationToken ct)
        {
            Interlocked.Increment(ref Connects);
            _session = session;
            return Task.CompletedTask;
        }
        private IBusTransportSession? _session;
        /** The session whose open failed; the test closes its channel during the backoff. */
        public IBusTransportSession? Dead;
        public Task SubscribeAsync(string t, CancellationToken ct)
        {
            if (!t.StartsWith("platform/replies/", StringComparison.Ordinal) || Interlocked.Exchange(ref _failed, 1) == 1) return Task.CompletedTask;
            Dead = _session!;
            return Task.FromException(new PlatformBusException(ErrorCodes.Disconnected, "hub gone", retryable: true));
        }
        public Task UnsubscribeAsync(string t, CancellationToken ct) => Task.CompletedTask;
        public Task SendAsync(Envelope envelope, CancellationToken ct) => Task.CompletedTask;
        public Task CloseAsync() => Task.CompletedTask;
    }

    private sealed class OnWarning(Action<string> onMessage) : Microsoft.Extensions.Logging.ILogger<BusConnection>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            onMessage(formatter(state, exception));
    }

    [Fact]
    public async Task A_down_signal_from_a_session_whose_open_already_failed_queues_no_second_loop()
    {
        var transport = new FailedOpenThenClosedTransport();
        // The failed attempt's warning is logged after the open failed and before the backoff
        // sleep: exactly the window in which the dead session's channel reports itself closed.
        var logger = new OnWarning(message =>
        {
            if (message.Contains("connect attempt", StringComparison.Ordinal)) transport.Dead?.OnDown("channel closed");
        });
        await using var bus = new BusConnection("mcp-bridge", transport, logger, new BusConnectionOptions
        {
            ReconnectBase = TimeSpan.FromMilliseconds(40),
            ReconnectCap = TimeSpan.FromMilliseconds(40),
        });

        await bus.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(200);

        Assert.True(bus.IsConnected);
        Assert.Equal(2, Volatile.Read(ref transport.Connects));
    }

    [Fact]
    public async Task A_session_that_goes_down_while_opening_is_not_declared_connected()
    {
        var transport = new FlakyOpenTransport(Topics.Control, failures: 1, downInstead: true);
        await using var bus = Connection(transport);
        // Which session raised each Connected: the count of connects at that moment.
        var connectedAt = new List<int>();
        bus.Connected += _ => { lock (connectedAt) connectedAt.Add(Volatile.Read(ref transport.Connects)); };
        bus.Subscribe(Topics.Control, _ => ValueTask.CompletedTask);

        await bus.StartAsync(CancellationToken.None);
        await Task.Delay(50);

        // Connected by a later session only — never over the first, which died while opening —
        // and once: the open in progress retries by itself, so the down signal starts no second loop.
        Assert.True(bus.IsConnected);
        lock (connectedAt) Assert.Equal([2], connectedAt);
        Assert.Equal(2, transport.Connects);
    }

    [Fact]
    public async Task A_hub_internal_fault_is_not_requeued_and_fails_a_request_as_internal()
    {
        var transport = new FailingTransport(Topics.KernelBridge, new PlatformBusException(ErrorCodes.Internal, "hub fault"));
        await using var bus = Connection(transport);
        await bus.StartAsync(CancellationToken.None);

        bus.Publish(Topics.KernelBridge, new { type = "x" });
        await Eventually(() => { lock (transport.SendAttempts) return transport.SendAttempts.Count == 1; });
        var ex = await Assert.ThrowsAsync<PlatformBusException>(() => bus.RequestAsync(Topics.KernelBridge, new { }, null, CancellationToken.None));
        Assert.Equal(ErrorCodes.Internal, ex.Code);

        // Nothing queued: the session is up, so no reconnect would ever flush it.
        var queue = typeof(BusConnection).GetField("_outboundQueue", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(bus)!;
        Assert.Equal(0, (int)queue.GetType().GetProperty("Count")!.GetValue(queue)!);
    }

    [Fact]
    public async Task A_refused_request_says_unauthorized()
    {
        var transport = new RefusingTransport(Topics.KernelIngress);
        await using var bus = Connection(transport);
        await bus.StartAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<PlatformBusException>(
            () => bus.RequestAsync(Topics.KernelIngress, new { }, null, CancellationToken.None));
        Assert.Equal(ErrorCodes.Unauthorized, ex.Code);
    }

    [Fact]
    public async Task A_refused_publish_is_dropped_not_queued_for_the_next_session()
    {
        var transport = new RefusingTransport(Topics.KernelBridge);
        await using var bus = Connection(transport);
        await bus.StartAsync(CancellationToken.None);

        bus.Publish(Topics.KernelBridge, new { type = "x" });
        await Eventually(() => { lock (transport.SendAttempts) return transport.SendAttempts.Count == 1; });

        // A reconnect flushes the outbound queue: a queued refusal would be sent again here.
        transport.Session!.OnDown("test drop");
        await Eventually(() => Volatile.Read(ref transport.Connects) == 2 && bus.IsConnected);
        bus.Publish(Topics.Control, new { type = "y" });
        await Eventually(() => { lock (transport.SendAttempts) return transport.SendAttempts.Contains(Topics.Control); });

        lock (transport.SendAttempts) Assert.Single(transport.SendAttempts, t => t == Topics.KernelBridge);
    }
}
