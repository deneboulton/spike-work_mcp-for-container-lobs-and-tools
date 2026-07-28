using System.Text.Json;
using System.Text.Json.Nodes;
using Fdc3.Core.Connection;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;
using Platform.Core.Bridge;
using Platform.Core.Protocol;

namespace Fdc3.Core.Intents;

// ============================================================================
// IntentCatalog — the FDC3 projection over the SAME registry the MCP surface reads.
//
// This is the whole point of the plan: "An FDC3 surface is a second projection of the same
// data, not a second system — findIntent is a registry query over binding.intent, and
// raiseIntent is the same resolve → validate → dispatch pipeline with a different front
// door." So this class owns no routing rules of its own. It translates FDC3 vocabulary
// (intent names, contexts, AppIdentifiers, AppIntents, IntentResolutions) to and from the
// neutral IProviderResolver + IInvocationDispatcher, and nothing more. If it grew a second
// registry, a second dispatcher or its own ambiguity policy, the projection idea would have
// failed.
//
// Two spec facts pin the shape:
//   - A bridged raiseIntent ALWAYS carries `app` (raiseIntentAgentRequest requires it), so
//     the resolver is always called pre-targeted and can never return Ambiguous. The bridge
//     never resolves ambiguity — that is the originating agent's job.
//   - raiseIntent is two-phase: raiseIntentResponse (IntentResolution — who took it) then
//     raiseIntentResultResponse (IntentResult — the answer). IntentResolution.source.instanceId
//     MUST be set, which is why a live provider (instance known now) answers phase 1 early,
//     while a launch target's resolution rides its completed result (the instance is not known
//     until the launched app registers).
// ============================================================================

/// <summary>Both phases of a completed raise: who took it, and what came back.</summary>
public sealed record RaiseResult(IntentResolution Resolution, IntentResult Result);

/// <summary>
/// The verdict of <see cref="IIntentCatalog.RaiseAsync"/>. Either the target was chosen (and
/// the two-phase answer is in flight) or resolution failed with an FDC3 error to report on
/// <c>raiseIntentResponse</c>.
/// </summary>
public abstract record RaiseOutcome
{
    private RaiseOutcome() { }

    /// <summary>
    /// A target was chosen. <see cref="EarlyResolution"/> is non-null when the instance was
    /// known at raise time (a live provider), so the caller answers phase 1 immediately; for a
    /// launch target it is null and the resolution rides <see cref="Result"/> instead (the
    /// launched instance is not known until it registers). <see cref="Result"/> completes when
    /// the handler answers, or faults with an <see cref="Fdc3IntentException"/> carrying the
    /// result-phase FDC3 error.
    /// </summary>
    public sealed record Accepted(IntentResolution? EarlyResolution, Task<RaiseResult> Result) : RaiseOutcome;

    /// <summary>Resolution failed before dispatch; answer <c>raiseIntentResponse</c> with this error.</summary>
    public sealed record Failed(ResponseErrorDetail Fdc3Error, string Detail) : RaiseOutcome;
}

/// <summary>
/// The FDC3 intent surface as a projection of the capability registry. Free of any wire /
/// socket vocabulary — it takes FDC3 request shapes and returns FDC3 answer shapes; the
/// bridging envelope, correlation and sending are the router's job.
/// </summary>
public interface IIntentCatalog
{
    /// <summary>
    /// <c>findIntent</c>: the apps that can resolve one intent (optionally narrowed by the
    /// context's <c>type</c>). Returns null when nothing registers it — the caller maps that to
    /// <c>ResolveError.NoAppsFound</c>. Answers from the live registry, with launchable apps
    /// included as latent candidates (no <c>instanceId</c>) — "live registration stays
    /// authoritative", never the static directory alone.
    /// </summary>
    AppIntent? FindIntent(string intent, JsonElement? context, string? resultType);

    /// <summary>
    /// <c>findIntentsByContext</c>: every intent some app can resolve for the given context
    /// type, one <see cref="AppIntent"/> per intent. Context-first discovery — "how a lot of
    /// real FDC3 code is written" (plan).
    /// </summary>
    IReadOnlyList<AppIntent> FindIntentsByContext(JsonElement context, string? resultType);

