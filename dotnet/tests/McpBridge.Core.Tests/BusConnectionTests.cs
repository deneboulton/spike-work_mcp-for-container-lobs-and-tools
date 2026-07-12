using System.Text.Json;
using McpBridge.Core.Bus;
using McpBridge.Core.Protocol;
using static McpBridge.Core.Tests.TestHelpers;

namespace McpBridge.Core.Tests;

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
}
