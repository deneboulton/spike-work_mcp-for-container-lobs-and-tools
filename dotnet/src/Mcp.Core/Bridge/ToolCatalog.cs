using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcp.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using Platform.Core.Bridge;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Mcp.Core.Bridge;

public sealed record CatalogTool
{
    public required string Name { get; init; }
    public string? Title { get; init; }
    public required string Description { get; init; }
    public required JsonElement InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public ToolAnnotations? Annotations { get; init; }
    public IReadOnlyList<IconDefinition> Icons { get; init; } = [];

    /// <summary>
    /// [MCP Apps] The <c>ui://</c> resource this tool's results render through, when the tool
    /// declared a view AND the client can render one. Null otherwise. Minted from the PRIMARY
    /// provider's app and view, like every other merged field, so same-named tools across desks
    /// present through the primary desk's view.
    /// </summary>
    public string? ViewUri { get; init; }

    /// <summary>
    /// [MCP Apps] Who may call the tool, as declared. Present only for a client that renders
    /// views. Null means the spec default of model and app.
    /// </summary>
    public IReadOnlyList<string>? Visibility { get; init; }

    /// <summary>
    /// Whether a call of this name can only ever reach a provider that declares it read-only:
    /// EVERY live provider annotates <c>readOnlyHint: true</c>, and the name has no launchable
    /// (latent) candidate. <see cref="Annotations"/> is the primary provider's alone, and a call can
    /// be routed to any provider (<c>targetAppId</c>, the elicited pick) or launch a latent, whose
    /// annotations nobody knows until it runs — so a decision that has to hold for every route,
    /// such as what a read-only API key may call, reads this and never <see cref="Annotations"/>.
    /// Fails closed: one provider that is silent or says otherwise, or one latent, makes it false.
    /// </summary>
    public bool ReadOnlyEverywhere { get; init; }
}

public sealed record ToolCallOutcome
{
    public required bool IsError { get; init; }
    public required string Text { get; init; }
    public JsonElement? Structured { get; init; }
    /// <summary>Resource links the handler attached, surfaced as resource_link content blocks.</summary>
    public IReadOnlyList<ResourceLink> ResourceLinks { get; init; } = [];
    /// <summary>
    /// Which app (or launch target) the catalog resolved the call to, when it got far
    /// enough to pick one. Null for a pre-dispatch failure (unknown/ambiguous tool).
    /// Carried purely so the Server layer can name the target in its MCP log narration —
    /// it is NOT part of the MCP result surface.
    /// </summary>
    public string? AnsweredBy { get; init; }

    /// <summary>
    /// The resolver found no app registering this name. Internal and set at exactly one exit, so
    /// the metric can be told "unknown" from "registered but failed" by the verdict itself —
    /// asking the registry again afterwards would race an app closing mid-call and bucket a
    /// genuine tool, and calling <c>Resolve</c> again would count the resolution twice.
    /// </summary>
    internal bool UnknownTool { get; init; }
}

/// <summary>
/// The MCP projection of the bridge's capabilities: it turns the groupings
/// <see cref="IProviderResolver"/> reports into MCP tools, and turns a tools/call into a
/// resolution, a dispatch and an MCP-shaped result. Routing rules themselves live in the
/// resolver — this type owns only what is MCP-specific about them.
///
/// When several apps register the same tool name, the exposed tool gains an optional
/// <c>targetAppId</c> argument: that argument IS how an MCP client names a target, so
/// the catalog strips it before handing the rest to the resolver as plain arguments.
/// An ambiguous call is offered to the user through <see cref="IInteractionGate"/>, and
/// falls back to failing fast with the candidate list when the client cannot elicit.
///
/// Launchable (latent) candidates: in kernel topology the <see cref="LaunchDirectory"/>
/// may declare apps that COULD handle a tool's intent but aren't running. Those appIds
/// join the targetAppId enum (marked "launch on demand"), and calls addressed to one
/// dispatch with a null instance — the Interop Router starts the app and waits for its
/// live registration before raising. The tool's schema always comes from a live
/// provider; latents never define surface, only extra resolution targets.
/// </summary>
public interface IToolCatalog
{
    /// <summary>
    /// The tool surface for one client. <paramref name="clientRendersViews"/> is the neutral
    /// form of "this client declared the MCP Apps extension with the HTML profile". It is the
    /// one per-client difference in the listing. A client that renders views gets each tool's
    /// view link and visibility, including app-only tools, which its host keeps from the model.
    /// A client that does not render views gets plain tools and no app-only ones: "If host does
    /// not support MCP Apps, tool behaves as standard tool (text-only fallback)" (apps.mdx), and
    /// an app-only tool has no text-only form. Defaults to false, the conservative direction.
    /// </summary>
    IReadOnlyList<CatalogTool> List(bool clientRendersViews = false);

