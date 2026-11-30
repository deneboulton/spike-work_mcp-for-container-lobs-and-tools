using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
        /// <summary>Runs inside the dispatch — stands in for a launch landing (the app registering) mid-call.</summary>
        public Action? OnDispatch { get; set; }

        public Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct)
        {
            LastInvocation = invocation;
            OnDispatch?.Invoke();
            return Throws is not null ? Task.FromException<JsonElement>(Throws) : Task.FromResult(Result);
        }
    }

    private const string ResultType = "fdc3.fx.orderAck";

    private static CapabilityRegistration Registration(string appId, string instanceId, string? resultType = null) => new()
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
                // `resultType` defaults to null, so every test that does not care declares no
                // output type — which is also the state that must NOT match a result-typed query.
                Binding = new ToolBinding { Type = "intent", Intent = Intent, ContextType = ContextType, ResultType = resultType },
            },
        ],
    };

    /// <summary>A registration whose binding declares a CHANNEL result over an app-hosted channel.</summary>
    private static CapabilityRegistration ChannelRegistration(string appId, string instanceId, string resultType)
    {
        var baseline = Registration(appId, instanceId, resultType);
        return baseline with
        {
            Tools = [baseline.Tools[0] with
            {
                Binding = baseline.Tools[0].Binding with { ResultChannelId = $"{appId}.stream" },
            }],
        };
    }

    /// <summary>Records the calls a raise makes onto the result-channel plane, and mints a fixed id.</summary>
    private sealed class FakeResultChannels : IResultChannelRegistry
    {
        public readonly List<(string AppId, string InstanceId, string BusChannelId, string? ContextType)> Minted = [];

        public MintedResultChannel MintForContainerApp(string appId, string instanceId, string busChannelId, string? contextType)
        {
            Minted.Add((appId, instanceId, busChannelId, contextType));
            return new MintedResultChannel(
                Fdc3Channel.PrivateChannel("pc-test"),
                new ResultChannelKey(TestOptions.Default.ContainerAgentName, "pc-test"));
        }

        public ResultChannelKey RecordAgentCreated(string channelId, string creatorAgent, AppIdentifier? creatorApp = null) => new(creatorAgent, channelId);
        public void BindHolder(ResultChannelKey key, AgentSession holder, AppIdentifier? holderApp) { }
        public void BindContainerHolder(ResultChannelKey key, AppIdentifier? holderApp) { }
        public RemoteChannelEventAck RouteFromContainer(RemoteChannelEventRequest request) => RemoteChannelEventAck.Ok();
        public bool Route(AgentSession from, BridgingFrame frame) => false;
        public void DropSession(AgentSession session) { }
        public void Dispose() { }
    }

    private static (IntentCatalog Catalog, CapabilityRegistry Registry, LaunchDirectory Launch, FakeDispatcher Dispatcher) Build(
        FakeDispatcher? dispatcher = null,
        IResultChannelRegistry? resultChannels = null,
        TimeProvider? time = null)
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launch = new LaunchDirectory();
        var options = new BridgeOptions();
        var resolver = new ProviderResolver(registry, launch, options);
        var disp = dispatcher ?? new FakeDispatcher();
        var catalog = new IntentCatalog(resolver, disp, Contexts.Standard, new Fdc3BridgeOptions(), NullLogger<IntentCatalog>.Instance, resultChannels, time);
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
        // resultType is the type of output an intent RETURNS (api.schema.json). This
        // registration declared none, and the field is nullable exactly so an agent that cannot
        // know says nothing rather than echoing the input context type back as if it were the
        // output.
        Assert.Null(app.ResultType);
    }

    [Fact]
    public void A_declared_result_type_is_surfaced_on_AppMetadata()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1", ResultType), "sess-1");

        var app = Assert.Single(catalog.FindIntent(Intent, Context(), resultType: null)!.Apps);

        // "The type of output returned for any intent specified during resolution"
        // (spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/api/api.schema.json) — the binding's
        // OWN declaration, never its input context type.
        Assert.Equal(ResultType, app.ResultType);
        Assert.NotEqual(ContextType, app.ResultType);
    }

    [Fact]
    public void A_result_typed_query_matches_the_apps_that_declared_that_exact_type()
    {
        // "An optional input context object and/or `resultType` argument may be specified, which
        // the resolver MUST use to filter the returned applications such that each supports the
        // specified input and result types" (spec/fdc3/v2.2.3/…/api/ref/DesktopAgent.md), and the
        // conformance suite pins the comparison to an exact type name (…/api/conformance/
        // Intents-Tests.md: findIntent("cTestingIntent", testContextX, "testContextZ") returns
        // only the app registered `cTestingIntent(testContextX) => testContextZ`).
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1", ResultType), "sess-1");

        var matched = catalog.FindIntent(Intent, Context(), resultType: ResultType);
        Assert.Equal("fx-trader", Assert.Single(matched!.Apps).AppId);
        Assert.Equal("fx-trader", Assert.Single(Assert.Single(catalog.FindIntentsByContext(Context(), ResultType)).Apps).AppId);

        // A different type is a different claim: no partial or prefix credit.
        Assert.Null(catalog.FindIntent(Intent, Context(), resultType: "fdc3.chart"));
        Assert.Empty(catalog.FindIntentsByContext(Context(), resultType: "fdc3.chart"));
    }

    [Fact]
    public void An_app_that_declared_no_result_type_is_excluded_from_a_result_typed_query()
    {
        // The conservative half of the MUST, and the whole reason declaring the field is worth an
        // app team's time. Silence means "we do not know what this returns"; reading it as
        // "matches anything" would hand a caller who asked for a chart back an app that may never
        // produce one. The spec's own conformance table says the same — its app G, registered
        // with no result type, is excluded from every result-typed search of the intent it shares.
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1", ResultType), "sess-1");
        registry.Register(Registration("fx-sales", "inst-2", resultType: null), "sess-2");

        var declared = catalog.FindIntent(Intent, Context(), resultType: ResultType);
        Assert.Equal("fx-trader", Assert.Single(declared!.Apps).AppId);

        // An UNFILTERED query still returns both — the exclusion is the filter's, not the
        // registry's, and an app without a declared result type stays fully discoverable
        // everywhere a result type was not asked for.
        Assert.Equal(2, catalog.FindIntent(Intent, Context(), resultType: null)!.Apps.Count);
        Assert.Equal(2, Assert.Single(catalog.FindIntentsByContext(Context(), resultType: null)).Apps.Count);
    }

    [Fact]
    public void A_launchable_latent_is_excluded_from_a_result_typed_query()
    {
        // A latent is a directory entry, not a registration: it has no binding, so it can declare
        // no result type and is excluded for the same reason an undeclared running app is.
        // Result-typed discovery therefore sees only what is running — worth knowing, and the
        // honest consequence of not inventing claims on a cold app's behalf.
        var (catalog, registry, launch, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1", ResultType), "sess-1");
        launch.Set([new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = [Intent] }]);

        Assert.Equal(2, catalog.FindIntent(Intent, context: null, resultType: null)!.Apps.Count);
        var app = Assert.Single(catalog.FindIntent(Intent, context: null, resultType: ResultType)!.Apps);
        Assert.Equal("fx-trader", app.AppId);
    }

    [Fact]
    public void A_channel_request_widens_onto_typed_channel_declarations()
    {
        // The spec's one non-exact filter rule: "If intent resolution to an app returning a channel
        // is requested without a specified context type, the desktop agent MUST include both apps
        // that are registered as returning a channel and those registered as returning a channel
        // with a specific type in the response" (api/ref/DesktopAgent.md).
        //
        // The conformance suite pins it against two apps sharing one intent
        // (api/conformance/Intents-Tests.md): E is registered `=> channel`, F is registered
        // `=> channel<testContextZ>`. `2.0-FindIntentAppDByResultChannel1` — findIntent(…,
        // "channel") — returns E AND F.
        var (catalog, registry, _, _) = Build();
        registry.Register(ChannelRegistration("app-e", "inst-e", "channel"), "sess-1");
        registry.Register(ChannelRegistration("app-f", "inst-f", "channel<testContextZ>"), "sess-2");
        registry.Register(Registration("app-g", "inst-g", resultType: null), "sess-3");
        registry.Register(Registration("app-h", "inst-h", ResultType), "sess-4");

        var widened = catalog.FindIntent(Intent, Context(), resultType: "channel")!;

        Assert.Equal(["app-e", "app-f"], widened.Apps.Select(a => a.AppId).Order());
    }

    [Fact]
    public void A_typed_channel_request_stays_exact_and_does_not_narrow_onto_a_bare_declaration()
    {
        // `2.0-FindIntentAppDByResultChannel2` — findIntent(…, "channel<testContextZ>") — returns F
        // ALONE. The widening is one-way for a reason worth stating: an app that promised only "a
        // channel" has not promised one carrying testContextZ, so matching it here would hand a
        // caller a stream of the wrong type, which is the failure the MUST exists to prevent.
        var (catalog, registry, _, _) = Build();
        registry.Register(ChannelRegistration("app-e", "inst-e", "channel"), "sess-1");
        registry.Register(ChannelRegistration("app-f", "inst-f", "channel<testContextZ>"), "sess-2");

        var exact = catalog.FindIntent(Intent, Context(), resultType: "channel<testContextZ>")!;

        Assert.Equal("app-f", Assert.Single(exact.Apps).AppId);
        // …and a channel declaration is not a value declaration: nothing crosses the line either way.
        Assert.Null(catalog.FindIntent(Intent, Context(), resultType: "testContextZ"));
        Assert.Null(catalog.FindIntent(Intent, Context(), resultType: "channel<somethingElse>"));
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

    /// <summary>
    /// GATE 1 — the standard context schemas, applied to a raise at a CONTAINER app as well as to
    /// one leaving for an agent. Consistency is the argument (a context is malformed or it is not,
    /// whoever is being raised at), and it costs the container's own desks nothing: they trade in
    /// `demo.*` and `gallery.*` types, which have no standard schema and degrade to the base one —
    /// which every test in this class is already sending and passing.
    /// </summary>
    [Fact]
    public async Task RaiseAsync_refuses_a_standard_context_that_breaks_its_own_schema()
    {
        var (catalog, registry, _, dispatcher) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");

        // `fdc3.instrument` is a standard type and instrument.schema.json requires `id`. The
        // registered inputSchema would have accepted this shape — it only asks for `symbol` —
        // so nothing but the standard-context gate can refuse it.
        var notAnInstrument = JsonDocument.Parse("""{"type":"fdc3.instrument","symbol":"EURUSD","ticker":"MSFT"}""").RootElement;

        var outcome = await catalog.RaiseAsync(Intent, notAnInstrument, new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None);

        var failed = Assert.IsType<RaiseOutcome.Failed>(outcome);
        Assert.Equal(ResolveError.MalformedContext, failed.Fdc3Error);
        // The detail names the standard schema, not the app — that is what tells gate 1's refusal
        // apart from gate 2's in a log, since the spec gives both the same error literal.
        Assert.Contains("fdc3.instrument", failed.Detail);
        Assert.DoesNotContain("fx-trader", failed.Detail);
        Assert.Null(dispatcher.LastInvocation);
    }

    /// <summary>
    /// GATE 2 — the target's registered <c>inputSchema</c>, and the reason both gates exist. This
    /// context IS a valid standard context; the desk still will not take it.
    /// </summary>
    [Fact]
    public async Task A_context_the_standard_accepts_can_still_be_refused_by_the_app()
    {
        var (catalog, registry, _, _) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");
        // Valid `fdc3.instrument` (schema-required `id` present, extra fields allowed) — and no
        // `symbol`, which this desk's inputSchema requires.
        var instrument = JsonDocument.Parse("""{"type":"fdc3.instrument","id":{"ticker":"MSFT"}}""").RootElement;

        var outcome = await catalog.RaiseAsync(Intent, instrument, new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None);

        var failed = Assert.IsType<RaiseOutcome.Failed>(outcome);
        Assert.Equal(ResolveError.MalformedContext, failed.Fdc3Error);
        Assert.Contains("fx-trader", failed.Detail);
    }

    /// <summary>
    /// The acceptance direction, and the one that would break working desks if the gate were too
    /// strict: FDC3's base context is `"additionalProperties": true`, so a standard context
    /// carrying fields the standard never named is legitimate traffic and must dispatch.
    /// </summary>
    [Fact]
    public async Task A_standard_context_carrying_extra_fields_is_dispatched()
    {
        var (catalog, registry, _, dispatcher) = Build();
        registry.Register(Registration("fx-trader", "inst-1"), "sess-1");
        var instrument = JsonDocument.Parse("""{"type":"fdc3.instrument","id":{"ticker":"MSFT"},"symbol":"EURUSD","desk":"DEMO-DESK-7"}""").RootElement;

        var outcome = await catalog.RaiseAsync(Intent, instrument, new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None);

        Assert.IsType<RaiseOutcome.Accepted>(outcome);
        Assert.Equal("DEMO-DESK-7", dispatcher.LastInvocation!.Arguments.GetProperty("desk").GetString());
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
        Assert.Null(result.Result.Channel);
    }

    [Fact]
    public async Task A_launched_app_that_declares_a_result_channel_answers_with_the_Channel_arm_for_its_real_instance()
    {
        // A launch target has no registration when the raise is accepted, so its binding — and
        // with it any result channel — is unknown until the launch lands. Reading the channel
        // spec up front therefore silently downgrades a launched app's `channel<X>` to the
        // handler's plain value. The spec must be read AFTER the dispatch, from the instance the
        // launch registered, and the channel minted for that instance (not the app id, which no
        // registry lookup would ever find, so the channel would close at the next change).
        var channels = new FakeResultChannels();
        var launching = new FakeDispatcher();
        var (catalog, registry, launch, _) = Build(launching, channels);
        registry.Register(ChannelRegistration("fx-trader", "inst-1", "channel<demo.fx.quote>"), "sess-1");
        launch.Set([new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = [Intent] }]);
        launching.OnDispatch = () =>
            registry.Register(ChannelRegistration("fx-sales", "sales-1", "channel<demo.fx.quote>"), "sess-2");

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-sales" }, CancellationToken.None));
        Assert.Null(accepted.EarlyResolution); // a launch target answers resolution with the result
        var result = await accepted.Result;

        Assert.Equal("pc-test", result.Result.Channel!.Id);
        Assert.Null(result.Result.Context);
        Assert.Equal(("fx-sales", "sales-1", "fx-sales.stream", "demo.fx.quote"), Assert.Single(channels.Minted));
        Assert.Equal("sales-1", result.Resolution.Source.InstanceId);
    }

    [Fact]
    public async Task A_launched_app_that_has_not_registered_yet_is_waited_for_before_its_result_is_shaped()
    {
        // The registry can lag the launch: in the container topology the provider forwards a
        // registration to the bridge without waiting. The catalog waits (bounded) for the launched
        // instance rather than shaping the result from a binding it cannot see.
        var channels = new FakeResultChannels();
        var (catalog, registry, launch, _) = Build(resultChannels: channels);
        registry.Register(ChannelRegistration("fx-trader", "inst-1", "channel<demo.fx.quote>"), "sess-1");
        launch.Set([new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = [Intent] }]);

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-sales" }, CancellationToken.None));
        await Task.Delay(50);
        registry.Register(ChannelRegistration("fx-sales", "sales-1", "channel<demo.fx.quote>"), "sess-2");
        var result = await accepted.Result;

        Assert.Equal("pc-test", result.Result.Channel!.Id);
        Assert.Equal(("fx-sales", "sales-1", "fx-sales.stream", "demo.fx.quote"), Assert.Single(channels.Minted));
    }

    [Fact]
    public async Task A_launched_app_is_found_by_intent_even_under_a_different_tool_name()
    {
        // A latent joins a group by the intents its directory entry lists, so the launched app may
        // register the intent under its own tool name and land in another group. The readback
        // matches by intent, so it finds the app at once instead of waiting out the bound and
        // answering without the binding.
        var channels = new FakeResultChannels();
        var launching = new FakeDispatcher();
        var (catalog, registry, launch, _) = Build(launching, channels);
        registry.Register(ChannelRegistration("fx-trader", "inst-1", "channel<demo.fx.quote>"), "sess-1");
        launch.Set([new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = [Intent] }]);
        var sales = ChannelRegistration("fx-sales", "sales-1", "channel<demo.fx.quote>");
        launching.OnDispatch = () =>
            registry.Register(sales with { Tools = [sales.Tools[0] with { Name = "quote-sales-order" }] }, "sess-2");

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-sales" }, CancellationToken.None));
        var result = await accepted.Result;

        Assert.Equal(("fx-sales", "sales-1", "fx-sales.stream", "demo.fx.quote"), Assert.Single(channels.Minted));
        Assert.Equal("sales-1", result.Resolution.Source.InstanceId);
    }

    [Fact]
    public async Task A_launched_app_that_never_registers_is_answered_without_a_channel_after_the_wait()
    {
        // The safety property behind the bound: if the launched instance never reaches the
        // registry, the answer names the app id and is shaped WITHOUT a binding. It must never
        // mint a channel for an instance id no lookup would find (it would close at the next
        // registry change and strand its holder).
        var channels = new FakeResultChannels();
        var time = new FakeTimeProvider();
        var (catalog, registry, launch, _) = Build(resultChannels: channels, time: time);
        registry.Register(ChannelRegistration("fx-trader", "inst-1", "channel<demo.fx.quote>"), "sess-1");
        launch.Set([new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = [Intent] }]);

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-sales" }, CancellationToken.None));
        for (var i = 0; i < 200 && !accepted.Result.IsCompleted; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(25));
            await Task.Delay(1);
        }
        var result = await accepted.Result;

        Assert.Empty(channels.Minted);
        Assert.Null(result.Result.Channel);
        Assert.Equal("fx-sales", result.Resolution.Source.InstanceId);
    }

    [Fact]
    public async Task RaiseAsync_answers_a_channel_binding_with_the_Channel_arm_whatever_the_handler_returned()
    {
        // The verifiability claim, as a test. The handler here returns a perfectly good context —
        // the same one every other test uses — and the FDC3 answer is still the Channel arm,
        // because the arm is decided by the BINDING. That is what a registered `channel<X>` buys:
        // the platform returns the channel, so the declaration cannot be dishonoured by handler
        // code. The arms are exclusive by schema, so `context` must be absent.
        var channels = new FakeResultChannels();
        var (catalog, registry, _, _) = Build(resultChannels: channels);
        registry.Register(ChannelRegistration("fx-trader", "inst-1", "channel<demo.fx.quote>"), "sess-1");

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None));
        var result = await accepted.Result;

        Assert.Equal("pc-test", result.Result.Channel!.Id);
        Assert.Equal("private", result.Result.Channel.Type);
        Assert.Null(result.Result.Context);
        // Minted over the app's OWN channel, carrying the context type read out of `channel<X>` —
        // which is what the bridge stamps on a datum the app published without one.
        Assert.Equal(("fx-trader", "inst-1", "fx-trader.stream", "demo.fx.quote"), Assert.Single(channels.Minted));
    }

    [Fact]
    public async Task A_bare_channel_declaration_mints_with_no_context_type_to_stamp()
    {
        var channels = new FakeResultChannels();
        var (catalog, registry, _, _) = Build(resultChannels: channels);
        registry.Register(ChannelRegistration("fx-trader", "inst-1", "channel"), "sess-1");

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None));
        await accepted.Result;

        Assert.Null(Assert.Single(channels.Minted).ContextType);
    }

    [Fact]
    public async Task A_channel_binding_with_no_channel_plane_composed_in_fails_the_result_phase()
    {
        // A host that cannot serve the arm must say so rather than quietly answering with the
        // handler's value: a caller that asked for a stream and got an object has been misled, and
        // ResultError.NoResultReturned is the member for a raise that produced no usable result.
        var (catalog, registry, _, _) = Build(resultChannels: null);
        registry.Register(ChannelRegistration("fx-trader", "inst-1", "channel<demo.fx.quote>"), "sess-1");

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-trader" }, CancellationToken.None));

        var ex = await Assert.ThrowsAsync<Fdc3IntentException>(async () => await accepted.Result);
        Assert.Equal(ResultError.NoResultReturned, ex.Fdc3Error);
    }

    [Fact]
    public async Task One_desk_streaming_does_not_make_another_provider_of_the_same_tool_stream()
    {
        // A capability group merges same-named tools from several apps, so the result-channel spec
        // is read from the TARGETED provider's binding — the same per-app rule AppMetadata.resultType
        // follows. Reading the group's primary would let one desk's contract answer for another's.
        var channels = new FakeResultChannels();
        var (catalog, registry, _, _) = Build(resultChannels: channels);
        registry.Register(ChannelRegistration("fx-trader", "inst-1", "channel<demo.fx.quote>"), "sess-1");
        registry.Register(Registration("fx-sales", "inst-2", ResultType), "sess-2");

        var accepted = Assert.IsType<RaiseOutcome.Accepted>(
            await catalog.RaiseAsync(Intent, Context(), new AppIdentifier { AppId = "fx-sales" }, CancellationToken.None));
        var result = await accepted.Result;

        Assert.Null(result.Result.Channel);
        Assert.NotNull(result.Result.Context);
        Assert.Empty(channels.Minted);
    }
}
