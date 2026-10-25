using System.Text.Json;
using Mcp.Core.Bridge;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Mcp.Core.Tests;

/// <summary>
/// The MCP projection of views: a neutral <see cref="ViewDefinition"/> becomes a <c>ui://</c>
/// resource whose content is read live from the app, and a tool that presents through it gains
/// the link and visibility an MCP Apps host reads. What the MCP wire looks like (`_meta.ui`) is
/// McpSurfaceMap's and is pinned by the assembled-host suite. This suite pins the decisions.
/// </summary>
public class ViewCatalogTests
{
    private static readonly BridgeOptions Options = new() { SnapshotTimeoutMs = 500, DefaultToolTimeoutMs = 500 };

    private const string ReadTopic = "platform/views/fx-trader/ticket/read";

    private static ViewDefinition Ticket => new() { Name = "ticket", Title = "FX order ticket", ReadTopic = ReadTopic };

    /// <summary>fx-trader with a ticket view, its order tool presenting through it, and an app-only approve tool.</summary>
    private static CapabilityRegistration Presented(string appId = "fx-trader", string instanceId = "inst-1")
    {
        var baseline = FxTraderRegistration(instanceId, appId);
        return baseline with
        {
            Views = [Ticket with { ReadTopic = $"platform/views/{appId}/ticket/read" }],
            Tools =
            [
                baseline.Tools[0] with { View = "ticket" },
                baseline.Tools[1],
                new ToolDefinition
                {
                    Name = "approve-order",
                    Description = "Approve a pending order from inside the ticket",
                    InputSchema = JsonOf("""{ "type": "object", "properties": { "orderId": { "type": "string" } }, "required": ["orderId"] }"""),
                    Binding = new ToolBinding { Type = "request", Topic = $"platform/tools/{appId}/approve-order" },
                    Visibility = [ToolVisibility.App],
                },
            ],
        };
    }

