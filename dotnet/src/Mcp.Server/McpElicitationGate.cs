using Platform.Core.Bridge;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Mcp.Server;

/// <summary>
/// The Server-side implementation of <see cref="IInteractionGate"/> for one MCP session:
/// it maps the catalog's neutral "pick a candidate" / "confirm this" requests onto the
/// MCP elicitation wire (2025-11-25, SEP-1330 shapes) and back. Constructed per tools/call
/// with that call's <see cref="McpServer"/>, exactly like <see cref="McpProgressRelay"/> —
/// which keeps all SDK-facing elicitation logic in the composition-root project and
/// <c>Mcp.Core</c> free of any MCP-SDK dependency (the same rule as
/// <c>McpSurfaceMap</c>).
///
/// <para><b>Capability gating is the first thing every method does.</b> If the client did
/// not declare the elicitation capability at initialize, <see cref="McpServer.ClientCapabilities"/>
/// carries no <c>Elicitation</c> and we return the neutral "unsupported" result WITHOUT
/// touching the wire — the catalog then takes its historical non-interactive path
/// (fail-fast with candidates; automatic launch). The SDK's <c>ElicitAsync</c> would throw
/// <see cref="System.InvalidOperationException"/> for an unsupporting client, so this
/// pre-check is both the degradation contract and the guard that avoids that throw.</para>
///
/// <para><b>Migration seam.</b> The final 2026-07-28 revision turns server-initiated
/// elicitation into a stateless Multi Round-Trip Request (SEP-2322): the handler answers
/// <c>input_required</c> and the client retries with <c>inputResponses</c>. Only THIS class
/// changes then — it answers from the retry's responses when present and otherwise raises the
/// neutral "input required" signal — and the catalog's decision logic behind
/// <see cref="IInteractionGate"/> does not.</para>
/// </summary>
public sealed class McpElicitationGate(McpServer server) : IInteractionGate
{
    // The single form field carrying the user's choice in the ambiguity pick. Arbitrary
    // but stable: the client echoes it back in ElicitResult.Content, and we read it back out.
    private const string PickProperty = "target";

    private bool ClientCanElicit => server.ClientCapabilities?.Elicitation is not null;

    public async Task<CandidatePick> PickCandidateAsync(string prompt, IReadOnlyList<InteractionCandidate> candidates, CancellationToken ct)
    {
        if (!ClientCanElicit) return CandidatePick.Unsupported;

        // SEP-1330 single-select: one object property whose schema is a titled enum, so the
        // client renders a labelled dropdown (const = the appId we route on, title = the
        // human label). Required, so "accept with nothing chosen" isn't representable.
        var request = new ElicitRequestParams
        {
            Message = prompt,
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties =
                {
                    [PickProperty] = new ElicitRequestParams.TitledSingleSelectEnumSchema
                    {
                        Title = "App",
                        Description = "Which app should handle this call.",
                        OneOf = [.. candidates.Select(c => new ElicitRequestParams.EnumSchemaOption
                        {
                            Const = c.Id,
                            Title = c.Label,
                        })],
                    },
                },
                Required = [PickProperty],
            },
        };

        var result = await server.ElicitAsync(request, ct).ConfigureAwait(false);

        // "accept" with the field populated → a real pick. "decline"/"cancel" (or a
        // malformed accept missing the field) → declined; the caller returns a clean error.
        if (result.Action == "accept"
            && result.Content is { } content
            && content.TryGetValue(PickProperty, out var chosen)
            && chosen.ValueKind == System.Text.Json.JsonValueKind.String
            && chosen.GetString() is { Length: > 0 } id)
        {
            return CandidatePick.Pick(id);
        }
        return CandidatePick.Declined;
    }

    public async Task<ConfirmResult> ConfirmAsync(string prompt, CancellationToken ct)
    {
        if (!ClientCanElicit) return ConfirmResult.Unsupported;

        // A confirmation is an elicitation with no fields to collect: the accept/decline
        // action IS the answer. The empty schema keeps clients that render a form from
        // asking for anything beyond the yes/no.
        var request = new ElicitRequestParams
        {
            Message = prompt,
            RequestedSchema = new ElicitRequestParams.RequestSchema(),
        };

        var result = await server.ElicitAsync(request, ct).ConfigureAwait(false);
        // "accept" = confirmed; "decline" and "cancel" both mean "do not proceed".
        return result.Action == "accept" ? ConfirmResult.Confirmed : ConfirmResult.Declined;
    }
}
