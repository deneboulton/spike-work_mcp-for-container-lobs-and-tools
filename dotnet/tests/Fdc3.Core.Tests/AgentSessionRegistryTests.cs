using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Time.Testing;

namespace Fdc3.Core.Tests;

/// <summary>
/// The Bridge Connection Protocol end to end, and the failure paths that matter more than the
/// happy one. Every time-dependent assertion drives a <see cref="FakeTimeProvider"/> — there
/// is not a sleep in this file, and there must never be one.
/// </summary>
public class AgentSessionRegistryTests
{
    private static FakeTimeProvider NewClock() => new(DateTimeOffset.Parse("2026-07-26T10:00:00Z"));

    // --- step 2: the bridge speaks first ------------------------------------

    [Fact]
    public async Task Sends_hello_on_accept_before_the_agent_says_anything()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var channel = new FakeAgentChannel();

        var session = await registry.AcceptAsync(channel, CancellationToken.None);
        await channel.WaitForSendsAsync(1);

        // "When a new connection is made to the Desktop Agent Bridge websocket, it sends a
        //  `hello` message" — the agent has sent nothing at this point.
        var hello = Assert.Single(channel.SentOfType(ConnectionStepTypes.Hello));
        Assert.Equal("0.1.0", hello.GetProperty("payload").GetProperty("desktopAgentBridgeVersion").GetString());
        Assert.Equal(AgentConnectionState.Connecting, session.State);
    }

    // --- steps 3-6: handshake, naming, announcement ------------------------

    [Fact]
    public async Task Handshake_assigns_the_requested_name_and_announces_it_to_the_joining_agent()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (session, channel) = await Frames.ConnectAsync(registry, "acme", requestUuid: "handshake-1");
        await channel.WaitForSendsAsync(2);

        Assert.Equal(AgentConnectionState.Active, session.State);
        Assert.Equal("acme", session.AssignedName);

        var update = Assert.Single(channel.SentOfType(ConnectionStepTypes.ConnectedAgentsUpdate));
        // The joining agent learns its name here, not in step 4 — "the assigned name is not
        // communicated to the connecting agent until step 6".
        Assert.Equal("acme", update.GetProperty("payload").GetProperty("addAgent").GetString());
        // "For a new connection, should be the same as the handshake requestUuid" — this is
        // how the agent recognises the broadcast as the answer to its own handshake.
        Assert.Equal("handshake-1", update.GetProperty("meta").GetProperty("requestUuid").GetString());
        Assert.NotEqual("handshake-1", update.GetProperty("meta").GetProperty("responseUuid").GetString());
        var allAgents = update.GetProperty("payload").GetProperty("allAgents");
        Assert.Equal("acme", allAgents[0].GetProperty("desktopAgent").GetString());
    }

    [Fact]
    public async Task A_second_agent_claiming_a_live_name_is_derived_not_merged()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (first, _) = await Frames.ConnectAsync(registry, "acme");
        var (second, secondChannel) = await Frames.ConnectAsync(registry, "acme");
        await secondChannel.WaitForSendsAsync(2);

        // The name is the bridge's to give: the newcomer gets a derived one and the incumbent
        // is untouched. Merging them, or evicting the incumbent, would let any local process
        // take over a healthy peer's identity by asking for it.
        Assert.Equal("acme", first.AssignedName);
        Assert.Equal("acme-2", second.AssignedName);
        Assert.Equal(AgentConnectionState.Active, first.State);
        Assert.Equal(2, registry.Connected.Count);
    }

    [Fact]
    public async Task A_second_agent_claiming_a_live_name_is_refused_under_the_strict_policy()
    {
        // A real drain budget, unlike the suite default of zero: the promise under test is that the
        // refusal FRAME reaches the agent before the close, and that promise is kept by the drain
        // (RejectAsync queues the frame, then the teardown flushes it). With a zero budget the
        // teardown cancels the pump immediately, and whether the frame got out first is a race the
        // pump loses on a cold run. Against a reading channel the drain returns as soon as the
        // pump finishes, so the fake clock never has to be advanced.
        var options = TestOptions.Default with { DuplicateNamePolicy = "reject", DrainTimeoutMs = 2_000 };
        await using var registry = Frames.Registry(options, NewClock());
        await Frames.ConnectAsync(registry, "acme");

        var (second, channel) = await Frames.ConnectAsync(registry, "acme");
        await channel.WaitForSendsAsync(2);

        Assert.Equal(AgentConnectionState.Rejected, second.State);
        Assert.Single(channel.SentOfType(ConnectionStepTypes.AuthenticationFailed));
        Assert.Equal(AgentCloseReason.Unauthorized, await channel.WaitForCloseAsync());
        Assert.Single(registry.Connected);
    }

    [Fact]
    public async Task The_container_agent_name_can_never_be_assigned_to_a_remote_agent()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());

        var (session, _) = await Frames.ConnectAsync(registry, "openfin-container");

        // The container's Desktop Agent is the kernel's interop broker, inside the container, and
        // this process answers on its behalf under that name — so the name is claimed before anyone
        // dials in. A remote agent asking for it gets a derivative, never the container's identity.
        Assert.Equal("openfin-container-2", session.AssignedName);
    }

    [Fact]
    public async Task Sanitizes_a_hostile_requested_name()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());

        var (session, _) = await Frames.ConnectAsync(registry, "ext:acme/fx-trader");

        Assert.Equal("ext-acme-fx-trader", session.AssignedName);
        Assert.False(AgentNames.IsRemote(session.AssignedName!));
    }

    [Fact]
    public async Task Merges_and_publishes_channel_state_on_join()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        // `id` is an object on every FDC3 context (context.schema.json), and the bridge re-emits
        // channel state verbatim in step 6 — so the fixture has to be a legal context or the
        // announcement it provokes fails the schema check every sent frame goes through.
        var (_, first) = await Frames.ConnectAsync(registry, "acme",
            channelsState: """{"red":[{"type":"fdc3.instrument","id":{"ticker":"incumbent"}}]}""");
        await first.WaitForSendsAsync(2);

        var (_, second) = await Frames.ConnectAsync(registry, "zenith", requestUuid: "req-2",
            channelsState: """{"red":[{"type":"fdc3.instrument","id":{"ticker":"newcomer"}},{"type":"fdc3.contact"}]}""");
        await second.WaitForSendsAsync(2);

        var update = second.SentOfType(ConnectionStepTypes.ConnectedAgentsUpdate)[^1];
        var red = update.GetProperty("payload").GetProperty("channelsState").GetProperty("red");
        Assert.Equal("incumbent", red[0].GetProperty("id").GetProperty("ticker").GetString());
        Assert.Equal("fdc3.contact", red[1].GetProperty("type").GetString());
    }

    // --- fan-out ------------------------------------------------------------

    [Fact]
    public async Task Connected_agents_update_reaches_every_connected_agent_on_join_and_on_leave()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (_, alpha) = await Frames.ConnectAsync(registry, "alpha");
        var (_, beta) = await Frames.ConnectAsync(registry, "beta", requestUuid: "req-2");
        var (gamma, gammaChannel) = await Frames.ConnectAsync(registry, "gamma", requestUuid: "req-3");

        // hello + its own join + beta's join + gamma's join
        await alpha.WaitForSendsAsync(4);
        Assert.Equal(3, alpha.SentOfType(ConnectionStepTypes.ConnectedAgentsUpdate).Count);
        await beta.WaitForSendsAsync(3);
        Assert.Equal(2, beta.SentOfType(ConnectionStepTypes.ConnectedAgentsUpdate).Count);

        await registry.RemoveAsync(gamma, AgentCloseReason.Normal, "bye", CancellationToken.None);

        // "the `connectedAgentsUpdate` message sent in step 6 should also be sent whenever an
        //  agent disconnects from the bridge to update other agents". Wait for the DEPARTURE
        // specifically: counting sends would be satisfied by the joins already banked.
        var departure = await alpha.WaitForAgentUpdateAsync("removeAgent", "gamma");
        await beta.WaitForAgentUpdateAsync("removeAgent", "gamma");
        Assert.Equal("gamma", departure.GetProperty("payload").GetProperty("removeAgent").GetString());
        Assert.Equal(2, departure.GetProperty("payload").GetProperty("allAgents").GetArrayLength());
        // A departure answers no request, so "should be the same as the responseUuid for a
        // disconnection" — one value in both fields.
        var meta = departure.GetProperty("meta");
        Assert.Equal(meta.GetProperty("responseUuid").GetString(), meta.GetProperty("requestUuid").GetString());
        // "If any agents remain connected, then the `channelState` does not change and can be
        //  omitted."
        Assert.False(departure.GetProperty("payload").TryGetProperty("channelsState", out _));
        Assert.DoesNotContain(gammaChannel.SentOfType(ConnectionStepTypes.ConnectedAgentsUpdate),
            u => u.GetProperty("payload").TryGetProperty("removeAgent", out _));
    }

    [Fact]
    public async Task A_wedged_socket_cannot_hold_the_departure_broadcast_hostage()
    {
        // The isolation property, asserted at its weakest point. A peer that stops reading
        // leaves the send pump parked inside the transport's send, and a real WebSocket's
        // CloseAsync queues behind that same lock — so closing before stopping the writer
        // would block teardown forever, and with it every other agent's view of the desktop.
        // Teardown must therefore cancel the session BEFORE it touches the transport.
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (_, healthy) = await Frames.ConnectAsync(registry, "healthy");

        var wedgedChannel = new FakeAgentChannel { BlockOnClose = true };
        var wedged = await registry.AcceptAsync(wedgedChannel, CancellationToken.None);
        await registry.DeliverAsync(wedged, Frames.Handshake("wedged", requestUuid: "req-2"), CancellationToken.None);

        var removal = registry.RemoveAsync(wedged, AgentCloseReason.Unresponsive, "stopped reading", CancellationToken.None).AsTask();

        Assert.True(await Task.WhenAny(removal, Task.Delay(TimeSpan.FromSeconds(5))) == removal,
            "teardown blocked on a wedged socket's close");
        await removal;

        // And the surviving agent was actually told, which is the point of not hanging.
        var departure = await healthy.WaitForAgentUpdateAsync("removeAgent", "wedged");
        Assert.Equal("wedged", departure.GetProperty("payload").GetProperty("removeAgent").GetString());
    }

    [Fact]
    public async Task Teardown_still_announces_when_the_callers_token_is_already_cancelled()
    {
        // Teardown is deliberately uncancellable: by the time it runs, the session is out of
        // the lookup tables, so abandoning midway cannot save work — it can only strand the
        // registry with an agent that left the tables but was never announced as gone.
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (_, healthy) = await Frames.ConnectAsync(registry, "healthy");
        var (leaving, _) = await Frames.ConnectAsync(registry, "leaving", requestUuid: "req-2");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await registry.RemoveAsync(leaving, AgentCloseReason.Normal, "bye", cancelled.Token);

        var departure = await healthy.WaitForAgentUpdateAsync("removeAgent", "leaving");
        Assert.Equal("leaving", departure.GetProperty("payload").GetProperty("removeAgent").GetString());
    }

    [Fact]
    public async Task The_last_agent_leaving_broadcasts_nothing_and_discards_channel_state()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (session, channel) = await Frames.ConnectAsync(registry, "solo",
            channelsState: """{"red":[{"type":"fdc3.instrument"}]}""");
        await channel.WaitForSendsAsync(2);

        await registry.RemoveAsync(session, AgentCloseReason.Normal, "bye", CancellationToken.None);

        // "if the last agent disconnects the bridge SHOULD discard its internal `channelState`,
        //  instead of issuing the update" — and there is nobody left to issue it to anyway.
        Assert.Empty(registry.Connected);
        var (_, rejoined) = await Frames.ConnectAsync(registry, "solo", requestUuid: "req-2",
            channelsState: """{"blue":[{"type":"fdc3.contact"}]}""");
        await rejoined.WaitForSendsAsync(2);
        var update = Assert.Single(rejoined.SentOfType(ConnectionStepTypes.ConnectedAgentsUpdate));
        var channelsState = update.GetProperty("payload").GetProperty("channelsState");
        // Stale state from an ended session must not be handed to the next agent to connect —
        // only what this agent itself just declared.
        Assert.False(channelsState.TryGetProperty("red", out _));
        Assert.True(channelsState.TryGetProperty("blue", out _));
    }

    // --- authentication -----------------------------------------------------

    [Fact]
    public async Task Auth_required_with_no_verifier_fails_closed()
    {
        // The dangerous configuration is the one that looks secure and is not, so the default
        // authenticator refuses everyone rather than silently staying open.
        // Drain budget for the same reason as the strict-policy refusal above: the frame must
        // beat the close, and only the drain makes that a guarantee rather than a race.
        var options = TestOptions.Default with { AuthRequired = true, DrainTimeoutMs = 2_000 };
        await using var registry = Frames.Registry(options, NewClock());
        var channel = new FakeAgentChannel();
        var session = await registry.AcceptAsync(channel, CancellationToken.None);

        await channel.WaitForSendsAsync(1);
        await registry.DeliverAsync(session, Frames.Handshake("acme", authToken: "a.b.c"), CancellationToken.None);
        await channel.WaitForSendsAsync(1);

        Assert.True(channel.SentOfType(ConnectionStepTypes.Hello)[0].GetProperty("payload").GetProperty("authRequired").GetBoolean());
        var failed = Assert.Single(channel.SentOfType(ConnectionStepTypes.AuthenticationFailed));
        Assert.Equal("req-1", failed.GetProperty("meta").GetProperty("requestUuid").GetString());
        Assert.Equal(AgentConnectionState.Rejected, session.State);
        Assert.Equal(AgentCloseReason.Unauthorized, await channel.WaitForCloseAsync());
        Assert.Empty(registry.Connected);
    }

    [Fact]
    public async Task A_rejected_agent_is_never_announced_to_anyone()
    {
        var options = TestOptions.Default with { DuplicateNamePolicy = "reject" };
        await using var registry = Frames.Registry(options, NewClock());
        var (_, incumbent) = await Frames.ConnectAsync(registry, "alpha");
        await incumbent.WaitForSendsAsync(2);

        var (refused, _) = await Frames.ConnectAsync(registry, "alpha", requestUuid: "req-2");

        // Rejected is not Closed: the agent never joined, so neither an arrival nor a departure
        // may be broadcast for it. The incumbent saw exactly hello + its own join and nothing
        // since.
        Assert.Equal(AgentConnectionState.Rejected, refused.State);
        Assert.False(refused.WasAnnounced);
        Assert.Equal(2, incumbent.Sent.Count);
    }

    // --- malformed input ----------------------------------------------------

    [Fact]
    public async Task A_malformed_frame_closes_the_session_without_throwing()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var channel = new FakeAgentChannel();
        var session = await registry.AcceptAsync(channel, CancellationToken.None);

        var outcome = await registry.DeliverAsync(session, Frames.Utf8("{ this is not json"), CancellationToken.None);

        Assert.Equal(AgentFrameOutcome.Closed, outcome);
        Assert.Equal(AgentCloseReason.ProtocolError, await channel.WaitForCloseAsync());
        Assert.Empty(registry.Connected);
    }

    [Fact]
    public async Task An_oversized_frame_closes_with_the_frame_too_large_reason()
    {
        var options = TestOptions.Default with { MaxFrameBytes = 256 };
        await using var registry = Frames.Registry(options, NewClock());
        var channel = new FakeAgentChannel();
        var session = await registry.AcceptAsync(channel, CancellationToken.None);

        var outcome = await registry.DeliverAsync(session, Frames.Handshake(new string('a', 400)), CancellationToken.None);

        Assert.Equal(AgentFrameOutcome.Closed, outcome);
        Assert.Equal(AgentCloseReason.FrameTooLarge, await channel.WaitForCloseAsync());
    }

    [Fact]
    public async Task A_frame_before_the_handshake_is_a_protocol_violation()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var channel = new FakeAgentChannel();
        var session = await registry.AcceptAsync(channel, CancellationToken.None);

        var outcome = await registry.DeliverAsync(
            session,
            Frames.Utf8("""{"type":"findIntentRequest","payload":{},"meta":{"requestUuid":"r","timestamp":"2026-07-26T10:00:00Z"}}"""),
            CancellationToken.None);

        Assert.Equal(AgentFrameOutcome.Closed, outcome);
        Assert.Equal(AgentCloseReason.ProtocolError, await channel.WaitForCloseAsync());
    }

    [Fact]
    public async Task An_unimplemented_message_from_an_active_agent_is_ignored_not_fatal()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (session, _) = await Frames.ConnectAsync(registry, "acme");

        var outcome = await registry.DeliverAsync(
            session,
            Frames.Utf8("""{"type":"raiseIntentRequest","payload":{},"meta":{"requestUuid":"r","timestamp":"2026-07-26T10:00:00Z"}}"""),
            CancellationToken.None);

        // The connection layer is all this batch implements. Killing a healthy agent for
        // sending a message we have not built yet would be a worse answer than dropping it.
        Assert.Equal(AgentFrameOutcome.Ignored, outcome);
        Assert.Equal(AgentConnectionState.Active, session.State);
    }

    // --- time-dependent transitions ----------------------------------------

    [Fact]
    public async Task A_socket_that_never_handshakes_is_swept_away()
    {
        var clock = NewClock();
        var options = TestOptions.Default with { HandshakeTimeoutMs = 5_000 };
        await using var registry = Frames.Registry(options, clock);
        var channel = new FakeAgentChannel();
        var session = await registry.AcceptAsync(channel, CancellationToken.None);

        clock.Advance(TimeSpan.FromMilliseconds(4_999));
        await registry.SweepAsync(CancellationToken.None);
        Assert.Equal(AgentConnectionState.Connecting, session.State);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await registry.SweepAsync(CancellationToken.None);

        // An accepted socket that never handshakes is a free slot held by anyone who can open
        // a TCP connection. The spec bounds neither step, so we do.
        Assert.Equal(AgentConnectionState.Rejected, session.State);
        Assert.Equal(AgentCloseReason.ProtocolError, await channel.WaitForCloseAsync());
    }

    [Fact]
    public async Task Silence_past_the_ttl_degrades_rather_than_closes_and_a_frame_recovers_it()
    {
        var clock = NewClock();
        var options = TestOptions.Default with { AgentTtlMs = 10_000, DegradedGraceMs = 30_000 };
        await using var registry = Frames.Registry(options, clock);
        var (session, _) = await Frames.ConnectAsync(registry, "acme");

        clock.Advance(TimeSpan.FromSeconds(11));
        await registry.SweepAsync(CancellationToken.None);
        // Degraded separates "slow" from "gone": flapping an agent's whole population out of
        // discovery is worse than being a few seconds late to notice a death.
        Assert.Equal(AgentConnectionState.Degraded, session.State);

        await registry.DeliverAsync(session, Frames.Utf8(
            """{"type":"findIntentRequest","payload":{},"meta":{"requestUuid":"r","timestamp":"2026-07-26T10:00:00Z"}}"""),
            CancellationToken.None);

        Assert.Equal(AgentConnectionState.Active, session.State);
    }

    [Fact]
    public async Task A_degraded_agent_is_closed_once_the_grace_elapses()
    {
        var clock = NewClock();
        var options = TestOptions.Default with { AgentTtlMs = 10_000, DegradedGraceMs = 30_000 };
        await using var registry = Frames.Registry(options, clock);
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");
        var (witnessSession, witness) = await Frames.ConnectAsync(registry, "beta", requestUuid: "req-2");
        await witness.WaitForSendsAsync(2);

        clock.Advance(TimeSpan.FromSeconds(11));
        await registry.SweepAsync(CancellationToken.None);
        // The witness keeps talking, so only `acme` is the silent one under test.
        await registry.DeliverAsync(witnessSession, Frames.Utf8(
            """{"type":"findIntentRequest","payload":{},"meta":{"requestUuid":"r","timestamp":"2026-07-26T10:00:00Z"}}"""),
            CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(31));
        await registry.SweepAsync(CancellationToken.None);

        Assert.Equal(AgentConnectionState.Closed, session.State);
        Assert.Equal(AgentCloseReason.Unresponsive, await channel.WaitForCloseAsync());
        var eviction = await witness.WaitForAgentUpdateAsync("removeAgent", "acme");
        Assert.Equal("acme", eviction.GetProperty("payload").GetProperty("removeAgent").GetString());
    }

    [Fact]
    public async Task A_dead_socket_short_circuits_the_grace_period()
    {
        var clock = NewClock();
        await using var registry = Frames.Registry(TestOptions.Default, clock);
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");

        channel.KillSocket();
        await registry.SweepAsync(CancellationToken.None);

        // A closed socket is a genuinely strong liveness signal — far stronger than any timer —
        // so it must not wait out a TTL that was sized for half-open sockets.
        Assert.Equal(AgentConnectionState.Closed, session.State);
        Assert.Empty(registry.Connected);
    }

    // --- backpressure -------------------------------------------------------

    [Fact]
    public async Task A_slow_consumer_hitting_the_queue_bound_is_degraded_then_closed()
    {
        var clock = NewClock();
        var options = TestOptions.Default with { OutboundQueueDepth = 4 };
        await using var registry = Frames.Registry(options, clock);

        // A consumer that never reads: its pump takes `hello` and parks inside the send, so
        // everything after that accumulates in the bounded queue and nowhere else.
        var slowChannel = new FakeAgentChannel { Block = true };
        var slow = await registry.AcceptAsync(slowChannel, CancellationToken.None);
        await slowChannel.WaitForParkAsync();
        await registry.DeliverAsync(slow, Frames.Handshake("slow"), CancellationToken.None);
        Assert.Equal(AgentConnectionState.Active, slow.State);

        // Every join fans out to EVERYONE, so healthy agents arriving is what applies the
        // pressure — and the barrier has to account for that fan-out. Awaiting only the newcomer's
        // own two frames leaves the agents that joined earlier holding an undrained broadcast each,
        // and by the seventh join an early queue can be six deep against a bound of four: one
        // healthy agent degrades, and the isolation assertion below fails describing a leak that
        // never happened. So after each join, wait for EVERY connected healthy channel to have
        // taken delivery of that join's announcement. It is the last frame the iteration produces,
        // so seeing it means that channel's queue is empty — a barrier, not a hope.
        var healthyChannels = new List<FakeAgentChannel>();
        for (var i = 2; i <= 7; i++)
        {
            var name = $"healthy-{i}";
            var (_, healthyChannel) = await Frames.ConnectAsync(registry, name, requestUuid: $"req-{i}");
            healthyChannels.Add(healthyChannel);
            foreach (var drained in healthyChannels) await drained.WaitForAgentUpdateAsync("addAgent", name);
        }

        // Degraded on the first refused enqueue, closed once it is still refusing while
        // degraded. Either way the cost of a wedged peer is bounded at OutboundQueueDepth
        // frames — it can never grow our heap on everyone else's behalf.
        Assert.Contains(slow.State, new[] { AgentConnectionState.Degraded, AgentConnectionState.Closed });

        // The isolation claim, asserted rather than assumed: every healthy agent is untouched.
        var healthy = registry.Connected.Where(a => a.Name.StartsWith("healthy")).ToList();
        Assert.Equal(6, healthy.Count);
        Assert.All(healthy, a => Assert.Equal(AgentConnectionState.Active, a.State));
        slowChannel.Release();
    }

    // --- teardown -----------------------------------------------------------

    [Fact]
    public async Task Draining_all_agents_closes_every_session()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (alpha, alphaChannel) = await Frames.ConnectAsync(registry, "alpha");
        var (beta, betaChannel) = await Frames.ConnectAsync(registry, "beta", requestUuid: "req-2");

        await registry.DrainAllAsync(CancellationToken.None);

        Assert.Empty(registry.Connected);
        Assert.Equal(AgentConnectionState.Closed, alpha.State);
        Assert.Equal(AgentConnectionState.Closed, beta.State);
        Assert.Equal(AgentCloseReason.Normal, await alphaChannel.WaitForCloseAsync());
        Assert.Equal(AgentCloseReason.Normal, await betaChannel.WaitForCloseAsync());
    }

    [Fact]
    public async Task Removing_the_same_session_twice_is_a_no_op()
    {
        await using var registry = Frames.Registry(TestOptions.Default, NewClock());
        var (session, _) = await Frames.ConnectAsync(registry, "acme");
        var (_, witness) = await Frames.ConnectAsync(registry, "beta", requestUuid: "req-2");
        await witness.WaitForSendsAsync(2);

        // The transport loop's finally and a sweep can both decide a session is over; only one
        // departure may be broadcast.
        await registry.RemoveAsync(session, AgentCloseReason.Normal, "bye", CancellationToken.None);
        await registry.RemoveAsync(session, AgentCloseReason.Normal, "bye again", CancellationToken.None);
        await witness.WaitForSendsAsync(1);

        Assert.Single(witness.SentOfType(ConnectionStepTypes.ConnectedAgentsUpdate),
            u => u.GetProperty("payload").TryGetProperty("removeAgent", out _));
    }

    /// <summary>
    /// Degrading is per-DIRECTION, and an inbound frame only clears one of them.
    ///
    /// An agent that floods the bridge while never draining its own socket is the adversarial
    /// case: every frame it sends refreshes its liveness TTL, so the silence backstop never
    /// fires for it. If an inbound frame also cleared a queue-overflow degradation, that agent
    /// would flip back to Active on every hop, reset the degraded grace forever, and stay in the
    /// population — bounded in memory, but a permanent bogus errorSource in every other agent's
    /// discovery. So a frame received proves the peer is TALKING; recovery additionally requires
    /// evidence it is LISTENING, which is the queue having moved.
    /// </summary>
    [Fact]
    public async Task An_agent_degraded_by_a_full_queue_does_not_recover_merely_by_talking()
    {
        var clock = NewClock();
        var options = TestOptions.Default with { OutboundQueueDepth = 1 };
        await using var registry = Frames.Registry(options, clock);

        // A consumer whose pump parks inside its first send, so everything after it accumulates
        // in the bounded queue and nowhere else.
        var channel = new FakeAgentChannel { Block = true };
        var session = await registry.AcceptAsync(channel, CancellationToken.None);
        await channel.WaitForParkAsync();
        await registry.DeliverAsync(session, Frames.Handshake("deaf"), CancellationToken.None);

        // Fill the queue past its bound. The refusal is what demotes the session — the verdict
        // lives in TrySend, so it is drawn on whichever path refused, not only on a broadcast.
        await BlockUntilQueueRefusesAsync(session);
        Assert.Equal(AgentConnectionState.Degraded, session.State);

        // It keeps talking. That is not evidence of anything the degradation was about.
        await registry.DeliverAsync(session, Frames.Handshake("deaf", requestUuid: "req-2"), CancellationToken.None);
        Assert.Equal(AgentConnectionState.Degraded, session.State);

        // Once it starts reading again, the queue drains and the next frame recovers it: degraded
        // is a state to leave, not a sentence.
        channel.Release();
        await channel.WaitForSendsAsync(2);
        await registry.DeliverAsync(session, Frames.Handshake("deaf", requestUuid: "req-3"), CancellationToken.None);
        Assert.Equal(AgentConnectionState.Active, session.State);
    }

    /// <summary>
    /// The other half of that rule, and the one that protects a HEALTHY agent. Recovery on an
    /// inbound frame is no use to an agent with nothing to say: a fan-out storm briefly overruns
    /// it, it drains the queue immediately, and then it sits idle — no frame arrives, nothing
    /// recovers it, and the grace period closes a perfectly live agent for having been outrun once.
    ///
    /// So the sweep recovers a drained queue too. What keeps that from resurrecting a half-open
    /// socket is <c>LastSeen</c>, not a flag recording why the session degraded: an agent degraded
    /// by SILENCE is past its TTL by definition, so it cannot match this branch, while one degraded
    /// by overflow has been heard from within the TTL. One condition, both cases, no extra state.
    /// </summary>
    [Fact]
    public async Task An_idle_agent_degraded_by_a_transient_overrun_is_recovered_by_the_sweep()
    {
        var clock = NewClock();
        var options = TestOptions.Default with { OutboundQueueDepth = 1 };
        await using var registry = Frames.Registry(options, clock);

        var channel = new FakeAgentChannel { Block = true };
        var session = await registry.AcceptAsync(channel, CancellationToken.None);
        await channel.WaitForParkAsync();
        await registry.DeliverAsync(session, Frames.Handshake("quiet"), CancellationToken.None);

        await BlockUntilQueueRefusesAsync(session);
        Assert.Equal(AgentConnectionState.Degraded, session.State);

        // It starts reading again — but says nothing further, which is what "idle" looks like.
        channel.Release();
        await channel.WaitForSendsAsync(2);

        // Well inside the TTL, so this agent is silent-but-recent rather than silent-past-its-TTL.
        clock.Advance(TimeSpan.FromMilliseconds(options.AgentTtlMs / 2));
        await registry.SweepAsync(CancellationToken.None);

        Assert.Equal(AgentConnectionState.Active, session.State);
        Assert.Contains(registry.Connected, a => a.Name == "quiet");
    }

    /// <summary>
    /// The guard on that recovery: a half-open socket must still die on schedule. Same sweep, same
    /// drained queue — the only difference is that this agent has not been heard from inside the
    /// TTL, and that difference alone must be enough to keep it out of the recovery branch.
    /// </summary>
    [Fact]
    public async Task The_sweep_does_not_recover_an_agent_degraded_by_silence()
    {
        var clock = NewClock();
        await using var registry = Frames.Registry(TestOptions.Default, clock);

        var channel = new FakeAgentChannel();
        var session = await registry.AcceptAsync(channel, CancellationToken.None);
        await registry.DeliverAsync(session, Frames.Handshake("halfopen"), CancellationToken.None);

        // Past the TTL with an empty outbound queue: the shape that would wrongly match a
        // recovery keyed on the queue alone.
        clock.Advance(TimeSpan.FromMilliseconds(TestOptions.Default.AgentTtlMs + 1));
        await registry.SweepAsync(CancellationToken.None);
        Assert.Equal(AgentConnectionState.Degraded, session.State);

        // And it stays degraded until the grace closes it, rather than being recovered by the
        // very next sweep.
        clock.Advance(TimeSpan.FromMilliseconds(TestOptions.Default.DegradedGraceMs + 1));
        await registry.SweepAsync(CancellationToken.None);
        Assert.DoesNotContain(registry.Connected, a => a.Name == "halfopen");
    }

    /// <summary>Queue frames until the bound refuses one, so the test never guesses at capacity.</summary>
    private static async Task BlockUntilQueueRefusesAsync(AgentSession session)
    {
        // A CONFORMANT filler, because the channel holds every frame it eventually receives to
        // the bridging schema, and a filler that happens to reach the wire must not be what fails
        // the test. `hello` is the smallest bridge → agent frame there is.
        var filler = new HelloMessage
        {
            Payload = new HelloPayload { DesktopAgentBridgeVersion = "0", SupportedFdc3Versions = ["2.2"], AuthRequired = false },
            Meta = new HelloMeta { Timestamp = DateTimeOffset.UnixEpoch },
        };
        for (var i = 0; i < 100; i++)
        {
            if (!session.TrySend(filler)) return;
            await Task.Yield();
        }
        Assert.Fail("the outbound bound never refused a frame");
    }
}
