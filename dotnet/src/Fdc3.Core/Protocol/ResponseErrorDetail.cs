using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The FDC3 error VOCABULARY as a type, so that prose cannot be written where the schema
// requires a literal.
//
// Two bridging fields are typed identically by the spec's own generated TypeScript
// (spec/fdc3/v2.2.3/packages/fdc3-schema/generated/bridging/BridgingTypes.ts):
//
//   "Error message payload containing an standardized error string."
//   export interface ErrorResponseMessagePayload { error: ResponseErrorDetail; … }
//
// and `meta.errorDetails`, whose items are `common.schema.json#/$defs/ErrorMessages` — a
// `oneOf` over api.schema.json's ChannelError | OpenError | ResolveError | ResultError |
// BridgingError — which the same generator flattens into the identical closed union. One
// vocabulary, so one type, used for BOTH fields.
//
// WHY A TYPE RATHER THAN A CONVENTION. `errorDetails` was `IReadOnlyList<string>` and quietly
// accumulated human prose ("no response before the peer deadline"), which a bridging agent
// that validates its frames rejects outright. A comment saying "literals only" had already
// failed; a `string` parameter accepts whatever is nearest to hand, and the nearest thing at
// a failure site is always the explanation. So the only way to obtain a value here is
// <see cref="From"/> / <see cref="TryFrom"/>, both of which check membership of the closed
// union — there is no public constructor and no implicit conversion from string, and a
// prose sentence therefore fails at the call site rather than on a stranger's wire.
//
// The human explanation has not been thrown away — it is genuinely the useful half for
// diagnosis. It goes to the LOG at each emission site, and to the `errorDetail` field of our
// own (non-spec) remote-intent responses, whose shape we control. What crosses a bridging
// socket is the literal alone.
//
// The 24 members below are the union verbatim from BridgingTypes.ts (`ResponseErrorDetail`,
// line 121). Fdc3ErrorLiteralParityTests re-derives the same set from the five vendored
// api.schema.json enums and fails if the two ever disagree — the transcription is checked by
// the machine-readable schema rather than trusted.
// ============================================================================

/// <summary>
/// One member of the FDC3 error vocabulary: what may appear in a bridging message's
/// <c>payload.error</c> and in each item of <c>meta.errorDetails</c>.
/// </summary>
[JsonConverter(typeof(ResponseErrorDetailJsonConverter))]
public sealed record ResponseErrorDetail
{
    /// <summary>
    /// Private on purpose: see the file header. Every value in the process comes from
    /// <see cref="From"/> or <see cref="TryFrom"/>, so every value is a schema member.
    /// </summary>
    private ResponseErrorDetail(string value) => Value = value;

    /// <summary>The literal as it travels on the wire.</summary>
    public string Value { get; }

    /// <summary>
    /// The closed union, verbatim from the spec's own generated
    /// <c>bridging/BridgingTypes.ts#ResponseErrorDetail</c> — the flattening of
    /// <c>ErrorMessages</c> over ChannelError / OpenError / ResolveError / ResultError /
    /// BridgingError.
    ///
    /// It is wider than the set this bridge EMITS, deliberately: a peer's own literal is
    /// carried through a collated response rather than re-derived (the remote agent knows why
    /// its handler failed and we do not), so the whole vocabulary must be admissible inbound
    /// even though members like <c>NoChannelFound</c> have no outbound emission site here.
    /// </summary>
    public static readonly FrozenSet<string> Members = new[]
    {
        // ChannelError
        "AccessDenied", "CreationFailed", "MalformedContext", "NoChannelFound", "ApiTimeout", "InvalidArguments",
        // OpenError
        "AppNotFound", "AppTimeout", "DesktopAgentNotFound", "ErrorOnLaunch", "ResolverUnavailable",
        // ResolveError
        "IntentDeliveryFailed", "NoAppsFound", "ResolverTimeout", "TargetAppUnavailable",
        "TargetInstanceUnavailable", "UserCancelledResolution", "IntentListenerConflict",
        // ResultError
        "IntentHandlerRejected", "NoResultReturned",
        // BridgingError
        "AgentDisconnected", "NotConnectedToBridge", "ResponseToBridgeTimedOut", "MalformedMessage",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The only way to make one. Throws on anything that is not a member — which is the point:
    /// a caller reaching for an explanation finds out at that line, not on the wire.
    /// </summary>
    public static ResponseErrorDetail From(string literal) =>
        TryFrom(literal, out var detail)
            ? detail
            : throw new ArgumentException(
                $"'{literal}' is not an FDC3 error literal. `payload.error` and `meta.errorDetails` items are " +
                "`api/common.schema.json#/$defs/ErrorMessages`; human explanation belongs in the log.",
                nameof(literal));

    /// <summary>Membership test and construction in one, for values that arrived from outside.</summary>
    public static bool TryFrom(string? literal, [NotNullWhen(true)] out ResponseErrorDetail? detail)
    {
        if (literal is not null && Members.Contains(literal))
        {
            detail = new ResponseErrorDetail(literal);
            return true;
        }
        detail = null;
        return false;
    }

    /// <summary>
    /// Sanitise a literal that came off a peer's socket. A conforming agent sends a member and
    /// it is carried through; a non-conforming one is replaced rather than relayed, because a
    /// bridge that forwards a peer's malformed field has simply moved the defect one hop and
    /// made its own output non-conformant.
    /// </summary>
    public static ResponseErrorDetail FromPeer(string? literal, ResponseErrorDetail fallback) =>
        TryFrom(literal, out var detail) ? detail : fallback;

    public override string ToString() => Value;
}

/// <summary>
/// Serialises as the bare literal, and — the load-bearing half — REFUSES to bind anything that
/// is not a member. Inbound strictness is what makes the golden-JSON tests a conformance check
/// in both directions rather than a spelling check on the way out.
/// </summary>
public sealed class ResponseErrorDetailJsonConverter : JsonConverter<ResponseErrorDetail>
{
    public override ResponseErrorDetail Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        return ResponseErrorDetail.TryFrom(raw, out var detail)
            ? detail
            : throw new JsonException(
                $"'{raw}' is not an FDC3 error literal (api/common.schema.json#/$defs/ErrorMessages).");
    }

    public override void Write(Utf8JsonWriter writer, ResponseErrorDetail value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value);
}
