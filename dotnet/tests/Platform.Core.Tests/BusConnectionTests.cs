using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using static Platform.Core.Tests.TestHelpers;

namespace Platform.Core.Tests;

public class BusConnectionTests
{
    [Fact]
    public async Task Publish_reaches_other_members_but_not_the_sender()
    {
        var hub = NewHub();
        await using var a = await ConnectAsync(hub, "app-a");
        await using var b = await ConnectAsync(hub, "app-b");

        var bSeen = new List<string>();
        var aSeen = new List<string>();
        b.Subscribe("t/x", env => { lock (bSeen) bSeen.Add(env.Source.AppId); return ValueTask.CompletedTask; });
        a.Subscribe("t/x", env => { lock (aSeen) aSeen.Add(env.Source.AppId); return ValueTask.CompletedTask; });

        a.Publish("t/x", new { n = 1 });

        await Eventually(() => bSeen.Count == 1);
        Assert.Equal(["app-a"], bSeen);
        Assert.Empty(aSeen); // no loopback
    }

    [Fact]
    public async Task Request_response_round_trips_with_correlation()
    {
        var hub = NewHub();
        await using var a = await ConnectAsync(hub, "app-a");
        await using var b = await ConnectAsync(hub, "app-b");

        b.HandleRequests("t/echo", (env, _) => ValueTask.FromResult<object?>(new { echoed = true }));

        var reply = await a.RequestAsync("t/echo", new { n = 1 }, null, CancellationToken.None);
        Assert.True(reply.GetProperty("echoed").GetBoolean());
    }

    [Fact]
    public async Task Handler_exceptions_come_back_as_structured_errors()
    {
        var hub = NewHub();
        await using var a = await ConnectAsync(hub, "app-a");
        await using var b = await ConnectAsync(hub, "app-b");

        b.HandleRequests("t/fail", (_, _) =>
            throw new PlatformBusException(ErrorCodes.ValidationFailed, "bad input"));

        var ex = await Assert.ThrowsAsync<PlatformBusException>(
            () => a.RequestAsync("t/fail", new { }, null, CancellationToken.None));
        Assert.Equal(ErrorCodes.ValidationFailed, ex.Code);
        Assert.Equal("bad input", ex.Message);
    }

    [Fact]
    public async Task Unanswered_requests_time_out()
    {
        var hub = NewHub();
        await using var a = await ConnectAsync(hub, "app-a");

        var ex = await Assert.ThrowsAsync<PlatformBusException>(
            () => a.RequestAsync("t/void", new { }, TimeSpan.FromMilliseconds(50), CancellationToken.None));
        Assert.Equal(ErrorCodes.Timeout, ex.Code);
    }

    [Fact]
    public async Task Progress_frames_reach_the_caller_before_the_response_and_do_not_settle_it()
    {
        var hub = NewHub();
        await using var a = await ConnectAsync(hub, "app-a");
        await using var b = await ConnectAsync(hub, "app-b");

        // The responder narrates two interim frames on the request's correlation, then
        // answers. Progress must arrive without completing the still-pending request.
        b.HandleRequests("t/work", (env, _) =>
        {
            b.ReportProgress(env, new { stage = 1 });
            b.ReportProgress(env, new { stage = 2 });
            return ValueTask.FromResult<object?>(new { done = true });
        });

        var progress = new List<int>();
        var reply = await a.RequestAsync("t/work", new { }, null,
            onProgress: p => { lock (progress) progress.Add(p.GetProperty("stage").GetInt32()); },
            CancellationToken.None);

        Assert.True(reply.GetProperty("done").GetBoolean());
        Assert.Equal([1, 2], progress);
    }

    [Fact]
    public async Task Progress_after_the_request_settled_is_dropped()
    {
        var hub = NewHub();
        await using var a = await ConnectAsync(hub, "app-a");
        await using var b = await ConnectAsync(hub, "app-b");

        Envelope? captured = null;
        b.HandleRequests("t/x", (env, _) =>
        {
            captured = env;
            return ValueTask.FromResult<object?>("ok");
        });

        var progress = new List<JsonElement>();
        var reply = await a.RequestAsync("t/x", new { }, null,
            onProgress: p => { lock (progress) progress.Add(p); }, CancellationToken.None);
        Assert.Equal("ok", reply.GetString());

        // A late frame for a request that already left the pending map is a no-op.
        b.ReportProgress(captured!, new { late = true });
        await Task.Delay(50);
        Assert.Empty(progress);
    }

