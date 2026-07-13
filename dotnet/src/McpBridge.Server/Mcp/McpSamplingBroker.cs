using McpBridge.Core.Bridge;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpBridge.Server.Mcp;

/// <summary>
/// The Server-side implementation of <see cref="ISamplingBroker"/>: it selects a connected,
/// sampling-capable MCP session and maps the catalog-neutral <see cref="SamplingRequest"/>
/// onto the MCP sampling wire (<c>sampling/createMessage</c>) via
/// <see cref="McpServer.SampleAsync(CreateMessageRequestParams, System.Threading.CancellationToken)"/>.
/// This is the ONLY place SDK sampling types appear, keeping <c>McpBridge.Core</c> free of any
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
/// <para><b>Migration seam.</b> The 2026-07-28 RC turns server-initiated sampling into a
/// stateless Multi Round-Trip Request (SEP-2322). Only THIS class changes then.</para>
///
/// <para><b>Text-only (SEP-1577 gap, documented).</b> The 1.4.1 surface does expose
/// <c>CreateMessageRequestParams.Tools</c>/<c>ToolChoice</c>, but the blotter-summary use case
/// is a pure text completion, so this broker sends plain text messages and never populates
/// them — see ARCHITECTURE "Sampling: the inverted arrow".</para>
/// </summary>
public sealed class McpSamplingBroker(McpSessionRegistry sessions) : ISamplingBroker
{
    // The MCP CreateMessageRequest requires maxTokens; default when the desk didn't cap it.
    private const int DefaultMaxTokens = 1024;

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
            MaxTokens = request.MaxTokens ?? DefaultMaxTokens,
        };

        var result = await server.SampleAsync(mcpRequest, ct).ConfigureAwait(false);

        // The assistant's reply is a list of content blocks; we surface the text ones joined
        // (a text-only request normally yields exactly one).
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        return SamplingOutcome.Completed(text, result.Model, result.StopReason);
    }
}
