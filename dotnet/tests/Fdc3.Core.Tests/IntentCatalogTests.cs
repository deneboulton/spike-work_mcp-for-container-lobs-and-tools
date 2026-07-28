using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Fdc3.Core.Tests;

/// <summary>
/// IntentCatalog is the FDC3 projection over the real neutral machinery, so these tests wire
/// the REAL <see cref="ProviderResolver"/> over a real <see cref="CapabilityRegistry"/> +
/// <see cref="LaunchDirectory"/> and fake only the one seam that would touch the bus
/// (<see cref="IInvocationDispatcher"/>). That is the point of the projection: the routing rules
/// under test are the same ones the MCP surface uses, not a parallel reimplementation.
/// </summary>
public sealed class IntentCatalogTests
{
    private const string Intent = "CreateFxOrder";
    private const string ContextType = "fdc3.fx.order";
    private const string Capability = "create-fx-order";

    /// <summary>A dispatcher that returns a preset result, or throws a preset platform error.</summary>
    private sealed class FakeDispatcher : IInvocationDispatcher
    {
        public JsonElement Result { get; init; } = JsonDocument.Parse("""{"type":"fdc3.fx.orderStatus","status":"QUOTED"}""").RootElement;
        public PlatformBusException? Throws { get; init; }
        public ResolvedInvocation? LastInvocation { get; private set; }

