using System.Collections.Concurrent;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Platform.Server.Tests;

/// <summary>
/// The resource half of the MCP surface: what <c>resources/list</c> shows, what a read
/// actually returns, and the subscription lifecycle — which is the only part of this bridge
/// where a client action has to be observable on the OTHER side of the wire.
///
/// That two-sidedness is the whole reason these tests live in an assembled host. MCP
/// subscribe/unsubscribe is projected onto <c>channel.listeners</c> counts so an app only
/// produces while somebody is listening; a bridge that notified correctly but never told the
/// app the demand had gone would look perfect from the client and would leave a real desk
/// streaming into nothing forever. Both ends are asserted here, in the same test, because
/// either one alone is compatible with the bug.
/// </summary>
public sealed class McpResourceTests
{
    /// <summary>The blotter snapshot the fake desk answers reads with.</summary>
    private static object Blotter(string status) => new { orders = new[] { new { orderId = "ORD-1", status } } };

    private static async Task<FakeApp> DeskWithBlotterAsync(BridgeHost host, string status = "PENDING_APPROVAL")
    {
        var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.HostChannel(Registrations.BlotterChannel, () => Blotter(status));
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()], resources: [Registrations.Blotter]));
        return app;
    }

    /// <summary>
    /// [MCP 2025-11-25] The session-era code for the same fact the modern suite pins as -32602:
    /// "Resource not found: `-32002`" (spec/mcp/2025-11-25/docs/specification/2025-11-25/server/
    /// resources.mdx). One handler serves both eras, so the code is the era decision.
    /// </summary>
    [Fact]
    public async Task A_read_of_a_uri_no_app_serves_is_resource_not_found_on_a_session()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var client = await McpHarness.ConnectClientAsync(host);

        var refusal = await Assert.ThrowsAsync<McpProtocolException>(async () =>
            await client.ReadResourceAsync("app://nobody/serves-this"));

        Assert.Equal(McpErrorCode.ResourceNotFound, refusal.ErrorCode);
        Assert.Contains("NO_HANDLER", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_channel_backed_resource_is_listed_and_read_from_the_apps_own_snapshot()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await DeskWithBlotterAsync(host, status: "FILLED");

        await using var client = await McpHarness.ConnectClientAsync(host);
        var listed = Assert.Single(await client.ListResourcesAsync());
        Assert.Equal(Registrations.BlotterUri, listed.Uri);
        Assert.Equal("FX blotter", listed.Name);
        Assert.Equal("application/json", listed.MimeType);

        var read = await client.ReadResourceAsync(Registrations.BlotterUri);
        var contents = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
        Assert.Equal(Registrations.BlotterUri, contents.Uri);
        Assert.Equal("application/json", contents.MimeType);
        // The read round-trips a channel.snapshot request to the APP; the bridge holds a cache
        // only as a fallback for a producer that is briefly away. Asserting on a value the app
        // decided at read time is what distinguishes "the desk answered" from "the bridge
        // replayed something it happened to have".
        Assert.Contains("FILLED", contents.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Subscribe_starts_the_producer_updates_reach_the_client_and_unsubscribe_stops_both()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await DeskWithBlotterAsync(host);

        await using var client = await McpHarness.ConnectClientAsync(host);
        var updates = new ConcurrentQueue<string>();
        await using var _ = client.RegisterNotificationHandler(
            NotificationMethods.ResourceUpdatedNotification,
            (notification, _) =>
            {
                if (notification.Params?["uri"]?.GetValue<string>() is { } uri) updates.Enqueue(uri);
                return ValueTask.CompletedTask;
            });

        await client.SubscribeToResourceAsync(Registrations.BlotterUri);
        // Demand, as the app sees it. 0→1 is the signal a real producer starts streaming on.
        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 1, "the app to be told it has one listener");

        app.PublishChannelData(Registrations.BlotterChannel, Blotter("FILLED"));
        await BridgeHost.WaitUntilAsync(() => updates.Count == 1, "notifications/resources/updated for the first publish");
        Assert.True(updates.TryPeek(out var notified));
        Assert.Equal(Registrations.BlotterUri, notified);

        await client.UnsubscribeFromResourceAsync(Registrations.BlotterUri);
        // →0 is the signal it stops. A bridge that only stopped forwarding would pass every
        // client-side assertion in this test and still burn a desk's render loop indefinitely.
        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 0, "the app to be told the last listener left");

        app.PublishChannelData(Registrations.BlotterChannel, Blotter("REJECTED"));
        await McpHarness.StaysFalseAsync(() => updates.Count > 1, "an update notification after unsubscribing");

        // Silence proves nothing on its own — a broken notification path is silent too. So
        // re-subscribe and publish again: the notification that arrives shows the pipe was
        // working the whole time, which is what makes the silence above evidence.
        await client.SubscribeToResourceAsync(Registrations.BlotterUri);
        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 1, "the app to be told a listener returned");
        app.PublishChannelData(Registrations.BlotterChannel, Blotter("FILLED"));
        await BridgeHost.WaitUntilAsync(() => updates.Count == 2, "notifications/resources/updated after re-subscribing");
    }

    [Fact]
    public async Task A_client_that_disconnects_mid_subscription_releases_its_demand_and_its_session()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await DeskWithBlotterAsync(host);

        await using (var client = await McpHarness.ConnectClientAsync(host))
        {
            await client.SubscribeToResourceAsync(Registrations.BlotterUri);
            await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 1, "the app to be told it has one listener");
            Assert.Equal(1, await McpHarness.McpSessionsAsync(host));
        }

        // A client that vanishes is the NORMAL end of an agent session — a laptop lid, a killed
        // Inspector — and it never sends an unsubscribe. If session teardown did not release the
        // subscription, every dead agent would leave a desk producing for an audience of nobody,
        // and the leak would be invisible until someone read the listener count on the desk.
        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 0, "the app to be told the demand is gone");
        await McpHarness.WaitUntilAsync(async () => await McpHarness.McpSessionsAsync(host) == 0, "/readyz to report no mcp sessions");
    }

    [Fact]
    public async Task A_resource_template_is_listed_and_a_concrete_expansion_is_answered_by_the_providing_app()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        string? readUri = null;
        string? readOrderId = null;
        app.ServeRequest(Registrations.ReadTopicFor("fx-trader"), payload =>
        {
            readUri = payload.GetProperty("uri").GetString();
            readOrderId = payload.GetProperty("variables").GetProperty("orderId").GetString();
            return new { orderId = readOrderId, pair = "EURUSD", status = "FILLED" };
        });
        await app.RegisterAsync(Registrations.For(
            app,
            tools: [Registrations.OrderTool()],
            templates: [Registrations.OrderTemplateFor("fx-trader")]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var template = Assert.Single(await client.ListResourceTemplatesAsync());
        Assert.Equal(Registrations.OrderTemplate, template.UriTemplate);
        Assert.Equal("FX order", template.Name);
        Assert.Equal("FX order detail", template.Title);

        var read = await client.ReadResourceAsync("fx://orders/ORD-1");
        var contents = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
        Assert.Equal("fx://orders/ORD-1", contents.Uri);
        Assert.Contains("EURUSD", contents.Text, StringComparison.Ordinal);
        // A template read is an INVOCATION, not a cached lookup: the app receives the concrete
        // URI and the extracted variables, and its answer is what the client gets. The bridge
        // never holds order state, so an assertion that the app was asked is the only one that
        // could distinguish the real path from a plausible-looking cache.
        Assert.Equal("fx://orders/ORD-1", readUri);
        Assert.Equal("ORD-1", readOrderId);
    }

    [Fact]
    public async Task Completions_come_from_the_app_and_stop_at_the_spec_fixed_hundred()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        string[] values = ["ORD-1", "ORD-2", "ORD-3"];
        string? completedVariable = null;
        string? completedValue = null;
        app.ServeRequest(Registrations.CompleteTopicFor("fx-trader"), payload =>
        {
            completedVariable = payload.GetProperty("variable").GetString();
            completedValue = payload.GetProperty("value").GetString();
            return values;
        });
        await app.RegisterAsync(Registrations.For(
            app,
            tools: [Registrations.OrderTool()],
            templates: [Registrations.OrderTemplateFor("fx-trader")]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var reference = new ResourceTemplateReference { Uri = Registrations.OrderTemplate };

        var small = await client.CompleteAsync(reference, "orderId", "ORD");
        Assert.Equal(values, small.Completion.Values);
        Assert.Equal(3, small.Completion.Total);
        Assert.NotEqual(true, small.Completion.HasMore);
        // The partial the user has typed reaches the app verbatim — completions are answered
        // live from the desk's own blotter, so the filtering is the app's job, not the bridge's.
        Assert.Equal("orderId", completedVariable);
        Assert.Equal("ORD", completedValue);

        // schema.ts, CompleteResult.completion.values: "An array of completion values. Must not
        // exceed 100 items." (spec/mcp/2025-11-25/schema/2025-11-25/schema.ts). A generous desk
        // must not be able to make this bridge emit a response no conforming client is obliged
        // to accept — and the true count still reaches the client through total/hasMore.
        values = [.. Enumerable.Range(1, 150).Select(i => $"ORD-{i}")];
        var capped = await client.CompleteAsync(reference, "orderId", "ORD");
        Assert.Equal(100, capped.Completion.Values.Count);
        Assert.Equal(150, capped.Completion.Total);
        Assert.True(capped.Completion.HasMore);
    }
}
