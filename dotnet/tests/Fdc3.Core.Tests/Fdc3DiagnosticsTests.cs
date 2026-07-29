using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Platform.Core.Diagnostics;

namespace Fdc3.Core.Tests;

/// <summary>
/// The FDC3 surface's instruments, asserted on the real code paths. The one that earns its
/// keep is the per-peer latency histogram: a fan-out where one agent answers instantly and
/// another never answers at all must produce two DIFFERENT observations, tagged by agent name,
/// or "which hop spent the budget" is unanswerable — which is the question this whole batch
/// exists to make answerable.
///
/// Time is a <see cref="FakeTimeProvider"/> throughout, so the silent peer's budget elapses
/// because the test advanced the clock, not because the test slept.
/// </summary>
public sealed class Fdc3DiagnosticsTests
{
    /// <summary>A container with no apps of its own — so only peers can answer a discovery.</summary>
    private sealed class EmptyCatalog : IIntentCatalog
    {
        public AppIntent? FindIntent(string intent, JsonElement? context, string? resultType) => null;
        public IReadOnlyList<AppIntent> FindIntentsByContext(JsonElement context, string? resultType) => [];
        public Task<RaiseOutcome> RaiseAsync(string intent, JsonElement context, AppIdentifier app, CancellationToken ct) =>
            Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(ResolveError.NoAppsFound, "no local apps"));
    }

    private static AgentSessionRegistry Build(Fdc3BridgeOptions options, TimeProvider time, Fdc3Diagnostics diagnostics)
    {
        var broker = new PeerIntentBroker(options, time, NullLogger<PeerIntentBroker>.Instance, diagnostics);
        var router = new IntentRequestRouter(new EmptyCatalog(), broker, new RaiseLoopGuard(), Contexts.Standard, options, time, NullLogger<IntentRequestRouter>.Instance, diagnostics);
        return new AgentSessionRegistry(options, new DevOpenAgentAuthenticator(options), time, NullLogger<AgentSessionRegistry>.Instance, router, diagnostics);
    }

    private static ReadOnlyMemory<byte> FindIntentReq(string intent, string uuid) => Frames.Utf8($$"""
        { "type": "findIntentRequest", "payload": { "intent": "{{intent}}" },
          "meta": { "requestUuid": "{{uuid}}", "timestamp": "2026-07-28T10:00:00.000Z", "source": { "appId": "acme-app" } } }
        """);

    private static ReadOnlyMemory<byte> FindIntentResp(string uuid, string appId, string intent) => Frames.Utf8($$"""
        { "type": "findIntentResponse",
          "payload": { "appIntent": { "intent": { "name": "{{intent}}" }, "apps": [ { "appId": "{{appId}}", "instanceId": "i-1" } ] } },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-1", "timestamp": "2026-07-28T10:00:00.000Z" } }
        """);

    private static string? Tag<T>(CollectedMeasurement<T> m, string key) where T : struct => m.Tags[key] as string;

    /// <summary>
    /// Advance the fake clock until <paramref name="until"/> holds. A loop rather than a single
    /// Advance because the peer deadline's timer is registered on a background task: advancing
    /// once, before that registration, would leave the timeout pending forever and turn a real
    /// assertion into a hang.
    /// </summary>
    private static async Task AdvanceUntilAsync(FakeTimeProvider time, TimeSpan step, Func<bool> until)
    {
        for (var i = 0; i < 200 && !until(); i++)
        {
            time.Advance(step);
            await Task.Delay(10);
        }
        Assert.True(until(), "the awaited condition never became true while advancing the fake clock");
    }

    [Fact]
    public async Task A_fan_out_records_every_peers_latency_and_counts_only_the_silent_one_as_a_failure()
    {
        var time = new FakeTimeProvider();
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var peerLatency = new MetricCollector<double>(diagnostics.PeerAnswerDuration);
        using var peerFailures = new MetricCollector<long>(diagnostics.PeerFailures);
        using var collation = new MetricCollector<double>(diagnostics.FanOutDuration);

        var options = TestOptions.Default with { PeerRequestTimeoutMs = 1_500 };
        await using var registry = Build(options, time, diagnostics);
        var (asker, askerChannel) = await Frames.ConnectAsync(registry, "asker", "req-a");
        var (prompt, promptChannel) = await Frames.ConnectAsync(registry, "prompt", "req-p");
        var (silent, silentChannel) = await Frames.ConnectAsync(registry, "silent", "req-s");
        _ = prompt; _ = silent;

        await registry.DeliverAsync(asker, FindIntentReq("ViewChart", "find-1"), CancellationToken.None);

        // The prompt peer answers immediately; the silent one is left holding its slice of the
        // budget, which is exactly the shape of the production question.
        var forwarded = await promptChannel.WaitForFrameAsync(IntentMessageTypes.FindIntentRequest);
        await silentChannel.WaitForFrameAsync(IntentMessageTypes.FindIntentRequest);
        var promptUuid = forwarded.GetProperty("meta").GetProperty("requestUuid").GetString()!;
        await registry.DeliverAsync(prompt, FindIntentResp(promptUuid, "chart-app", "ViewChart"), CancellationToken.None);

        // Wait for the facts this test is about to ASSERT on, not merely for the collated response.
        // The response reaching the asker and the per-peer measurements being recorded are
        // different code paths, and the deadline releases them in no guaranteed order — so waiting
        // only on the response leaves a window where the silent peer's latency has not landed yet,
        // and the assertions below read a one-entry dictionary. That window is small enough to be
        // invisible on a warm run and to open on a cold one, which is the worst kind of flake:
        // it fails once, passes on rerun, and looks like an infrastructure hiccup.
        await AdvanceUntilAsync(time, TimeSpan.FromMilliseconds(1_600),
            () => askerChannel.SentOfType(IntentMessageTypes.FindIntentResponse).Count > 0
                && peerLatency.GetMeasurementSnapshot().Count >= 2
                && peerFailures.GetMeasurementSnapshot().Count >= 1);

        var byAgent = peerLatency.GetMeasurementSnapshot()
            .ToDictionary(m => Tag(m, DiagnosticTags.Agent)!, m => m.Value);
        Assert.Equal(2, byAgent.Count);
        // The prompt peer answered before the clock moved at all; the silent one spent the whole
        // budget. That gap, per agent, IS the answer to "which hop spent it".
        Assert.True(byAgent["prompt"] < 1_500, $"prompt peer recorded {byAgent["prompt"]}ms");
        Assert.True(byAgent["silent"] >= 1_500, $"silent peer recorded {byAgent["silent"]}ms");
        Assert.All(peerLatency.GetMeasurementSnapshot(),
            m => Assert.Equal(IntentOperations.FindIntent, Tag(m, DiagnosticTags.Operation)));

        var failure = Assert.Single(peerFailures.GetMeasurementSnapshot());
        Assert.Equal("silent", Tag(failure, DiagnosticTags.Agent));
        Assert.Equal(PeerFailureReasons.Timeout, Tag(failure, DiagnosticTags.Reason));

        // The collation histogram is what the ASKER waited for, tagged with the origin that asked.
        var collated = Assert.Single(collation.GetMeasurementSnapshot());
        Assert.Equal(IntentDirections.Socket, Tag(collated, DiagnosticTags.Direction));
    }

    [Fact]
    public async Task A_refused_duplicate_name_is_counted_as_a_rejection_with_its_reason()
    {
        var time = new FakeTimeProvider();
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var connections = new MetricCollector<long>(diagnostics.Connections);

        // "reject" is the stricter local posture: a second claimant is a fault worth surfacing,
        // and a fault worth surfacing is one an operator should be able to graph.
        var options = TestOptions.Default with { DuplicateNamePolicy = "reject" };
        await using var registry = Build(options, time, diagnostics);
        await Frames.ConnectAsync(registry, "alpha", "req-1");
        await Frames.ConnectAsync(registry, "alpha", "req-2");

        var snapshot = connections.GetMeasurementSnapshot();
        var accepted = Assert.Single(snapshot, m => Tag(m, DiagnosticTags.Outcome) == "accepted");
        Assert.Equal(1, accepted.Value);
        var rejected = Assert.Single(snapshot, m => Tag(m, DiagnosticTags.Outcome) == "rejected");
        Assert.Equal(ConnectionRejectReasons.DuplicateName, Tag(rejected, DiagnosticTags.Reason));
    }

    [Fact]
    public async Task A_socket_that_never_handshakes_is_counted_as_a_handshake_timeout()
    {
        var time = new FakeTimeProvider();
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var connections = new MetricCollector<long>(diagnostics.Connections);

        var options = TestOptions.Default with { HandshakeTimeoutMs = 5_000 };
        await using var registry = Build(options, time, diagnostics);
        await registry.AcceptAsync(new FakeAgentChannel(), CancellationToken.None);

        time.Advance(TimeSpan.FromMilliseconds(5_001));
        await registry.SweepAsync(CancellationToken.None);

        var rejected = Assert.Single(connections.GetMeasurementSnapshot());
        Assert.Equal("rejected", Tag(rejected, DiagnosticTags.Outcome));
        Assert.Equal(ConnectionRejectReasons.HandshakeTimeout, Tag(rejected, DiagnosticTags.Reason));
    }

    [Fact]
    public async Task The_connected_gauge_rises_on_a_join_and_falls_on_a_departure()
    {
        var time = new FakeTimeProvider();
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var connected = new MetricCollector<long>(diagnostics.AgentsConnected);
        using var departures = new MetricCollector<long>(diagnostics.Disconnections);

        await using var registry = Build(TestOptions.Default, time, diagnostics);
        var (session, _) = await Frames.ConnectAsync(registry, "alpha", "req-1");
        Assert.Equal(1, connected.GetMeasurementSnapshot().Sum(m => m.Value));

        await registry.RemoveAsync(session, AgentCloseReason.Normal, "test", CancellationToken.None);

        // Net zero, not "one up and one down somewhere": a live-population gauge that drifts is
        // indistinguishable from a leak, which is what makes the net the thing worth asserting.
        Assert.Equal(0, connected.GetMeasurementSnapshot().Sum(m => m.Value));
        Assert.Equal("normal", Tag(Assert.Single(departures.GetMeasurementSnapshot()), DiagnosticTags.Reason));
    }

    [Fact]
    public async Task Frames_the_bounded_queue_refuses_are_counted_as_outbound_drops()
    {
        var time = new FakeTimeProvider();
        using var platform = new BridgeDiagnostics();
        var diagnostics = new Fdc3Diagnostics(platform);
        using var drops = new MetricCollector<long>(diagnostics.OutboundDrops);

        // Depth 1 against a consumer that never reads: the isolation bound is reached almost at
        // once, which is the point — the drop is the guarantee working, and it has to be visible.
        var options = TestOptions.Default with { OutboundQueueDepth = 1 };
        await using var session = new AgentSession(
            new FakeAgentChannel { Block = true }, options, time, NullLogger.Instance, diagnostics);

        var sent = 0;
        while (sent < 100 && session.TrySend(new { type = "noise" })) sent++;

        Assert.True(sent < 100, "the bounded queue accepted everything, so nothing was isolated");
        var drop = Assert.Single(drops.GetMeasurementSnapshot());
        Assert.Equal(AgentSessionNames.Unnamed, Tag(drop, DiagnosticTags.Agent));
    }

    /// <summary>Mirrors the internal constant the session tags a pre-handshake drop with.</summary>
    private static class AgentSessionNames
    {
        public const string Unnamed = "(unnamed)";
    }
}
