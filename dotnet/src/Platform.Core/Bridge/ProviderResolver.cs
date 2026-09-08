using System.Text.Json;
using System.Text.Json.Nodes;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Platform.Core.Bridge;

/// <summary>
/// A running app paired with one of the tools it registered. The registration carries
/// the identity the resolver routes on (appId + instanceId); the definition carries the
/// contract it validates against (schemas, binding, timeout).
/// </summary>
public sealed record LiveProvider(CapabilityRegistration App, ToolDefinition Tool);

/// <summary>
/// Everyone who could answer one capability name: the live providers that registered it
/// (ordered by appId, so the first is the deterministic primary), then the launchable
/// apps that declare its intent but are not running.
///
/// The two lists stay separate rather than merging into one candidate collection because
/// they are different kinds of truth — a live provider has a contract the bridge can
/// validate against, a latent has only a hint (see <see cref="ILaunchDirectory"/>) — and
/// every surface that renders candidates describes the two differently.
/// </summary>
public sealed record ProviderGroup(
    string Name,
    IReadOnlyList<LiveProvider> Providers,
    IReadOnlyList<LaunchableApp> Latents)
{
    /// <summary>
    /// The provider whose contract defines the capability. Latents never define surface,
    /// so a call routed to one still borrows this provider's schema, binding and timeout.
    /// </summary>
    public LiveProvider Primary => Providers[0];

    public int CandidateCount => Providers.Count + Latents.Count;
}

/// <summary>
/// What <see cref="IProviderResolver.Resolve"/> concluded. A closed hierarchy (the base
/// constructor is private, so every case lives here) because callers are expected to
/// switch over it exhaustively and each case demands a genuinely different reaction.
/// </summary>
public abstract record ProviderResolution
{
    private ProviderResolution() { }

    /// <summary>
    /// One provider chosen and the arguments validated: <see cref="Invocation"/> is ready
    /// for <see cref="IInvocationDispatcher"/> as-is. <see cref="Tool"/> rides along so the
    /// caller can hold the answer to the same contract (the registered outputSchema)
    /// without going back to the registry — by then the app may already have exited.
    ///
    /// A null <see cref="ResolvedInvocation.TargetInstanceId"/> means the chosen target is
    /// a latent: resolved, but not yet running.
    /// </summary>
    public sealed record Resolved(ResolvedInvocation Invocation, ToolDefinition Tool) : ProviderResolution;

    /// <summary>
    /// Several candidates and no target named. The resolver stops here on purpose and
    /// hands back the group so the caller can disambiguate in whatever way its surface
    /// affords.
    /// </summary>
    public sealed record Ambiguous(ProviderGroup Group) : ProviderResolution;

    /// <summary>No live app registers this capability at all.</summary>
    public sealed record NotFound(string Name) : ProviderResolution;

    /// <summary>
    /// A target was named but is neither a live provider nor a launchable candidate —
    /// distinct from <see cref="NotFound"/> because the capability itself exists, and the
    /// candidate list in <see cref="Group"/> is what the caller should say so.
    /// </summary>
    public sealed record TargetNotFound(string Name, string TargetAppId, ProviderGroup Group) : ProviderResolution;

    /// <summary>Arguments failed the chosen provider's registered inputSchema.</summary>
    public sealed record ValidationFailed(string Detail) : ProviderResolution;
}

/// <summary>
/// The bridge's routing rules, independent of the front end asking: who can handle a
/// named capability, how a named target is honoured, when a not-running app is still a
/// legitimate destination, and whether the arguments satisfy the contract the provider
/// registered.
///
/// <para><b>Why this returns an outcome instead of resolving ambiguity itself.</b> More
/// than one front end sits on top of these rules, and they disagree about what "several
/// apps could do this" means. The MCP surface treats it as a question for a human and
/// asks through <see cref="IInteractionGate"/> (falling back to a machine-readable
/// fail-fast when the client cannot elicit). Other front ends arrive pre-targeted and
/// would find a dialog nonsensical. Baking either policy in here would force the other
/// to route around the resolver — and routing around it is exactly how two surfaces
/// start disagreeing about which app answered. So the resolver reports
/// <see cref="ProviderResolution.Ambiguous"/> and the caller owns the reaction; a caller
/// that resolves the ambiguity simply calls back with a target.</para>
///
/// <para>Everything here is deliberately free of any wire vocabulary — no elicitation, no
/// result shaping, no notion of how a target was communicated. It reads the two registries
/// and returns a verdict.</para>
/// </summary>
public interface IProviderResolver
{
    /// <summary>
    /// Every capability name with everyone who can handle it, name-ordered. This is the
    /// projection a front end builds its surface from, and the same grouping
    /// <see cref="Resolve"/> routes on — one source of truth for "who can handle X", so a
    /// listed candidate is always a callable one.
    /// </summary>
    IReadOnlyList<ProviderGroup> Groups();

    /// <summary>
    /// Pick the provider for one call. <paramref name="targetAppId"/> is the caller's
    /// explicit choice (null when it has none — however that surface expresses targeting);
    /// <paramref name="arguments"/> is the argument object with any such routing hint
    /// already removed, since it is validated against the provider's schema verbatim.
    /// </summary>
    ProviderResolution Resolve(string name, JsonObject arguments, string? targetAppId);
}

