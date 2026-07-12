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
