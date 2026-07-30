using System.Net.WebSockets;
using System.Text;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Platform.Core.Diagnostics;

namespace Platform.Server.Tests;

/// <summary>
/// What a local process can try on a socket that requires no credentials, and what it costs
/// everyone else. Loopback is not an authorisation boundary — any process on the desktop can
/// reach <c>/fdc3</c> — so each of these is a thing the bridge must survive without the agent
/// next to it noticing.
/// </summary>
public sealed class ProtocolAbuseTests
{
    // --- scenario: duplicate agent name ---------------------------------------

    /// <summary>
    /// The spec's own answer to a name collision: *"the Desktop Agent Bridge should assign the
    /// Desktop Agent the name requested in the `handshake` message, unless another agent is
    /// already connected with that name in which case it should generate a new name which MAY be
    /// derived from the requested name"* (`agent-bridging/spec.md`, step 4). Note where the
    /// authority sits — a client PROPOSES and the bridge DECIDES, which is what makes
    /// impersonation structurally impossible rather than merely validated against.
    /// </summary>
    [Fact]
    public async Task Under_derive_a_second_claimant_gets_a_new_name_and_the_incumbent_is_untouched()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:DuplicateNamePolicy"] = "derive",
        });

        await using var incumbent = await host.ConnectAsync("acme", AgentBehaviour.Responsive);
        await using var claimant = await host.ConnectAsync("acme", AgentBehaviour.Responsive);

        Assert.Equal("acme", incumbent.AssignedName);
        Assert.Equal("acme-2", claimant.AssignedName);

        // Both are real, distinct participants — the collision was resolved by naming, never by
        // merging two sockets under one identity or by evicting the agent that got there first.
        var connected = host.Agents.Connected.Select(a => a.Name).ToList();
        Assert.Contains("acme", connected);
        Assert.Contains("acme-2", connected);

        // And the incumbent is told about the newcomer, which is what keeps its view of the
        // desktop correct after somebody tried to take its name.
        await incumbent.WaitForAsync(
            f => FakeAgent.TypeOf(f) == ConnectionStepTypes.ConnectedAgentsUpdate
                 && f.GetProperty("payload").TryGetProperty("addAgent", out var added)
                 && added.GetString() == "acme-2",
            "the incumbent to be told about the derived agent");
    }

    /// <summary>
    /// The stricter local posture, for a deployment with a fixed agent roster where an unexpected
    /// second claimant is a fault worth surfacing rather than accommodating. The refusal is the
    /// spec's step-4 failure branch — *"the bridge should respond with the below authentication
    /// failed message and the socket should be disconnected by the bridge"* — so the claimant
    /// learns why before its socket dies, and the incumbent keeps its name and its session.
    /// </summary>
    [Fact]
    public async Task Under_reject_a_second_claimant_is_refused_and_the_incumbent_keeps_its_name()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:DuplicateNamePolicy"] = "reject",
            ["Fdc3:DrainTimeoutMs"] = "0",
        });
        using var connections = new MetricCollector<long>(host.Diagnostics.Connections);

        await using var incumbent = await host.ConnectAsync("acme", AgentBehaviour.Responsive);
        await using var claimant = await host.OpenAsync("acme", AgentBehaviour.Responsive);
        await claimant.SendAsync(FakeAgent.HandshakeFrame("acme"));

        var refusal = await claimant.WaitForAsync(
            f => FakeAgent.TypeOf(f) == ConnectionStepTypes.AuthenticationFailed,
            "an authenticationFailed for the duplicate name");
        // The message never says WHICH check failed. A process probing the loopback socket learns
        // "no" and nothing it could use to enumerate the agents already connected.
        Assert.Equal("the requested agent name is unavailable", refusal.GetProperty("payload").GetProperty("message").GetString());

        await BridgeHost.WaitUntilAsync(() => claimant.ClosedWith is not null, "the refused socket to be closed");
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, claimant.ClosedWith);

        // The incumbent never learns any of it happened, which is the isolation claim in its
        // smallest form: exactly one agent is named `acme`, and it is the one that was there.
        Assert.Equal(["acme"], host.Agents.Connected.Select(a => a.Name));
        Assert.Contains(connections.GetMeasurementSnapshot(), m => Reason(m) == "duplicate_name");
    }

    /// <summary>
    /// The container's own Desktop Agent name is permanently taken. That agent is the kernel's
    /// interop broker, inside the container, with no socket here; this process is the Bridge and
    /// answers under the name on its behalf. An agent that asks for it is derived away from it,
    /// never handed the container's identity.
    /// </summary>
    [Fact]
    public async Task An_agent_cannot_be_assigned_the_containers_own_name()
    {
        using var host = BridgeHost.Create();
        await using var impostor = await host.ConnectAsync("openfin-container", AgentBehaviour.Responsive);

        Assert.NotEqual("openfin-container", impostor.AssignedName);
        Assert.Equal("openfin-container-2", impostor.AssignedName);
    }

    // --- scenario: duplicate requestUuid --------------------------------------

    /// <summary>
    /// The replay defence that matters, because it is the one an agent can actually attempt: the
    /// bridge mints the <c>requestUuid</c> for anything IT asks a peer, so the only duplicate a
    /// peer can produce is a replay of a uuid it was handed. A second terminal response on a
    /// settled request must not reach the origin — the waiter is unregistered the moment the
    /// terminal response is consumed, so the replay finds nobody and is dropped.
    ///
    /// The consequence if it were not: a peer could deliver a second, different
    /// <c>intentResult</c> for a raise the caller had already completed.
    /// </summary>
    [Fact]
    public async Task A_peer_replaying_a_terminal_response_cannot_settle_the_same_raise_twice()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:PeerRequestTimeoutMs"] = "200",
        });

        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        await using var peer = await host.ConnectAsync("peer", AgentBehaviour.Responsive);

        var callerUuid = await caller.RaiseAtAgentAsync("ViewChart", peer.AssignedName, "peer-handler");
        await caller.WaitForResponseAsync(IntentMessageTypes.RaiseIntentResultResponse, callerUuid, TimeSpan.FromSeconds(10));

        // Replay the terminal phase on the bridge-minted uuid the peer was given.
        var forwarded = await peer.WaitForAsync(
            f => FakeAgent.TypeOf(f) == IntentMessageTypes.RaiseIntentRequest, "the forwarded raise");
        var bridgeUuid = FakeAgent.Meta(forwarded, "requestUuid")!;
        await peer.SendAsync(peer.RaiseResult(bridgeUuid));
        await peer.SendAsync(peer.RaiseResult(bridgeUuid));

        // Prove the replays have been PROCESSED rather than waiting a guessed interval: frames on
        // one socket are handled in order, so a request sent after them whose answer has come back
        // is evidence that everything ahead of it is done with.
        var barrier = await peer.FindIntentAsync("SomethingElse");
        await peer.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, barrier, TimeSpan.FromSeconds(10));

        var results = caller.Received.Count(f =>
            FakeAgent.TypeOf(f) == IntentMessageTypes.RaiseIntentResultResponse
            && FakeAgent.Meta(f, "requestUuid") == callerUuid);
        Assert.Equal(1, results);
    }

    /// <summary>
    /// The other half of the control the design calls for — *"Duplicate `requestUuid` |
    /// Idempotency; replay defence | Reject; do not double-dispatch"* — applied to requests an
    /// AGENT originates. Today the bridge treats the agent's uuid as an opaque value to echo, so
    /// a repeated one is answered twice on the same correlation id, and a client's own
    /// correlation table has to sort it out.
    ///
    /// SKIPPED, ASSERTING THE INTENDED BEHAVIOUR. Nothing about this corrupts the bridge — its own
    /// waiters are keyed on uuids it minted — so this is a caller-facing idempotency gap rather
    /// than a security hole, and closing it needs a decision the spec does not make for us: there
    /// is no FDC3 error member meaning "duplicate request", and inventing one is a wire decision
    /// this batch should not take alone.
    ///
    /// It asserts on what the PEER was asked, not on what the caller was answered, and that choice
    /// is what keeps the test honest about the control it is defending. "Do not double-dispatch"
    /// is a statement about work, and a rejected duplicate will almost certainly still produce a
    /// second frame to the caller — `IntentRequestRouter.SendError` answers under the request's own
    /// response type, so the refusal arrives as a `findIntentResponse` carrying `payload.error`.
    /// Counting the caller's responses would therefore encode ONE possible fix (a silent drop) and
    /// go red against the likelier one, which is the failure mode a skipped test can least afford.
    /// </summary>
    [Fact(Skip = "Design control not implemented: a repeated agent-supplied requestUuid is dispatched twice. Needs an error-literal decision; see docs/PRODUCTION-READINESS.md.")]
    public async Task A_repeated_agent_requestUuid_is_not_dispatched_twice()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:PeerRequestTimeoutMs"] = "300",
        });

        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        await using var peer = await host.ConnectAsync("peer", AgentBehaviour.Responsive);

        const string Uuid = "same-uuid-twice";
        static int Dispatched(FakeAgent peer) =>
            peer.Received.Count(f => FakeAgent.TypeOf(f) == IntentMessageTypes.FindIntentRequest);

        await caller.FindIntentAsync("ViewChart", Uuid);
        await caller.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, Uuid, TimeSpan.FromSeconds(10));
        Assert.Equal(1, Dispatched(peer));

        await caller.FindIntentAsync("ViewChart", Uuid);
        // A barrier, not a sleep: a SECOND request with a fresh uuid must be fully answered before
        // the duplicate could still be in flight, since the bridge handles one agent's frames in
        // order. That makes the assertion below a statement about what happened rather than about
        // how long we were willing to wait — the distinction the suite's no-sleeps rule exists for.
        await caller.FindIntentAsync("ViewChart", "barrier-uuid");
        await caller.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, "barrier-uuid", TimeSpan.FromSeconds(10));

        // The barrier legitimately dispatched once, so the duplicate must have added nothing.
        Assert.Equal(2, Dispatched(peer));
    }

    // --- scenario: oversized frames -------------------------------------------

    /// <summary>
    /// The memory bound, at both of the places it is enforced — and it is enforced twice on
    /// purpose. The codec refuses a frame that arrives whole and is one byte too big; the
    /// transport refuses one MID-MESSAGE, because waiting for the last continuation frame of a
    /// deliberately enormous message would defeat the point of having a ceiling at all.
    /// </summary>
    [Theory]
    [InlineData(4097, "just over the limit — the codec's rejection")]
    [InlineData(200_000, "far over the limit — severed by the transport before it is whole")]
    public async Task An_oversized_frame_closes_only_the_socket_that_sent_it(int frameBytes, string why)
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:MaxFrameBytes"] = "4096",
            ["Fdc3:DrainTimeoutMs"] = "0",
        });
        // The DISCONNECTION counter, not the connection one, and the difference is worth naming.
        // Both frame-limit paths tear the socket down with the same reason, but only the codec's
        // path also records a connection REJECTION — which is arguably right, since an agent that
        // was already Active did not fail to connect, it failed later. Asserting on the instrument
        // both paths agree about keeps the test about the limit rather than about that seam.
        using var disconnections = new MetricCollector<long>(host.Diagnostics.Disconnections);

        await using var bystander = await host.ConnectAsync("bystander", AgentBehaviour.Responsive);
        await using var flooder = await host.ConnectAsync("flooder", AgentBehaviour.Responsive);

        await flooder.SendBytesAsync(OversizedFrame(frameBytes));

        await BridgeHost.WaitUntilAsync(() => flooder.ClosedWith is not null || flooder.Aborted, $"the socket to be closed ({why})");
        // RFC 6455's "message too big", which is a diagnosis rather than a mystery: an agent that
        // hits this learns it breached a limit, not that the bridge fell over.
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, flooder.ClosedWith);
        // Polled, not asserted outright: the socket close goes out BEFORE the departure is
        // recorded (teardown closes the transport, then counts and announces), so the client
        // observing its own close is not yet evidence that the bridge has finished the eviction.
        await BridgeHost.WaitUntilAsync(
            () => disconnections.GetMeasurementSnapshot().Any(m => Reason(m) == "frame_too_large"),
            "the eviction to be recorded against the frame limit");

        // The bystander neither notices nor loses its seat.
        await BridgeHost.WaitUntilAsync(
            () => host.Agents.Connected.Select(a => a.Name).SequenceEqual(["bystander"]),
            "the flooder to be the only agent evicted");
        var uuid = await bystander.FindIntentAsync("ViewChart");
        var response = await bystander.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, uuid, TimeSpan.FromSeconds(10));
        Assert.NotEqual(default, response);
    }

    /// <summary>
    /// The refusal reason on one connection measurement, or null. Read through TryGetValue
    /// because an ACCEPTED connection carries no reason tag at all — indexing would turn a
    /// perfectly ordinary measurement into a KeyNotFoundException.
    /// </summary>
    private static string? Reason(CollectedMeasurement<long> measurement) =>
        measurement.Tags.TryGetValue(DiagnosticTags.Reason, out var reason) ? reason as string : null;

    /// <summary>
    /// A structurally valid bridging frame padded to an exact byte length, so the test exercises
    /// the size ceiling rather than the parser: a frame that is both too big AND malformed would
    /// not tell us which rule fired.
    /// </summary>
    private static byte[] OversizedFrame(int totalBytes)
    {
        var prefix = "{\"type\":\"broadcastRequest\",\"payload\":{\"channelId\":\"c\",\"context\":{\"type\":\"fdc3.nothing\"}},"
            + "\"meta\":{\"requestUuid\":\"pad\",\"timestamp\":\"2026-07-28T10:00:00.000Z\",\"source\":{\"appId\":\"";
        const string Suffix = "\"}}}";
        var padding = totalBytes - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(Suffix);
        Assert.True(padding > 0, "the padded frame is already larger than the requested size");
        return Encoding.UTF8.GetBytes(prefix + new string('x', padding) + Suffix);
    }
}
