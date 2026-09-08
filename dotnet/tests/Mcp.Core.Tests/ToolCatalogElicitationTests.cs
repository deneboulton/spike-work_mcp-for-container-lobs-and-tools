using System.Diagnostics;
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
/// The human-in-the-loop paths through <see cref="ToolCatalog"/>: ambiguity resolution
/// and launch consent, both driven through the <see cref="IInteractionGate"/> seam. The
/// gate is mocked here — that is exactly why the seam exists, so the catalog's decision
/// logic is testable without a live MCP client or the SDK. The Server-side mapping onto
/// the elicitation wire is a separate concern (McpElicitationGate).
/// </summary>
public class ToolCatalogElicitationTests
{
    private static readonly BridgeOptions Options = new() { DefaultToolTimeoutMs = 500 };

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone());

    /// <summary>
    /// A programmable gate: returns canned pick/confirm outcomes, records what it was
    /// asked, and can stall for a set delay to model human think-time.
    /// </summary>
    private sealed class FakeGate : IInteractionGate
    {
        public CandidatePick PickResponse = CandidatePick.Unsupported;
        public ConfirmResult ConfirmResponse = ConfirmResult.Unsupported;
        public TimeSpan Delay = TimeSpan.Zero;

        public IReadOnlyList<InteractionCandidate>? PickedFrom;
        public string? PickPrompt;
        public string? ConfirmPrompt;
        public int PickCalls;
        public int ConfirmCalls;

        public async Task<CandidatePick> PickCandidateAsync(string prompt, IReadOnlyList<InteractionCandidate> candidates, CancellationToken ct)
        {
            PickCalls++;
            PickPrompt = prompt;
            PickedFrom = candidates;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            return PickResponse;
        }

        public async Task<ConfirmResult> ConfirmAsync(string prompt, CancellationToken ct)
        {
            ConfirmCalls++;
            ConfirmPrompt = prompt;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            return ConfirmResponse;
        }
    }

    private sealed class RecordingDispatcher : IInvocationDispatcher
    {
        public ResolvedInvocation? Last;
        public int Calls;
        public JsonElement Result = JsonDocument.Parse("""{ "status": "QUOTED" }""").RootElement;

        public Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct)
        {
            Calls++;
            Last = invocation;
            return Task.FromResult(Result);
        }
    }

    // ------------------------------------------------------------- ambiguity (a)

    [Fact]
    public async Task Ambiguity_with_no_elicitation_capability_fails_fast_with_candidates()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        registry.Register(FxTraderRegistration("inst-s", "fx-sales"), "s1");

        // NullInteractionGate reports Unsupported: exactly today's fail-fast path.
        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance, CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("multiple apps can handle", outcome.Text);
        Assert.Contains(ToolCatalog.TargetAppIdArg, outcome.Text);
        Assert.Equal(0, dispatcher.Calls); // nothing dispatched
    }

    [Fact]
    public async Task Ambiguity_pick_dispatches_to_the_chosen_provider()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        registry.Register(FxTraderRegistration("inst-s", "fx-sales"), "s1");
        var gate = new FakeGate { PickResponse = CandidatePick.Pick("fx-sales") };

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, gate, CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal(1, gate.PickCalls);
        // The pick offered both running desks as candidates, labelled human-readably.
        Assert.Equal(["fx-sales", "fx-trader"], gate.PickedFrom!.Select(c => c.Id).Order());
        Assert.All(gate.PickedFrom!, c => Assert.Contains("running", c.Label));
        // And the call was dispatched to the picked desk, as if targetAppId had been passed.
        Assert.Equal("fx-sales", dispatcher.Last!.TargetAppId);
        Assert.Equal("inst-s", dispatcher.Last.TargetInstanceId);
    }

    [Fact]
    public async Task Ambiguity_decline_returns_a_clean_error_and_dispatches_nothing()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        registry.Register(FxTraderRegistration("inst-s", "fx-sales"), "s1");
        var gate = new FakeGate { PickResponse = CandidatePick.Declined };

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, gate, CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("declined", outcome.Text);
        // The bridge must not report a decline as the person's decision. The protocol's answers
        // are accept/decline/cancel with no "I could not ask", so a client that cannot render the
        // question has no honest reply and sends `decline` — measured behaviour, not a theory.
        Assert.DoesNotContain("the user declined", outcome.Text);
        // And the caller is left a route that needs no human at all, which is the difference
        // between a dead end and a retry.
        Assert.Contains(ToolCatalog.TargetAppIdArg, outcome.Text);
        Assert.Contains("fx-trader", outcome.Text);
        Assert.Contains("fx-sales", outcome.Text);
        Assert.Equal(0, dispatcher.Calls);
    }

    [Fact]
    public async Task Ambiguity_pick_offers_launchable_candidates_too()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        // One live desk + one launchable-but-closed desk: still ambiguous when untargeted.
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);
        var gate = new FakeGate { PickResponse = CandidatePick.Pick("fx-trader") };

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, gate, CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal(1, gate.PickCalls);
        var sales = gate.PickedFrom!.Single(c => c.Id == "fx-sales");
        Assert.Contains("not running", sales.Label);
        var trader = gate.PickedFrom!.Single(c => c.Id == "fx-trader");
        Assert.Contains("running", trader.Label);
    }

    [Fact]
    public async Task Single_live_provider_never_elicits()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration(), "s1");
        var gate = new FakeGate { PickResponse = CandidatePick.Pick("nope") };

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, gate, CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal(0, gate.PickCalls); // unambiguous → no dialog
        Assert.Equal("fx-trader", dispatcher.Last!.TargetAppId);
    }

    // -------------------------------------------------------- launch consent (b)

    [Fact]
    public async Task Launch_consent_accept_dispatches_the_launch()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);
        var gate = new FakeGate { ConfirmResponse = ConfirmResult.Confirmed };

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "GBPUSD", "side": "SELL", "notional": 5, "targetAppId": "fx-sales" }"""),
            progress: null, gate, CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal(1, gate.ConfirmCalls);
        Assert.Contains("fx-sales", gate.ConfirmPrompt);
        Assert.Contains("Launch", gate.ConfirmPrompt);
        Assert.Equal(1, dispatcher.Calls);
        Assert.Null(dispatcher.Last!.TargetInstanceId); // dispatched as a launch (no instance)
    }

    [Fact]
    public async Task Launch_consent_decline_returns_a_clean_error_and_dispatches_nothing()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);
        var gate = new FakeGate { ConfirmResponse = ConfirmResult.Declined };

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "GBPUSD", "side": "SELL", "notional": 5, "targetAppId": "fx-sales" }"""),
            progress: null, gate, CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("declined", outcome.Text);
        Assert.DoesNotContain("the user declined", outcome.Text);
        // Two routes out, neither of which needs the question to be answerable: open the app, or
        // aim at one that is already running.
        Assert.Contains("fx-sales", outcome.Text);
        Assert.Contains(ToolCatalog.TargetAppIdArg, outcome.Text);
        Assert.Equal("fx-sales", outcome.AnsweredBy);
        Assert.Equal(0, dispatcher.Calls); // no launch, no dispatch
    }

    [Fact]
    public async Task Launch_consent_unsupported_proceeds_automatically_as_before()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);

        // NullInteractionGate → ConfirmAsync reports Unsupported → automatic launch (today's behaviour).
        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "GBPUSD", "side": "SELL", "notional": 5, "targetAppId": "fx-sales" }"""),
            progress: null, NullInteractionGate.Instance, CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal(1, dispatcher.Calls);
        Assert.Null(dispatcher.Last!.TargetInstanceId);
    }

    [Fact]
    public async Task Elicitation_pick_of_a_launchable_then_asks_for_launch_consent()
    {
        // The chained showcase: untargeted call → pick the closed desk → consent to launch it.
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);
        var gate = new FakeGate
        {
            PickResponse = CandidatePick.Pick("fx-sales"),
            ConfirmResponse = ConfirmResult.Confirmed,
        };

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, gate, CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal(1, gate.PickCalls);
        Assert.Equal(1, gate.ConfirmCalls); // pick a latent → then consent to launch it
        Assert.Equal("fx-sales", dispatcher.Last!.TargetAppId);
        Assert.Null(dispatcher.Last.TargetInstanceId);
    }

    [Fact]
    public async Task Invalid_arguments_never_cost_the_user_a_consent_dialog()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);
        var gate = new FakeGate { ConfirmResponse = ConfirmResult.Confirmed };

        // Targeted at the closed desk, but with arguments the schema rejects: the call
        // must fail validation BEFORE asking anyone to launch anything.
        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "GBPUSD", "side": "LONG", "notional": "big", "targetAppId": "fx-sales" }"""),
            progress: null, gate, CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("schema", outcome.Text);
        Assert.Equal(0, gate.ConfirmCalls); // no dialog for a doomed call
        Assert.Equal(0, dispatcher.Calls);
    }

    // ------------------------------------------------------- timeout sequencing

    [Fact]
    public async Task Human_think_time_is_not_charged_against_the_invocation_deadline()
    {
        // Two live providers → elicitation. The tool's app-answer budget is 200ms, but the
        // gate stalls 400ms modelling a human mulling the dialog. Over a REAL bus (so the
        // deadline is genuinely enforced), the call must still succeed: the deadline clock
        // starts only when the dispatcher issues the bus request, AFTER elicitation resolves.
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var salesBus = await ConnectAsync(hub, "fx-sales");

        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new DirectInvocationDispatcher(bridgeBus), Options, NullLogger<ToolCatalog>.Instance);

        // Both desks provide create-fx-order with a deliberately tight 200ms answer budget.
        static CapabilityRegistration Tight(string inst, string app)
        {
            var reg = FxTraderRegistration(inst, app);
            return reg with { Tools = [reg.Tools[0] with { TimeoutMs = 200 }, reg.Tools[1]] };
        }
        registry.Register(Tight("inst-t", "fx-trader"), "s1");
        registry.Register(Tight("inst-s", "fx-sales"), "s1");

        salesBus.HandleRequests(Topics.Intent("CreateFxOrder"), (env, _) =>
        {
            var raise = PlatformJson.Deserialize<IntentRaiseMessage>(env.Payload)!;
            return raise.Target?.AppId == "fx-sales"
                ? ValueTask.FromResult<object?>(new { status = "QUOTED" })
                : ValueTask.FromResult<object?>(IgnoreRequest.Instance);
        });

        var gate = new FakeGate
        {
            PickResponse = CandidatePick.Pick("fx-sales"),
            Delay = TimeSpan.FromMilliseconds(400), // > the 200ms invocation budget
        };

        var sw = Stopwatch.StartNew();
        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, gate, CancellationToken.None);
        sw.Stop();

        // The whole call outlived the 200ms budget (the think-time alone was 400ms), yet
        // it succeeded — proof the budget did not start until after the gate resolved.
        Assert.True(sw.ElapsedMilliseconds >= 400, $"expected think-time to dominate, was {sw.ElapsedMilliseconds}ms");
        Assert.False(outcome.IsError);
        Assert.Equal("QUOTED", outcome.Structured!.Value.GetProperty("status").GetString());
    }
}
