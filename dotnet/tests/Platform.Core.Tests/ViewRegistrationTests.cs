using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Platform.Core.Tests;

/// <summary>
/// Views on the neutral registration wire: an app declares a renderable HTML view and the tools
/// that present through it, and the registry decides what is admissible. Two halves, as for every
/// other wire shape here — golden JSON both ways against the TS zod schema
/// (packages/interop/src/protocol/capabilities.ts), and the registry's refusals.
/// </summary>
public class ViewRegistrationTests
{
    private static CapabilityRegistry NewRegistry() => new(NullLogger<CapabilityRegistry>.Instance);

    private static ViewDefinition TicketView(string name = "ticket") => new()
    {
        Name = name,
        Title = "FX order ticket",
        ReadTopic = $"platform/views/fx-trader/{name}/read",
    };

    /// <summary>The fx-trader registration plus one view, with the order tool presenting through it.</summary>
    private static CapabilityRegistration WithView(
        ViewDefinition? view = null,
        string? toolView = "ticket",
        List<string>? visibility = null)
    {
        var baseline = FxTraderRegistration();
        return baseline with
        {
            Views = view is null ? [TicketView()] : [view],
            Tools = [baseline.Tools[0] with { View = toolView, Visibility = visibility }, baseline.Tools[1]],
        };
    }

    // --- the wire, both ways -------------------------------------------------------------------

    [Fact]
    public void Parses_a_ts_registration_carrying_a_view_and_a_tool_that_presents_through_it()
    {
        // Shape @platform/platform emits for an app that declares a view.
        const string wire = """
        {
          "type": "capabilities.register",
          "registration": {
            "appId": "fx-trader",
            "instanceId": "abc-123",
            "tools": [{
              "name": "create-fx-order",
              "description": "Populate the FX order ticket",
              "inputSchema": { "type": "object" },
              "binding": { "type": "intent", "intent": "CreateFxOrder", "contextType": "demo.fx.order" },
              "view": "ticket",
              "visibility": ["model", "app"]
            }],
            "resources": [],
            "views": [{
              "name": "ticket",
              "title": "FX order ticket",
              "description": "Review an order before it is booked.",
              "readTopic": "platform/views/fx-trader/ticket/read",
              "timeoutMs": 4000,
              "csp": {
                "connectDomains": ["https://api.example.com"],
                "resourceDomains": ["https://cdn.example.com"],
                "frameDomains": ["https://player.example.com"],
                "baseUriDomains": ["https://base.example.com"]
              },
              "permissions": ["camera", "clipboardWrite"],
              "prefersBorder": true
            }]
          }
        }
        """;

        var msg = JsonSerializer.Deserialize<RegisterCapabilitiesMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        var view = Assert.Single(msg.Registration.Views);
        Assert.Equal("ticket", view.Name);
        Assert.Equal("platform/views/fx-trader/ticket/read", view.ReadTopic);
        Assert.Equal(4_000, view.TimeoutMs);
        Assert.Equal(["https://api.example.com"], view.Csp!.ConnectDomains!);
        Assert.Equal(["https://cdn.example.com"], view.Csp.ResourceDomains!);
        Assert.Equal(["https://player.example.com"], view.Csp.FrameDomains!);
        Assert.Equal(["https://base.example.com"], view.Csp.BaseUriDomains!);
        Assert.Equal([ViewPermissions.Camera, ViewPermissions.ClipboardWrite], view.Permissions!);
        Assert.True(view.PrefersBorder);
        var tool = Assert.Single(msg.Registration.Tools);
        Assert.Equal("ticket", tool.View);
        Assert.Equal([ToolVisibility.Model, ToolVisibility.App], tool.Visibility!);
    }

    [Fact]
    public void A_view_serializes_to_the_ts_wire_shape_with_absent_options_omitted()
    {
        var json = JsonSerializer.SerializeToElement(TicketView(), PlatformJson.Options);

        // Must satisfy ViewDefinitionSchema: camelCase keys, and nulls omitted rather than written
        // as null — zod's .optional() accepts an absent key, not a null one.
        Assert.Equal("ticket", json.GetProperty("name").GetString());
        Assert.Equal("platform/views/fx-trader/ticket/read", json.GetProperty("readTopic").GetString());
        foreach (var absent in new[] { "description", "timeoutMs", "csp", "permissions", "prefersBorder" })
        {
            Assert.False(json.TryGetProperty(absent, out _), $"{absent} should be omitted when unset");
        }
    }

