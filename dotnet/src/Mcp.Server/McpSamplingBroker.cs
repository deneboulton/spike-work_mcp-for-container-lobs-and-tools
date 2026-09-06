using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Platform.Core.Bridge;

// [MCP 2025-11-25] Sampling is deprecated in the next revision — "The Sampling feature is
// deprecated as of specification version 2026-07-28 and may be removed in a future version.
// See SEP-2577" (the SDK's MCP9005 text) — and, as the class comment records, the flow this
// file serves has no 2026-07-28 shape at all. Suppressed for this file only: it is the whole
// of the deprecated surface, and when the last session-holding client goes, so does the file.
#pragma warning disable MCP9005

namespace Mcp.Server;

/// <summary>
/// <b>[MCP 2025-11-25]</b> — this whole class serves one revision, and the next one has no
/// shape for what it does (see the migration note below).
///
/// <para>The Server-side implementation of <see cref="ISamplingBroker"/>: it selects a connected,
/// sampling-capable MCP session and maps the catalog-neutral <see cref="SamplingRequest"/>
/// onto the MCP sampling wire (<c>sampling/createMessage</c>) via
/// <see cref="McpServer.SampleAsync(CreateMessageRequestParams, System.Threading.CancellationToken)"/>.
/// This is the ONLY place SDK sampling types appear, keeping <c>Platform.Core</c> free of any
/// MCP-SDK dependency (the <c>McpElicitationGate</c>/<c>McpSurfaceMap</c> discipline).</para>
///
/// <para><b>Capability gating + deterministic session choice.</b> Unlike elicitation (which is
/// bound to the one <c>McpServer</c> of the in-flight tools/call), sampling is app-initiated
/// with no ambient session, so the broker picks from ALL live sessions: the most recently
/// connected one whose client declared the <c>sampling</c> capability
/// (<see cref="ClientCapabilities.Sampling"/>). The selection rule is the pure, unit-tested
/// <see cref="SamplingSessionSelector"/>; if it returns none, the outcome is
/// <see cref="SamplingOutcome.NoCapableClient"/> — a clean result the coordinator turns into
/// the desk's honest in-UI error, never an exception.</para>
///
/// <para><b>The limit, now reached.</b> The 2026-07-28 revision deprecates sampling (SEP-2577)
/// and allows a sampling request only as a Multi Round-Trip Request (SEP-2322) carried inside
/// a client's own in-flight request. A desk-initiated request has no such request to ride, so
/// the flow has no 2026-07-28 shape at all. In practice the bound enforces itself: only
/// <c>initialize</c>-handshake clients become sessions (a 2026-07-28 request is served
/// statelessly and is never registered), so the selector can only ever pick a client that can
/// actually be called back into, and <see cref="SamplingOutcome.NoCapableClient"/> is the
/// honest answer for every stateless one. See ARCHITECTURE "Sampling: the inverted arrow".</para>
///
/// <para><b>Text-only (SEP-1577 gap, documented).</b> The SDK does expose
/// <c>CreateMessageRequestParams.Tools</c>/<c>ToolChoice</c>, but the blotter-summary use case
/// is a pure text completion, so this broker sends plain text messages and never populates
/// them — see ARCHITECTURE "Sampling: the inverted arrow".</para>
/// </summary>
public sealed class McpSamplingBroker(McpSessionRegistry sessions, BridgeOptions options) : ISamplingBroker
{
    public async Task<SamplingOutcome> CompleteAsync(SamplingRequest request, CancellationToken ct)
    {
        var candidates = sessions.AllWithSequence();
        var chosenId = SamplingSessionSelector.Pick(candidates.Select(c =>
            new SamplingSessionInfo(c.SessionId, c.Sequence, c.Server.ClientCapabilities?.Sampling is not null)));

        if (chosenId is null)
        {
            return SamplingOutcome.NoCapableClient;
        }

        var server = candidates.First(c => c.SessionId == chosenId).Server;

        var mcpRequest = new CreateMessageRequestParams
        {
            Messages = [.. request.Messages.Select(m => new SamplingMessage
            {
                Role = m.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? Role.Assistant : Role.User,
                Content = [new TextContentBlock { Text = m.Text }],
            })],
            SystemPrompt = request.SystemPrompt,
            // Required by the schema, so there is always a number here: the desk's own cap when it
            // set one, the deployment's policy default (Bridge:DefaultSamplingMaxTokens) when it
            // did not. The client MAY sample fewer — this is a ceiling, never a quota to spend.
            MaxTokens = request.MaxTokens ?? options.DefaultSamplingMaxTokens,
        };

        var result = await server.SampleAsync(mcpRequest, ct).ConfigureAwait(false);

        // The assistant's reply is a list of content blocks; we surface the text ones joined
        // (a text-only request normally yields exactly one).
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        return SamplingOutcome.Completed(text, result.Model, result.StopReason);
    }
}
