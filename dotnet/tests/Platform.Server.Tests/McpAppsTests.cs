using System.Text.Json;
using System.Text.Json.Nodes;
using Mcp.Core.Bridge;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Platform.Core.Protocol;

namespace Platform.Server.Tests;

// ============================================================================
// MCP Apps (SEP-1865, spec/mcp-apps/v2.0.3/specification/2026-01-26/apps.mdx), end to end on
// the assembled host. Every test runs in BOTH eras, because the extension is negotiated through
// client capabilities and neither revision owns it. The Stable spec's own negotiation example is
// an `initialize` request, and a 2026-07-28 client declares the same object per request in
// `_meta`. So a session-era host is as much an MCP Apps host as a modern one, and an era-bound
// gate here would be a bug rather than a design.
//
// The other axis is whether the client DECLARED it renders views. That axis is the feature's
// degradation contract, so each behaviour is pinned from both sides: what a UI host sees, and
// that a client which cannot render one sees a plain bridge with no app-only tools.
// ============================================================================

/// <summary>
/// Views as MCP Apps resources, tools linked to them, app-only visibility, and the capability
/// gate, in both eras.
/// </summary>
public sealed class McpAppsTests
{
    private const string Html = "<!DOCTYPE html><html><body>FX order ticket</body></html>";
    private const string TicketUri = "ui://mcp-bridge/fx-trader/ticket";
    private const string ApproveTool = "approve-order";

    private static string ReadTopic(FakeApp app) => $"platform/views/{app.AppId}/ticket/read";

    private static string ApproveTopic(FakeApp app) => $"platform/tools/{app.AppId}/{ApproveTool}";

    /// <summary>The fx-trader desk with a ticket view, its order tool presenting through it, and an app-only approve.</summary>
    private static async Task<FakeApp> PresentingDeskAsync(BridgeHost host, Action? onApprove = null)
    {
        var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeRequest(ReadTopic(app), _ => new ViewContent { Html = Html });
        app.ServeRequest(ApproveTopic(app), _ =>
        {
            onApprove?.Invoke();
            return new { approved = true };
        });
        app.ServeIntent(Registrations.CreateOrderIntent, _ => new { orderId = "ORD-1", status = "PENDING_APPROVAL" });
        await app.RegisterAsync(Registrations.For(
            app,
            tools:
            [
                Registrations.OrderTool() with { View = "ticket" },
                new ToolDefinition
                {
                    Name = ApproveTool,
                    Description = "Approve a pending order from inside the ticket",
                    InputSchema = McpHarness.Json("""{ "type": "object", "properties": { "orderId": { "type": "string" } }, "required": ["orderId"] }"""),
                    Binding = new ToolBinding { Type = "request", Topic = ApproveTopic(app) },
                    Visibility = [ToolVisibility.App],
                },
            ],
            views:
            [
                new ViewDefinition
                {
                    Name = "ticket",
                    Title = "FX order ticket",
                    Description = "Review an order before it is booked.",
                    ReadTopic = ReadTopic(app),
                    Csp = new ViewCsp { ConnectDomains = ["https://api.example.com"], BaseUriDomains = ["https://base.example.com"] },
                    Permissions = [ViewPermissions.ClipboardWrite],
                    PrefersBorder = true,
                },
            ]));
        return app;
    }

    /// <summary>
    /// The client's half of the negotiation, verbatim from the spec: "Clients advertise MCP Apps
    /// support … using the extension identifier `io.modelcontextprotocol/ui`" with
    /// "`mimeTypes`: Array of supported content types (REQUIRED, e.g., `["text/html;profile=mcp-app"]`)".
    /// </summary>
    private static ClientCapabilities RendersViews(string mimeType = McpAppsProtocol.HtmlMimeType) => new()
    {
        Extensions = new Dictionary<string, object>
        {
            [McpAppsProtocol.ExtensionId] = JsonNode.Parse($$"""{ "mimeTypes": ["{{mimeType}}"] }""")!,
        },
    };

    private static Task<McpClient> ConnectAsync(BridgeHost host, bool modern, ClientCapabilities? capabilities) =>
        modern
            ? McpHarness.ConnectModernClientAsync(host, capabilities)
            : McpHarness.ConnectClientAsync(host, capabilities);

