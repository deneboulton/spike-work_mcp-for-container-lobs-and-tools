using System.Text.Json.Nodes;
using McpBridge.Core.Bridge;
using McpBridge.Core.Protocol;
using McpBridge.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using static McpBridge.Core.Tests.TestHelpers;

namespace McpBridge.Core.Tests;

/// <summary>
/// The routing rules on their own, with no front end attached. That these tests never
/// mention MCP — no elicitation gate, no tool result, no dispatcher — is the point of the
/// seam: resolution is decided from the two registries and the caller's target alone, so
/// a second surface can reuse it and reach the same verdict.
/// </summary>
public class ProviderResolverTests
{
    private static readonly BridgeOptions Options = new() { DefaultToolTimeoutMs = 500 };

    private static (CapabilityRegistry registry, LaunchDirectory launchables, ProviderResolver resolver) Fixture()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        return (registry, launchables, new ProviderResolver(registry, launchables, Options));
    }

    private static JsonObject GoodOrder() => new()
    {
        ["pair"] = "EURUSD",
        ["side"] = "BUY",
        ["notional"] = 1_000_000,
    };

    private static JsonObject BadOrder() => new()
    {
        ["pair"] = "EURUSD",
        ["side"] = "LONG",     // not in the enum
        ["notional"] = "big",  // not a number
    };

    [Fact]
    public void Groups_report_who_can_handle_each_capability()
    {
        var (registry, launchables, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        registry.Register(FxTraderRegistration("inst-s", "fx-sales"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-ops", Intents = ["CreateFxOrder"] }]);

        var groups = resolver.Groups();

        Assert.Equal(["create-fx-order", "get-fx-quote"], groups.Select(g => g.Name));
        var order = groups[0];
        // Live providers are appId-ordered, so the primary is deterministic across calls.
        Assert.Equal(["fx-sales", "fx-trader"], order.Providers.Select(p => p.App.AppId));
        Assert.Equal("fx-sales", order.Primary.App.AppId);
        Assert.Equal(["fx-ops"], order.Latents.Select(l => l.AppId));
        Assert.Equal(3, order.CandidateCount);
        // get-fx-quote is request-bound: a topic only exists while its owner runs, so a
        // launchable can never be a candidate for it however many intents it declares.
        Assert.Empty(groups[1].Latents);
    }

    [Fact]
    public void A_single_live_provider_resolves_to_its_running_instance()
    {
        var (registry, _, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");

        var resolved = Assert.IsType<ProviderResolution.Resolved>(
            resolver.Resolve("create-fx-order", GoodOrder(), targetAppId: null));

        Assert.Equal("fx-trader", resolved.Invocation.TargetAppId);
        Assert.Equal("inst-t", resolved.Invocation.TargetInstanceId);
        Assert.Equal("CreateFxOrder", resolved.Invocation.Binding.Intent);
        Assert.Equal("EURUSD", resolved.Invocation.Arguments.GetProperty("pair").GetString());
        Assert.Equal(TimeSpan.FromMilliseconds(1_000), resolved.Invocation.Timeout); // the tool's own budget
        Assert.Equal("create-fx-order", resolved.Tool.Name);
    }

    [Fact]
    public void A_tool_without_its_own_timeout_inherits_the_bridge_default()
    {
        var (registry, _, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");

        var resolved = Assert.IsType<ProviderResolution.Resolved>(
            resolver.Resolve("get-fx-quote", new JsonObject { ["pair"] = "EURUSD" }, targetAppId: null));

        Assert.Equal(TimeSpan.FromMilliseconds(Options.DefaultToolTimeoutMs), resolved.Invocation.Timeout);
    }

    [Fact]
    public void A_named_live_target_wins_over_the_primary()
    {
        var (registry, _, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        registry.Register(FxTraderRegistration("inst-s", "fx-sales"), "s1"); // the primary, by appId order

        var resolved = Assert.IsType<ProviderResolution.Resolved>(
            resolver.Resolve("create-fx-order", GoodOrder(), targetAppId: "fx-trader"));

        Assert.Equal("fx-trader", resolved.Invocation.TargetAppId);
        Assert.Equal("inst-t", resolved.Invocation.TargetInstanceId);
    }

    [Fact]
    public void A_launchable_target_resolves_with_no_instance_and_the_primary_contract()
    {
        var (registry, launchables, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);

        var resolved = Assert.IsType<ProviderResolution.Resolved>(
            resolver.Resolve("create-fx-order", GoodOrder(), targetAppId: "fx-sales"));

        Assert.Equal("fx-sales", resolved.Invocation.TargetAppId);
        Assert.Null(resolved.Invocation.TargetInstanceId); // "not running — launch me"
        // Contract borrowed from the live primary: a latent declared an intent, not a schema.
        Assert.Equal("CreateFxOrder", resolved.Invocation.Binding.Intent);
        Assert.Equal(TimeSpan.FromMilliseconds(1_000), resolved.Invocation.Timeout);
    }

    [Fact]
    public void An_untargeted_call_with_live_and_launchable_candidates_is_ambiguous()
    {
        var (registry, launchables, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = ["CreateFxOrder"] }]);

        var ambiguous = Assert.IsType<ProviderResolution.Ambiguous>(
            resolver.Resolve("create-fx-order", GoodOrder(), targetAppId: null));

        // The two kinds of candidate stay distinguishable — callers describe them differently.
        Assert.Equal(["fx-trader"], ambiguous.Group.Providers.Select(p => p.App.AppId));
        Assert.Equal(["fx-sales"], ambiguous.Group.Latents.Select(l => l.AppId));
        Assert.Equal("FX Sales", ambiguous.Group.Latents[0].Title);
    }

    [Fact]
    public void Ambiguity_is_decided_before_the_arguments_are_judged()
    {
        // No provider has been chosen yet, so there is no schema to judge against: an
        // untargeted ambiguous call must report Ambiguous even with hopeless arguments,
        // which is what lets a caller disambiguate and retry without special-casing.
        var (registry, _, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        registry.Register(FxTraderRegistration("inst-s", "fx-sales"), "s1");

        Assert.IsType<ProviderResolution.Ambiguous>(
            resolver.Resolve("create-fx-order", BadOrder(), targetAppId: null));
    }

    [Fact]
    public void An_unregistered_capability_is_not_found()
    {
        var (registry, _, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");

        var notFound = Assert.IsType<ProviderResolution.NotFound>(
            resolver.Resolve("cancel-fx-order", new JsonObject(), targetAppId: null));

        Assert.Equal("cancel-fx-order", notFound.Name);
    }

    [Fact]
    public void A_target_that_is_neither_live_nor_launchable_reports_the_candidates()
    {
        var (registry, launchables, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);

        var unknown = Assert.IsType<ProviderResolution.TargetNotFound>(
            resolver.Resolve("create-fx-order", GoodOrder(), targetAppId: "fx-mystery"));

        Assert.Equal("fx-mystery", unknown.TargetAppId);
        Assert.Equal("create-fx-order", unknown.Name);
        // The capability exists — only the target was wrong — so both kinds of candidate
        // ride along for the caller to offer as alternatives.
        Assert.Equal(["fx-trader"], unknown.Group.Providers.Select(p => p.App.AppId));
        Assert.Equal(["fx-sales"], unknown.Group.Latents.Select(l => l.AppId));
    }

    [Fact]
    public void Arguments_are_judged_against_the_chosen_providers_registered_schema()
    {
        var (registry, _, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");

        var failed = Assert.IsType<ProviderResolution.ValidationFailed>(
            resolver.Resolve("create-fx-order", BadOrder(), targetAppId: null));

        Assert.NotEmpty(failed.Detail);
        Assert.Contains("side", failed.Detail); // the detail names what to fix
    }

    [Fact]
    public void A_launch_target_is_still_validated_against_the_primary_contract()
    {
        // A latent has no schema of its own, so a doomed call must be rejected before it
        // ever becomes a reason to open a window.
        var (registry, launchables, resolver) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);

        Assert.IsType<ProviderResolution.ValidationFailed>(
            resolver.Resolve("create-fx-order", BadOrder(), targetAppId: "fx-sales"));
    }
}
