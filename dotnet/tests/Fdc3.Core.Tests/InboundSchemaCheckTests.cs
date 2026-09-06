using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Platform.Core.Diagnostics;

namespace Fdc3.Core.Tests;

/// <summary>
/// The warn-only inbound schema check: a violation is counted and logged, and the frame is then
/// handled exactly as it would have been without the check. The second half is the one that
/// matters — this posture exists so an operator can see every gap before deciding to refuse, and
/// a check that changed an outcome would be refusal by another name.
/// </summary>
public sealed class InboundSchemaCheckTests
{
    private static AgentSessionRegistry Build(Fdc3BridgeOptions options, Fdc3Diagnostics diagnostics) =>
        new(options, new DevOpenAgentAuthenticator(options), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentSessionRegistry>.Instance,
            diagnostics: diagnostics, bridgingSchemas: BridgingSchemas.Catalog);

    /// <summary>
    /// The report is taken off the receive loop, so a delivery returns before its verdict is
    /// counted; wait for the counter rather than read it.
    /// </summary>
    private static async Task<IReadOnlyList<CollectedMeasurement<long>>> WaitForMeasurementsAsync(MetricCollector<long> collector, int count)
    {
        for (var i = 0; i < 250 && collector.GetMeasurementSnapshot().Count < count; i++) await Task.Delay(20);
        return collector.GetMeasurementSnapshot();
    }

    /// <summary>A `broadcastRequest` missing its required `channelId` — an exchange the bridge drops, so the only trace of it is this check.</summary>
    private static ReadOnlyMemory<byte> MalformedBroadcast() => Frames.Utf8("""
        { "type": "broadcastRequest", "payload": { "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } } },
          "meta": { "requestUuid": "b-1", "timestamp": "2026-09-06T10:00:00Z", "source": { "appId": "acme-app" } } }
        """);

    [Fact]
    public async Task A_violation_is_counted_by_type_and_the_frame_is_still_handled_as_before()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var violations = new MetricCollector<long>(diagnostics.InboundSchemaViolations);
        await using var registry = Build(TestOptions.Default, diagnostics);
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");

        var outcome = await registry.DeliverAsync(session, MalformedBroadcast(), CancellationToken.None);

        // Dropped, as an unimplemented Request-only exchange always was — not closed, not answered.
        Assert.Equal(AgentFrameOutcome.Ignored, outcome);
        Assert.Equal(AgentConnectionState.Active, session.State);
        Assert.True(channel.IsOpen);
        var measurement = Assert.Single(await WaitForMeasurementsAsync(violations, 1));
        Assert.Equal("broadcastRequest", measurement.Tags["mcpbridge.fdc3.frame_type"]);
    }

    [Fact]
    public async Task A_type_the_protocol_does_not_define_is_counted_as_unknown_not_as_the_callers_string()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var violations = new MetricCollector<long>(diagnostics.InboundSchemaViolations);
        await using var registry = Build(TestOptions.Default, diagnostics);
        var (session, _) = await Frames.ConnectAsync(registry, "acme");

        await registry.DeliverAsync(session, Frames.Utf8("""{ "type": "made.up.by.a.scanner", "payload": {}, "meta": {} }"""), CancellationToken.None);

        var measurement = Assert.Single(await WaitForMeasurementsAsync(violations, 1));
        Assert.Equal("unknown", measurement.Tags["mcpbridge.fdc3.frame_type"]);
    }

    [Fact]
    public async Task Off_means_no_evaluation_at_all()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var violations = new MetricCollector<long>(diagnostics.InboundSchemaViolations);
        await using var registry = Build(TestOptions.Default with { InboundSchemaCheck = "off" }, diagnostics);
        var (session, _) = await Frames.ConnectAsync(registry, "acme");

        await registry.DeliverAsync(session, MalformedBroadcast(), CancellationToken.None);

        // Give an (absent) reporter every chance to have counted before asserting it did not.
        await Task.Delay(100);
        Assert.Empty(violations.GetMeasurementSnapshot());
    }
}
