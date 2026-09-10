using System.Diagnostics;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;

namespace Platform.Core.Tests;

/// <summary>
/// The two directions of the W3C context on our own wire: rendering the ambient span as the
/// string an envelope carries, and reading one back into the context a span can be parented
/// to. Both are BCL (<see cref="Activity"/> / <see cref="ActivityContext"/>), which is what
/// keeps <c>Platform.Core</c> free of any OpenTelemetry package while still speaking the
/// format every backend expects.
/// </summary>
public class TraceContextTests
{
    private const string TraceId = "0af7651916cd43dd8448eb211c80319c";
    private const string SpanId = "00f067aa0ba902b7";

    [Fact]
    public void A_well_formed_traceparent_parses_to_a_remote_context()
    {
        var context = TraceContext.Parse($"00-{TraceId}-{SpanId}-01");

        Assert.Equal(TraceId, context.TraceId.ToHexString());
        Assert.Equal(SpanId, context.SpanId.ToHexString());
        Assert.Equal(ActivityTraceFlags.Recorded, context.TraceFlags);
        // Remote, because it arrived on the wire: a span started under it is a child of work
        // that happened in another process, and samplers treat that differently from a local parent.
        Assert.True(context.IsRemote);
    }

    /// <summary>
    /// Trace context is an operator's convenience riding on a caller's message and must never
    /// cost the caller its call — so a value that does not parse is simply not there. Same rule
    /// <c>McpSurfaceMap.TraceContextOf</c> applies on the MCP side.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-traceparent")]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7")] // flags missing
    [InlineData("00-00000000000000000000000000000000-00f067aa0ba902b7-01")] // all-zero trace id is invalid per W3C
    public void A_malformed_traceparent_is_treated_as_absent(string? traceparent)
    {
        Assert.Equal(default, TraceContext.Parse(traceparent));

        var env = Envelope.Create(MessageKind.Request, "t/x", new Participant("a", "b"), new { }, traceparent: traceparent);
        Assert.Equal(default, TraceContext.Of(env));
    }

    [Fact]
    public void The_current_activity_is_rendered_as_the_w3c_traceparent_and_round_trips()
    {
        using var source = new ActivitySource("TraceContextTests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "TraceContextTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity("work");
        Assert.NotNull(activity);

        var rendered = TraceContext.Current();

        Assert.Equal(activity.Id, rendered);
        var parsed = TraceContext.Parse(rendered);
        Assert.Equal(activity.TraceId, parsed.TraceId);
        Assert.Equal(activity.SpanId, parsed.SpanId);
        Assert.Equal(ActivityTraceFlags.Recorded, parsed.TraceFlags);
    }

    [Fact]
    public void Nothing_is_rendered_when_no_activity_is_current()
    {
        Assert.Null(Activity.Current);
        Assert.Null(TraceContext.Current());
    }
}
