using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Platform.Core.Tests;

public class CapabilityRegistryTests
{
    private static CapabilityRegistry NewRegistry(FakeTimeProvider? time = null) =>
        new(NullLogger<CapabilityRegistry>.Instance, time);

    [Fact]
    public void Accepts_a_valid_registration_and_reports_per_item_results()
    {
        var registry = NewRegistry();
        var ack = registry.Register(FxTraderRegistration(), "session-1");

        Assert.True(ack.Accepted);
        Assert.Equal(2, ack.Tools.Count);
        Assert.All(ack.Tools, r => Assert.True(r.Accepted));
        Assert.Single(ack.Resources);
        Assert.Single(registry.LiveByApp());
    }

    [Fact]
    public void Stores_resource_templates_and_strips_an_invalid_one()
    {
        var registry = NewRegistry();
        var registration = FxTraderRegistrationWithTemplate() with
        {
            ResourceTemplates =
            [
                TraderOrderTemplate(),
                // A template with no {variable} placeholder is not a template — it must be rejected.
                TraderOrderTemplate() with { UriTemplate = "fx://orders", Name = "bad" },
            ],
        };

        var ack = registry.Register(registration, "s1");

        // A stripped template drags Accepted down like any other rejected item…
        Assert.False(ack.Accepted);
        // …but the valid one is stored on the live registration for the catalog to surface.
        var stored = Assert.Single(registry.LiveByApp());
        var template = Assert.Single(stored.ResourceTemplates);
        Assert.Equal("fx://orders/{orderId}", template.UriTemplate);
    }

    [Fact]
    public void Raises_granular_lifecycle_events_for_register_unregister_and_evict()
    {
        var time = new FakeTimeProvider();
        var registry = NewRegistry(time);
        var events = new List<RegistryLifecycleEvent>();
        registry.Lifecycle += events.Add;

        registry.Register(FxTraderRegistration("inst-1"), "s1");
        registry.Register(FxTraderRegistration("inst-1"), "s1"); // idempotent no-op → no event
        registry.Unregister("fx-trader", "inst-1");

        registry.Register(FxTraderRegistration("inst-2"), "s1");
        time.Advance(TimeSpan.FromMinutes(1));
        registry.Sweep(TimeSpan.FromSeconds(10));

        Assert.Equal(
            [
                RegistryLifecycleKind.Registered,
                RegistryLifecycleKind.Unregistered,
                RegistryLifecycleKind.Registered,
                RegistryLifecycleKind.Evicted,
            ],
            events.Select(e => e.Kind));
        // The register event carries the accepted counts the log narration reports.
        var registered = events[0];
        Assert.Equal("fx-trader", registered.AppId);
        Assert.Equal(2, registered.ToolCount);
        Assert.Equal(1, registered.ResourceCount);
    }

    [Fact]
    public void Rejects_invalid_items_but_keeps_the_valid_ones()
    {
        var registry = NewRegistry();
        var registration = FxTraderRegistration() with
        {
            Tools =
            [
                FxTraderRegistration().Tools[0],
                new ToolDefinition
                {
                    Name = "bad name with spaces",
                    Description = "x",
                    InputSchema = JsonOf("""{ "type": "object" }"""),
                    Binding = new ToolBinding { Type = "request", Topic = "t" },
                },
                new ToolDefinition
                {
                    Name = "no-object-schema",
                    Description = "x",
                    InputSchema = JsonOf("""{ "type": "string" }"""),
                    Binding = new ToolBinding { Type = "request", Topic = "t" },
                },
                new ToolDefinition
                {
                    Name = "intent-without-name",
                    Description = "x",
                    InputSchema = JsonOf("""{ "type": "object" }"""),
                    Binding = new ToolBinding { Type = "intent", ContextType = "demo.x" },
                },
            ],
        };

        var ack = registry.Register(registration, "session-1");

        Assert.False(ack.Accepted);
        Assert.Equal([true, false, false, false], ack.Tools.Select(r => r.Accepted));
        var live = Assert.Single(registry.LiveByApp());
        Assert.Single(live.Tools); // only the valid tool survived
    }

