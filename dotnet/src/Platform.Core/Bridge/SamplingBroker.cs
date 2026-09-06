namespace Platform.Core.Bridge;

/// <summary>One neutral chat message handed to the broker (role + plain text).</summary>
public sealed record SamplingChatTurn(string Role, string Text);

/// <summary>
/// A neutral (SDK-free) sampling request: the messages to complete plus the optional
/// system prompt and token cap. <see cref="AppId"/> is carried for logging/attribution.
/// </summary>
public sealed record SamplingRequest(
    string AppId,
    IReadOnlyList<SamplingChatTurn> Messages,
    string? SystemPrompt,
    int? MaxTokens);

/// <summary>Outcome kind of a sampling attempt.</summary>
public enum SamplingResultKind
{
    /// <summary>A connected sampling-capable client's LLM produced a completion.</summary>
    Completed,
    /// <summary>No connected MCP session declared the sampling capability — an honest, in-UI error.</summary>
    NoCapableClient,
}

/// <summary>Neutral result of <see cref="ISamplingBroker.CompleteAsync"/>.</summary>
public sealed record SamplingOutcome(SamplingResultKind Kind, string? Text, string? Model, string? StopReason)
{
    public static readonly SamplingOutcome NoCapableClient = new(SamplingResultKind.NoCapableClient, null, null, null);
    public static SamplingOutcome Completed(string text, string? model, string? stopReason) =>
        new(SamplingResultKind.Completed, text, model, stopReason);
}

/// <summary>
/// The seam through which the bridge asks "the connected client's LLM" to complete a set of
/// messages — today MCP sampling (2025-11-25 <c>sampling/createMessage</c>). It exists as an
/// interface in Core for the same two reasons the elicitation gate does, which together make
/// it mandatory:
///
/// <para><b>Core must not see the MCP SDK.</b> Sampling is a client-facing wire concern; the
/// SDK mapping (session selection, capability check, <c>McpServer.SampleAsync</c>) lives only
/// in the Server composition root — exactly like <c>McpElicitationGate</c> and
/// <c>McpSurfaceMap</c>. <see cref="SamplingCoordinator"/> expresses the NEED neutrally and
/// never learns which client answered.</para>
///
/// <para><b>The final 2026-07-28 revision removes the wire this need rode on.</b> Sampling is
/// deprecated (SEP-2577) and survives only as a Multi Round-Trip Request (SEP-2322) inside a
/// client's own in-flight request — which a desk-initiated request never has. Keeping the need
/// behind this one interface means the Server-side implementation is still the only code that
/// changes, but the honest outcome for a stateless client is <see cref="SamplingOutcome.NoCapableClient"/>;
/// the coordinator's routing and that capability-gated honest-error behaviour are exactly what
/// make the deprecation survivable.</para>
/// </summary>
public interface ISamplingBroker
{
    /// <summary>
    /// Ask a connected sampling-capable client's LLM to complete the request. Returns a
    /// <see cref="SamplingResultKind.Completed"/> outcome with the text, or
    /// <see cref="SamplingOutcome.NoCapableClient"/> when no connected session declared the
    /// sampling capability (a clean result, NOT an exception — the coordinator maps it to a
    /// structured error the desk renders in-UI).
    /// </summary>
    Task<SamplingOutcome> CompleteAsync(SamplingRequest request, CancellationToken ct);
}

/// <summary>
/// The no-op broker: always "no capable client". Used wherever there is no MCP session to
/// sample through (and by Core unit tests that aren't exercising a real broker).
/// </summary>
public sealed class NullSamplingBroker : ISamplingBroker
{
    public static readonly NullSamplingBroker Instance = new();
    private NullSamplingBroker() { }

    public Task<SamplingOutcome> CompleteAsync(SamplingRequest request, CancellationToken ct) =>
        Task.FromResult(SamplingOutcome.NoCapableClient);
}

/// <summary>One candidate MCP session the broker may sample through.</summary>
public sealed record SamplingSessionInfo(string SessionId, long Sequence, bool SupportsSampling);

/// <summary>
/// The session-selection rule, kept as a pure (SDK-free) function so it is unit-testable in
/// Core even though the real candidates come from SDK <c>McpServer</c>s in the Server layer.
///
/// <para><b>The rule: pick the MOST RECENTLY connected sampling-capable session.</b> Recency
/// (highest <see cref="SamplingSessionInfo.Sequence"/>) is a deterministic, defensible choice
/// — the session a human most likely just opened to drive the desk — and it means a stale
/// background session never shadows the one the user is actually looking at. Sessions that did
/// not declare the sampling capability are ignored entirely (that is the capability gate).</para>
/// </summary>
public static class SamplingSessionSelector
{
    /// <summary>Returns the chosen session id, or null when none is sampling-capable.</summary>
    public static string? Pick(IEnumerable<SamplingSessionInfo> candidates) =>
        candidates
            .Where(c => c.SupportsSampling)
            .OrderByDescending(c => c.Sequence)
            .Select(c => c.SessionId)
            .FirstOrDefault();
}
