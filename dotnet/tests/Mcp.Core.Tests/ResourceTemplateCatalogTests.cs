using System.Text.Json;
using Mcp.Core.Bridge;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Mcp.Core.Tests;

public class ResourceTemplateCatalogTests
{
    private static readonly BridgeOptions Options = new() { SnapshotTimeoutMs = 500 };

    private static ResourceTemplateCatalog CatalogFor(CapabilityRegistry registry, BusConnection bus) =>
        new(registry, new DirectInvocationDispatcher(bus), Options, NullLogger<ResourceTemplateCatalog>.Instance);

    [Fact]
    public void Lists_registered_templates_with_their_metadata()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistrationWithTemplate(), "s1");
        // No bus needed for List(): templates are registration metadata, not an invocation.
        var catalog = new ResourceTemplateCatalog(
            registry, new DirectInvocationDispatcher(null!), Options, NullLogger<ResourceTemplateCatalog>.Instance);

        var template = Assert.Single(catalog.List());
        Assert.Equal("fx://orders/{orderId}", template.UriTemplate);
        Assert.Equal("FX order", template.Name);
        Assert.Equal("application/json", template.MimeType);
    }

    [Fact]
    public async Task Reading_an_expansion_routes_to_the_app_and_returns_the_detail()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistrationWithTemplate(), "s1");

        Envelope? received = null;
        appBus.HandleRequests("platform/templates/fx-trader/FX order/read", (env, _) =>
        {
            received = env;
            return ValueTask.FromResult<object?>(new { orderId = "ORD-123", status = "FILLED", rate = 1.2345 });
        });

        var read = await CatalogFor(registry, bridgeBus).ReadAsync("fx://orders/ORD-123", CancellationToken.None);

        Assert.Equal("fx://orders/ORD-123", read.Uri);
        Assert.Contains("FILLED", read.Text);
        Assert.False(read.FromCache);
        // The read carried the concrete URI and the extracted template variable to the app.
        Assert.Equal("fx://orders/ORD-123", received!.Payload.GetProperty("uri").GetString());
        Assert.Equal("ORD-123", received.Payload.GetProperty("variables").GetProperty("orderId").GetString());
    }

    [Fact]
    public async Task Reading_an_offline_templates_expansion_fails_fast()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        // Nobody registered the template (provider offline) — no match, clean error, no hang.

        var ex = await Assert.ThrowsAsync<PlatformBusException>(() =>
            CatalogFor(registry, bridgeBus).ReadAsync("fx://orders/ORD-1", CancellationToken.None));
        Assert.Equal(ErrorCodes.NoHandler, ex.Code);
        Assert.False(CatalogFor(registry, bridgeBus).Handles("fx://orders/ORD-1"));
    }

    [Fact]
    public async Task Completing_a_variable_answers_live_from_the_app()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistrationWithTemplate(), "s1");

        appBus.HandleRequests("platform/templates/fx-trader/FX order/complete/orderId", (env, _) =>
        {
            var value = env.Payload.GetProperty("value").GetString();
            // Simulate a live blotter filtered by the client's prefix.
            var ids = new[] { "ORD-1", "ORD-2", "ORD-17" }.Where(id => id.StartsWith(value!, StringComparison.OrdinalIgnoreCase));
            return ValueTask.FromResult<object?>(new { values = ids });
        });

        var outcome = await CatalogFor(registry, bridgeBus).CompleteAsync(
            "fx://orders/{orderId}", "orderId", "ORD-1", CancellationToken.None);

        Assert.Equal(["ORD-1", "ORD-17"], outcome.Values);
        Assert.Equal(2, outcome.Total);
        Assert.False(outcome.HasMore);
    }

    [Fact]
    public async Task Completions_are_capped_at_100_with_hasMore_and_the_true_total()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistrationWithTemplate(), "s1");

        // The app has 150 matching orders — more than the MCP cap of 100.
        appBus.HandleRequests("platform/templates/fx-trader/FX order/complete/orderId", (_, _) =>
            ValueTask.FromResult<object?>(new { values = Enumerable.Range(0, 150).Select(i => $"ORD-{i}") }));

        var outcome = await CatalogFor(registry, bridgeBus).CompleteAsync(
            "fx://orders/{orderId}", "orderId", "ORD", CancellationToken.None);

        Assert.Equal(ResourceTemplateCatalog.MaxCompletionValues, outcome.Values.Count);
        Assert.Equal(150, outcome.Total);
        Assert.True(outcome.HasMore);
    }

    [Fact]
    public async Task Completing_an_unknown_variable_yields_an_empty_completion_without_dispatch()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistrationWithTemplate(), "s1");

        // No completion provider is registered for 'currency', so the catalog answers empty
        // — spec-correct (no suggestions), not an error — and never touches the bus.
        var outcome = await CatalogFor(registry, bridgeBus).CompleteAsync(
            "fx://orders/{orderId}", "currency", "US", CancellationToken.None);

        Assert.Empty(outcome.Values);
        Assert.Equal(0, outcome.Total);
        Assert.False(outcome.HasMore);
    }

    [Fact]
    public async Task An_offline_completion_provider_degrades_to_no_suggestions_not_an_error()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        // Template registered but no app is listening on the completion topic → request times
        // out. Completion is best-effort UX, so this must be an empty completion, not a throw.
        registry.Register(FxTraderRegistrationWithTemplate(), "s1");

        var outcome = await CatalogFor(registry, bridgeBus).CompleteAsync(
            "fx://orders/{orderId}", "orderId", "ORD", CancellationToken.None);

        Assert.Empty(outcome.Values);
    }
}