    [Fact]
    public async Task Progress_is_ignored_by_a_caller_that_passed_no_callback()
    {
        var hub = NewHub();
        await using var a = await ConnectAsync(hub, "app-a");
        await using var b = await ConnectAsync(hub, "app-b");

        b.HandleRequests("t/x", (env, _) =>
        {
            b.ReportProgress(env, new { stage = 1 }); // nobody tracking on the other side
            return ValueTask.FromResult<object?>("ok");
        });

        // Progress is advisory: a frame with no tracker neither throws nor blocks the settle.
        var reply = await a.RequestAsync("t/x", new { }, null, CancellationToken.None);
        Assert.Equal("ok", reply.GetString());
    }

    [Fact]
    public async Task Ignored_requests_let_another_member_answer()
    {
        var hub = NewHub();
        await using var a = await ConnectAsync(hub, "app-a");
        await using var b = await ConnectAsync(hub, "app-b");
        await using var c = await ConnectAsync(hub, "app-c");

        b.HandleRequests("t/pick", (_, _) => ValueTask.FromResult<object?>(IgnoreRequest.Instance));
        c.HandleRequests("t/pick", (_, _) => ValueTask.FromResult<object?>("c"));

        var reply = await a.RequestAsync("t/pick", new { }, null, CancellationToken.None);
        Assert.Equal("c", reply.GetString());
    }

    // ---- trace context on the way out ---------------------------------------------------
    //
    // The connection stamps whatever span is ambient when it MINTS a request or a publish, the
    // way HttpClient stamps an outgoing request: the caller does not pass a context, it just
    // runs its send inside its span. Replies, errors and progress are deliberately NOT
    // stamped (see the class remarks on BusConnection). Observed at the transport rather than
    // at the receiving connection, because a receiver never sees its own replies and progress
    // frames — those are routed to a pending request, not to a subscriber.

    /// <summary>Wraps the in-process transport and keeps every envelope this member sent.</summary>
    private sealed class RecordingTransport(IBusTransport inner) : IBusTransport
    {
        public readonly List<Envelope> Sent = [];
        public string Name => inner.Name;
        public Task ConnectAsync(IBusTransportSession session, CancellationToken ct) => inner.ConnectAsync(session, ct);
        public Task SubscribeAsync(string topic, CancellationToken ct) => inner.SubscribeAsync(topic, ct);
        public Task UnsubscribeAsync(string topic, CancellationToken ct) => inner.UnsubscribeAsync(topic, ct);
        public Task SendAsync(Envelope envelope, CancellationToken ct)
        {
            lock (Sent) Sent.Add(envelope);
            return inner.SendAsync(envelope, ct);
        }
        public Task CloseAsync() => inner.CloseAsync();
    }

    private static async Task<(BusConnection Bus, RecordingTransport Transport)> ConnectRecordingAsync(BusHub hub, string appId)
    {
        var transport = new RecordingTransport(new LocalHubTransport(hub));
        var bus = new BusConnection(appId, transport, Microsoft.Extensions.Logging.Abstractions.NullLogger<BusConnection>.Instance,
            new BusConnectionOptions { DefaultRequestTimeout = TimeSpan.FromMilliseconds(500) });
        await bus.StartAsync(CancellationToken.None);
        return (bus, transport);
    }

