using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fdc3.Core.Tests;

/// <summary>
/// The CONTAINER as the asker: a container app discovering and raising at an app another Desktop
/// Agent fronts, over the kernel↔bridge remote-intent link. The mirror of
/// <see cref="IntentFanoutTests"/>, which drives the same peer machinery from a socket instead.
///
/// The kernel is stubbed out entirely — these tests call <see cref="RemoteIntentGateway"/>
/// directly, because what is under test is the bridge's half: who gets asked, what the collation
/// says, and which raises are refused before anything leaves the process.
/// </summary>
public sealed class RemoteIntentTests
{
    /// <summary>A container with no apps of its own: the gateway must not consult it either way.</summary>
    private sealed class EmptyCatalog : IIntentCatalog
    {
        public AppIntent? FindIntent(string intent, JsonElement? context, string? resultType) => null;
        public IReadOnlyList<AppIntent> FindIntentsByContext(JsonElement context, string? resultType) => [];
        public Task<RaiseOutcome> RaiseAsync(string intent, JsonElement context, AppIdentifier app, CancellationToken ct) =>
            Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(ResolveError.NoAppsFound, "no local apps"));
    }

    /// <summary>Records what the gateway asked of the channel bookkeeping, and nothing else.</summary>
    private sealed class RecordingResultChannels : IResultChannelRegistry
    {
        public readonly List<(string ChannelId, string Creator)> Created = [];
        public readonly List<(string ChannelId, string Creator, string? HolderApp)> ContainerHolders = [];

        public MintedResultChannel MintForContainerApp(string appId, string instanceId, string busChannelId, string? contextType) =>
            new(Fdc3Channel.PrivateChannel("pc-unused"), new ResultChannelKey(TestOptions.Default.ContainerAgentName, "pc-unused"));
        public ResultChannelKey RecordAgentCreated(string channelId, string creatorAgent, AppIdentifier? creatorApp = null)
        {
            Created.Add((channelId, creatorAgent));
            return new ResultChannelKey(creatorAgent, channelId);
        }
        public void BindHolder(ResultChannelKey key, AgentSession holder, AppIdentifier? holderApp) { }
        // Recorded as the PAIR: the gateway binding the container against the creator the response
        // named is the fact this fake exists to pin, and an id-only record could not see it change.
        public void BindContainerHolder(ResultChannelKey key, AppIdentifier? holderApp) =>
            ContainerHolders.Add((key.ChannelId, key.CreatorAgent, holderApp?.AppId));
        public bool Route(AgentSession from, BridgingFrame frame) => false;
        public RemoteChannelEventAck RouteFromContainer(RemoteChannelEventRequest request) => RemoteChannelEventAck.Ok();
        public void DropSession(AgentSession session) { }
        public void Dispose() { }
    }

    private sealed record Harness(
        AgentSessionRegistry Registry,
        RemoteIntentGateway Gateway,
        IRaiseLoopGuard Guard,
        RecordingResultChannels Channels);

    private static Harness Build(int peerTimeoutMs = 5000, int maxHops = 4)
    {
        var options = TestOptions.Default with { PeerRequestTimeoutMs = peerTimeoutMs, MaxRemoteHops = maxHops };
        var broker = new PeerIntentBroker(options, TimeProvider.System, NullLogger<PeerIntentBroker>.Instance);
        var guard = new RaiseLoopGuard();
        var router = new IntentRequestRouter(new EmptyCatalog(), broker, guard, Contexts.Standard, options, TimeProvider.System, NullLogger<IntentRequestRouter>.Instance);
        var registry = new AgentSessionRegistry(options, new DevOpenAgentAuthenticator(options), TimeProvider.System, NullLogger<AgentSessionRegistry>.Instance, router);
        var channels = new RecordingResultChannels();
        var gateway = new RemoteIntentGateway(broker, registry, guard, Contexts.Standard, options, TimeProvider.System, NullLogger<RemoteIntentGateway>.Instance, diagnostics: null, channels);
        return new Harness(registry, gateway, guard, channels);
    }

    /// <summary>
    /// A spec-valid <c>fdc3.instrument</c>: identifiers live under <c>id</c>, which
    /// instrument.schema.json makes REQUIRED. A bare <c>ticker</c> at the top level is the
    /// mistake the standard-context gate exists to catch, so a fixture written that way would
    /// now be refused before it reached any of the routing rules under test here.
    /// </summary>
    private static JsonElement Context(string type) =>
        JsonDocument.Parse($$"""{ "type": "{{type}}", "id": { "ticker": "AAPL" } }""").RootElement.Clone();

    private static ReadOnlyMemory<byte> FindIntentResp(string uuid, string appId, string agent, string intent) => Frames.Utf8($$"""
        { "type": "findIntentResponse",
          "payload": { "appIntent": { "intent": { "name": "{{intent}}" }, "apps": [ { "appId": "{{appId}}", "instanceId": "i-1", "desktopAgent": "{{agent}}" } ] } },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-1", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    /// <summary>A spec-legal answer from an agent that leaves <c>desktopAgent</c> for the bridge to add.</summary>
    private static ReadOnlyMemory<byte> UnstampedFindIntentResp(string uuid, string appId, string intent) => Frames.Utf8($$"""
        { "type": "findIntentResponse",
          "payload": { "appIntent": { "intent": { "name": "{{intent}}" }, "apps": [ { "appId": "{{appId}}", "instanceId": "i-1" } ] } },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-1", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    private static ReadOnlyMemory<byte> FindByContextResp(string uuid, string intent, string appId, string agent) => Frames.Utf8($$"""
        { "type": "findIntentsByContextResponse",
          "payload": { "appIntents": [ { "intent": { "name": "{{intent}}" }, "apps": [ { "appId": "{{appId}}", "instanceId": "i-1", "desktopAgent": "{{agent}}" } ] } ] },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-1", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    private static ReadOnlyMemory<byte> RaiseResolution(string uuid, string appId, string agent) => Frames.Utf8($$"""
        { "type": "raiseIntentResponse",
          "payload": { "intentResolution": { "intent": "ViewChart", "source": { "appId": "{{appId}}", "instanceId": "i-1", "desktopAgent": "{{agent}}" } } },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-a", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    private static ReadOnlyMemory<byte> RaiseResult(string uuid) => Frames.Utf8($$"""
        { "type": "raiseIntentResultResponse",
          "payload": { "intentResult": { "context": { "type": "fdc3.chart", "status": "shown" } } },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-b", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    private static ReadOnlyMemory<byte> RaiseChannelResult(string uuid, string channelId) => Frames.Utf8($$"""
        { "type": "raiseIntentResultResponse",
          "payload": { "intentResult": { "channel": { "id": "{{channelId}}", "type": "private" } } },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-b", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    /// <summary>
    /// A peer's error response, conformant: `agentErrorResponse.schema.json` gives it no
    /// `meta.errorDetails` (that member is the BRIDGE's, paired with `errorSources`), so the only
    /// word the peer gets is `payload.error`.
    /// </summary>
    private static ReadOnlyMemory<byte> RaiseError(string uuid, ResponseErrorDetail error) => Frames.Utf8($$"""
        { "type": "raiseIntentResponse", "payload": { "error": "{{error}}" },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-e", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    private static string RequestUuid(JsonElement frame) => frame.GetProperty("meta").GetProperty("requestUuid").GetString()!;

    [Fact]
    public async Task FindIntent_asks_every_connected_agent_and_returns_them_as_sources()
    {
        var h = Build();
        await using var registry = h.Registry;
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.FindIntentAsync(
            new RemoteFindIntentRequest { Intent = "ViewChart", Context = Context("fdc3.instrument") },
            CancellationToken.None);

        // The container is the asker, so the bridge stamps ITS name as the request source — the
        // same anti-impersonation rule an agent-origin fan-out follows.
        var forwarded = await peerCh.WaitForFrameAsync(IntentMessageTypes.FindIntentRequest);
        Assert.Equal(TestOptions.Default.ContainerAgentName, forwarded.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());

        await registry.DeliverAsync(peer, FindIntentResp(RequestUuid(forwarded), "blotter", "zenith", "ViewChart"), CancellationToken.None);

        var response = await pending;
        Assert.Equal("blotter", Assert.Single(response.AppIntent.Apps).AppId);
        Assert.Equal("zenith", Assert.Single(response.Sources!).DesktopAgent);
        Assert.Null(response.ErrorSources);
    }

    [Fact]
    public async Task The_bridge_stamps_desktopAgent_onto_a_peers_apps_because_the_peer_need_not()
    {
        // A conforming agent answers with NO desktopAgent — the spec's own worked example does
        // exactly this ("the AppMetadata elements in the AppIntent do not have a desktopAgent field
        // yet… both of which the bridge will add", agent-bridging/ref/findIntent.md). Without the
        // stamp the candidate is indistinguishable from a container app, and the caller's follow-up
        // raise resolves locally instead of going back out. Our own reference agent self-stamps,
        // which is precisely why this case needs a fixture of its own.
        var h = Build();
        await using var registry = h.Registry;
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.FindIntentAsync(
            new RemoteFindIntentRequest { Intent = "ViewChart", Context = Context("fdc3.instrument") },
            CancellationToken.None);

        var forwarded = await peerCh.WaitForFrameAsync(IntentMessageTypes.FindIntentRequest);
        await registry.DeliverAsync(peer, UnstampedFindIntentResp(RequestUuid(forwarded), "blotter", "ViewChart"), CancellationToken.None);

        var response = await pending;
        Assert.Equal("zenith", Assert.Single(response.AppIntent.Apps).DesktopAgent);
    }

    [Fact]
    public async Task A_desktopAgent_the_peer_did_set_survives_the_stamp()
    {
        // An agent fronting apps on behalf of a further agent knows an origin the bridge cannot
        // see; overwriting it would flatten that chain into a hop that never happened.
        var h = Build();
        await using var registry = h.Registry;
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.FindIntentAsync(
            new RemoteFindIntentRequest { Intent = "ViewChart", Context = Context("fdc3.instrument") },
            CancellationToken.None);

        var forwarded = await peerCh.WaitForFrameAsync(IntentMessageTypes.FindIntentRequest);
        await registry.DeliverAsync(peer, FindIntentResp(RequestUuid(forwarded), "blotter", "downstream-agent", "ViewChart"), CancellationToken.None);

        var response = await pending;
        Assert.Equal("downstream-agent", Assert.Single(response.AppIntent.Apps).DesktopAgent);
    }

    [Fact]
    public async Task FindIntent_with_no_peers_answers_empty_rather_than_NoAppsFound()
    {
        var h = Build();
        await using var registry = h.Registry;

        var response = await h.Gateway.FindIntentAsync(
            new RemoteFindIntentRequest { Intent = "ViewChart" }, CancellationToken.None);

        // "No PEER has one" is a normal intermediate answer: the kernel merges this with the
        // container's own hits, so failing here would hide the container's own apps.
        Assert.Empty(response.AppIntent.Apps);
        Assert.Equal("ViewChart", response.AppIntent.Intent.Name);
        Assert.Null(response.ErrorSources);
    }

    [Fact]
    public async Task A_silent_peer_becomes_an_errorSource_not_a_stall()
    {
        var h = Build(peerTimeoutMs: 150);
        await using var registry = h.Registry;
        await Frames.ConnectAsync(registry, "zenith", "req-b"); // connected, never answers

        var response = await h.Gateway.FindIntentAsync(
            new RemoteFindIntentRequest { Intent = "ViewChart" }, CancellationToken.None);

        Assert.Equal("zenith", Assert.Single(response.ErrorSources!).DesktopAgent);
        // Paired with the source and drawn from the spec's vocabulary, not written: a peer that
        // held the budget and said nothing is BridgingError.ResponseToBridgeTimedOut. The prose
        // account of it is in the bridge's log, where it does not have to be schema-legal.
        Assert.Equal(BridgingError.ResponseToBridgeTimedOut, Assert.Single(response.ErrorDetails!));
    }

    [Fact]
    public async Task FindIntentsByContext_merges_peers_by_intent_name()
    {
        var h = Build();
        await using var registry = h.Registry;
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.FindIntentsByContextAsync(
            new RemoteFindIntentsByContextRequest { Context = Context("fdc3.instrument"), Source = new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1" } }, CancellationToken.None);

        var forwarded = await peerCh.WaitForFrameAsync(IntentMessageTypes.FindIntentsByContextRequest);
        await registry.DeliverAsync(peer, FindByContextResp(RequestUuid(forwarded), "ViewChart", "blotter", "zenith"), CancellationToken.None);

        var response = await pending;
        var appIntent = Assert.Single(response.AppIntents);
        Assert.Equal("ViewChart", appIntent.Intent.Name);
        Assert.Equal("blotter", Assert.Single(appIntent.Apps).AppId);
    }

    [Fact]
    public async Task A_remote_raise_returns_BOTH_phases_in_one_response()
    {
        var h = Build();
        await using var registry = h.Registry;
        var (target, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Source = new AppIdentifier { AppId = "fx-trader" },
        }, CancellationToken.None);

        var forwarded = await targetCh.WaitForFrameAsync(IntentMessageTypes.RaiseIntentRequest);
        var uuid = RequestUuid(forwarded);
        await registry.DeliverAsync(target, RaiseResolution(uuid, "blotter", "zenith"), CancellationToken.None);
        await registry.DeliverAsync(target, RaiseResult(uuid), CancellationToken.None);

        var response = await pending;
        // The bus settles once, so the resolution cannot arrive on a frame of its own — both
        // phases ride this answer (see RemoteRaiseIntentResponse).
        Assert.Equal("i-1", response.Resolution!.Source.InstanceId);
        Assert.Equal("fdc3.chart", response.Result!.Context!.Value.GetProperty("type").GetString());
        Assert.Null(response.Error);
        Assert.Equal("zenith", response.Source!.DesktopAgent);
    }

    /// <summary>
    /// The container is not a privileged origin: a desk's raise meets the same standard-context
    /// gate an external agent's does, and it meets it before any peer is contacted — the desk
    /// that built the context is a better place to learn it is malformed than two hops away.
    /// </summary>
    [Fact]
    public async Task A_container_origin_raise_is_held_to_the_standard_context_schema_too()
    {
        var h = Build();
        await using var registry = h.Registry;
        var (_, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var response = await h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            // instrument.schema.json requires `id`; a bare top-level ticker is not one.
            Context = JsonDocument.Parse("""{ "type": "fdc3.instrument", "ticker": "AAPL" }""").RootElement.Clone(),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Source = new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1" },
        }, CancellationToken.None);

        Assert.Equal(ResolveError.MalformedContext, response.Error);
        Assert.Equal(RemoteRaisePhase.Resolution, response.ErrorPhase);
        Assert.Empty(targetCh.SentOfType(IntentMessageTypes.RaiseIntentRequest));
    }

    /// <summary>
    /// The other half of the same rule, and the one that would break real desks if it went the
    /// other way: the container's own `demo.*` vocabulary has no standard schema, degrades to the
    /// base context schema, and passes through untouched.
    /// </summary>
    [Fact]
    public async Task A_container_origin_raise_carrying_a_non_standard_type_is_forwarded()
    {
        var h = Build();
        await using var registry = h.Registry;
        var (_, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        _ = h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "CreateFxOrder",
            Context = JsonDocument.Parse("""{ "type": "demo.fx.order", "pair": "EURUSD", "side": "BUY" }""").RootElement.Clone(),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Source = new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1" },
        }, CancellationToken.None);

        var forwarded = await targetCh.WaitForFrameAsync(IntentMessageTypes.RaiseIntentRequest);
        Assert.Equal("demo.fx.order", forwarded.GetProperty("payload").GetProperty("context").GetProperty("type").GetString());
    }

    [Fact]
    public async Task A_remote_handler_failure_keeps_the_FDC3_error_literal()
    {
        var h = Build();
        await using var registry = h.Registry;
        var (target, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Source = new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1" },
        }, CancellationToken.None);

        var forwarded = await targetCh.WaitForFrameAsync(IntentMessageTypes.RaiseIntentRequest);
        await registry.DeliverAsync(target, RaiseError(RequestUuid(forwarded), ResolveError.TargetAppUnavailable), CancellationToken.None);

        var response = await pending;
        Assert.Equal(ResolveError.TargetAppUnavailable, response.Error);
        Assert.Equal(RemoteRaisePhase.Resolution, response.ErrorPhase);
        Assert.Null(response.Result);
    }

    [Fact]
    public async Task A_raise_at_an_unconnected_agent_is_DesktopAgentNotFound()
    {
        var h = Build();
        await using var registry = h.Registry;

        var response = await h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "ghost" },
        }, CancellationToken.None);

        Assert.Equal(ResolveError.DesktopAgentNotFound, response.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("openfin-container")]
    public async Task A_raise_targeting_the_container_itself_is_refused(string? agent)
    {
        var h = Build();
        await using var registry = h.Registry;

        var response = await h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "fx-trader", DesktopAgent = agent },
        }, CancellationToken.None);

        // The container's own apps are reachable natively; a round trip through the bridge back
        // to where it started would be latency and nothing else.
        Assert.Equal(ResolveError.TargetAppUnavailable, response.Error);
    }

    [Fact]
    public async Task A_raise_is_refused_once_the_route_reaches_the_hop_limit()
    {
        var h = Build(maxHops: 2);
        await using var registry = h.Registry;
        await Frames.ConnectAsync(registry, "zenith", "req-b");

        var response = await h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Route = ["acme", "openfin-container"],
        }, CancellationToken.None);

        Assert.Equal(ResolveError.IntentDeliveryFailed, response.Error);
        Assert.Contains("hop limit", response.ErrorDetail);
    }

    [Fact]
    public async Task A_raise_at_an_agent_already_on_the_route_is_refused()
    {
        var h = Build();
        await using var registry = h.Registry;
        await Frames.ConnectAsync(registry, "zenith", "req-b");

        var response = await h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Route = ["zenith"],
        }, CancellationToken.None);

        Assert.Equal(ResolveError.IntentDeliveryFailed, response.Error);
    }

    [Fact]
    public async Task An_app_cannot_raise_back_at_the_agent_whose_raise_it_is_handling()
    {
        var h = Build();
        await using var registry = h.Registry;
        await Frames.ConnectAsync(registry, "zenith", "req-b");

        // zenith's raise is in flight at fx-trader — the state IntentRequestRouter registers
        // around a local raise. fx-trader raising back at zenith right now closes the cycle.
        using (h.Guard.EnterInboundRaise("zenith", "fx-trader"))
        {
            var refused = await h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
            {
                Intent = "ViewChart",
                Context = Context("fdc3.instrument"),
                App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
                Source = new AppIdentifier { AppId = "fx-trader" },
            }, CancellationToken.None);
            Assert.Equal(ResolveError.IntentDeliveryFailed, refused.Error);

            // Narrow on purpose: another container app raising at zenith is ordinary traffic, so
            // it must NOT be caught — it reaches the forwarding path (and fails only for want of
            // an answer within the test's budget, which is a different error).
            var other = await h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
            {
                Intent = "ViewChart",
                Context = Context("fdc3.instrument"),
                App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
                Source = new AppIdentifier { AppId = "fx-sales" },
                Route = ["zenith"], // refused for a DIFFERENT reason, so the call returns promptly
            }, CancellationToken.None);
            Assert.DoesNotContain("already handling", other.ErrorDetail);
        }

        // …and once the inbound raise settles, the guard lifts.
        var afterwards = await h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "ghost" },
            Source = new AppIdentifier { AppId = "fx-trader" },
        }, CancellationToken.None);
        Assert.Equal(ResolveError.DesktopAgentNotFound, afterwards.Error);
    }

    [Fact]
    public async Task A_remote_result_channel_is_tracked_and_bound_to_the_container_before_the_raise_answers()
    {
        // The spec's retention rule applied to the container as receiver: "For applications receiving
        // a private channel as an `IntentResult`, the `AppIdentifier` with `desktopAgent` field MUST
        // be tracked against the private channel's id." This is the only moment the bridge sees both
        // ends of the handover, and it must land BEFORE the answer does — a desk that takes the
        // channel and listens immediately would otherwise race the bookkeeping.
        var h = Build();
        await using var registry = h.Registry;
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "QuoteStream",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Source = new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1" },
        }, CancellationToken.None);

        var forwarded = await peerCh.WaitForFrameAsync(IntentMessageTypes.RaiseIntentRequest);
        var uuid = RequestUuid(forwarded);
        await registry.DeliverAsync(peer, RaiseResolution(uuid, "blotter", "zenith"), CancellationToken.None);
        await registry.DeliverAsync(peer, RaiseChannelResult(uuid, "pc-remote-1"), CancellationToken.None);

        var response = await pending;
        Assert.Equal("pc-remote-1", response.Result!.Channel!.Id);
        Assert.Equal(("pc-remote-1", "zenith"), Assert.Single(h.Channels.Created));
        Assert.Equal(("pc-remote-1", "zenith", "fx-trader"), Assert.Single(h.Channels.ContainerHolders));
    }

    [Fact]
    public async Task A_remote_context_result_binds_no_channel_at_all()
    {
        // The negative half, which is what keeps the bookkeeping from growing an entry per raise: only
        // the Channel arm has a lifetime beyond the request.
        var h = Build();
        await using var registry = h.Registry;
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Source = new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1" },
        }, CancellationToken.None);

        var forwarded = await peerCh.WaitForFrameAsync(IntentMessageTypes.RaiseIntentRequest);
        var uuid = RequestUuid(forwarded);
        await registry.DeliverAsync(peer, RaiseResolution(uuid, "blotter", "zenith"), CancellationToken.None);
        await registry.DeliverAsync(peer, RaiseResult(uuid), CancellationToken.None);

        await pending;
        Assert.Empty(h.Channels.Created);
        Assert.Empty(h.Channels.ContainerHolders);
    }

    // ---- trace context: the container's span is the parent, and the socket never sees it ----

    private static Harness BuildTraced(Fdc3Diagnostics diagnostics)
    {
        var options = TestOptions.Default;
        var broker = new PeerIntentBroker(options, TimeProvider.System, NullLogger<PeerIntentBroker>.Instance, diagnostics);
        var guard = new RaiseLoopGuard();
        var router = new IntentRequestRouter(new EmptyCatalog(), broker, guard, Contexts.Standard, options, TimeProvider.System, NullLogger<IntentRequestRouter>.Instance, diagnostics);
        var registry = new AgentSessionRegistry(options, new DevOpenAgentAuthenticator(options), TimeProvider.System, NullLogger<AgentSessionRegistry>.Instance, router, diagnostics);
        var channels = new RecordingResultChannels();
        var gateway = new RemoteIntentGateway(broker, registry, guard, Contexts.Standard, options, TimeProvider.System, NullLogger<RemoteIntentGateway>.Instance, diagnostics, channels);
        return new Harness(registry, gateway, guard, channels);
    }

    // Scoped to THIS harness's source instance, not to the source name: the name is one
    // constant shared by every BridgeDiagnostics in the process, and this assembly runs its
    // test classes in parallel — a name-keyed listener would collect another class's fan-out
    // span and turn Assert.Single into a two-core-runner flake. Same per-instance isolation
    // the MetricCollectors already rely on.
    private static System.Diagnostics.ActivityListener Recording(Platform.Core.Diagnostics.BridgeDiagnostics platform, List<System.Diagnostics.Activity> stopped) => new()
    {
        ShouldListenTo = source => ReferenceEquals(source, platform.ActivitySource),
        Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
            System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
        ActivityStopped = activity => { lock (stopped) stopped.Add(activity); },
    };

    private const string ContainerTraceId = "0af7651916cd43dd8448eb211c80319c";
    private const string ContainerSpanId = "00f067aa0ba902b7";
    private static readonly System.Diagnostics.ActivityContext ContainerTrace =
        Platform.Core.Diagnostics.TraceContext.Parse($"00-{ContainerTraceId}-{ContainerSpanId}-01");

    /// <summary>
    /// A raise that arrived on the bus with a trace context continues that trace: the gateway's
    /// server span is the container span's child, and the forward down the socket is that
    /// span's child in turn — one tree from the desk to the peer's door. And the door is where
    /// it stops: the bridging frame is spec-fixed, so the context that parented the span is
    /// nowhere in the JSON the peer receives.
    /// </summary>
    [Fact]
    public async Task A_container_origin_raise_joins_the_envelopes_trace_and_puts_nothing_on_the_socket()
    {
        using var platform = new Platform.Core.Diagnostics.BridgeDiagnostics();
        var h = BuildTraced(new Fdc3Diagnostics(platform));
        await using var registry = h.Registry;
        var stopped = new List<System.Diagnostics.Activity>();
        using var listener = Recording(platform, stopped);
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var (target, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        var pending = h.Gateway.RaiseIntentAsync(new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Context("fdc3.instrument"),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
            Source = new AppIdentifier { AppId = "fx-trader" },
        }, CancellationToken.None, ContainerTrace);

        var forwarded = await targetCh.WaitForFrameAsync(IntentMessageTypes.RaiseIntentRequest);
        var uuid = RequestUuid(forwarded);
        await registry.DeliverAsync(target, RaiseResolution(uuid, "blotter", "zenith"), CancellationToken.None);
        await registry.DeliverAsync(target, RaiseResult(uuid), CancellationToken.None);
        await pending;

        System.Diagnostics.Activity raise, forward;
        lock (stopped)
        {
            raise = Assert.Single(stopped, a => a.OperationName == Fdc3Diagnostics.RaiseActivityName);
            forward = Assert.Single(stopped, a => a.OperationName == Fdc3Diagnostics.ForwardActivityName);
        }
        Assert.Equal(ContainerTraceId, raise.TraceId.ToHexString());
        Assert.Equal(ContainerSpanId, raise.ParentSpanId.ToHexString());
        Assert.Equal(raise.SpanId, forward.ParentSpanId);
        Assert.DoesNotContain("traceparent", forwarded.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Discovery has no server span of its own at the gateway, so the fan-out span is the first
    /// the bridge records for it — and it must still be the container's child, or a find that
    /// arrived traced would start a second, unrelated trace at the bridge's door.
    /// </summary>
    [Fact]
    public async Task A_container_origin_find_fans_out_under_the_envelopes_trace()
    {
        using var platform = new Platform.Core.Diagnostics.BridgeDiagnostics();
        var h = BuildTraced(new Fdc3Diagnostics(platform));
        await using var registry = h.Registry;
        var stopped = new List<System.Diagnostics.Activity>();
        using var listener = Recording(platform, stopped);
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-a");

        var pending = h.Gateway.FindIntentAsync(new RemoteFindIntentRequest { Intent = "ViewChart" }, CancellationToken.None, ContainerTrace);
        var forwarded = await peerCh.WaitForFrameAsync(IntentMessageTypes.FindIntentRequest);
        await registry.DeliverAsync(peer, FindIntentResp(RequestUuid(forwarded), "blotter", "zenith", "ViewChart"), CancellationToken.None);
        await pending;

        System.Diagnostics.Activity fanOut;
        lock (stopped) fanOut = Assert.Single(stopped, a => a.OperationName == Fdc3Diagnostics.FanOutActivityName);
        Assert.Equal(ContainerTraceId, fanOut.TraceId.ToHexString());
        Assert.Equal(ContainerSpanId, fanOut.ParentSpanId.ToHexString());
        Assert.DoesNotContain("traceparent", forwarded.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_container_channel_event_is_handed_to_the_channel_bookkeeping()
    {
        // The gateway holds no channel policy of its own — the ack is the registry's verdict, relayed.
        var h = Build();
        var ack = h.Gateway.ChannelEvent(new RemoteChannelEventRequest
        {
            Event = RemoteChannelEvents.AddContextListener,
            ChannelId = "pc-remote-1",
            DesktopAgent = "zenith",
            ContextType = null,
        });
        Assert.True(ack.Accepted);
    }
}
