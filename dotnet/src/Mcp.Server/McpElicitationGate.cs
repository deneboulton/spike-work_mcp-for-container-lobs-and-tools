using System.Text.Json;
using System.Text.Json.Nodes;
using Platform.Core.Bridge;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Mcp.Server;

/// <summary>
/// The Server-side implementation of <see cref="IInteractionGate"/> for one <c>tools/call</c>:
/// it maps the catalog's neutral "pick a candidate" / "confirm this" requests onto MCP's
/// Multi Round-Trip Request wire (SEP-2322, with SEP-1330 single-select shapes) and back.
/// Constructed per call with that call's <see cref="RequestContext{T}"/>, exactly like
/// <see cref="McpProgressRelay"/> — which keeps all SDK-facing elicitation logic in the MCP
/// surface library and <c>Mcp.Core</c>/<c>Platform.Core</c> free of any MCP-SDK dependency
/// (the same rule as <c>McpSurfaceMap</c>).
///
/// <para><b>One handler shape, both revisions.</b> MRTR inverts who drives: instead of the
/// server calling the client mid-request, the handler answers
/// <c>resultType: "input_required"</c> and the client <i>re-issues the same call</i> with
/// <c>inputResponses</c> — "Servers return an <c>InputRequiredResult</c>
/// (<c>resultType: "input_required"</c>) whose <c>inputRequests</c> field carries the
/// requests… Clients respond with <c>inputResponses</c> on a retry of the original request"
/// (spec/mcp/2026-07-28 changelog.mdx, SEP-2322). The SDK serves a 2025-11-25 session from
/// this same code by resolving the input request into a real <c>elicitation/create</c> and
/// re-running the handler, so there is exactly one gate implementation rather than one per
/// era. <see cref="McpServer.IsMrtrSupported"/> is what says the retry will happen.</para>
///
/// <para><b>Capability gating is still the first thing every method does</b>, because
/// <c>IsMrtrSupported</c> is true for every 2.x client — it says the client will retry, not
/// that it can ask a human. A client that declared no elicitation capability gets the neutral
/// "unsupported" result WITHOUT touching the wire, and the catalog takes its historical
/// non-interactive path (fail-fast with candidates; automatic launch). Where the capability
/// is read differs by era and is the one genuinely era-specific line in this class:
/// a 2025-11-25 session negotiated it at <c>initialize</c>
/// (<see cref="McpServer.ClientCapabilities"/>), while a 2026-07-28 request carries it per
/// request in <c>_meta</c> under <see cref="MetaKeys.ClientCapabilities"/> and leaves
/// <c>ClientCapabilities</c> null — "Every request now carries its protocol version and
/// client capabilities in <c>_meta</c>" (changelog.mdx, SEP-2575).</para>
///
/// <para><b>Why answers are accumulated in <c>requestState</c>.</b> A retry carries only the
/// round it is answering: the client does not re-send earlier <c>inputResponses</c>. A call
/// that needs the ambiguity pick AND then launch consent therefore needs the pick carried
/// forward, or round three would ask for it again — measured, not assumed: without this the
/// SDK client loops until its ten-round limit. So each round emits the answers gathered so
/// far as the opaque <c>requestState</c> the spec provides for exactly this
/// ("Servers are free to encode the state in any format", mrtr.mdx), and the gate answers from the union
/// of that state and this round's responses. Nothing secret rides there — a desk id and an
/// accept/decline — so it is plain JSON rather than encrypted.</para>
/// </summary>
public sealed class McpElicitationGate : IInteractionGate
{
    /// <summary>
    /// Stable per-call keys the answer comes back under. They must be stable across rounds
    /// (that is how a retry's answer is matched to the question that caused it) and distinct
    /// per question (a call can legitimately ask both).
    /// </summary>
    private const string PickKey = "pick";
    private const string ConfirmKey = "confirm";

    /// <summary>The single form field carrying the user's choice in the ambiguity pick.</summary>
    private const string PickProperty = "target";

    private readonly McpServer _server;
    private readonly JsonObject? _meta;

    // Answers already in hand for THIS call: prior rounds (echoed back as requestState) merged
    // with the round the client just answered. Read-only after construction — a gate answers
    // from what arrived, and everything it cannot answer becomes another round trip.
    private readonly Dictionary<string, JsonElement> _answers = new(StringComparer.Ordinal);