    private static CapabilityRegistry RegistryWith(params CapabilityRegistration[] registrations)
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        foreach (var registration in registrations) registry.Register(registration, "s1");
        return registry;
    }

    private static ViewCatalog ViewsFor(CapabilityRegistry registry, BusConnection? bus = null) =>
        new(registry, new DirectInvocationDispatcher(bus!), Options, NullLogger<ViewCatalog>.Instance);

    private static ToolCatalog ToolsFor(CapabilityRegistry registry, BusConnection? bus = null) =>
        new(new ProviderResolver(registry, new LaunchDirectory(), Options),
            new DirectInvocationDispatcher(bus!), Options, NullLogger<ToolCatalog>.Instance);

    // --- addressing ----------------------------------------------------------------------------

    [Fact]
    public void A_view_is_addressed_under_the_bridge_then_app_then_name()
    {
        // The spec's examples put a server name first (`ui://weather-server/dashboard-template`),
        // so the authority is the bridge's own name and the path says which desk and which view.
        // Two desks may both declare a "ticket" without colliding.
        Assert.Equal("ui://mcp-bridge/fx-trader/ticket", McpAppsProtocol.ViewUri("fx-trader", "ticket"));
    }

    [Theory]
    [InlineData("fx-trader")]
    [InlineData("FX-Trader")]
    [InlineData("desk/7@x")]
    [InlineData("café")]
    public void A_view_uri_survives_a_standard_uri_parser_and_still_names_its_app(string appId)
    {
        // App ids are app-chosen strings with no pattern of their own. Kept in the AUTHORITY, an id
        // like "FX-Trader" is lowercased by System.Uri and "desk%2F7%40x" makes it throw, so a
        // host or proxy on .NET would read a different (or no) URI than the one we listed. In the
        // path, escaped, both survive. This pins the round trip through the parser a host would
        // use, not just through our own.
        var minted = McpAppsProtocol.ViewUri(appId, "ticket");
        var reparsed = new Uri(minted).AbsoluteUri;

        Assert.True(McpAppsProtocol.TryParseViewUri(reparsed, out var parsedApp, out var parsedName));
        Assert.Equal(appId, parsedApp);
        Assert.Equal("ticket", parsedName);
    }

    [Theory]
    [InlineData("fx://blotter")]
    [InlineData("ui://mcp-bridge/fx-trader")]
    [InlineData("ui://mcp-bridge/fx-trader/ticket/extra")]
    [InlineData("ui://mcp-bridge//ticket")]
    [InlineData("ui://another-server/fx-trader/ticket")]
    public void Only_a_well_formed_view_uri_of_this_bridge_parses(string uri)
    {
        Assert.False(McpAppsProtocol.TryParseViewUri(uri, out _, out _));
    }

    // --- listing and reading -------------------------------------------------------------------

    [Fact]
    public void Every_live_view_is_listed_under_its_minted_uri()
    {
        var catalog = ViewsFor(RegistryWith(Presented(), Presented("fx-sales", "inst-2")));

        var views = catalog.List();

        Assert.Equal(["ui://mcp-bridge/fx-sales/ticket", "ui://mcp-bridge/fx-trader/ticket"], views.Select(v => v.Uri));
        Assert.Equal("FX order ticket", views[0].View.Title);
        Assert.True(catalog.Handles("ui://mcp-bridge/fx-trader/ticket"));
        Assert.False(catalog.Handles("ui://mcp-bridge/fx-trader/nonexistent"));
        Assert.False(catalog.Handles("fx://blotter"));
    }

    [Fact]
    public async Task Reading_a_view_asks_its_app_and_returns_the_html_with_the_declaration_beside_it()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        Envelope? received = null;
        appBus.HandleRequests(ReadTopic, (env, _) =>
        {
            received = env;
            return ValueTask.FromResult<object?>(new ViewContent { Html = "<!DOCTYPE html><html><body>ticket</body></html>" });
        });

        var read = await ViewsFor(RegistryWith(Presented()), bridgeBus).ReadAsync("ui://mcp-bridge/fx-trader/ticket", CancellationToken.None);

        Assert.Equal("ui://mcp-bridge/fx-trader/ticket", read.Uri);
        Assert.Equal("<!DOCTYPE html><html><body>ticket</body></html>", read.Html);
        // The declaration rides along so the surface can stamp `_meta.ui` on the CONTENT, which is
        // where a host looks for the CSP at render time.
        Assert.Equal("ticket", read.View.Name);
        // The app is told which view, by its neutral name, never by the ui:// address.
        Assert.Equal("""{"name":"ticket"}""", received!.Payload.GetRawText());
    }

    [Fact]
    public async Task A_read_of_a_view_no_live_app_declares_fails_fast()
    {
        var error = await Assert.ThrowsAsync<PlatformBusException>(() =>
            ViewsFor(RegistryWith(Presented())).ReadAsync("ui://mcp-bridge/fx-trader/nonexistent", CancellationToken.None));

        Assert.Equal(ErrorCodes.NoHandler, error.Code);
    }

    [Fact]
    public async Task An_app_that_answers_a_read_with_anything_but_html_is_reported_not_passed_through()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        appBus.HandleRequests(ReadTopic, (_, _) => ValueTask.FromResult<object?>(new { text = "not the contract" }));

        // A host renders whatever `text` it is given inside an iframe, so a malformed answer must
        // stop here as an error rather than reach a host as an empty or JSON-shaped "document".
        var error = await Assert.ThrowsAsync<PlatformBusException>(() =>
            ViewsFor(RegistryWith(Presented()), bridgeBus).ReadAsync("ui://mcp-bridge/fx-trader/ticket", CancellationToken.None));

        Assert.Equal(ErrorCodes.HandlerError, error.Code);
        Assert.Contains("html", error.Message);
    }

    // --- how tools present, per client ---------------------------------------------------------

    [Fact]
    public void A_client_that_renders_views_sees_the_link_the_visibility_and_the_app_only_tool()
    {
        var tools = ToolsFor(RegistryWith(Presented())).List(clientRendersViews: true);

        var order = tools.Single(t => t.Name == "create-fx-order");
        Assert.Equal("ui://mcp-bridge/fx-trader/ticket", order.ViewUri);
        Assert.Null(order.Visibility);
        var approve = tools.Single(t => t.Name == "approve-order");
        Assert.Null(approve.ViewUri);
        Assert.Equal([ToolVisibility.App], approve.Visibility!);
    }

    [Fact]
    public void A_client_that_cannot_render_views_sees_plain_tools_and_no_app_only_one()
    {
        var tools = ToolsFor(RegistryWith(Presented())).List(clientRendersViews: false);

        // The spec's own degradation: "If host does not support MCP Apps, tool behaves as standard
        // tool (text-only fallback)". An app-only tool has no text-only form, because its caller is
        // a view that this client will never render. Listed here, it would be handed to the
        // model, which is exactly who "app" visibility excludes.
        Assert.Equal(["create-fx-order", "get-fx-quote"], tools.Select(t => t.Name));
        Assert.All(tools, t => Assert.Null(t.ViewUri));
        Assert.All(tools, t => Assert.Null(t.Visibility));
    }

    [Fact]
    public async Task An_app_only_tool_is_refused_to_a_client_that_cannot_render_views_before_the_app_is_asked()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var invoked = 0;
        appBus.HandleRequests("platform/tools/fx-trader/approve-order", (_, _) =>
        {
            Interlocked.Increment(ref invoked);
            return ValueTask.FromResult<object?>(new { approved = true });
        });

        var outcome = await ToolsFor(RegistryWith(Presented()), bridgeBus).CallAsync(
            "approve-order", Args("""{ "orderId": "ORD-1" }"""), progress: null, NullInteractionGate.Instance,
            CancellationToken.None, clientRendersViews: false);

        // Such a client has no views, so any call it makes is the model's, and the model is the
        // one caller "app" visibility rules out. A host enforces this for the clients that render
        // views; for the ones that do not, the bridge is the only party that can.
        Assert.True(outcome.IsError);
        Assert.Contains("app", outcome.Text);
        Assert.Equal(0, Volatile.Read(ref invoked));
    }

    /// <summary>Records whether the catalog ever tried to ask a human.</summary>
    private sealed class RecordingGate : IInteractionGate
    {
        public int Asked;

        public Task<CandidatePick> PickCandidateAsync(string prompt, IReadOnlyList<InteractionCandidate> candidates, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(CandidatePick.Pick(candidates[0].Id));
        }

        public Task<ConfirmResult> ConfirmAsync(string prompt, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(ConfirmResult.Confirmed);
        }
    }

    [Fact]
    public async Task A_hidden_app_only_tool_is_refused_before_any_ambiguity_is_put_to_anyone()
    {
        // Two desks share an app-only approve button, so the name is ambiguous. For a client that
        // cannot render views the tool is hidden. Asking that client's user which desk should
        // approve, or telling its model to retry with targetAppId, would reveal the tool and ask a
        // question whose only right answer is "neither".
        var gate = new RecordingGate();
        var tools = ToolsFor(RegistryWith(Presented(), Presented("fx-sales", "inst-2")));

        var outcome = await tools.CallAsync(
            "approve-order", Args("""{ "orderId": "ORD-1" }"""), progress: null, gate,
            CancellationToken.None, clientRendersViews: false);

        Assert.True(outcome.IsError);
        Assert.Contains("visibility: app", outcome.Text);
        Assert.DoesNotContain("targetAppId", outcome.Text);
        Assert.Equal(0, gate.Asked);
    }

    [Fact]
    public async Task Visibility_is_judged_on_the_provider_that_would_answer_not_the_one_that_was_listed()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var salesBus = await ConnectAsync(hub, "fx-sales");
        salesBus.HandleRequests("platform/tools/fx-sales/approve-order", (_, _) => ValueTask.FromResult<object?>(new { approved = "sales" }));
        // fx-sales sorts first, so it is the listed primary, and it lets the model call the tool.
        // fx-trader declares the same name app-only. A plain client sees the tool (through its
        // primary), may call fx-sales's, and must still be refused fx-trader's.
        var sales = Presented("fx-sales", "inst-2");
        sales = sales with { Tools = [.. sales.Tools.Select(t => t.Name == "approve-order" ? t with { Visibility = null } : t)] };
        var tools = ToolsFor(RegistryWith(Presented(), sales), bridgeBus);

        Assert.Contains(tools.List(clientRendersViews: false), t => t.Name == "approve-order");
        var allowed = await tools.CallAsync(
            "approve-order", Args("""{ "orderId": "ORD-1", "targetAppId": "fx-sales" }"""), progress: null,
            NullInteractionGate.Instance, CancellationToken.None, clientRendersViews: false);
        var refused = await tools.CallAsync(
            "approve-order", Args("""{ "orderId": "ORD-1", "targetAppId": "fx-trader" }"""), progress: null,
            NullInteractionGate.Instance, CancellationToken.None, clientRendersViews: false);

        Assert.False(allowed.IsError, allowed.Text);
        Assert.True(refused.IsError);
        Assert.Contains("visibility: app", refused.Text);
    }

    [Fact]
    public async Task A_call_from_a_view_passes_the_same_input_validation_as_any_other()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var invoked = 0;
        appBus.HandleRequests("platform/tools/fx-trader/approve-order", (_, _) =>
        {
            Interlocked.Increment(ref invoked);
            return ValueTask.FromResult<object?>(new { approved = true });
        });
        var tools = ToolsFor(RegistryWith(Presented()), bridgeBus);

        // A view's callback reaches the bridge as an ordinary tools/call relayed by the host, so
        // nothing about it is privileged: the registered inputSchema judges it exactly as it
        // judges the model's calls, and a bad one never reaches the desk.
        var rejected = await tools.CallAsync(
            "approve-order", Args("""{ "orderId": 42 }"""), progress: null, NullInteractionGate.Instance,
            CancellationToken.None, clientRendersViews: true);
        var accepted = await tools.CallAsync(
            "approve-order", Args("""{ "orderId": "ORD-1" }"""), progress: null, NullInteractionGate.Instance,
            CancellationToken.None, clientRendersViews: true);

        Assert.True(rejected.IsError);
        Assert.Contains("schema", rejected.Text);
        Assert.False(accepted.IsError);
        Assert.Equal(1, Volatile.Read(ref invoked));
    }

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
}