    private static ValueTask<TResult> Raw<TParams, TResult>(McpClient client, string method)
        where TParams : new()
        where TResult : notnull =>
        client.SendRequestAsync<TParams, TResult>(method, new TParams(), McpJsonUtilities.DefaultOptions);

    private static JsonNode? Ui(JsonObject? meta) => meta?["ui"];

    // --- a client that renders views ---------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_server_advertises_the_extension(bool modern)
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var client = await ConnectAsync(host, modern, RendersViews());

        // "Servers advertise extension support in the `server/discover` response" with
        // `"extensions": { "io.modelcontextprotocol/ui": {} }` (spec/mcp/2026-07-28
        // docs/extensions/overview.mdx). A session client reads the same field from initialize.
        Assert.NotNull(client.ServerCapabilities.Extensions);
        Assert.True(client.ServerCapabilities.Extensions.ContainsKey(McpAppsProtocol.ExtensionId));
        // Beside the tasks extension, not instead of it: both write into one map, and a
        // composition that replaced the map would silently un-advertise whichever came first.
        Assert.True(client.ServerCapabilities.Extensions.ContainsKey(ModelContextProtocol.Extensions.Tasks.TasksProtocol.ExtensionId));
    }

    [Theory]
    [InlineData(false, "true")]
    [InlineData(true, "true")]
    [InlineData(false, "[]")]
    [InlineData(true, "\"text/html;profile=mcp-app\"")]
    public async Task A_malformed_ui_capability_reads_as_cannot_render_rather_than_failing_the_request(bool modern, string settings)
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await PresentingDeskAsync(host);
        var capabilities = new ClientCapabilities
        {
            Extensions = new Dictionary<string, object> { [McpAppsProtocol.ExtensionId] = JsonNode.Parse(settings)! },
        };
        await using var client = await ConnectAsync(host, modern, capabilities);

        // The settings object is the client's to get wrong, and a wrong one must cost that client
        // its views, not every list and call it makes.
        var tools = await client.ListToolsAsync();
        var resources = await client.ListResourcesAsync();

        Assert.Equal(Registrations.CreateOrderTool, Assert.Single(tools).Name);
        Assert.DoesNotContain(resources, r => r.Uri.StartsWith("ui://", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_presented_tool_carries_its_ui_resource_and_an_app_only_tool_is_listed_with_its_visibility(bool modern)
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await PresentingDeskAsync(host);
        await using var client = await ConnectAsync(host, modern, RendersViews());

        var tools = await client.ListToolsAsync();

        // "Tools are associated with UI resources through the `_meta.ui` field" — resourceUri,
        // plus visibility when declared. The app-only tool IS listed to a host that renders
        // views: the host needs it to let the view call it, and keeps it from the model itself.
        var order = tools.Single(t => t.Name == Registrations.CreateOrderTool).ProtocolTool;
        Assert.Equal(TicketUri, Ui(order.Meta)?["resourceUri"]?.GetValue<string>());
        Assert.Null(Ui(order.Meta)?["visibility"]);
        var approve = tools.Single(t => t.Name == ApproveTool).ProtocolTool;
        Assert.Null(Ui(approve.Meta)?["resourceUri"]);
        Assert.Equal("""["app"]""", Ui(approve.Meta)?["visibility"]?.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_view_is_listed_and_read_as_an_mcp_app_resource(bool modern)
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await PresentingDeskAsync(host);
        await using var client = await ConnectAsync(host, modern, RendersViews());

        var listed = (await client.ListResourcesAsync()).Single(r => r.Uri == TicketUri).ProtocolResource;
        var read = await client.ReadResourceAsync(TicketUri);

        Assert.Equal(McpAppsProtocol.HtmlMimeType, listed.MimeType);
        Assert.Equal("ticket", listed.Name);
        Assert.Equal("FX order ticket", listed.Title);
        var content = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
        // "mimeType: "text/html;profile=mcp-app"; // MUST be" and the HTML as `text`.
        Assert.Equal(McpAppsProtocol.HtmlMimeType, content.MimeType);
        Assert.Equal(Html, content.Text);
        // The declaration a host enforces at render time rides on the CONTENT, in the spec's own
        // shape. In particular the CSP member is `baseUriDomains` and permissions are an object of
        // empty objects, which are the two places the C# SDK's Apps package diverges.
        var ui = Ui(content.Meta)!;
        Assert.Equal("""["https://api.example.com"]""", ui["csp"]?["connectDomains"]?.ToJsonString());
        Assert.Equal("""["https://base.example.com"]""", ui["csp"]?["baseUriDomains"]?.ToJsonString());
        Assert.Null(ui["csp"]?["resourceDomains"]);
        Assert.Equal("""{"clipboardWrite":{}}""", ui["permissions"]?.ToJsonString());
        Assert.True(ui["prefersBorder"]?.GetValue<bool>());
        // The listing carries the same declaration, so a host can review it before any read:
        // "Host can review UI templates during connection setup".
        Assert.Equal(ui.ToJsonString(), Ui(listed.Meta)?.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_call_relayed_from_a_view_is_judged_by_the_same_schema_as_any_other(bool modern)
    {
        var approvals = 0;
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await PresentingDeskAsync(host, () => Interlocked.Increment(ref approvals));
        await using var client = await ConnectAsync(host, modern, RendersViews());

        // A view reaches the bridge only as an ordinary tools/call that the host relays, so no
        // call is privileged: the registered inputSchema judges it, and a bad one never reaches
        // the desk.
        var rejected = await client.CallToolAsync(ApproveTool, new Dictionary<string, object?> { ["orderId"] = 42 });
        var accepted = await client.CallToolAsync(ApproveTool, new Dictionary<string, object?> { ["orderId"] = "ORD-1" });

        Assert.True(rejected.IsError);
        Assert.NotEqual(true, accepted.IsError);
        Assert.Equal(1, Volatile.Read(ref approvals));
    }

    [Fact]
    public async Task A_listing_that_depends_on_the_callers_capabilities_is_not_offered_to_shared_caches()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await PresentingDeskAsync(host);
        await using var client = await McpHarness.ConnectModernClientAsync(host, RendersViews());

        // "public" is "appropriate for lists of tools … when they are identical for all users"
        // (spec/mcp/2026-07-28 server/utilities/caching.mdx). With a view live, these lists are not:
        // a UI host gets links and an app-only tool that a plain client must not. A shared cache
        // serving one to the other would hand an iframe-only action to a model, so they go out
        // private. With no view live, both are identical again and stay public, which
        // McpModernEraTests pins.
        var tools = await Raw<ListToolsRequestParams, ListToolsResult>(client, RequestMethods.ToolsList);
        var resources = await Raw<ListResourcesRequestParams, ListResourcesResult>(client, RequestMethods.ResourcesList);

        Assert.Equal(CacheScope.Private, tools.CacheScope);
        Assert.Equal(CacheScope.Private, resources.CacheScope);
    }

    // --- a client that does not --------------------------------------------------------------

    public static TheoryData<bool, string?> PlainClients => new()
    {
        { false, null },
        { true, null },
        // Declaring the extension without the HTML profile is declaring no renderable type: the
        // Stable revision defines only that one.
        { false, "text/uri-list" },
        { true, "text/uri-list" },
    };

    [Theory]
    [MemberData(nameof(PlainClients))]
    public async Task A_client_that_cannot_render_views_sees_a_plain_bridge(bool modern, string? otherMimeType)
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await PresentingDeskAsync(host);
        await using var client = await ConnectAsync(host, modern, otherMimeType is null ? null : RendersViews(otherMimeType));

        var tools = await client.ListToolsAsync();
        var resources = await client.ListResourcesAsync();

        // "If host does not support MCP Apps, tool behaves as standard tool (text-only fallback)".
        var order = Assert.Single(tools);
        Assert.Equal(Registrations.CreateOrderTool, order.Name);
        Assert.Null(Ui(order.ProtocolTool.Meta));
        Assert.DoesNotContain(resources, r => r.Uri.StartsWith("ui://", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_app_only_tool_is_refused_to_a_client_that_cannot_render_views(bool modern)
    {
        var approvals = 0;
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await PresentingDeskAsync(host, () => Interlocked.Increment(ref approvals));
        await using var client = await ConnectAsync(host, modern, capabilities: null);

        // Not listed, but a name can still be guessed. Such a client has no views, so the call is
        // the model's, and for this client no host stands between the model and the tool.
        var result = await client.CallToolAsync(ApproveTool, new Dictionary<string, object?> { ["orderId"] = "ORD-1" });

        Assert.True(result.IsError);
        Assert.Contains(McpAppsProtocol.ExtensionId, McpHarness.TextOf(result), StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref approvals));
    }
}