    public McpElicitationGate(RequestContext<CallToolRequestParams> context)
    {
        _server = context.Server;
        _meta = context.Params?.Meta;
        if (context.Params?.RequestState is { Length: > 0 } state)
        {
            // Our own state from a previous round of this same call. A client MUST echo it
            // unmodified, but it still crossed a process boundary, so a malformed blob is
            // treated as "no prior answers" rather than failing the call.
            try
            {
                foreach (var (key, value) in JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(state) ?? [])
                {
                    _answers[key] = value;
                }
            }
            catch (JsonException)
            {
                // Fall through with no prior answers: the unanswered question is simply asked
                // again, which is the spec's own preference over failing the call — "the server
                // SHOULD respond with a new InputRequiredResult requesting the missing
                // information again, rather than returning an error" (mrtr.mdx).
            }
        }
        foreach (var (key, response) in context.Params?.InputResponses ?? new Dictionary<string, InputResponse>())
        {
            _answers[key] = response.RawValue;
        }
    }

    /// <summary>
    /// Whether the client can put a question in front of a human at all. Both eras are read
    /// here because both reach this class: a session negotiated capabilities once, a
    /// 2026-07-28 request restates them on every call.
    /// </summary>
    private bool ClientCanElicit =>
        // [MCP 2025-11-25] negotiated at initialize and held on the session.
        _server.ClientCapabilities?.Elicitation is not null
        // [MCP 2026-07-28] per-request _meta; ClientCapabilities is null for these.
        || _meta?[MetaKeys.ClientCapabilities]?["elicitation"] is not null;

    public Task<CandidatePick> PickCandidateAsync(string prompt, IReadOnlyList<InteractionCandidate> candidates, CancellationToken ct)
    {
        if (_answers.TryGetValue(PickKey, out var answered))
        {
            var result = Deserialize(answered);
            // "accept" with the field populated → a real pick. "decline"/"cancel" (or a
            // malformed accept missing the field) → declined; the caller returns a clean error.
            // The id is NOT trusted from here: the catalog re-resolves with it, so a stale or
            // invented target fails resolution against the live candidates rather than routing.
            if (result?.Action == "accept"
                && result.Content is { } content
                && content.TryGetValue(PickProperty, out var chosen)
                && chosen.ValueKind == JsonValueKind.String
                && chosen.GetString() is { Length: > 0 } id)
            {
                return Task.FromResult(CandidatePick.Pick(id));
            }
            return Task.FromResult(CandidatePick.Declined);
        }

        if (!CanAsk) return Task.FromResult(CandidatePick.Unsupported);
        throw new InteractionRequiredException(new InteractionRequest(PickKey, prompt, candidates));
    }

    public Task<ConfirmResult> ConfirmAsync(string prompt, CancellationToken ct)
    {
        if (_answers.TryGetValue(ConfirmKey, out var answered))
        {
            // "accept" = confirmed; "decline" and "cancel" both mean "do not proceed".
            return Task.FromResult(Deserialize(answered)?.Action == "accept" ? ConfirmResult.Confirmed : ConfirmResult.Declined);
        }

        if (!CanAsk) return Task.FromResult(ConfirmResult.Unsupported);
        throw new InteractionRequiredException(new InteractionRequest(ConfirmKey, prompt, Candidates: null));
    }

    // Asking costs the client a whole extra round trip, so both halves must hold: it has to be
    // willing to retry (MRTR) and able to show a human the question (the elicitation capability).
    private bool CanAsk => _server.IsMrtrSupported && ClientCanElicit;

    /// <summary>
    /// Turn the neutral signal into the MCP input-required result for this round: the one
    /// outstanding question, plus every answer gathered so far as the opaque state the client
    /// echoes back. Called by the tools/call handler at the boundary where SDK types are legal.
    /// </summary>
    public InputRequiredException ToInputRequired(InteractionRequiredException required)
    {
        var request = required.Request;
        return new InputRequiredException(
            new Dictionary<string, InputRequest>(StringComparer.Ordinal)
            {
                [request.Key] = InputRequest.ForElicitation(ToElicitation(request)),
            },
            requestState: JsonSerializer.Serialize(_answers));
    }

    private static ElicitRequestParams ToElicitation(InteractionRequest request) => new()
    {
        Message = request.Prompt,
        RequestedSchema = request.Candidates is { } candidates
            // SEP-1330 single-select: one object property whose schema is a titled enum, so the
            // client renders a labelled dropdown (const = the appId we route on, title = the
            // human label). Required, so "accept with nothing chosen" isn't representable.
            ? new ElicitRequestParams.RequestSchema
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
            }
            // A confirmation is an elicitation with no fields to collect: the accept/decline
            // action IS the answer. The empty schema keeps clients that render a form from
            // asking for anything beyond the yes/no.
            : new ElicitRequestParams.RequestSchema(),
    };

    private static ElicitResult? Deserialize(JsonElement raw) =>
        new InputResponse { RawValue = raw }.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
}