    /// <summary>
    /// Execute a tool call, surfacing interim hop narration through
    /// <paramref name="progress"/> (see <see cref="IInvocationDispatcher"/>): the Server
    /// layer supplies a sink so it can relay <c>notifications/progress</c> and MCP log
    /// lines, and only the kernel topology ever reports through it. Pass a null sink when
    /// there is nothing to narrate to.
    ///
    /// <paramref name="gate"/> is the human-in-the-loop seam (see
    /// <see cref="IInteractionGate"/>): when several apps can handle a call and none was
    /// targeted, or when a resolved target is a launchable-but-closed app, the catalog
    /// asks the user through it. A gate that reports "unsupported" (a headless client, or
    /// <see cref="NullInteractionGate"/>) makes both cases fall back to the historical
    /// non-interactive behaviour — fail-fast with candidates, and automatic launch.
    ///
    /// <paramref name="taskAugmented"/> is the neutral (SDK-free) signal from the Server
    /// layer that the client opted this call into MCP tasks. It changes exactly one thing:
    /// how a <c>platform.deferredResult</c> reply is handled. When false (every client
    /// today), the deferral is ignored and the immediate value is returned synchronously —
    /// the single most important compatibility invariant. When true, the call is held open
    /// until the deferred terminal result arrives (or the approval window lapses). It
    /// trails <paramref name="ct"/> with a default so every non-task call site — and every
    /// existing test — is unchanged, itself the regression lock on today's path.
    /// </summary>
    /// <param name="trace">
    /// The caller's trace context when its request carried one (W3C <c>traceparent</c> in
    /// MCP's <c>_meta</c>), so the bridge's tool-call span continues the agent's trace;
    /// default when the request carried none.
    /// </param>
    /// <param name="clientRendersViews">
    /// Whether the calling client renders views (see <see cref="List"/>). A client that does not
    /// is refused an app-only tool, because it has no views and so every call it makes is the
    /// model's. The model is the one caller "app" visibility rules out, and for such a client
    /// no host is there to enforce it.
    /// </param>
    /// <param name="clientKeyId">
    /// The id of the API key the caller authenticated with, when the front end authenticates by
    /// key; recorded on the tool-call span as <see cref="McpDiagnostics.ClientKeyIdTag"/> for audit
    /// and nowhere else. Null when callers are not authenticated.
    /// </param>
    Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, JsonElement>? arguments, IProgress<InvocationProgress>? progress, IInteractionGate gate, CancellationToken ct, bool taskAugmented = false, ActivityContext trace = default, bool clientRendersViews = false, string? clientKeyId = null);
}