    /// <summary>
    /// <c>raiseIntent</c> at the pre-targeted <paramref name="app"/>: resolve → validate →
    /// dispatch, returning a <see cref="RaiseOutcome"/> that carries the two-phase answer.
    /// </summary>
    Task<RaiseOutcome> RaiseAsync(string intent, JsonElement context, AppIdentifier app, CancellationToken ct);
}

public sealed class IntentCatalog(
    IProviderResolver resolver,
    IInvocationDispatcher dispatcher,
    Fdc3BridgeOptions options,
    ILogger<IntentCatalog> log) : IIntentCatalog
{
    public AppIntent? FindIntent(string intent, JsonElement? context, string? resultType)
    {
        var contextType = ContextType(context);
        var apps = ResultTypeExcludesEverything(resultType)
            ? []
            : IntentGroups(intent)
                .Where(g => contextType is null || BindingContextType(g) == contextType)
                .SelectMany(AppsOf)
                .ToList();
        return apps.Count == 0 ? null : new AppIntent { Intent = new IntentMetadata { Name = intent }, Apps = apps };
    }

    public IReadOnlyList<AppIntent> FindIntentsByContext(JsonElement context, string? resultType)
    {
        var contextType = ContextType(context);
        if (ResultTypeExcludesEverything(resultType)) return [];
        return resolver.Groups()
            .Where(g => g.Primary.Tool.Binding.Type == "intent" && g.Primary.Tool.Binding.Intent is not null)
            .Where(g => contextType is null || BindingContextType(g) == contextType)
            .GroupBy(g => g.Primary.Tool.Binding.Intent!)
            .Select(byIntent => new AppIntent
            {
                Intent = new IntentMetadata { Name = byIntent.Key },
                Apps = byIntent.SelectMany(AppsOf).ToList(),
            })
            .OrderBy(a => a.Intent.Name, StringComparer.Ordinal)
            .ToList();
    }

    public Task<RaiseOutcome> RaiseAsync(string intent, JsonElement context, AppIdentifier app, CancellationToken ct)
    {
        // Minimal FDC3 context conformance: base context.schema.json requires a non-empty
        // string `type`. Full per-type validation against the vendored standard context schemas
        // is still deferred — it matters most for a raise at a REMOTE app, whose schema we never
        // see, so the target's own inputSchema cannot stand in (TASKS.md "Open, still");
        // here the target's registered inputSchema is the real gate, enforced by the resolver.
        if (context.ValueKind != JsonValueKind.Object
            || !context.TryGetProperty("type", out var t)
            || t.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(t.GetString()))
        {
            return Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(
                ResolveError.MalformedContext, "context must be an object with a non-empty string `type`"));
        }

        // Map the FDC3 intent to the capability group whose binding declares it, then to the one
        // that the targeted app can actually answer. Two distinct failures: the intent is known
        // to no app (NoAppsFound) vs. it is, but not by THIS app (TargetAppUnavailable).
        var groups = IntentGroups(intent).ToList();
        if (groups.Count == 0)
        {
            return Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(
                ResolveError.NoAppsFound, $"no app registers intent '{intent}'"));
        }
        var group = groups.FirstOrDefault(g => CanAnswer(g, app.AppId));
        if (group is null)
        {
            return Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(
                ResolveError.TargetAppUnavailable, $"'{app.AppId}' does not resolve intent '{intent}'"));
        }

        // Map the FDC3 context to invocation arguments the SAME way the MCP path does: the
        // argument body is the context WITHOUT its `type`. `type` is not an argument — the
        // binding owns the context type and the dispatcher stamps it downstream (see
        // InvocationDispatcher), so an MCP tools/call never carries one either. Stripping it here
        // makes inputSchema validation and the bytes the app finally receives byte-identical
        // across both front ends — which is exactly the "apps cannot tell which plane delivered"
        // guarantee, and why raising at a container app needs no app-side change.
        var arguments = JsonNode.Parse(context.GetRawText())!.AsObject();
        arguments.Remove("type");
        var resolution = resolver.Resolve(group.Name, arguments, app.AppId);
        switch (resolution)
        {
            case ProviderResolution.Resolved resolved:
                return Task.FromResult<RaiseOutcome>(Accept(intent, app.AppId, group.Name, resolved.Invocation, ct));
            case ProviderResolution.ValidationFailed v:
                return Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(ResolveError.MalformedContext, v.Detail));
            default:
                return Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(
                    Fdc3ErrorMap.ForResolution(resolution), $"could not resolve '{intent}' at '{app.AppId}'"));
        }
    }

    /// <summary>
    /// Wire the resolved invocation to the dispatcher and shape the two-phase answer. A live
    /// target (instance known) answers phase 1 up front; a launch target defers its resolution
    /// until the launched instance appears in the registry.
    /// </summary>
    private RaiseOutcome.Accepted Accept(string intent, string appId, string capability, ResolvedInvocation invocation, CancellationToken ct)
    {
        var container = options.ContainerAgentName;

        if (invocation.TargetInstanceId is { } liveInstance)
        {
            var early = new IntentResolution
            {
                Intent = intent,
                Source = new AppIdentifier { AppId = appId, InstanceId = liveInstance, DesktopAgent = container },
            };
            var result = DispatchAsync(invocation, early, ct);
            return new RaiseOutcome.Accepted(early, result);
        }

        // Launch target: dispatch first (the kernel launches and raises), THEN read back the
        // instance the app registered, because IntentResolution.source.instanceId MUST be set
        // and the id does not exist until the launch lands. Resolution and result therefore
        // arrive together for a cold app — honest, and the app had to start anyway.
        var deferred = DispatchThenResolveAsync(intent, appId, capability, invocation, ct);
        return new RaiseOutcome.Accepted(EarlyResolution: null, deferred);
    }

    private async Task<RaiseResult> DispatchAsync(ResolvedInvocation invocation, IntentResolution resolution, CancellationToken ct)
    {
        try
        {
            var result = await dispatcher.DispatchAsync(invocation, progress: null, ct).ConfigureAwait(false);
            return new RaiseResult(resolution, ToIntentResult(result));
        }
        catch (PlatformBusException ex)
        {
            // After resolution: the handler was reached, so this is a result-phase error.
            throw new Fdc3IntentException(Fdc3ErrorMap.ForDispatchFailure(ex, afterResolution: true), ex.Message);
        }
    }

    private async Task<RaiseResult> DispatchThenResolveAsync(
        string intent, string appId, string capability, ResolvedInvocation invocation, CancellationToken ct)
    {
        JsonElement result;
        try
        {
            result = await dispatcher.DispatchAsync(invocation, progress: null, ct).ConfigureAwait(false);
        }
        catch (PlatformBusException ex)
        {
            // Before resolution could be answered (a launch target): this is a resolution-phase
            // delivery failure, reported on raiseIntentResponse by the caller.
            throw new Fdc3IntentException(Fdc3ErrorMap.ForDispatchFailure(ex, afterResolution: false), ex.Message);
        }

        // The app is now running and registered; recover the instance it was given so the
        // resolution names a real one. Fall back to the appId only if the registry has not yet
        // caught up (a best-effort id beats an empty one the schema forbids).
        var liveInstance = resolver.Groups()
            .FirstOrDefault(g => g.Name == capability)?.Providers
            .FirstOrDefault(p => p.App.AppId == appId)?.App.InstanceId;
        if (liveInstance is null)
        {
            log.LogWarning("fdc3 raise of '{Intent}' launched '{App}' but no live instance was found to name in the resolution", intent, appId);
        }
        var resolution = new IntentResolution
        {
            Intent = intent,
            Source = new AppIdentifier { AppId = appId, InstanceId = liveInstance ?? appId, DesktopAgent = options.ContainerAgentName },
        };
        return new RaiseResult(resolution, ToIntentResult(result));
    }

    /// <summary>
    /// Wrap a container handler's result as an <see cref="IntentResult"/>. A JSON object is the
    /// Context arm (the app is expected to return a context-shaped result); anything else — a
    /// null/absent result — is the void arm ("handled, nothing to return").
    /// </summary>
    private static IntentResult ToIntentResult(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object ? IntentResult.FromContext(result) : IntentResult.Void;

    // --- projection helpers --------------------------------------------------

    /// <summary>Capability groups whose binding is an intent binding for <paramref name="intent"/>.</summary>
    private IEnumerable<ProviderGroup> IntentGroups(string intent) =>
        resolver.Groups().Where(g =>
            g.Primary.Tool.Binding.Type == "intent" &&
            string.Equals(g.Primary.Tool.Binding.Intent, intent, StringComparison.Ordinal));

    private static bool CanAnswer(ProviderGroup group, string appId) =>
        group.Providers.Any(p => p.App.AppId == appId) || group.Latents.Any(l => l.AppId == appId);

    private static string? BindingContextType(ProviderGroup group) => group.Primary.Tool.Binding.ContextType;

    /// <summary>
    /// Whether a <c>resultType</c> filter rules out every container app — which, today, it always
    /// does when one is asked for.
    ///
    /// The spec makes filtering mandatory: an optional context and/or <c>resultType</c> "may be
    /// specified, which the resolver MUST use to filter the returned applications such that each
    /// supports the specified input and result types" (<c>api/ref/DesktopAgent.md</c>). Our tool
    /// registrations declare an intent and an INPUT context type and nothing about their output, so
    /// there is no honest way to assert that an app supports a requested result type. Returning
    /// candidates anyway would break the MUST in the direction that hurts — a caller who asked for
    /// a chart back and got an app that never returns one — whereas returning none is merely
    /// incomplete, and reports itself as <c>NoAppsFound</c>, which is the spec's own answer for
    /// "nothing resolves this".
    ///
    /// The real fix is to let app teams declare a result type on the intent binding, which is a
    /// wire change (TASKS.md). Until then this is deliberately conservative rather than quietly
    /// permissive.
    /// </summary>
    private static bool ResultTypeExcludesEverything(string? resultType) => !string.IsNullOrEmpty(resultType);

    /// <summary>
    /// The AppMetadata for one capability group's candidates: live providers (instance known),
    /// then launchable latents (no instance — they are not running). Each is stamped with the
    /// container's assigned desktopAgent name, the third addressing level FDC3 bridging adds.
    ///
    /// <para><c>resultType</c> is deliberately LEFT UNSET. It means "the type of output returned
    /// for any intent specified during resolution" (<c>api.schema.json</c>), and a registration
    /// declares only the intent and the INPUT context type — nothing about what comes back. It was
    /// previously filled with the binding's context type, which advertised the input as if it were
    /// the output: a desk taking a <c>demo.fx.order</c> claimed to RETURN one while actually
    /// answering with a deferred-result envelope. The field is nullable in the schema precisely so
    /// an agent that does not know can say nothing, and saying nothing is the only honest option
    /// until app teams can declare a result type on the binding (TASKS.md).</para>
    /// </summary>
    private IEnumerable<AppMetadata> AppsOf(ProviderGroup group)
    {
        var container = options.ContainerAgentName;
        foreach (var p in group.Providers)
        {
            yield return new AppMetadata
            {
                AppId = p.App.AppId,
                InstanceId = p.App.InstanceId,
                DesktopAgent = container,
                Title = p.App.AppTitle ?? p.Tool.Title,
            };
        }
        foreach (var l in group.Latents)
        {
            yield return new AppMetadata
            {
                AppId = l.AppId,
                DesktopAgent = container,
                Title = l.Title,
            };
        }
    }

    private static string? ContextType(JsonElement? context) =>
        context is { ValueKind: JsonValueKind.Object } c
        && c.TryGetProperty("type", out var t)
        && t.ValueKind == JsonValueKind.String
            ? t.GetString()
            : null;
}
