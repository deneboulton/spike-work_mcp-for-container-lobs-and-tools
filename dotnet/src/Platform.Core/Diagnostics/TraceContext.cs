using System.Diagnostics;
using Platform.Core.Protocol;

namespace Platform.Core.Diagnostics;

/// <summary>
/// The W3C trace context as it crosses our own wire: rendered from the ambient span onto an
/// outgoing <see cref="Envelope"/>, and read back off an incoming one into the context a span
/// can be parented to.
///
/// <para>BCL only, on purpose. <see cref="Activity.Id"/> in W3C format IS the
/// <c>traceparent</c> header value, and <see cref="ActivityContext.TryParse(string?, string?, bool, out ActivityContext)"/>
/// is the parser every OpenTelemetry propagator ends up in — so this assembly speaks the format
/// a backend expects without taking an OpenTelemetry package, the same posture that keeps its
/// <c>Meter</c> and <c>ActivitySource</c> vendor-free (see <see cref="BridgeDiagnostics"/>).
/// The MCP surface reads the same header out of a call's <c>_meta</c> and routes through
/// <see cref="Parse"/> too, so there is one parser and one leniency rule in the process.</para>
///
/// <para>The leniency rule: a value that does not parse is ABSENT, never an error. Trace
/// context is an operator's convenience riding on a caller's message; the caller must never
/// lose its call to a malformed one, and a receiver must never refuse a message over it.</para>
/// </summary>
public static class TraceContext
{
    /// <summary>
    /// The ambient span as a <c>traceparent</c> string, or null when there is none to speak of.
    /// A connection stamps this onto every envelope it mints, the way <c>HttpClient</c> stamps
    /// an outgoing request: the sender does not pass a context, it runs its send inside its span.
    /// Only the W3C id format renders — a hierarchical-format activity has no header value.
    /// </summary>
    public static string? Current() =>
        Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null;

    /// <summary>
    /// Parse a <c>traceparent</c> (and, where a caller has one, a <c>tracestate</c>) into the
    /// context a span is started under. Remote, because it arrived from another process: a
    /// sampler treats a remote parent's decision as an upstream's, which is what makes an
    /// upstream's "do not trace this" (<c>-00</c>) something the bridge obeys.
    /// Default when absent or malformed — see the type remarks for why that is not an error.
    /// </summary>
    public static ActivityContext Parse(string? traceparent, string? tracestate = null) =>
        traceparent is not null && ActivityContext.TryParse(traceparent, tracestate, isRemote: true, out var context)
            ? context
            : default;

    /// <summary>The context an envelope carried, or default when it carried none or a malformed one.</summary>
    public static ActivityContext Of(Envelope envelope) => Parse(envelope.Traceparent);
}
