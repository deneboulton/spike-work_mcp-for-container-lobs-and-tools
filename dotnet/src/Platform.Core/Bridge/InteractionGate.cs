namespace Platform.Core.Bridge;

/// <summary>
/// A neutral candidate offered to the user when a call has to be disambiguated:
/// <see cref="Id"/> is what the catalog routes on (an appId), <see cref="Label"/> is the
/// human-readable string a client renders in its picker ("fx-trader (running)",
/// "fx-sales (not running — will be launched)").
/// </summary>
public sealed record InteractionCandidate(string Id, string Label);

/// <summary>Neutral outcome of a single-select pick.</summary>
public enum PickResult
{
    /// <summary>The user chose a candidate; <see cref="CandidatePick.PickedId"/> is set.</summary>
    Picked,
    /// <summary>The user explicitly declined / cancelled without choosing.</summary>
    Declined,
    /// <summary>The client cannot elicit (no capability) — caller should take its non-interactive path.</summary>
    Unsupported,
}

/// <summary>Neutral outcome of a yes/no confirmation.</summary>
public enum ConfirmResult
{
    Confirmed,
    Declined,
    /// <summary>The client cannot elicit (no capability) — caller should take its non-interactive path.</summary>
    Unsupported,
}

/// <summary>
/// A neutral description of the one thing the gate needs a human to answer. It is the
/// payload of <see cref="InteractionRequiredException"/>, and it is deliberately
/// protocol-free: <see cref="Key"/> is a stable server-assigned identifier the answer
/// comes back under, <see cref="Prompt"/> is what the human reads, and
/// <see cref="Candidates"/> is null for a yes/no confirmation and non-empty for a pick.
/// A front end turns this into whatever its own wire calls "ask the user".
/// </summary>
public sealed record InteractionRequest(string Key, string Prompt, IReadOnlyList<InteractionCandidate>? Candidates);

/// <summary>
/// Thrown by a gate that cannot answer within the current call and needs the caller to
/// come back with the answer. This is the neutral shape of a *stateless* human round trip:
/// the front end abandons this attempt, asks the user, and the client re-issues the same
/// call carrying the answer, at which point the gate answers from it without asking again.
///
/// <para>It is an exception rather than a third <c>PickResult</c> because there is no
/// result to return: the call genuinely has no answer yet, and every frame between the
/// gate and the front end has to unwind. <see cref="IInteractionGate"/>'s contract is
/// therefore three-valued in practice — answered, unsupported, or "not without another
/// round trip" — and only the front end knows how to perform that round trip.</para>
///
/// <para>Core defines it (rather than the MCP surface) because it travels up through
/// protocol-neutral code — <c>ToolCatalog</c> is the frame it unwinds through — and Core
/// must stay free of any MCP SDK type. The MCP surface catches it at the handler boundary
/// and converts it to that protocol's own input-required result.</para>
/// </summary>
public sealed class InteractionRequiredException(InteractionRequest request)
    : Exception($"input required from the user: {request.Key}")
{
    public InteractionRequest Request { get; } = request;
}

/// <summary>Result of <see cref="IInteractionGate.PickCandidateAsync"/>.</summary>
public sealed record CandidatePick(PickResult Result, string? PickedId)
{
    public static readonly CandidatePick Unsupported = new(PickResult.Unsupported, null);
    public static readonly CandidatePick Declined = new(PickResult.Declined, null);
    public static CandidatePick Pick(string id) => new(PickResult.Picked, id);
}

/// <summary>
/// The seam through which the bridge asks a *human* to resolve something mid-call — today,
/// MCP elicitation carried as a Multi Round-Trip Request (SEP-2322, SEP-1330 single-select
/// shapes). It exists as an interface in Core for two reasons that together make it
/// mandatory:
///
/// <para><b>Core must not see the MCP SDK.</b> Elicitation is a client-facing wire
/// concern; the SDK mapping (schema construction, capability check, ElicitAsync) lives
/// only in the Server composition root, exactly like <c>McpSurfaceMap</c> and
/// <c>McpProgressRelay</c>. ToolCatalog expresses the *need* — "pick one of these
/// candidates", "confirm this launch" — in neutral terms and never knows how the answer
/// was obtained.</para>
///
/// <para><b>One shape for both revisions.</b> Under SEP-2322 the server returns an
/// input-required result and the client re-issues the call carrying the answer, rather
/// than the server calling the client mid-request. Both methods below therefore have a
/// third outcome — <see cref="InteractionRequiredException"/>, "not without another round
/// trip" — which only the front end can perform. Keeping the need behind this one
/// interface is what kept ToolCatalog's decision logic (when to disambiguate, when to ask
/// before launching) untouched across that migration.</para>
///
/// <para><b>Capability-gated, cheap to no-op.</b> A client that did not declare the
/// elicitation capability must see exactly the historical behaviour — fail-fast with
/// candidates on ambiguity, automatic launch on a latent target. So both methods return
/// an <c>Unsupported</c> result the catalog reads as "take your non-interactive path".
/// <see cref="NullInteractionGate"/> is that no-op, and a real gate returns Unsupported
/// the instant it sees no client capability, before touching the wire.</para>
/// </summary>
public interface IInteractionGate
{
    /// <summary>
    /// Ask the user to pick one candidate. Returns <see cref="PickResult.Unsupported"/>
    /// when the client cannot elicit (caller then fails fast with the candidate list),
    /// <see cref="PickResult.Declined"/> when the user declined/cancelled, or the picked id.
    /// </summary>
    Task<CandidatePick> PickCandidateAsync(string prompt, IReadOnlyList<InteractionCandidate> candidates, CancellationToken ct);

    /// <summary>
    /// Ask the user to confirm an action (e.g. launching a closed app). Returns
    /// <see cref="ConfirmResult.Unsupported"/> when the client cannot elicit (caller then
    /// proceeds as it would without elicitation), else confirmed / declined.
    /// </summary>
    Task<ConfirmResult> ConfirmAsync(string prompt, CancellationToken ct);
}

/// <summary>
/// The no-op gate: every request reports "unsupported", so the catalog takes its exact
/// non-interactive path. Used wherever there is no MCP session to elicit through (and by
/// Core unit tests that aren't exercising elicitation).
/// </summary>
public sealed class NullInteractionGate : IInteractionGate
{
    public static readonly NullInteractionGate Instance = new();
    private NullInteractionGate() { }

    public Task<CandidatePick> PickCandidateAsync(string prompt, IReadOnlyList<InteractionCandidate> candidates, CancellationToken ct) =>
        Task.FromResult(CandidatePick.Unsupported);

    public Task<ConfirmResult> ConfirmAsync(string prompt, CancellationToken ct) =>
        Task.FromResult(ConfirmResult.Unsupported);
}