        public Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct)
        {
            LastInvocation = invocation;
            return Throws is not null ? Task.FromException<JsonElement>(Throws) : Task.FromResult(Result);
        }
    }

    private static CapabilityRegistration Registration(string appId, string instanceId) => new()
    {
        AppId = appId,
        InstanceId = instanceId,
        AppTitle = $"{appId} desk",
        Tools =
        [
            new ToolDefinition
            {
                Name = Capability,
                Title = "Create FX order",
                Description = "Raises an FX order ticket.",
                // Describes the argument BODY only — no `type`. `type` is stamped from the
                // binding by the dispatcher on both planes, so it is never an argument, exactly
                // as a real MCP intent-tool inputSchema is written.
                InputSchema = JsonDocument.Parse(
                    """{"type":"object","properties":{"symbol":{"type":"string"}},"required":["symbol"]}""").RootElement,
                Binding = new ToolBinding { Type = "intent", Intent = Intent, ContextType = ContextType },
            },
        ],
    };

    private static (IntentCatalog Catalog, CapabilityRegistry Registry, LaunchDirectory Launch, FakeDispatcher Dispatcher) Build(
        FakeDispatcher? dispatcher = null)
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launch = new LaunchDirectory();
        var options = new BridgeOptions();
        var resolver = new ProviderResolver(registry, launch, options);
        var disp = dispatcher ?? new FakeDispatcher();
        var catalog = new IntentCatalog(resolver, disp, new Fdc3BridgeOptions(), NullLogger<IntentCatalog>.Instance);
        return (catalog, registry, launch, disp);
    }

    private static JsonElement Context(string type = ContextType, string symbol = "EURUSD") =>
        JsonDocument.Parse($$"""{"type":"{{type}}","symbol":"{{symbol}}"}""").RootElement;

    // --- findIntent ----------------------------------------------------------

    [Fact]
    public void FindIntent_returns_live_provider_with_instance_and_container_agent()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        var appIntent = catalog.FindIntent(Intent, Context(), resultType: null);

        Assert.NotNull(appIntent);
        Assert.Equal(Intent, appIntent!.Intent.Name);
        var app = Assert.Single(appIntent.Apps);
        Assert.Equal("fx-trader", app.AppId);
        Assert.Equal("inst-1", app.InstanceId);
        Assert.Equal("openfin-container", app.DesktopAgent);
        // resultType is the type of output an intent RETURNS (api.schema.json). A registration
        // declares its input context type and nothing about its output, so the honest answer is
        // silence — the field is nullable exactly so an agent that cannot know can say nothing.
        // It used to carry the input context type, which claimed a desk returns what it consumes.
        Assert.Null(app.ResultType);
    }

    [Fact]
    public void A_resultType_filter_matches_nothing_rather_than_claiming_support_we_cannot_verify()
    {
        // "An optional input context object and/or `resultType` argument may be specified, which
        // the resolver MUST use to filter the returned applications such that each supports the
        // specified input and result types" (spec/fdc3/v2.2.3/…/api/ref/DesktopAgent.md). We hold
        // no declared output type for any app, so returning candidates for a resultType query
        // would break that MUST in the direction that hurts: a caller who asked for a chart back
        // and got an app that never returns one. None is incomplete; wrong is worse.
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        Assert.Null(catalog.FindIntent(Intent, Context(), resultType: "fdc3.chart"));
        Assert.Empty(catalog.FindIntentsByContext(Context(), resultType: "fdc3.chart"));

        // …and the same queries without a resultType still resolve normally.
        Assert.NotNull(catalog.FindIntent(Intent, Context(), resultType: null));
        Assert.NotEmpty(catalog.FindIntentsByContext(Context(), resultType: null));
    }

    [Fact]
    public void FindIntent_includes_launchable_latents_without_an_instance()
    {
        var (catalog, registry, launch, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");
        launch.Set([new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = [Intent] }]);

        var apps = catalog.FindIntent(Intent, context: null, resultType: null)!.Apps;

        var sales = Assert.Single(apps, a => a.AppId == "fx-sales");
        Assert.Null(sales.InstanceId); // latent: not running
        Assert.Equal("openfin-container", sales.DesktopAgent);
    }

    [Fact]
    public void FindIntent_returns_null_when_no_app_registers_the_intent()
    {
        var (catalog, _, _, _) = Build();
        Assert.Null(catalog.FindIntent("NoSuchIntent", context: null, resultType: null));
    }

    [Fact]
    public void FindIntent_filters_by_context_type_when_a_context_is_given()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        Assert.NotNull(catalog.FindIntent(Intent, Context(type: ContextType), resultType: null));
        Assert.Null(catalog.FindIntent(Intent, Context(type: "fdc3.instrument"), resultType: null));
    }

    [Fact]
    public void FindIntentsByContext_groups_apps_by_intent_for_the_context_type()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");
        registry.Register(Registration("fx-sales", "inst-2"), "sess-2");

        var appIntents = catalog.FindIntentsByContext(Context(), resultType: null);

        var appIntent = Assert.Single(appIntents);
        Assert.Equal(Intent, appIntent.Intent.Name);
        Assert.Equal(2, appIntent.Apps.Count);
    }

    // --- raiseIntent ---------------------------------------------------------

    [Fact]
    public async Task RaiseAsync_live_provider_answers_early_resolution_then_result()
    {
        var (catalog, registry, _, disp) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        var outcome = await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None);

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(outcome);
        Assert.NotNull(accepted.EarlyResolution); // live provider → instance known now
        Assert.Equal("inst-1", accepted.EarlyResolution!.Source.InstanceId);
        Assert.Equal("openfin-container", accepted.EarlyResolution.Source.DesktopAgent);

        var result = await accepted.Result;
        Assert.NotNull(result.Result.Context);
        Assert.Equal("QUOTED", result.Result.Context!.Value.GetProperty("status").GetString());
        // The FDC3 context reached the dispatcher as the invocation arguments — with `type`
        // stripped, byte-identical to what an MCP tools/call would produce (the dispatcher
        // re-stamps the type from the binding).
        Assert.Equal("EURUSD", disp.LastInvocation!.Arguments.GetProperty("symbol").GetString());
        Assert.False(disp.LastInvocation.Arguments.TryGetProperty("type", out _));
    }

    [Fact]
    public async Task RaiseAsync_rejects_a_context_without_a_type()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");
        var noType = JsonDocument.Parse("""{"symbol":"EURUSD"}""").RootElement;

        var outcome = await catalog.RaiseAsync(Intent, noType, new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None);

        var failed = Assert.IsType<RaiseOutcome.Failed>(outcome);
        Assert.Equal(ResolveError.MalformedContext, failed.Fdc3Error);
    }

    [Fact]
    public async Task RaiseAsync_maps_unknown_intent_to_NoAppsFound()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        var outcome = await catalog.RaiseAsync("NoSuchIntent", Context(), new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None);

        Assert.Equal(ResolveError.NoAppsFound, Assert.IsType<RaiseOutcome.Failed>(outcome).Fdc3Error);
    }

    [Fact]
    public async Task RaiseAsync_maps_a_target_that_does_not_resolve_the_intent_to_TargetAppUnavailable()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        var outcome = await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "not-a-desk" }, CancellationToken.None);

        Assert.Equal(ResolveError.TargetAppUnavailable, Assert.IsType<RaiseOutcome.Failed>(outcome).Fdc3Error);
    }

    [Fact]
    public async Task RaiseAsync_maps_a_schema_failure_to_MalformedContext()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");
        // Has a `type` (passes the structural gate) but omits the schema-required `symbol`.
        var badArgs = JsonDocument.Parse($$"""{"type":"{{ContextType}}"}""").RootElement;

        var outcome = await catalog.RaiseAsync(Intent, badArgs, new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None);

        Assert.Equal(ResolveError.MalformedContext, Assert.IsType<RaiseOutcome.Failed>(outcome).Fdc3Error);
    }

    [Fact]
    public async Task RaiseAsync_maps_a_handler_error_to_IntentHandlerRejected_in_the_result_phase()
    {
        var throwing = new FakeDispatcher { Throws = new PlatformBusException(ErrorCodes.HandlerError, "desk rejected") };
        var (catalog, registry, _, _) = Build(throwing);
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        var outcome = await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None);
        var accepted = Assert.IsType<RaiseOutcome.Accepted>(outcome);
        Assert.NotNull(accepted.EarlyResolution); // resolution still happens; the handler fails after

        var ex = await Assert.ThrowsAsync<Fdc3IntentException>(async () => await accepted.Result);
        Assert.Equal(ResultError.IntentHandlerRejected, ex.Fdc3Error);
    }

    [Fact]
    public async Task RaiseAsync_void_result_when_the_handler_returns_a_non_object()
    {
        var voidDisp = new FakeDispatcher { Result = JsonDocument.Parse("null").RootElement };
        var (catalog, registry, _, _) = Build(voidDisp);
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None));
        var result = await accepted.Result;
        Assert.Null(result.Result.Context); // the void arm
    }
}