    [Theory]
    [InlineData("channel")]
    [InlineData("channel<fdc3.instrument>")]
    public void An_intent_binding_declaring_a_channel_result_type_is_refused(string resultType)
    {
        // FDC3 spells a channel result "channel" or "channel<contextType>"
        // (spec/fdc3/v2.2.3/website/docs/api/spec.md). The Channel arm of IntentResult is
        // unimplemented here — a handler returns a context or nothing — so the declaration is
        // refused at registration rather than accepted and silently unmatchable, which would
        // leave a desk believing it is discoverable when nothing can ever match it.
        var registry = NewRegistry();
        var registration = FxTraderRegistration() with
        {
            Tools =
            [
                new ToolDefinition
                {
                    Name = "stream-quotes",
                    Description = "x",
                    InputSchema = JsonOf("""{ "type": "object" }"""),
                    Binding = new ToolBinding { Type = "intent", Intent = "QuoteStream", ContextType = "demo.x", ResultType = resultType },
                },
            ],
        };

        var ack = registry.Register(registration, "session-1");

        Assert.False(ack.Accepted);
        Assert.False(Assert.Single(ack.Tools).Accepted);
        Assert.Contains("channel result types are not supported", Assert.Single(ack.Tools).Error);
        Assert.Empty(Assert.Single(registry.LiveByApp()).Tools);
    }

    [Fact]
    public void An_intent_binding_may_declare_a_context_type_name_as_its_result_type()
    {
        var registry = NewRegistry();
        var registration = FxTraderRegistration() with
        {
            Tools =
            [
                new ToolDefinition
                {
                    Name = "create-fx-order",
                    Description = "x",
                    InputSchema = JsonOf("""{ "type": "object" }"""),
                    Binding = new ToolBinding
                    {
                        Type = "intent",
                        Intent = "CreateFxOrder",
                        ContextType = "demo.fx.order",
                        ResultType = "demo.fx.orderAck",
                    },
                },
            ],
        };

        var ack = registry.Register(registration, "session-1");

        Assert.True(ack.Accepted);
        Assert.Equal("demo.fx.orderAck", Assert.Single(Assert.Single(registry.LiveByApp()).Tools).Binding.ResultType);
    }

    [Fact]
    public void Registration_is_idempotent_per_instance()
    {
        var registry = NewRegistry();
        registry.Register(FxTraderRegistration(), "session-1");
        registry.Register(FxTraderRegistration(), "session-1");

        Assert.Single(registry.LiveByApp());
    }

    [Fact]
    public void Identical_reregistration_does_not_raise_changed_but_a_real_change_does()
    {
        var registry = NewRegistry();
        var registration = FxTraderRegistration();
        registry.Register(registration, "session-1");

        var changes = 0;
        registry.Changed += _ => changes++;

        // Apps re-send their set on every reconnect/hello: must be notification-silent.
        registry.Register(FxTraderRegistration(), "session-1");
        registry.Register(FxTraderRegistration(), "session-1");
        Assert.Equal(0, changes);

        // A genuinely reduced set (ad-hoc deregistration) must notify.
        registry.Register(registration with { Tools = [registration.Tools[0]] }, "session-1");
        Assert.Equal(1, changes);
        Assert.Single(registry.LiveByApp()[0].Tools);
    }

    [Fact]
    public void Sweep_evicts_instances_that_stopped_heartbeating()
    {
        var time = new FakeTimeProvider();
        var registry = NewRegistry(time);
        registry.Register(FxTraderRegistration("inst-1"), "session-1");

        var changes = 0;
        registry.Changed += _ => changes++;

        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(registry.Heartbeat("fx-trader", "inst-1"));
        Assert.Equal(0, registry.Sweep(TimeSpan.FromSeconds(15)));

        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(1, registry.Sweep(TimeSpan.FromSeconds(15)));
        Assert.Empty(registry.LiveByApp());
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Heartbeat_from_unknown_instance_is_rejected()
    {
        var registry = NewRegistry();
        Assert.False(registry.Heartbeat("fx-trader", "never-registered"));
    }

    [Fact]
    public void Newest_instance_wins_when_an_app_restarts()
    {
        var time = new FakeTimeProvider();
        var registry = NewRegistry(time);
        registry.Register(FxTraderRegistration("old-instance"), "session-1");
        time.Advance(TimeSpan.FromSeconds(1));
        var updated = FxTraderRegistration("new-instance") with { AppTitle = "FX Trader v2" };
        registry.Register(updated, "session-1");

        var live = Assert.Single(registry.LiveByApp());
        Assert.Equal("new-instance", live.InstanceId);
        Assert.Equal("FX Trader v2", live.AppTitle);
    }

    [Fact]
    public void Unregister_removes_the_instance_and_raises_changed()
    {
        var registry = NewRegistry();
        registry.Register(FxTraderRegistration("inst-1"), "session-1");
        var changes = 0;
        registry.Changed += _ => changes++;

        registry.Unregister("fx-trader", "inst-1");

        Assert.Empty(registry.LiveByApp());
        Assert.Equal(1, changes);
    }
}
