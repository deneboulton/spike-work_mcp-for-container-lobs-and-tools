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

    // --- refuse ------------------------------------------------------------
    //
    // Every case below is a malformation ONLY the schema can see — a stray member the hand-written
    // binds ignore — so a refusal proves the gate, not the bind. That is the discriminating design:
    // a missing required member would be refused either way and prove nothing about this posture.

    private static Fdc3BridgeOptions Refusing => TestOptions.Default with { InboundSchemaCheck = "refuse" };

    [Fact]
    public async Task Refuse_answers_a_malformed_request_with_MalformedMessage_on_its_own_response_type()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var violations = new MetricCollector<long>(diagnostics.InboundSchemaViolations);
        await using var registry = Build(Refusing, diagnostics);
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");

        // `meta.source` is an AppIdentifier, closed by the schema; `type` is not one of its members.
        var outcome = await registry.DeliverAsync(session, Frames.Utf8("""
            { "type": "findIntentRequest", "payload": { "intent": "ViewChart" },
              "meta": { "requestUuid": "find-1", "timestamp": "2026-09-06T10:00:00Z", "source": { "appId": "acme-app", "type": "leak" } } }
            """), CancellationToken.None);

        Assert.Equal(AgentFrameOutcome.Accepted, outcome);
        var refusal = await channel.WaitForFrameAsync(IntentMessageTypes.FindIntentResponse);
        Assert.Equal("find-1", refusal.GetProperty("meta").GetProperty("requestUuid").GetString());
        Assert.Equal("MalformedMessage", refusal.GetProperty("payload").GetProperty("error").GetString());
        Assert.Equal("MalformedMessage", refusal.GetProperty("meta").GetProperty("errorDetails")[0].GetString());
        Assert.Equal(TestOptions.Default.ContainerAgentName, refusal.GetProperty("meta").GetProperty("errorSources")[0].GetProperty("desktopAgent").GetString());
        // One bad frame is that agent's problem with that request, not the end of its connection.
        Assert.Equal(AgentConnectionState.Active, session.State);
        Assert.True(channel.IsOpen);
        Assert.Equal("findIntentRequest", Assert.Single(violations.GetMeasurementSnapshot()).Tags["mcpbridge.fdc3.frame_type"]);
    }

    /// <summary>
    /// spec.md, Handling Malformed Messages: "For 'request only' message exchanges, no specific
    /// error response schema is provided. Hence, the generic Bridge Error Response Message schema
    /// should be used for such messages (with the type set to match the request message type)."
    /// The test double holds the refusal to that generic schema on the way out.
    /// </summary>
    [Fact]
    public async Task Refuse_answers_a_malformed_request_only_frame_on_the_generic_error_shape_typed_as_the_request()
    {
        using var platform = new BridgeDiagnostics();
        await using var registry = Build(Refusing, new Fdc3Diagnostics(platform));
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");

        // privateChannelOnDisconnectAgentRequest's payload is `additionalProperties: false`.
        var outcome = await registry.DeliverAsync(session, Frames.Utf8("""
            { "type": "PrivateChannel.onDisconnect", "payload": { "channelId": "pc-1", "extra": true },
              "meta": { "requestUuid": "d-1", "timestamp": "2026-09-06T10:00:00Z" } }
            """), CancellationToken.None);

        Assert.Equal(AgentFrameOutcome.Accepted, outcome);
        var refusal = await channel.WaitForFrameAsync(PrivateChannelMessageTypes.OnDisconnect, f => f.GetProperty("payload").TryGetProperty("error", out _));
        Assert.Equal("d-1", refusal.GetProperty("meta").GetProperty("requestUuid").GetString());
        Assert.Equal("MalformedMessage", refusal.GetProperty("payload").GetProperty("error").GetString());
        Assert.Equal(AgentConnectionState.Active, session.State);
    }

    [Fact]
    public async Task Refuse_drops_a_malformed_request_that_carries_no_requestUuid_to_answer_on()
    {
        using var platform = new BridgeDiagnostics();
        await using var registry = Build(Refusing, new Fdc3Diagnostics(platform));
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");
        // hello + the announcement; counted only once both are on the wire, or the announcement
        // landing late reads as a frame the refusal sent.
        await channel.WaitForSendsAsync(2);
        var before = channel.Sent.Count;

        var outcome = await registry.DeliverAsync(session, Frames.Utf8("""
            { "type": "PrivateChannel.onDisconnect", "payload": { "channelId": "pc-1", "extra": true },
              "meta": { "timestamp": "2026-09-06T10:00:00Z" } }
            """), CancellationToken.None);

        Assert.Equal(AgentFrameOutcome.Ignored, outcome);
        Assert.Equal(before, channel.Sent.Count);
        Assert.Equal(AgentConnectionState.Active, session.State);
    }

    [Fact]
    public async Task Refuse_closes_the_socket_on_a_malformed_handshake_like_an_unbindable_one()
    {
        using var platform = new BridgeDiagnostics();
        await using var registry = Build(Refusing with { DrainTimeoutMs = 2_000 }, new Fdc3Diagnostics(platform));
        var channel = new FakeAgentChannel();
        var session = await registry.AcceptAsync(channel, CancellationToken.None);

        // connectionStep3Handshake's meta is `additionalProperties: false`; everything else is legal.
        var outcome = await registry.DeliverAsync(session, Frames.Utf8("""
            { "type": "handshake",
              "payload": { "implementationMetadata": { "fdc3Version": "2.2", "provider": "t", "providerVersion": "1",
                             "optionalFeatures": { "OriginatingAppMetadata": false, "UserChannelMembershipAPIs": false, "DesktopAgentBridging": true } },
                           "requestedName": "acme", "channelsState": {} },
              "meta": { "requestUuid": "h-1", "timestamp": "2026-09-06T10:00:00Z", "extra": 1 } }
            """), CancellationToken.None);

        Assert.Equal(AgentFrameOutcome.Closed, outcome);
        Assert.Equal(AgentCloseReason.ProtocolError, await channel.WaitForCloseAsync());
        Assert.Empty(registry.Connected);
    }

    [Fact]
    public async Task Refuse_leaves_a_conformant_agent_exactly_as_before()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var violations = new MetricCollector<long>(diagnostics.InboundSchemaViolations);
        await using var registry = Build(Refusing, diagnostics);
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");

        // A well-formed frame of an exchange this bridge refuses as unimplemented: the schema gate
        // passes it, and the ordinary ResolverUnavailable refusal is what answers.
        await registry.DeliverAsync(session, Frames.Utf8("""
            { "type": "openRequest", "payload": { "app": { "appId": "x", "desktopAgent": "openfin-container" } },
              "meta": { "requestUuid": "o-1", "timestamp": "2026-09-06T10:00:00Z", "source": { "appId": "acme-app" } } }
            """), CancellationToken.None);

        var answer = await channel.WaitForFrameAsync("openResponse");
        Assert.Equal("ResolverUnavailable", answer.GetProperty("payload").GetProperty("error").GetString());
        Assert.Empty(violations.GetMeasurementSnapshot());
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