public sealed class ToolCatalog(
    IProviderResolver resolver,
    IInvocationDispatcher dispatcher,
    BridgeOptions options,
    ILogger<ToolCatalog> log,
    IDeferredInvocationRegistry? deferrals = null,
    McpDiagnostics? diagnostics = null) : IToolCatalog
{
    public const string TargetAppIdArg = "targetAppId";

    /// <summary>
    /// The sentence every declined interaction carries, and the reason it does not say "the user".
    ///
    /// <para>An elicitation answer is <c>accept</c>, <c>decline</c> or <c>cancel</c>. There is no
    /// "I could not ask", so a client that does not implement the prompt has no honest reply and
    /// sends one of the refusals anyway — measured: the Claude Code desktop app answers in
    /// milliseconds with nothing shown to anybody, a known gap in that surface while its CLI
    /// renders the same request. The bridge sees a refusal and cannot tell which happened, so it
    /// reports the refusal and stops short of attributing it to a person who may never have been
    /// asked. Saying "the user declined" would put a decision in someone's mouth on the strength
    /// of a client's silence.</para>
    ///
    /// <para>Every refusal therefore also hands back a route that needs no human at all, which is
    /// what turns an unanswerable question into a retry instead of a dead end.</para>
    /// </summary>
    private const string DeclineIsAmbiguous =
        "A client answers this way both when a person refuses and when it cannot put the question " +
        "to them at all, and the two are indistinguishable on the wire.";

    // The deferral table is shared with the ControlPlane (which resolves entries from
    // task.complete frames); Program.cs injects the singleton. It stays optional because
    // deferral correlation is an opt-in leaf concern — a catalog that never sees a
    // task-augmented call needs a table only to have somewhere to look nothing up.
    private readonly IDeferredInvocationRegistry _deferrals = deferrals ?? new DeferredInvocationRegistry();

    // Routing is a shared rule set — which app handles a name, how a named target and a
    // launchable candidate are honoured, whether the arguments satisfy the registered schema
    // — so it is injected rather than owned. This catalog is the MCP *projection* on top of
    // it: everything below here is about how MCP phrases and shapes a call, never about who
    // answers it. That split is what lets a second front end reuse the routing without
    // inheriting MCP's vocabulary.
    private readonly IProviderResolver _resolver = resolver;

    public IReadOnlyList<CatalogTool> List(bool clientRendersViews = false)
    {
        return _resolver.Groups()
            .Where(group => clientRendersViews || ModelMayCall(group.Primary.Tool))
            .Select(group => Present(Project(group), group.Primary, clientRendersViews))
            .ToList();
    }

    /// <summary>
    /// "visibility defaults to ["model", "app"] if omitted" (apps.mdx, <i>Visibility</i>), so
    /// only a declared list that leaves the model out makes a tool app-only.
    /// </summary>
    private static bool ModelMayCall(ToolDefinition tool) =>
        tool.Visibility is not { } visibility || visibility.Contains(ToolVisibility.Model);

    /// <summary>
    /// Add the presentation fields for a client that can use them. Kept apart from
    /// <see cref="Project"/> so the merge rules stay one function and the per-client decision is
    /// visibly a single, separate step.
    /// </summary>
    private static CatalogTool Present(CatalogTool tool, LiveProvider primary, bool clientRendersViews) =>
        clientRendersViews
            ? tool with
            {
                ViewUri = primary.Tool.View is { } view ? McpAppsProtocol.ViewUri(primary.App.AppId, view) : null,
                Visibility = primary.Tool.Visibility,
            }
            : tool;

    /// <summary>
    /// One capability name as one MCP tool, the same for every client: a single provider's tool
    /// as registered, or several providers merged behind a <c>targetAppId</c> argument.
    /// </summary>
    private static CatalogTool Project(ProviderGroup group)
    {
        var name = group.Name;
        var providers = group.Providers;
        var primary = group.Primary;
        var latents = group.Latents;
        var readOnlyEverywhere = latents.Count == 0 && providers.All(p => p.Tool.Annotations?.ReadOnlyHint == true);
        if (providers.Count == 1 && latents.Count == 0)
        {
            return new CatalogTool
            {
                Name = name,
                ReadOnlyEverywhere = readOnlyEverywhere,
                Title = primary.Tool.Title,
                Description = primary.Tool.Description,
                InputSchema = primary.Tool.InputSchema,
                OutputSchema = primary.Tool.OutputSchema,
                // Annotations/icons are the primary provider's — hints and branding
                // are properties of the capability, and a single provider owns it.
                Annotations = primary.Tool.Annotations,
                Icons = primary.Tool.Icons ?? [],
            };
        }

        var appIds = providers.Select(p => p.App.AppId).Concat(latents.Select(l => l.AppId)).ToList();
        var described = string.Join(", ", providers
            .Select(p => $"{p.App.AppId} ({p.App.AppTitle ?? p.App.AppId}, running)")
            .Concat(latents.Select(l => $"{l.AppId} ({l.Title ?? l.AppId}, not running — will be launched on demand)")));
        return new CatalogTool
        {
            Name = name,
            ReadOnlyEverywhere = readOnlyEverywhere,
            Title = primary.Tool.Title,
            Description =
                $"{primary.Tool.Description}\n\nMultiple apps can handle this tool: {described}. " +
                $"Pass '{TargetAppIdArg}' to choose which app handles the call.",
            InputSchema = InjectTargetAppId(primary.Tool.InputSchema, appIds),
            OutputSchema = primary.Tool.OutputSchema,
            Annotations = primary.Tool.Annotations,
            // Branding follows the capability, so the merged tool carries every
            // desk's icons — live providers AND launchable latents. That is the
            // point of pushing app-registry icons into the LaunchDirectory: a
            // launchable desk's monogram appears on the shared tool before its
            // window ever opens.
            Icons = MergeIcons(group),
        };
    }

    /// <summary>
    /// One measurement per call, wrapped around the whole projection rather than threaded through
    /// its several exits — <see cref="ToolCallOutcome.IsError"/> already carries the verdict, so
    /// there is exactly one place that needs to read it.
    /// </summary>
    public async Task<ToolCallOutcome> CallAsync(string name, IDictionary<string, JsonElement>? arguments, IProgress<InvocationProgress>? progress, IInteractionGate gate, CancellationToken ct, bool taskAugmented = false, ActivityContext trace = default, bool clientRendersViews = false, string? clientKeyId = null)
    {
        // ActivityKind.Server, parented to the caller's context when it sent one: from the
        // agent's point of view the bridge is the server that took its request, and its trace
        // should read that way — one trace from the agent, through this span, down to the
        // dispatch span the bus leg records, rather than a fresh root at the bridge's door.
        using var activity = diagnostics?.StartActivity(McpDiagnostics.ToolCallActivityName, ActivityKind.Server, trace);
        activity?.SetTag(DiagnosticTags.Tool, name);
        if (clientKeyId is not null) activity?.SetTag(McpDiagnostics.ClientKeyIdTag, clientKeyId);
        var started = Stopwatch.GetTimestamp();
        var outcome = DiagnosticOutcomes.Error;
        var unknownTool = false;
        try
        {
            var result = await CallCoreAsync(name, arguments, progress, gate, ct, taskAugmented, clientRendersViews).ConfigureAwait(false);
            outcome = result.IsError ? DiagnosticOutcomes.Error : DiagnosticOutcomes.Ok;
            unknownTool = result.UnknownTool;
            activity?.SetTag(DiagnosticTags.TargetAppId, result.AnsweredBy);
            return result;
        }
        catch (OperationCanceledException)
        {
            // tasks/cancel is a first-class MCP operation, and CallCoreAsync deliberately rethrows
            // on a cancelled token so the executor can mark the task Cancelled. Recording that as
            // an error would contradict the task store's own verdict on the same call.
            outcome = DiagnosticOutcomes.Cancelled;
            throw;
        }
        finally
        {
            activity?.SetTag(DiagnosticTags.Outcome, outcome);
            activity?.SetStatus(outcome switch
            {
                DiagnosticOutcomes.Ok => ActivityStatusCode.Ok,
                DiagnosticOutcomes.Cancelled => ActivityStatusCode.Unset,
                _ => ActivityStatusCode.Error,
            });
            diagnostics?.ToolCallSettled(name, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds, unknownTool);
        }
    }

    private async Task<ToolCallOutcome> CallCoreAsync(string name, IDictionary<string, JsonElement>? arguments, IProgress<InvocationProgress>? progress, IInteractionGate gate, CancellationToken ct, bool taskAugmented, bool clientRendersViews)
    {
        // targetAppId is MCP's way of naming a target — an injected argument rather than a
        // field of the call — so it is peeled off here and the remainder handed to the
        // resolver as the arguments its schema will judge.
        var args = new JsonObject();
        string? targetAppId = null;
        if (arguments is not null)
        {
            foreach (var (key, value) in arguments)
            {
                if (key == TargetAppIdArg)
                {
                    targetAppId = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    continue;
                }
                args[key] = JsonNode.Parse(value.GetRawText());
            }
        }

        // An app-only tool is decided BEFORE resolution for a client that cannot render views.
        // Resolution can stop at an ambiguity, and handling that asks the user which desk should
        // answer, or tells the model to retry with targetAppId. For a tool this client was never
        // shown, either one reveals it and asks a question whose only right answer is "neither".
        // The rule here is the group's: refuse when no live provider lets the model call it. A
        // group where only SOME providers are app-only gets past this check, and the resolved
        // provider is judged after resolution below. A refused call never reaches the resolver, so
        // it records no resolution verdict, which is correct: nothing was asked to resolve.
        if (!clientRendersViews
            && _resolver.Groups().FirstOrDefault(g => g.Name == name) is { } group
            && !group.Providers.Any(p => ModelMayCall(p.Tool)))
        {
            return AppOnlyRefusal(name, answeredBy: null);
        }

        var resolution = _resolver.Resolve(name, args, targetAppId);

        // (a) Ambiguity resolution — the resolver's one deliberate non-answer. Several apps
        // can handle this call and none was named. If the client declared the elicitation
        // capability the gate asks the user to pick — a titled single-select of live +
        // launchable candidates — and we re-resolve as if that pick had arrived as
        // targetAppId. If it cannot elicit (headless client, or NullInteractionGate) the
        // gate reports Unsupported, the Ambiguous outcome stands, and the switch below
        // turns it into the fail-fast candidate list. That capability-gated degradation is
        // the whole design — an agent that can't show a dialog still gets a deterministic,
        // machine-readable error telling it to retry with a target.
        if (resolution is ProviderResolution.Ambiguous ambiguous)
        {
            var pick = await gate.PickCandidateAsync(
                $"More than one app can handle '{name}'. Which should handle this call?",
                BuildCandidates(ambiguous.Group),
                ct).ConfigureAwait(false);
            switch (pick.Result)
            {
                case PickResult.Picked:
                    resolution = _resolver.Resolve(name, args, pick.PickedId);
                    break;
                case PickResult.Declined:
                    return Error(
                        $"the choice of app for '{name}' was declined, so the call was not made. " +
                        $"{DeclineIsAmbiguous} Call again with '{TargetAppIdArg}' set to one of: " +
                        $"{DescribeCandidates(ambiguous.Group)}.");
            }
        }

        if (resolution is not ProviderResolution.Resolved resolved)
        {
            // Every non-answer becomes an MCP error, phrased for an agent that has to
            // decide what to try next: name the tool, name the candidates it could have
            // targeted, quote the schema complaint verbatim.
            return resolution switch
            {
                ProviderResolution.Ambiguous a => Error(
                    $"multiple apps can handle '{name}': {DescribeCandidates(a.Group)}. " +
                    $"Call again with '{TargetAppIdArg}' set to one of them."),
                ProviderResolution.TargetNotFound t => Error(
                    $"no app '{t.TargetAppId}' can handle tool '{name}'; " +
                    $"candidates: {DescribeCandidates(t.Group)}"),
                ProviderResolution.ValidationFailed v => Error(
                    $"arguments failed the tool's registered schema: {v.Detail}"),
                _ => UnknownToolError(name),
            };
        }

        // Visibility is judged again on the RESOLVED provider's declaration, not the listed
        // primary's: the desk that would run the call is the one whose rule applies. This catches
        // the mixed group the pre-resolution check lets through. It runs before any launch-consent
        // dialog or dispatch, so a refused call costs the user nothing and the desk never sees it.
        if (!clientRendersViews && !ModelMayCall(resolved.Tool))
        {
            return AppOnlyRefusal(name, answeredBy: resolved.Invocation.TargetAppId);
        }

        var invocation = resolved.Invocation;

        // (b) Launch consent. The resolved target is a launchable-but-closed app (a null
        // instance only ever comes from a latent match). With elicitation we ask before
        // opening a window; a decline is a clean structured error, not a launch. Without
        // the capability the gate reports Unsupported and we proceed to dispatch exactly
        // as before — the kernel's Interop Router launches on demand, today's behaviour.
        // Deliberately AFTER resolution (which validates the arguments): a call that would
        // be rejected anyway must never cost the user a consent dialog, or an app launch.
        if (invocation.TargetInstanceId is null)
        {
            var launchAppId = invocation.TargetAppId;
            var confirm = await gate.ConfirmAsync(
                $"'{launchAppId}' isn't running. Launch it to handle '{name}'?", ct).ConfigureAwait(false);
            if (confirm == ConfirmResult.Declined)
            {
                return Error(
                    $"launching '{launchAppId}' was declined, so '{name}' was not run. " +
                    $"{DeclineIsAmbiguous} Open '{launchAppId}' yourself, or call again with " +
                    $"'{TargetAppIdArg}' set to an app that is already running.")
                    with { AnsweredBy = launchAppId };
            }
            // Confirmed or Unsupported → fall through and dispatch (launch proceeds).
        }

        // Timeout sequencing (the reason elicitation is awaited ABOVE this line, not
        // below it): the invocation deadline the resolver computed is a budget for the APP
        // to answer, and it only begins ticking when the dispatcher starts the bus request
        // inside DispatchAsync. Because every gate call is awaited before we get here,
        // arbitrary human think-time (picking a desk, confirming a launch) is spent
        // entirely outside that budget — a person mulling a dialog can never cause the
        // app-invocation to time out. The deadline clock effectively starts here.
        var timeout = invocation.Timeout;
        try
        {
            var answeredBy = invocation.TargetAppId;
            var raw = await dispatcher.DispatchAsync(invocation, progress, ct).ConfigureAwait(false);

            // Outputs are a contract too: when the app registered an outputSchema, the
            // (structured) result must honour it — enforced here, not just in the app, so an
            // MCP client can trust structuredContent regardless of which app answered.
            ToolCallOutcome Finalize(JsonElement structured, IReadOnlyList<ResourceLink> links)
            {
                if (resolved.Tool.OutputSchema is { } outputSchema)
                {
                    var outputError = SchemaCheck.Validate(outputSchema, structured);
                    if (outputError is not null)
                    {
                        log.LogWarning("tool {Tool} → {AppId} returned a result violating its outputSchema: {Error}",
                            name, answeredBy, outputError);
                        return Error(
                            $"the app '{answeredBy}' answered, but its response violates the tool's registered outputSchema: {outputError}")
                            with { AnsweredBy = answeredBy };
                    }
                }
                return new ToolCallOutcome
                {
                    IsError = false,
                    Text = JsonSerializer.Serialize(structured, PlatformJson.Options),
                    Structured = structured,
                    ResourceLinks = links,
                    AnsweredBy = answeredBy,
                };
            }

            // Deferred result: the app answered "pending now, terminal result later". How we
            // treat it is the whole tasks feature, and it turns entirely on whether the
            // client opted into MCP tasks for THIS call.
            if (PayloadType.Of(raw) == DeferredResultEnvelope.TypeName)
            {
                var deferred = PlatformJson.Deserialize<DeferredResultEnvelope>(raw)!;

                // Not task-augmented → today's behaviour EXACTLY: hand back the immediate
                // value (PENDING_APPROVAL) and its links synchronously. The deferral is
                // dropped; the human's later decision surfaces only in the blotter, as before.
                if (!taskAugmented)
                {
                    return Finalize(deferred.Immediate ?? EmptyObject, deferred.ResourceLinks);
                }

                // Task-augmented → hold the invocation open for the real terminal result,
                // correlated by the app-minted deferralId. This runs inside a background task
                // (the Server layer created the MCP task and returned CreateTaskResult already),
                // so blocking here is exactly right — we are the task's body.
                var key = IDeferredInvocationRegistry.Key(answeredBy, deferred.DeferralId);
                using var handle = _deferrals.Register(key);

                // The approval window is a SEPARATE clock from the raise deadline above: the
                // raise budget already elapsed getting PENDING_APPROVAL back; this bounds a
                // human deciding. Linked to ct so an MCP tasks/cancel (which trips ct via the
                // task store) interrupts the wait too.
                using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
                window.CancelAfter(TimeSpan.FromMilliseconds(options.TaskApprovalTimeoutMs));
                JsonElement terminalRaw;
                try
                {
                    terminalRaw = await handle.Completion.WaitAsync(window.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // ct cancelled → a real tasks/cancel: propagate so the executor records
                    // the task Cancelled (not a spurious Failed).
                    if (ct.IsCancellationRequested) throw;
                    // Otherwise the approval window lapsed: no decision in time → Failed task.
                    log.LogWarning("deferred tool {Tool} → {AppId} ({DeferralId}) not resolved within {Window}ms",
                        name, answeredBy, deferred.DeferralId, options.TaskApprovalTimeoutMs);
                    return Error(
                        $"'{name}' was submitted to '{answeredBy}' but no decision arrived within " +
                        $"{options.TaskApprovalTimeoutMs / 1000}s, so the task did not complete.")
                        with { AnsweredBy = answeredBy };
                }

                // The late result may itself be a platform.toolResult wrapper carrying links,
                // so run it through the same unwrap+validate machinery as any reply.
                var (terminal, terminalLinks) = UnwrapResult(terminalRaw);
                return Finalize(terminal, terminalLinks);
            }

            // A handler may wrap its (immediate, terminal) result to attach resource_link
            // content blocks. Unwrap so outputSchema validation sees the STRUCTURED result.
            var (result, resourceLinks) = UnwrapResult(raw);
            return Finalize(result, resourceLinks);
        }
        catch (PlatformBusException ex)
        {
            var target = invocation.TargetAppId;
            log.LogWarning("tool call {Tool} → {AppId} failed: {Code} {Message}", name, target, ex.Code, ex.Message);
            return Error(ex.Code switch
            {
                ErrorCodes.Timeout =>
                    $"the app '{target}' did not answer within {timeout.TotalSeconds:F0}s — it may be busy or awaiting user input",
                ErrorCodes.Disconnected =>
                    "the platform bus is currently disconnected; try again shortly",
                _ => $"{ex.Code}: {ex.Message}",
            }) with { AnsweredBy = target };
        }
    }

    /// <summary>
    /// Splits a dispatch result into (structured result, resource links). If the payload
    /// carries the <see cref="ToolResultEnvelope.TypeName"/> discriminator it is a wrapper:
    /// return its <c>structured</c> (or an empty object if it only carried links) plus its
    /// links. Otherwise the payload IS the structured result and there are no links — the
    /// plain-value path a handler with nothing to link takes.
    /// </summary>
    private static (JsonElement Result, IReadOnlyList<ResourceLink> Links) UnwrapResult(JsonElement raw)
    {
        if (PayloadType.Of(raw) != ToolResultEnvelope.TypeName)
        {
            return (raw, []);
        }
        var envelope = PlatformJson.Deserialize<ToolResultEnvelope>(raw);
        var structured = envelope?.Structured ?? EmptyObject;
        return (structured, envelope?.ResourceLinks ?? []);
    }

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>
    /// Icons for a merged tool: every live provider's tool icons followed by each
    /// launchable candidate's registry icons, de-duplicated by <c>Src</c> (first wins)
    /// so the same desk listed twice doesn't double up. Order is providers-then-latents
    /// to match the targetAppId enum's ordering.
    /// </summary>
    private static IReadOnlyList<IconDefinition> MergeIcons(ProviderGroup group)
    {
        var merged = new List<IconDefinition>();
        var seen = new HashSet<string>();
        void Add(IconDefinition? icon)
        {
            if (icon is not null && seen.Add(icon.Src)) merged.Add(icon);
        }
        foreach (var p in group.Providers)
            foreach (var icon in p.Tool.Icons ?? []) Add(icon);
        foreach (var l in group.Latents)
            foreach (var icon in l.Icons ?? []) Add(icon);
        return merged;
    }

    /// <summary>
    /// The candidate list for an ambiguity elicitation: every live provider (running)
    /// then every launchable latent (not running — will be launched), in the same order
    /// as the targetAppId enum. Id is the appId the catalog routes on; Label is the
    /// human string the client renders in its picker.
    /// </summary>
    private static IReadOnlyList<InteractionCandidate> BuildCandidates(ProviderGroup group)
    {
        var candidates = new List<InteractionCandidate>(group.CandidateCount);
        foreach (var p in group.Providers)
            candidates.Add(new InteractionCandidate(p.App.AppId, $"{p.App.AppId} (running)"));
        foreach (var l in group.Latents)
            candidates.Add(new InteractionCandidate(l.AppId, $"{l.AppId} (not running — will be launched)"));
        return candidates;
    }

    private static string DescribeCandidates(ProviderGroup group) =>
        string.Join(", ", group.Providers.Select(p => $"{p.App.AppId} (running)")
            .Concat(group.Latents.Select(l => $"{l.AppId} (launchable)")));

    private static JsonElement InjectTargetAppId(JsonElement schema, List<string> appIds)
    {
        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        var properties = node["properties"]?.AsObject();
        if (properties is null)
        {
            properties = [];
            node["properties"] = properties;
        }
        properties[TargetAppIdArg] = new JsonObject
        {
            ["type"] = "string",
            ["enum"] = new JsonArray([.. appIds.Select(id => JsonValue.Create(id))]),
            ["description"] = "Which app should handle this call (required when several apps provide the tool).",
        };
        return JsonSerializer.SerializeToElement(node, PlatformJson.Options);
    }

    /// <summary>
    /// The one exit whose name the metrics will not record (they take
    /// <see cref="DiagnosticBuckets.Unknown"/> instead), so it is the one exit that logs: the
    /// warning keeps the verbatim name where an unbounded string is free, the same split
    /// <c>mcpbridge.fdc3.requests.rejected</c> makes with its offender.
    /// </summary>
    private ToolCallOutcome UnknownToolError(string name)
    {
        log.LogWarning("tools/call named {Tool}, which no app registers", name);
        return Error($"unknown tool '{name}' — it may have been unregistered (app closed?)") with { UnknownTool = true };
    }

    /// <summary>One wording for both places an app-only tool is refused, so the two cannot drift.</summary>
    private static ToolCallOutcome AppOnlyRefusal(string name, string? answeredBy) =>
        Error(
            $"'{name}' is callable only from an MCP Apps view (visibility: app), and this client " +
            $"did not declare that it renders views ({McpAppsProtocol.ExtensionId}).")
            with { AnsweredBy = answeredBy };

    private static ToolCallOutcome Error(string message) => new()
    {
        IsError = true,
        Text = message,
        Structured = null,
    };
}