public sealed class ProviderResolver(
    ICapabilityRegistry registry,
    ILaunchDirectory launchables,
    BridgeOptions options,
    // Optional so the routing rules stay testable (and constructible) without a telemetry
    // object, and so instrumentation can never be the reason a call site has to change. Null
    // is the "nobody is measuring" case, not a degraded one.
    BridgeDiagnostics? diagnostics = null) : IProviderResolver
{
    public IReadOnlyList<ProviderGroup> Groups()
    {
        return registry.LiveByApp()
            .SelectMany(app => app.Tools.Select(tool => new LiveProvider(app, tool)))
            .GroupBy(p => p.Tool.Name)
            .Select(g =>
            {
                // Ordinal for the same reason as the outer sort below: this order elects the
                // primary (whose schema and title the merged tool advertises) and orders the
                // targetAppId enum and the pick dialog, so it too must not move with the locale.
                var providers = g.OrderBy(p => p.App.AppId, StringComparer.Ordinal).ToList();
                return new ProviderGroup(g.Key, providers, LatentsFor(providers));
            })
            // Ordinal, not culture-aware: this order is the one a front end publishes (MCP asks
            // that "Servers SHOULD return tools from `tools/list` in a deterministic order",
            // spec/mcp/2026-07-28 changelog.mdx), and a collation that decides whether a hyphen
            // sorts before a letter must not be able to reorder a client's cached tool list
            // because the process started under a different locale.
            .OrderBy(g => g.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The verdict is recorded once, HERE, rather than at each of the rule's several exits:
    /// a counter that is incremented at five call sites is a counter that grows a sixth exit
    /// without one. <see cref="ResolveCore"/> holds the rules and is unchanged by measurement.
    /// </summary>
    public ProviderResolution Resolve(string name, JsonObject arguments, string? targetAppId)
    {
        var resolution = ResolveCore(name, arguments, targetAppId);
        diagnostics?.RecordResolution(name, OutcomeOf(resolution));
        return resolution;
    }

    private static string OutcomeOf(ProviderResolution resolution) => resolution switch
    {
        ProviderResolution.Resolved => ResolutionOutcomes.Resolved,
        ProviderResolution.Ambiguous => ResolutionOutcomes.Ambiguous,
        ProviderResolution.TargetNotFound => ResolutionOutcomes.TargetNotFound,
        ProviderResolution.ValidationFailed => ResolutionOutcomes.ValidationFailed,
        _ => ResolutionOutcomes.NotFound,
    };

    private ProviderResolution ResolveCore(string name, JsonObject arguments, string? targetAppId)
    {
        var group = Groups().FirstOrDefault(g => g.Name == name);
        if (group is null)
        {
            return new ProviderResolution.NotFound(name);
        }

        // Ambiguity is decided before anything else is inspected: an untargeted call with
        // several candidates has no provider yet, so there is no schema to validate against
        // and no meaningful timeout. The caller disambiguates and calls back.
        if (targetAppId is null && group.CandidateCount > 1)
        {
            return new ProviderResolution.Ambiguous(group);
        }

        LiveProvider provider;
        string? targetInstanceId;
        if (targetAppId is not null)
        {
            var match = group.Providers.FirstOrDefault(p => p.App.AppId == targetAppId);
            if (match is not null)
            {
                provider = match;
                targetInstanceId = match.App.InstanceId;
            }
            else if (group.Latents.Any(l => l.AppId == targetAppId))
            {
                // Launch target: the contract (schema, binding, timeout) borrows from the
                // primary live provider — a latent declared an intent, not a schema. A null
                // instance is the signal "not running yet"; only a dispatcher that can start
                // apps is able to honour it.
                provider = group.Primary;
                targetInstanceId = null;
            }
            else
            {
                return new ProviderResolution.TargetNotFound(name, targetAppId, group);
            }
        }
        else
        {
            // Unambiguous: exactly one candidate in total (a single live provider with no
            // launchable latents — anything more returned Ambiguous above).
            provider = group.Primary;
            targetInstanceId = provider.App.InstanceId;
        }

        var argumentsElement = JsonSerializer.SerializeToElement(arguments, PlatformJson.Options);
        var validationError = SchemaCheck.Validate(provider.Tool.InputSchema, argumentsElement);
        if (validationError is not null)
        {
            return new ProviderResolution.ValidationFailed(validationError);
        }

        return new ProviderResolution.Resolved(
            new ResolvedInvocation
            {
                Binding = provider.Tool.Binding,
                Arguments = argumentsElement,
                TargetAppId = targetAppId ?? provider.App.AppId,
                TargetInstanceId = targetInstanceId,
                Timeout = TimeSpan.FromMilliseconds(provider.Tool.TimeoutMs ?? options.DefaultToolTimeoutMs),
            },
            provider.Tool);
    }

    /// <summary>
    /// Launchable apps declaring this capability's intent that are NOT already live
    /// providers. Only intent bindings can be launched into — a request binding's topic
    /// exists solely while its owner runs. Empty in app-direct topology (nothing populates
    /// the directory), so the merge logic is topology-blind.
    /// </summary>
    private List<LaunchableApp> LatentsFor(List<LiveProvider> providers)
    {
        var binding = providers[0].Tool.Binding;
        if (binding.Type != "intent") return [];
        var liveAppIds = providers.Select(p => p.App.AppId).ToHashSet();
        return [.. launchables.DeclaringIntent(binding.Intent!).Where(l => !liveAppIds.Contains(l.AppId))];
    }
}