    [Fact]
    public async Task Requests_and_publishes_carry_the_ambient_span_and_the_return_kinds_carry_nothing()
    {
        using var source = new System.Diagnostics.ActivitySource("BusConnectionTests");
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = s => s.Name == "BusConnectionTests",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        var hub = NewHub();
        var (a, aSent) = await ConnectRecordingAsync(hub, "app-a");
        var (b, bSent) = await ConnectRecordingAsync(hub, "app-b");
        await using var _a = a;
        await using var _b = b;

        string? servingSpan = null;
        b.HandleRequests("t/work", (env, _) =>
        {
            // The responder narrates from inside a span of its own — and even so, the
            // progress frame carries nothing: what is ambient on a receive path is not the
            // connection's to hand on (on a hosted transport it is the peer's socket request
            // activity, not a unit of work), so the return kinds are never stamped.
            using var serving = source.StartActivity("serve");
            servingSpan = serving?.Id;
            b.ReportProgress(env, new { stage = 1 });
            return ValueTask.FromResult<object?>("ok");
        });
        b.HandleRequests("t/fail", (_, _) => throw new PlatformBusException(ErrorCodes.HandlerError, "boom"));

        using (var calling = source.StartActivity("call"))
        {
            Assert.NotNull(calling);
            a.Publish("t/x", new { n = 1 });
            await a.RequestAsync("t/work", new { }, null, CancellationToken.None);
            await Assert.ThrowsAsync<PlatformBusException>(() => a.RequestAsync("t/fail", new { }, null, CancellationToken.None));

            Assert.Equal(calling.Id, SentOfKind(aSent.Sent, MessageKind.Publish).Traceparent);
            Assert.Equal(calling.Id, SentOn(aSent.Sent, MessageKind.Request, "t/work").Traceparent);
            Assert.NotNull(servingSpan);
            // On the in-process hub the serving path even runs inside the requester's own
            // flow, so a span IS ambient for all three return kinds — which is exactly why
            // asserting absence here has teeth: it fails if anyone reinstates the stamp.
            Assert.Null(SentOfKind(bSent.Sent, MessageKind.Progress).Traceparent);
            Assert.Null(SentOfKind(bSent.Sent, MessageKind.Response).Traceparent);
            Assert.Null(SentOfKind(bSent.Sent, MessageKind.Error).Traceparent);
        }

        static Envelope SentOfKind(List<Envelope> from, string kind) { lock (from) return Assert.Single(from, e => e.Kind == kind); }
        static Envelope SentOn(List<Envelope> from, string kind, string topic) { lock (from) return Assert.Single(from, e => e.Kind == kind && e.Topic == topic); }
    }

    [Fact]
    public async Task Outbound_envelopes_carry_no_traceparent_when_nothing_is_current()
    {
        var hub = NewHub();
        var (a, aSent) = await ConnectRecordingAsync(hub, "app-a");
        var (b, bSent) = await ConnectRecordingAsync(hub, "app-b");
        await using var _a = a;
        await using var _b = b;
        b.HandleRequests("t/echo", (_, _) => ValueTask.FromResult<object?>("ok"));

        Assert.Null(System.Diagnostics.Activity.Current);
        a.Publish("t/x", new { });
        await a.RequestAsync("t/echo", new { }, null, CancellationToken.None);

        // Absent, not empty: a producer with nothing to say sends the envelope it always sent.
        lock (aSent.Sent) Assert.All(aSent.Sent, e => Assert.Null(e.Traceparent));
        lock (bSent.Sent) Assert.All(bSent.Sent, e => Assert.Null(e.Traceparent));
    }

    /// <summary>
    /// A TypeScript handler that returns nothing replies with no `payload` member at all (JSON
    /// drops an undefined value), which arrives here as an undefined element: not null, not a
    /// value, and something most consumers cannot serialise or validate. The bus is the one seam
    /// every reply passes, so it reads "no payload" as JSON null once, and every consumer (tool
    /// results, template reads, intent results) sees a value it can handle. A .NET handler that
    /// returns null already sends JSON null, so the two languages now agree.
    /// </summary>
    [Fact]
    public async Task A_reply_with_no_payload_reads_as_json_null()
    {
        await using var bus = new BusConnection("asker", new AnswersWithoutPayload(), NullLogger<BusConnection>.Instance);
        await bus.StartAsync(CancellationToken.None);

        var reply = await bus.RequestAsync("t/void", new { n = 1 }, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(JsonValueKind.Null, reply.ValueKind);
    }

    /// <summary>A fabric whose only peer answers every request the way a void TypeScript handler does.</summary>
    private sealed class AnswersWithoutPayload : IBusTransport
    {
        private IBusTransportSession? _session;

        public string Name => "answers-without-payload";

        public Task ConnectAsync(IBusTransportSession session, CancellationToken ct)
        {
            _session = session;
            return Task.CompletedTask;
        }

        public Task SubscribeAsync(string topic, CancellationToken ct) => Task.CompletedTask;

        public Task UnsubscribeAsync(string topic, CancellationToken ct) => Task.CompletedTask;

        public Task SendAsync(Envelope envelope, CancellationToken ct)
        {
            if (envelope.Kind == MessageKind.Request)
            {
                _session!.OnEnvelope(new Envelope
                {
                    Id = Guid.NewGuid().ToString(),
                    Kind = MessageKind.Response,
                    Topic = Topics.Replies(envelope.Source.InstanceId),
                    CorrelationId = envelope.Id,
                    Source = new Participant("ts-app", "ts-app-1"),
                });
            }
            return Task.CompletedTask;
        }

        public Task CloseAsync() => Task.CompletedTask;
    }
}