    [Fact]
    public void A_registration_without_views_parses_to_an_empty_list()
    {
        // Every app written before views existed omits the key, and the kernel forwards those
        // registrations verbatim — absence must mean "none", never a null the registry trips on.
        const string wire = """{ "appId": "a", "instanceId": "i", "tools": [], "resources": [] }""";

        var registration = JsonSerializer.Deserialize<CapabilityRegistration>(wire, PlatformJson.Options);

        Assert.NotNull(registration);
        Assert.Empty(registration.Views);
    }

    [Fact]
    public void The_app_answers_a_view_read_with_its_html()
    {
        const string wire = """{ "html": "<!DOCTYPE html><html><body>ticket</body></html>" }""";

        var content = JsonSerializer.Deserialize<ViewContent>(wire, PlatformJson.Options);

        Assert.Equal("<!DOCTYPE html><html><body>ticket</body></html>", content!.Html);
    }

    [Fact]
    public void A_view_read_request_serializes_to_the_ts_wire_shape()
    {
        var json = JsonSerializer.SerializeToElement(new ViewReadRequest { Name = "ticket" }, PlatformJson.Options);

        // Must satisfy ViewReadRequestSchema: exactly { name }, the only thing the app is told.
        Assert.Equal("""{"name":"ticket"}""", json.GetRawText());
    }

    // --- what the registry admits --------------------------------------------------------------

    [Fact]
    public void A_view_and_a_tool_that_presents_through_it_are_both_admitted()
    {
        var registry = NewRegistry();

        var ack = registry.Register(WithView(visibility: [ToolVisibility.Model, ToolVisibility.App]), "s1");

        Assert.True(ack.Accepted);
        var live = Assert.Single(registry.LiveByApp());
        Assert.Equal("ticket", Assert.Single(live.Views).Name);
        Assert.Equal("ticket", live.Tools.Single(t => t.Name == "create-fx-order").View);
    }

    [Fact]
    public void A_tool_that_names_a_view_its_own_registration_does_not_declare_is_refused()
    {
        var registry = NewRegistry();

        var ack = registry.Register(WithView(toolView: "nonexistent"), "s1");

        // A view is resolved within the app that declared it — the HTML is fetched from THAT
        // app's read topic — so a link to anything else is a tool whose presentation could never
        // be served. Refusing it per tool, in the ack, is what tells the app which one is wrong.
        Assert.False(ack.Accepted);
        var refused = Assert.Single(ack.Tools, t => !t.Accepted);
        Assert.Equal("create-fx-order", refused.Name);
        Assert.Contains("nonexistent", refused.Error);
        Assert.DoesNotContain(Assert.Single(registry.LiveByApp()).Tools, t => t.Name == "create-fx-order");
    }

    public static TheoryData<ViewDefinition, string> InadmissibleViews => new()
    {
        { TicketView() with { Name = "" }, "empty name" },
        { TicketView() with { Name = "has space" }, "name outside the URI-safe pattern" },
        { TicketView() with { Name = "../escape" }, "name that could leave its URI path segment" },
        { TicketView() with { ReadTopic = " " }, "no read topic" },
        { TicketView() with { Permissions = ["camera", "telepathy"] }, "a permission the spec does not define" },
        { TicketView() with { Permissions = ["camera", "camera"] }, "a repeated permission" },
        { TicketView() with { Permissions = [null!] }, "a null permission, which a non-TS app can send" },
        { TicketView() with { Permissions = [] }, "an empty permissions list (omit it to request none)" },
        { TicketView() with { Csp = new ViewCsp { ConnectDomains = [""] } }, "a blank CSP origin" },
    };

