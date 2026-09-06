using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Platform.Core.Bridge;

namespace Mcp.Server;

/// <summary>
/// The Server-side implementation of <see cref="ISamplingBroker"/>: it selects a connected,
/// sampling-capable MCP session and maps the catalog-neutral <see cref="SamplingRequest"/>
/// onto the MCP sampling wire (<c>sampling/createMessage</c>) via
/// <see cref="McpServer.SampleAsync(CreateMessageRequestParams, System.Threading.CancellationToken)"/>.
/// This is the ONLY place SDK sampling types appear, keeping <c>Platform.Core</c> free of any
/// MCP-SDK dependency (the <c>McpElicitationGate</c>/<c>McpSurfaceMap</c> discipline).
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
/// <para><b>Migration seam — and its limit.</b> The final 2026-07-28 revision deprecates
/// sampling (SEP-2577) and allows a sampling request only as a Multi Round-Trip Request
/// (SEP-2322) carried inside a client's own in-flight request. A desk-initiated request has
/// no such request to ride, so the flow has no 2026-07-28 shape: it is served only to clients
/// holding a 2025-11-25 session, where <c>SampleAsync</c> still works. This is still the only
/// class that changes — what changes is that it stops being able to promise an answer, and
/// <see cref="SamplingOutcome.NoCapableClient"/> becomes the honest answer for every
/// stateless client. See ARCHITECTURE "Sampling: the inverted arrow" (migration note).</para>
///
/// <para><b>Text-only (SEP-1577 gap, documented).</b> The 1.4.1 surface does expose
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
