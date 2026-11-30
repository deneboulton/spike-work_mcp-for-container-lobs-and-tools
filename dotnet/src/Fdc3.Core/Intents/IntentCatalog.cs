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
    ContextSchemaCatalog contexts,
    Fdc3BridgeOptions options,
    ILogger<IntentCatalog> log,
    IResultChannelRegistry? resultChannels = null,
    TimeProvider? time = null) : IIntentCatalog
{
    // The clock the launch readback waits on. Injected so a test can run the full wait in
    // milliseconds, and monotonic-safe because only elapsed time is ever compared.
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// The channel a raise of this binding answers with: the app's hosted bus channel plus the
    /// context type its stream carries. Null for every ordinary binding.
    ///
    /// <para>Read from the BINDING rather than from what the handler returned, which is what makes
    /// a <c>channel&lt;X&gt;</c> declaration verifiable. The platform mints and returns the channel;
    /// the handler's own value is the answer the MCP surface gets, and the FDC3 <c>IntentResult</c>
    /// arms are exclusive by schema (each is <c>additionalProperties: false</c>), so a channel
    /// binding answers FDC3 with the channel and nothing else.</para>
    /// </summary>
    private sealed record ResultChannelSpec(string BusChannelId, string? ContextType);
    public AppIntent? FindIntent(string intent, JsonElement? context, string? resultType)
    {
        var contextType = ContextType(context);
        var apps = IntentGroups(intent)
            .Where(g => contextType is null || BindingContextType(g) == contextType)
            .SelectMany(g => AppsOf(g, resultType))
            .ToList();
        return apps.Count == 0 ? null : new AppIntent { Intent = new IntentMetadata { Name = intent }, Apps = apps };
    }

    public IReadOnlyList<AppIntent> FindIntentsByContext(JsonElement context, string? resultType)
    {
        var contextType = ContextType(context);
        return resolver.Groups()
            .Where(g => g.Primary.Tool.Binding.Type == "intent" && g.Primary.Tool.Binding.Intent is not null)
            .Where(g => contextType is null || BindingContextType(g) == contextType)
            .GroupBy(g => g.Primary.Tool.Binding.Intent!)
            .Select(byIntent => new AppIntent
            {
                Intent = new IntentMetadata { Name = byIntent.Key },
                Apps = byIntent.SelectMany(g => AppsOf(g, resultType)).ToList(),
            })
            // An intent every one of whose candidates the result-type filter removed is not an
            // answer with an empty app list — it is not an answer. findIntent reports the same
            // situation as NoAppsFound, and the array form must agree with it.
            .Where(a => a.Apps.Count > 0)
            .OrderBy(a => a.Intent.Name, StringComparer.Ordinal)
            .ToList();
    }

    public Task<RaiseOutcome> RaiseAsync(string intent, JsonElement context, AppIdentifier app, CancellationToken ct)
    {
        // GATE 1 — is this a well-formed context AT ALL? Validated against the vendored FDC3
        // standard context schemas, with an unknown type degrading to the base one (see
        // ContextSchemaCatalog). This is a fact about the CONTEXT, independent of who is being
        // raised at: a payload calling itself `fdc3.instrument` with no `id` is malformed
        // wherever it is going, and this is the only gate a raise forwarded to a remote agent
        // ever gets, because that agent's inputSchema is not ours to see.
        //
        // GATE 2, below, is the target's own registered `inputSchema`, applied by the resolver:
        // a fact about the APP — does this desk accept this context? The order is deliberate.
        // Gate 1 is cheaper, needs no target, and its verdict is the same for every candidate,
        // so failing it first means an agent gets told its context is wrong rather than that
        // some app it never named would not take it. Both refusals wear ResolveError
        // .MalformedContext — the spec's only member for an unusable context — so the two are
        // told apart by their DETAIL, which the log carries: gate 1 names the standard schema
        // ("not a valid `fdc3.instrument`: …"), gate 2 names the app.
        if (contexts.Validate(context) is { } malformed)
        {
            return Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(ResolveError.MalformedContext, malformed));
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
                return Task.FromResult<RaiseOutcome>(Accept(intent, app.AppId, group.Name, resolved.Invocation, ChannelSpecFor(group, app.AppId), ct));
            case ProviderResolution.ValidationFailed v:
                // Gate 2's refusal, phrased so a log line cannot be mistaken for gate 1's: the
                // context is a legitimate one of its type and THIS app still will not take it.
                return Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(
                    ResolveError.MalformedContext, $"'{app.AppId}' does not accept this context: {v.Detail}"));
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
    private RaiseOutcome.Accepted Accept(string intent, string appId, string capability, ResolvedInvocation invocation, ResultChannelSpec? channel, CancellationToken ct)
    {
        var container = options.ContainerAgentName;

        if (invocation.TargetInstanceId is { } liveInstance)
        {
            var early = new IntentResolution
            {
                Intent = intent,
                Source = new AppIdentifier { AppId = appId, InstanceId = liveInstance, DesktopAgent = container },
            };
            var result = DispatchAsync(invocation, early, appId, liveInstance, channel, ct);
            return new RaiseOutcome.Accepted(early, result);
        }

        // Launch target: dispatch first (the kernel launches and raises), THEN read back the
        // instance the app registered, because IntentResolution.source.instanceId MUST be set
        // and the id does not exist until the launch lands. Resolution and result therefore
        // arrive together for a cold app — honest, and the app had to start anyway. The result
        // channel is read back the same way: `channel` here is always null, because a latent app
        // has no registration and so no binding to declare one.
        var deferred = DispatchThenResolveAsync(intent, appId, capability, invocation, ct);
        return new RaiseOutcome.Accepted(EarlyResolution: null, deferred);
    }

    private async Task<RaiseResult> DispatchAsync(
        ResolvedInvocation invocation, IntentResolution resolution, string appId, string instanceId, ResultChannelSpec? channel, CancellationToken ct)
    {
        try
        {
            var result = await dispatcher.DispatchAsync(invocation, progress: null, ct).ConfigureAwait(false);
            return new RaiseResult(resolution, ToIntentResult(result, appId, instanceId, channel));
        }
        catch (PlatformBusException ex)
        {
            // After resolution: the handler was reached, so this is a result-phase error.
            throw new Fdc3IntentException(Fdc3ErrorMap.ForDispatchFailure(ex, afterResolution: true), ex.Message);
        }
    }

    /// <summary>
    /// How long a launch-target raise waits, after its dispatch answered, for the launched instance
    /// to appear in the registry. The router answered only once the app registered with the
    /// PROVIDER; the bridge's registry hears of it through the provider's forward, which is sent
    /// without waiting, so it can trail by the length of one bus hop. Two seconds is generous for
    /// that and short beside the launch the caller has already paid for.
    /// </summary>
    internal static readonly TimeSpan LaunchRegistrationWait = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan LaunchRegistrationPoll = TimeSpan.FromMilliseconds(25);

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

        // The app is now running and registered. Read back the provider it became, because two
        // things that shape the answer exist only now: the instance id the resolution must name,
        // and the binding that says whether the result is a CHANNEL. Reading the channel spec
        // before the launch (as the live path can) would silently answer a launched app's
        // `channel<X>` with its handler's plain value instead of the stream it declared.
        var provider = await LaunchedProviderAsync(intent, appId, ct).ConfigureAwait(false);
        if (provider is null)
        {
            // The registry never caught up within the wait. Name the app id as the instance (a
            // best-effort id beats an empty one the schema forbids) and shape the result without
            // a binding. A channel cannot be minted honestly here: its creator would be an
            // instance id no registry lookup finds, so it would close at the next change.
            log.LogWarning("fdc3 raise of '{Intent}' launched '{App}' but no live instance registered within {Wait}; answering without its binding", intent, appId, LaunchRegistrationWait);
            var fallback = new IntentResolution
            {
                Intent = intent,
                Source = new AppIdentifier { AppId = appId, InstanceId = appId, DesktopAgent = options.ContainerAgentName },
            };
            return new RaiseResult(fallback, ToIntentResult(result, appId, appId, channel: null));
        }

        var instanceId = provider.App.InstanceId;
        var resolution = new IntentResolution
        {
            Intent = intent,
            Source = new AppIdentifier { AppId = appId, InstanceId = instanceId, DesktopAgent = options.ContainerAgentName },
        };
        return new RaiseResult(resolution, ToIntentResult(result, appId, instanceId, ChannelSpecOf(provider.Tool.Binding)));
    }

    /// <summary>
    /// The launched app's provider of <paramref name="intent"/>, waiting up to
    /// <see cref="LaunchRegistrationWait"/> for the registry to catch up. It is matched by INTENT
    /// across every group that declares it, not by the tool name the raise resolved through: a
    /// latent joins a group by the intents its directory entry lists, so the app may register the
    /// intent under a different tool name and land in another group. Looking only in the resolved
    /// group would then miss it every time and always pay the full wait.
    ///
    /// <para>It polls a cheap in-memory read rather than subscribing to registry changes, because
    /// the catalog is given the resolver seam, not the registry, and a few 25 ms reads on a path
    /// that has just paid for a window launch cost nothing worth widening that seam for.</para>
    /// </summary>
    private async Task<LiveProvider?> LaunchedProviderAsync(string intent, string appId, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            var provider = IntentGroups(intent)
                .SelectMany(g => g.Providers)
                .FirstOrDefault(p => p.App.AppId == appId &&
                    string.Equals(p.Tool.Binding.Intent, intent, StringComparison.Ordinal));
            if (provider is not null || _time.GetElapsedTime(started) >= LaunchRegistrationWait) return provider;
            await Task.Delay(LaunchRegistrationPoll, _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Wrap a container handler's result as an <see cref="IntentResult"/> — one of the schema's three
    /// exclusive arms.
    ///
    /// <para><b>Channel</b> comes first because it is decided by the BINDING, not by the handler: an
    /// intent whose binding names a result channel answers with a freshly minted per-raise
    /// PrivateChannel id over that channel. That ordering is the whole verifiability argument — a
    /// registered <c>channel&lt;X&gt;</c> cannot be dishonoured by a handler that returned a value
    /// instead, because the value never reaches this arm. (It is not lost: the MCP projection of the
    /// same call still returns it, which is how one tool serves an agent a summary and a Desktop
    /// Agent a stream.)</para>
    ///
    /// <para>Otherwise a JSON object is the <b>Context</b> arm (the app's own structured output,
    /// delivered as-is), and anything else — a null or absent result — is the <b>void</b> arm
    /// ("handled, nothing to return").</para>
    /// </summary>
    private IntentResult ToIntentResult(JsonElement result, string appId, string instanceId, ResultChannelSpec? channel)
    {
        if (channel is not null && resultChannels is not null)
        {
            // Only the Channel travels back: the key is reconstructible by the one caller that needs
            // it (the raise's holder binding) as (ContainerAgentName, id), because a channel this
            // branch minted is by construction the container's. Threading it through IntentResult
            // would put bridge bookkeeping on a spec-shaped wire type.
            return IntentResult.FromChannel(
                resultChannels.MintForContainerApp(appId, instanceId, channel.BusChannelId, channel.ContextType).Channel);
        }
        if (channel is not null)
        {
            // A channel binding with no registry composed in is a host that cannot honour the arm.
            // Fail the RESULT phase rather than quietly downgrading to the handler's value: a caller
            // that asked for a stream and was handed an object has been misled, and FDC3 has a
            // member for exactly this ("NoResultReturned").
            log.LogError("intent binding for '{App}' declares a result channel but no result-channel registry is composed in", appId);
            throw new Fdc3IntentException(ResultError.NoResultReturned, "this bridge cannot serve a channel intent result");
        }
        return result.ValueKind == JsonValueKind.Object ? IntentResult.FromContext(result) : IntentResult.Void;
    }

    /// <summary>
    /// The result-channel spec for the provider of <paramref name="capability"/> that
    /// <paramref name="appId"/> owns, or null when its binding declares none. Read from THAT
    /// provider's binding rather than the group's primary, for the same reason
    /// <see cref="AppsOf"/> reads <c>resultType</c> per provider: a merged capability group is
    /// several apps' claims, and one desk streaming does not make another one stream.
    /// </summary>
    private ResultChannelSpec? ChannelSpecFor(ProviderGroup capability, string appId) =>
        ChannelSpecOf(capability.Providers.FirstOrDefault(p => p.App.AppId == appId)?.Tool.Binding);

    private static ResultChannelSpec? ChannelSpecOf(ToolBinding? binding) =>
        binding?.ResultChannelId is { } busChannelId
            ? new ResultChannelSpec(busChannelId, ResultTypes.ContextTypeOf(binding.ResultType))
            : null;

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
    /// The <c>resultType</c> filter, applied per APP rather than per capability group.
    ///
    /// <para>The spec makes filtering mandatory: an optional context and/or <c>resultType</c> "may
    /// be specified, which the resolver MUST use to filter the returned applications such that each
    /// supports the specified input and result types" (<c>api/ref/DesktopAgent.md</c>), and the
    /// conformance suite pins the comparison to an exact type name — <c>findIntent("cTestingIntent",
    /// testContextX, "testContextZ")</c> returns only the app registered
    /// <c>cTestingIntent(testContextX) =&gt; testContextZ</c> (<c>api/conformance/Intents-Tests.md</c>).
    /// So this is an ordinal string equality, not a prefix or subtype relation.</para>
    ///
    /// <para><b>An app that declared nothing never matches a result-typed query.</b> That is the
    /// same conformance table's answer — app <b>G</b>, registered with no result type, is excluded
    /// from every result-typed search of the intent it shares — and it is the honest one here:
    /// silence means "we do not know what this returns", and reading unknown as "matches" would
    /// break the MUST in the direction that hurts, handing a caller who asked for a chart back an
    /// app that may never produce one. It is why declaring the field is worth an app team's time,
    /// and why the cost of not declaring it is visible rather than papered over.</para>
    ///
    /// <para>A launchable LATENT carries no binding at all — it is a directory entry, not a
    /// registration — so it cannot declare a result type and is excluded from result-typed discovery
    /// for exactly the reason above; result-typed discovery therefore sees only what is running.</para>
    ///
    /// <para><b>Channels are the one non-exact rule, and it widens in one direction only.</b>
    /// *"If intent resolution to an app returning a channel is requested without a specified context
    /// type, the desktop agent MUST include both apps that are registered as returning a channel and
    /// those registered as returning a channel with a specific type in the response"*
    /// (<c>api/ref/DesktopAgent.md</c>). So a bare <c>"channel"</c> request matches both
    /// <c>channel</c> and <c>channel&lt;X&gt;</c> declarations; a <c>"channel&lt;X&gt;"</c> request
    /// stays exact, because an app that promised only "a channel" has not promised one carrying
    /// <c>X</c>, and widening that way would hand a caller a stream of the wrong type. The
    /// conformance suite pins both halves against the same app set — <b>E</b> declares
    /// <c>sharedTestingIntent2(testContextY) =&gt; channel</c> and <b>F</b> declares
    /// <c>=&gt; channel&lt;testContextZ&gt;</c>:
    /// <c>findIntent("sharedTestingIntent2", testContextY, "channel")</c> returns E and F, while
    /// <c>findIntent("sharedTestingIntent2", testContextY, "channel&lt;testContextZ&gt;")</c>
    /// returns F alone (<c>api/conformance/Intents-Tests.md</c>).</para>
    /// </summary>
    private static bool MatchesResultType(string? declared, string? requested) =>
        string.IsNullOrEmpty(requested)
        || string.Equals(declared, requested, StringComparison.Ordinal)
        || (requested == "channel" && ResultTypes.IsChannel(declared));

    /// <summary>
    /// The AppMetadata for one capability group's candidates: live providers (instance known),
    /// then launchable latents (no instance — they are not running), each narrowed by
    /// <paramref name="requestedResultType"/> per <see cref="MatchesResultType"/>. Each is stamped
    /// with the container's assigned desktopAgent name, the third addressing level FDC3 bridging
    /// adds.
    ///
    /// <para><c>resultType</c> carries the provider's OWN declared output type — "the type of
    /// output returned for any intent specified during resolution" (<c>api.schema.json</c>) — read
    /// from that provider's binding rather than the group's primary. A capability group merges
    /// same-named tools from several apps, and the field is a per-app claim on the wire, so
    /// answering with the primary's value would attribute one desk's contract to another. An app
    /// that declared none leaves the field absent: the schema types it nullable precisely so an
    /// agent that does not know can say nothing.</para>
    /// </summary>
    private IEnumerable<AppMetadata> AppsOf(ProviderGroup group, string? requestedResultType)
    {
        var container = options.ContainerAgentName;
        foreach (var p in group.Providers)
        {
            var declared = p.Tool.Binding.ResultType;
            if (!MatchesResultType(declared, requestedResultType)) continue;
            yield return new AppMetadata
            {
                AppId = p.App.AppId,
                InstanceId = p.App.InstanceId,
                DesktopAgent = container,
                Title = p.App.AppTitle ?? p.Tool.Title,
                ResultType = declared,
            };
        }
        foreach (var l in group.Latents)
        {
            if (!MatchesResultType(null, requestedResultType)) continue;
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