    [Theory]
    [MemberData(nameof(InadmissibleViews))]
    public void An_inadmissible_view_is_stripped_and_takes_its_tools_with_it(ViewDefinition view, string why)
    {
        var registry = NewRegistry();

        var ack = registry.Register(WithView(view, toolView: view.Name), "s1");

        Assert.False(ack.Accepted, $"a view with {why} should drag the registration's Accepted flag down");
        var live = Assert.Single(registry.LiveByApp());
        Assert.Empty(live.Views);
        // The tool that presented through it is refused rather than admitted without its view:
        // the app declared a presented tool, and silently publishing a plain one instead would be
        // a different capability from the one it asked for.
        Assert.DoesNotContain(live.Tools, t => t.Name == "create-fx-order");
        Assert.Contains(live.Tools, t => t.Name == "get-fx-quote");
    }

    [Fact]
    public void A_view_whose_name_arrives_as_json_null_is_stripped_rather_than_crashing_the_registration()
    {
        // `required` stops a C# caller omitting the name, not a peer sending `"name": null`, and
        // the registry is the boundary that has to survive whatever the wire carries.
        const string wire = """
            { "appId": "fx-trader", "instanceId": "inst-1", "tools": [], "resources": [],
              "views": [{ "name": null, "readTopic": "platform/views/fx-trader/x/read" }] }
            """;
        var registration = JsonSerializer.Deserialize<CapabilityRegistration>(wire, PlatformJson.Options)!;

        var ack = NewRegistry().Register(registration, "s1");

        Assert.False(ack.Accepted);
    }

    [Fact]
    public void A_second_view_with_the_same_name_is_stripped_and_the_first_kept()
    {
        var registry = NewRegistry();
        var registration = WithView() with
        {
            Views = [TicketView(), TicketView() with { ReadTopic = "platform/views/fx-trader/other/read" }],
        };

        var ack = registry.Register(registration, "s1");

        // One name, one URI: the MCP projection mints `ui://mcp-bridge/{appId}/{name}`, so two views under one
        // name would be one resource answered by whichever won a race.
        Assert.False(ack.Accepted);
        var kept = Assert.Single(Assert.Single(registry.LiveByApp()).Views);
        Assert.Equal("platform/views/fx-trader/ticket/read", kept.ReadTopic);
    }

    public static TheoryData<List<string>, string> InadmissibleVisibility => new()
    {
        { [], "an empty list, which would be a tool nobody may call" },
        { ["model", "user"], "a member the spec does not define" },
        { ["app", "app"], "a repeated member" },
        { [null!], "a null member, which would otherwise read as app-only" },
    };

    [Theory]
    [MemberData(nameof(InadmissibleVisibility))]
    public void An_inadmissible_visibility_refuses_the_tool(List<string> visibility, string why)
    {
        var registry = NewRegistry();

        var ack = registry.Register(WithView(visibility: visibility), "s1");

        Assert.False(ack.Accepted, $"visibility with {why} should be refused");
        Assert.Contains(ack.Tools, t => t.Name == "create-fx-order" && !t.Accepted);
    }

    [Fact]
    public void An_app_only_tool_needs_no_view_of_its_own()
    {
        var registry = NewRegistry();

        // The spec's own pattern: a view's button calls a tool the model never sees. That tool
        // has no presentation of its own — "app" visibility is about who may CALL it, and the
        // caller is whichever view the app rendered.
        var ack = registry.Register(WithView(toolView: null, visibility: [ToolVisibility.App]), "s1");

        Assert.True(ack.Accepted);
        var tool = Assert.Single(registry.LiveByApp()).Tools.Single(t => t.Name == "create-fx-order");
        Assert.Null(tool.View);
        Assert.Equal([ToolVisibility.App], tool.Visibility!);
    }

    [Fact]
    public void Changing_only_a_view_is_a_change_to_the_surface()
    {
        var registry = NewRegistry();
        var changes = 0;
        registry.Changed += _ => changes++;
        registry.Register(WithView(), "s1");

        registry.Register(WithView(TicketView() with { Title = "Renamed ticket" }), "s1");

        // A client that cached the view's resource listing must hear about this, so the
        // idempotent-reregistration check has to see views — it compares the wire encoding, which
        // is exactly why a field missing from serialization would be a silent staleness bug.
        Assert.Equal(2, changes);
    }
}
