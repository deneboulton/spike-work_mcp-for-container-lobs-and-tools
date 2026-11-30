using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fdc3.Core.Tests;

/// <summary>
/// The inside → out direction: the bridge as a real multi-agent hub. Two agents connect; one
/// asks/​raises and the bridge fans discovery out to the other and forwards a targeted raise to
/// it, relaying the two-phase answer back. The container's own catalog is stubbed empty here so
/// the test isolates the peer machinery (fan-out correlation, collation, forwarding) — the
/// container-local path is covered by <see cref="IntentCatalogTests"/>.
/// </summary>
public sealed class IntentFanoutTests
{
    /// <summary>A container with no apps of its own — so only peers can answer.</summary>
    private sealed class EmptyCatalog : IIntentCatalog
    {
        public AppIntent? FindIntent(string intent, JsonElement? context, string? resultType) => null;
        public IReadOnlyList<AppIntent> FindIntentsByContext(JsonElement context, string? resultType) => [];
        public Task<RaiseOutcome> RaiseAsync(string intent, JsonElement context, AppIdentifier app, CancellationToken ct) =>
            Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(ResolveError.NoAppsFound, "no local apps"));
    }

    private static AgentSessionRegistry Build(int peerTimeoutMs = 5000, IPeerIntentBroker? peerBroker = null)
    {
        var options = TestOptions.Default with { PeerRequestTimeoutMs = peerTimeoutMs };
        var broker = peerBroker ?? new PeerIntentBroker(options, TimeProvider.System, NullLogger<PeerIntentBroker>.Instance);
        var router = new IntentRequestRouter(new EmptyCatalog(), broker, new RaiseLoopGuard(), Contexts.Standard, options, TimeProvider.System, NullLogger<IntentRequestRouter>.Instance);
        return new AgentSessionRegistry(options, new DevOpenAgentAuthenticator(options), TimeProvider.System, NullLogger<AgentSessionRegistry>.Instance, router);
    }

    /// <summary>A broker whose forwarded raise throws — the fault the backstop exists to absorb.</summary>
    private sealed class ThrowingBroker : IPeerIntentBroker
    {
        public Task FanOutAsync<TPayload>(string requestType, TPayload payload, PeerAsk ask, IntentCollation collation,
            Func<AgentResponseFrame, DesktopAgentIdentifier, bool> onSuccess, AgentSession? destination, CancellationToken ct, System.Diagnostics.ActivityContext parent = default) =>
            Task.CompletedTask;

        public Task ForwardRaiseAsync(AgentSession target, RaiseIntentRequestPayload payload, PeerAsk ask, IRaiseRelay relay, CancellationToken ct) =>
            throw new InvalidOperationException("simulated broker fault");
    }

    /// <summary>
    /// An UNtargeted discovery request: no `meta.destination`, which is the fan-out branch. Unlike a
    /// raise, `findIntentAgentRequest`'s schema does not require one — see the router's validation
    /// note for why the two exchanges differ here.
    /// </summary>
    private static ReadOnlyMemory<byte> FindIntentReq(string intent, string uuid) => Frames.Utf8($$"""
        { "type": "findIntentRequest", "payload": { "intent": "{{intent}}" },
          "meta": { "requestUuid": "{{uuid}}", "timestamp": "2026-07-27T10:00:00.000Z", "source": { "appId": "acme-app" } } }
        """);

    /// <summary>A spec-legal answer from an agent that leaves <c>desktopAgent</c> for the bridge to add.</summary>
    private static ReadOnlyMemory<byte> UnstampedFindIntentResp(string uuid, string appId, string intent) => Frames.Utf8($$"""
        { "type": "findIntentResponse",
          "payload": { "appIntent": { "intent": { "name": "{{intent}}" }, "apps": [ { "appId": "{{appId}}", "instanceId": "i-1" } ] } },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-1", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    private static ReadOnlyMemory<byte> FindIntentResp(string uuid, string appId, string agent, string intent) => Frames.Utf8($$"""
        { "type": "findIntentResponse",
          "payload": { "appIntent": { "intent": { "name": "{{intent}}" }, "apps": [ { "appId": "{{appId}}", "instanceId": "i-1", "desktopAgent": "{{agent}}" } ] } },
          "meta": { "requestUuid": "{{uuid}}", "responseUuid": "r-1", "timestamp": "2026-07-27T10:00:00.000Z" } }
        """);

    private static ReadOnlyMemory<byte> RaiseReq(string intent, string appId, string agent, string uuid) => Frames.Utf8($$"""
        { "type": "raiseIntentRequest",
          "payload": { "intent": "{{intent}}", "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } }, "app": { "appId": "{{appId}}", "desktopAgent": "{{agent}}" } },
          "meta": { "requestUuid": "{{uuid}}", "timestamp": "2026-07-27T10:00:00.000Z", "source": { "appId": "acme-app" }, "destination": { "appId": "{{appId}}", "desktopAgent": "{{agent}}" } } }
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

    /// <summary>Poll a channel until a frame of <paramref name="type"/> arrives (sends are async).</summary>
    private static async Task<JsonElement> WaitForFrame(FakeAgentChannel channel, string type)
    {
        for (var i = 0; i < 100; i++)
        {
            var match = channel.SentOfType(type);
            if (match.Count > 0) return match[^1];
            await Task.Delay(20);
        }
        throw new Xunit.Sdk.XunitException($"no `{type}` frame arrived; saw: {string.Join(", ", channel.Sent.Select(e => e.GetProperty("type").GetString()))}");
    }

    private static string RequestUuid(JsonElement frame) => frame.GetProperty("meta").GetProperty("requestUuid").GetString()!;

    [Fact]
    public async Task FindIntent_fans_out_to_a_peer_and_collates_it_as_a_source()
    {
        await using var registry = Build();
        var (asker, askerCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(asker, FindIntentReq("ViewChart", "find-1"), CancellationToken.None);

        // The bridge fans the request out to the peer, stamping the ASKER as the source.
        var forwarded = await WaitForFrame(peerCh, "findIntentRequest");
        Assert.Equal("acme", forwarded.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());

        // The peer answers; the bridge collates and replies to the asker.
        await registry.DeliverAsync(peer, FindIntentResp(RequestUuid(forwarded), "blotter", "zenith", "ViewChart"), CancellationToken.None);

        var response = await WaitForFrame(askerCh, "findIntentResponse");
        Assert.Equal("find-1", RequestUuid(response)); // the asker's own uuid, quoted back
        var apps = response.GetProperty("payload").GetProperty("appIntent").GetProperty("apps");
        Assert.Equal("blotter", apps[0].GetProperty("appId").GetString());
        var sources = response.GetProperty("meta").GetProperty("sources");
        Assert.Equal("zenith", sources[0].GetProperty("desktopAgent").GetString());
    }

    [Fact]
    public async Task The_bridge_adds_desktopAgent_to_a_peers_apps_before_collating_them()
    {
        // The spec assigns this to the bridge, not the answering agent: "the AppMetadata elements
        // in the AppIntent do not have a desktopAgent field yet, and the meta element does not
        // contain a sources element, both of which the bridge will add"
        // (spec/fdc3/v2.2.3/website/docs/agent-bridging/ref/findIntent.md). Without it the asking
        // agent cannot address a follow-up raise at the app it just discovered.
        await using var registry = Build();
        var (asker, askerCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(asker, FindIntentReq("ViewChart", "find-3"), CancellationToken.None);
        var forwarded = await WaitForFrame(peerCh, "findIntentRequest");
        await registry.DeliverAsync(peer, UnstampedFindIntentResp(RequestUuid(forwarded), "blotter", "ViewChart"), CancellationToken.None);

        var response = await WaitForFrame(askerCh, "findIntentResponse");
        var apps = response.GetProperty("payload").GetProperty("appIntent").GetProperty("apps");
        Assert.Equal("zenith", apps[0].GetProperty("desktopAgent").GetString());
    }

    [Fact]
    public async Task FindIntent_records_a_silent_peer_as_an_errorSource_not_a_stall()
    {
        await using var registry = Build(peerTimeoutMs: 150); // short so the test is fast
        var (asker, askerCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        await Frames.ConnectAsync(registry, "zenith", "req-b"); // connected but will never answer

        await registry.DeliverAsync(asker, FindIntentReq("ViewChart", "find-2"), CancellationToken.None);

        // No app answered, but we could not ask everyone → NoAppsFound is NOT sent; instead the
        // asker gets a response carrying the peer in errorSources (partial-result disclosure).
        var response = await WaitForFrame(askerCh, "findIntentResponse");
        var errorSources = response.GetProperty("meta").GetProperty("errorSources");
        Assert.Equal("zenith", errorSources[0].GetProperty("desktopAgent").GetString());
    }

    [Fact]
    public async Task RaiseIntent_at_a_remote_agent_forwards_and_relays_the_two_phase()
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (target, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(origin, RaiseReq("ViewChart", "blotter", "zenith", "raise-1"), CancellationToken.None);

        // The bridge forwards the raise to the target agent's socket.
        var forwarded = await WaitForFrame(targetCh, "raiseIntentRequest");
        var fwdUuid = RequestUuid(forwarded);
        Assert.Equal("acme", forwarded.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());

        // Phase 1: the target names the instance that took it → relayed to the origin.
        await registry.DeliverAsync(target, RaiseResolution(fwdUuid, "blotter", "zenith"), CancellationToken.None);
        var resolution = await WaitForFrame(originCh, "raiseIntentResponse");
        Assert.Equal("raise-1", RequestUuid(resolution)); // origin's own uuid
        Assert.Equal("i-1", resolution.GetProperty("payload").GetProperty("intentResolution").GetProperty("source").GetProperty("instanceId").GetString());
        Assert.Equal("zenith", resolution.GetProperty("meta").GetProperty("sources")[0].GetProperty("desktopAgent").GetString());

        // Phase 2: the result → relayed to the origin.
        await registry.DeliverAsync(target, RaiseResult(fwdUuid), CancellationToken.None);
        var result = await WaitForFrame(originCh, "raiseIntentResultResponse");
        Assert.Equal("fdc3.chart", result.GetProperty("payload").GetProperty("intentResult").GetProperty("context").GetProperty("type").GetString());
    }

    /// <summary>
    /// The standard-context gate on the one path where nothing else can apply it: a raise
    /// FORWARDED to a remote agent. Bridging has no <c>addIntentListener</c>, so the bridge never
    /// sees a remote app's input schema — the FDC3 standard's own context schema is the entire
    /// contract available, and this is where it is enforced.
    /// </summary>
    [Fact]
    public async Task A_forwarded_raise_whose_context_breaks_its_standard_schema_never_leaves_the_bridge()
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (_, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        // Calls itself an fdc3.instrument and omits `id`, which instrument.schema.json requires.
        await registry.DeliverAsync(origin, Frames.Utf8("""
            { "type": "raiseIntentRequest",
              "payload": { "intent": "ViewChart", "context": { "type": "fdc3.instrument", "ticker": "AAPL" }, "app": { "appId": "blotter", "desktopAgent": "zenith" } },
              "meta": { "requestUuid": "raise-bad", "timestamp": "2026-07-27T10:00:00.000Z", "source": { "appId": "acme-app" }, "destination": { "appId": "blotter", "desktopAgent": "zenith" } } }
            """), CancellationToken.None);

        var error = await WaitForFrame(originCh, "raiseIntentResponse");
        Assert.Equal(ResolveError.MalformedContext.Value, error.GetProperty("payload").GetProperty("error").GetString());
        // And the peer was never troubled with it: a malformed context is the bridge's to refuse.
        Assert.Empty(targetCh.SentOfType(IntentMessageTypes.RaiseIntentRequest));
    }

    /// <summary>
    /// The REQUEST direction of the same rule, <c>agent-bridging/spec.md:861</c>: *"It is the
    /// Bridge's responsibility to validate all messages that flow to and from Desktop Agents. When
    /// a request message is malformed the bridge MUST send a bridge error response message with
    /// `BridgingError.MalformedMessage` error to the sender."*
    ///
    /// Every one of these payloads is missing a member the schema marks required, which is the
    /// malformation that matters and the one that used to escape. <c>Deserialize&lt;T&gt;</c>
    /// returns null for a JSON <c>null</c> but THROWS for a missing <c>required</c> member, so the
    /// `payload is null` guard these branches were written around never saw the real case: the
    /// throw unwound through the receive loop and killed the socket instead. The agent that broke
    /// the protocol got a dead connection, and the MUST above went unanswered — a conformance
    /// failure in the very branch written to answer someone else's.
    ///
    /// A Theory over all three request types on purpose: the bug was identical in each, so a fix
    /// applied to the one that was noticed would have left the other two.
    /// </summary>
    [Theory]
    [InlineData("findIntentRequest", "findIntentResponse")]
    [InlineData("findIntentsByContextRequest", "findIntentsByContextResponse")]
    [InlineData("raiseIntentRequest", "raiseIntentResponse")]
    public async Task A_request_missing_a_required_member_is_refused_with_MalformedMessage(string requestType, string responseType)
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");

        await registry.DeliverAsync(origin, Frames.Utf8($$"""
            { "type": "{{requestType}}", "payload": { },
              "meta": { "requestUuid": "bad-1", "timestamp": "2026-07-27T10:00:00.000Z", "source": { "appId": "acme-app" } } }
            """), CancellationToken.None);

        var response = await WaitForFrame(originCh, responseType);
        Assert.Equal("bad-1", RequestUuid(response));
        Assert.Equal("MalformedMessage", response.GetProperty("payload").GetProperty("error").GetString());

        // And the socket is still usable afterwards, which is the half a thrown bind destroyed:
        // one bad frame is that agent's problem with that request, not the end of its connection.
        // Matched by uuid, not just by type: for the findIntent row the refusal above is itself a
        // findIntentResponse, so a type-only wait would re-match the frame we just asserted on.
        await registry.DeliverAsync(origin, FindIntentReq("ViewChart", "good-1"), CancellationToken.None);
        await originCh.WaitForFrameAsync("findIntentResponse", f => RequestUuid(f) == "good-1");
    }

    /// <summary>
    /// <c>agent-bridging/spec.md:863</c>: *"Where responses to requests from other agents are
    /// malformed, the bridge MUST send a bridge error response message with
    /// `BridgingError.MalformedMessage` to the sender and record `BridgingError.MalformedMessage`
    /// as the error response from the responder that sent the malformed message"* — and :861 makes
    /// the general case the bridge's job: *"It is the Bridge's responsibility to validate all
    /// messages that flow to and from Desktop Agents"*.
    ///
    /// The claim being defended is about WHO absorbs a peer's protocol fault. Relaying the payload
    /// on the strength of its `type` alone pushes a malformed frame onto the ORIGIN, so the agent
    /// that behaved correctly is the one whose parse blows up — a bridge that forwards a fault
    /// instead of containing it is not doing the one job that justifies its existence.
    /// </summary>
    [Fact]
    public async Task A_malformed_resolution_from_the_target_is_refused_not_relayed()
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (target, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(origin, RaiseReq("ViewChart", "blotter", "zenith", "raise-1"), CancellationToken.None);
        var forwarded = await WaitForFrame(targetCh, "raiseIntentRequest");

        // Well-formed envelope, right type, and `intentResolution` is entirely absent — which the
        // schema makes required. This is the shape that used to sail through.
        await registry.DeliverAsync(target, Frames.Utf8($$"""
            { "type": "raiseIntentResponse",
              "payload": { "nonsense": true },
              "meta": { "requestUuid": "{{RequestUuid(forwarded)}}", "responseUuid": "r-a", "timestamp": "2026-07-27T10:00:00.000Z" } }
            """), CancellationToken.None);

        var response = await WaitForFrame(originCh, "raiseIntentResponse");
        Assert.Equal("raise-1", RequestUuid(response));
        Assert.Equal("MalformedMessage", response.GetProperty("payload").GetProperty("error").GetString());
        // Recorded against the RESPONDER, per the spec's second clause — the origin must be able
        // to see which agent broke the protocol, not merely that something did.
        Assert.Equal("zenith", response.GetProperty("meta").GetProperty("errorSources")[0].GetProperty("desktopAgent").GetString());
        Assert.Equal("MalformedMessage", response.GetProperty("meta").GetProperty("errorDetails")[0].GetString());
    }

    /// <summary>
    /// The same rule on the second phase. Worth its own test because the phases fail into
    /// different FDC3 error spaces, so a fix applied to one arm can silently miss the other.
    /// </summary>
    [Fact]
    public async Task A_malformed_result_from_the_target_is_refused_after_a_good_resolution()
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (target, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(origin, RaiseReq("ViewChart", "blotter", "zenith", "raise-1"), CancellationToken.None);
        var fwdUuid = RequestUuid(await WaitForFrame(targetCh, "raiseIntentRequest"));

        // Phase 1 is good and must still be relayed — the failure is genuinely second-phase.
        await registry.DeliverAsync(target, RaiseResolution(fwdUuid, "blotter", "zenith"), CancellationToken.None);
        await WaitForFrame(originCh, "raiseIntentResponse");

        await registry.DeliverAsync(target, Frames.Utf8($$"""
            { "type": "raiseIntentResultResponse",
              "payload": { "intentResult": "not-an-object" },
              "meta": { "requestUuid": "{{fwdUuid}}", "responseUuid": "r-b", "timestamp": "2026-07-27T10:00:00.000Z" } }
            """), CancellationToken.None);

        var result = await WaitForFrame(originCh, "raiseIntentResultResponse");
        Assert.Equal("MalformedMessage", result.GetProperty("payload").GetProperty("error").GetString());
    }

    /// <summary>
    /// The raise schema requires MORE of `meta` than the generic envelope does —
    /// `bridging/raiseIntentAgentRequest.schema.json` gives its meta
    /// `required: ["requestUuid", "timestamp", "destination", "source"]` against the generic
    /// `agentRequest` meta's `["requestUuid", "timestamp"]` — and `spec.md:861` makes answering a
    /// malformed request with `MalformedMessage` a **MUST**.
    ///
    /// This bridge used to accept both omissions, on the reasoning that it could route from
    /// `payload.app.desktopAgent` and did not need `source`. That answers the wrong question: the
    /// bridge validates because the standard says it must, not because it personally needs the
    /// field. And the tolerant direction is the harmful one for an integrator — a client built
    /// against our tolerance emits frames a conforming bridge rejects, and nothing here would have
    /// told them.
    ///
    /// A Theory over both members and both together, because the useful part of the answer is
    /// WHICH one is missing, and a single case would not catch a message that named only one.
    /// </summary>
    [Theory]
    [InlineData("""{ "requestUuid": "raise-m", "timestamp": "2026-07-27T10:00:00.000Z", "destination": { "desktopAgent": "zenith" } }""", "meta.source")]
    [InlineData("""{ "requestUuid": "raise-m", "timestamp": "2026-07-27T10:00:00.000Z", "source": { "appId": "acme-app" } }""", "meta.destination")]
    [InlineData("""{ "requestUuid": "raise-m", "timestamp": "2026-07-27T10:00:00.000Z" }""", "meta.source and meta.destination")]
    public async Task A_raise_missing_the_meta_its_schema_requires_is_MalformedMessage(string meta, string expected)
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (_, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(origin, Frames.Utf8($$"""
            { "type": "raiseIntentRequest",
              "payload": { "intent": "ViewChart", "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } },
                           "app": { "appId": "blotter", "desktopAgent": "zenith" } },
              "meta": {{meta}} }
            """), CancellationToken.None);

        var response = await WaitForFrame(originCh, "raiseIntentResponse");
        Assert.Equal("raise-m", RequestUuid(response));
        Assert.Equal("MalformedMessage", response.GetProperty("payload").GetProperty("error").GetString());
        // Refused before anything left the bridge: the target agent is never troubled with a frame
        // the standard says should not have been sent.
        Assert.Empty(targetCh.SentOfType(IntentMessageTypes.RaiseIntentRequest));
        _ = expected;
    }

    [Fact]
    public async Task RaiseIntent_at_an_unconnected_agent_is_DesktopAgentNotFound()
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");

        await registry.DeliverAsync(origin, RaiseReq("ViewChart", "blotter", "ghost", "raise-1"), CancellationToken.None);

        var response = await WaitForFrame(originCh, "raiseIntentResponse");
        Assert.Equal("DesktopAgentNotFound", response.GetProperty("payload").GetProperty("error").GetString());
    }

    // ------------------------------------------------------------------------
    // meta.destination — the spec's single-destination branch.
    //
    // agent-bridging/spec.md:887 routes a request on `meta.destination` and only falls back to a
    // fan-out when the field is absent. For a raise the field usually agrees with
    // `payload.app.desktopAgent` (:531 makes the sender copy one into the other), which is why the
    // fallback alone passed every earlier test. Discovery has no `payload.app`, so a targeted
    // findIntent had no way to be targeted at all.
    // ------------------------------------------------------------------------

    private static ReadOnlyMemory<byte> TargetedFindIntentReq(string intent, string uuid, string agent) => Frames.Utf8($$"""
        { "type": "findIntentRequest", "payload": { "intent": "{{intent}}" },
          "meta": { "requestUuid": "{{uuid}}", "timestamp": "2026-07-27T10:00:00.000Z",
                    "source": { "appId": "acme-app" }, "destination": { "desktopAgent": "{{agent}}" } } }
        """);

    [Fact]
    public async Task A_targeted_findIntent_is_asked_of_that_agent_alone()
    {
        await using var registry = Build();
        var (asker, askerCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");
        var (_, otherCh) = await Frames.ConnectAsync(registry, "orion", "req-c");

        await registry.DeliverAsync(asker, TargetedFindIntentReq("ViewChart", "find-t1", "zenith"), CancellationToken.None);

        var forwarded = await WaitForFrame(peerCh, "findIntentRequest");
        await registry.DeliverAsync(peer, FindIntentResp(RequestUuid(forwarded), "blotter", "zenith", "ViewChart"), CancellationToken.None);

        var response = await WaitForFrame(askerCh, "findIntentResponse");
        Assert.Equal("find-t1", RequestUuid(response));
        // Only the destination answered, and only the destination was asked — the second half is the
        // point: a fanned-out "targeted" request returns apps the caller never scoped its question
        // to, and a slow third party can spend the caller's whole budget for nothing.
        var sources = response.GetProperty("meta").GetProperty("sources");
        Assert.Equal("zenith", Assert.Single(sources.EnumerateArray()).GetProperty("desktopAgent").GetString());
        Assert.Empty(otherCh.SentOfType(IntentMessageTypes.FindIntentRequest));
    }

    /// <summary>
    /// The mirror branch: the container is one of the addressable agents, so naming it means its own
    /// registry and no peer. An empty container catalog then legitimately answers NoAppsFound —
    /// which is only correct BECAUSE no peer was asked; a fan-out would have made the same request
    /// wait on peers the caller excluded.
    /// </summary>
    [Fact]
    public async Task A_findIntent_targeted_at_the_container_asks_no_peer()
    {
        await using var registry = Build();
        var (asker, askerCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (_, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(asker, TargetedFindIntentReq("ViewChart", "find-t2", TestOptions.Default.ContainerAgentName), CancellationToken.None);

        var response = await WaitForFrame(askerCh, "findIntentResponse");
        Assert.Equal("NoAppsFound", response.GetProperty("payload").GetProperty("error").GetString());
        Assert.Empty(peerCh.SentOfType(IntentMessageTypes.FindIntentRequest));
    }

    /// <summary>
    /// findIntentsByContext with nothing anywhere answers the same verdict findIntent does. The API
    /// names the case: "This includes the case where no intents with associated apps are found, when
    /// the `ResolveError.NoAppsFound` message should be used" (spec/fdc3/v2.2.3/website/docs/api/ref/
    /// DesktopAgent.md). An empty list would read as "asked everyone, found nothing" with no error,
    /// which is the same fact told in a shape the API does not use for it.
    /// </summary>
    [Fact]
    public async Task FindIntentsByContext_with_no_apps_anywhere_answers_NoAppsFound()
    {
        await using var registry = Build();
        var (asker, askerCh) = await Frames.ConnectAsync(registry, "acme", "req-a");

        await registry.DeliverAsync(asker, Frames.Utf8("""
            { "type": "findIntentsByContextRequest", "payload": { "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } } },
              "meta": { "requestUuid": "fibc-1", "timestamp": "2026-07-27T10:00:00.000Z", "source": { "appId": "acme-app" } } }
            """), CancellationToken.None);

        var response = await WaitForFrame(askerCh, "findIntentsByContextResponse");
        Assert.Equal("NoAppsFound", response.GetProperty("payload").GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_findIntent_targeted_at_an_unconnected_agent_is_DesktopAgentNotFound()
    {
        // The same literal the pre-targeted raise answers for the same fact, so a client sees one
        // verdict for "who?" rather than two shapes of it.
        await using var registry = Build();
        var (asker, askerCh) = await Frames.ConnectAsync(registry, "acme", "req-a");

        await registry.DeliverAsync(asker, TargetedFindIntentReq("ViewChart", "find-t3", "ghost"), CancellationToken.None);

        var response = await WaitForFrame(askerCh, "findIntentResponse");
        Assert.Equal("DesktopAgentNotFound", response.GetProperty("payload").GetProperty("error").GetString());
    }

    /// <summary>
    /// The same branch on the other discovery exchange. Its own test for the reason the
    /// missing-required-member Theory gives: the two collation methods are separate code, so a fix
    /// applied to the one that was noticed can leave the other fanning out.
    /// </summary>
    [Fact]
    public async Task A_targeted_findIntentsByContext_is_asked_of_that_agent_alone()
    {
        await using var registry = Build();
        var (asker, askerCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (peer, peerCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");
        var (_, otherCh) = await Frames.ConnectAsync(registry, "orion", "req-c");

        await registry.DeliverAsync(asker, Frames.Utf8($$"""
            { "type": "findIntentsByContextRequest",
              "payload": { "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } } },
              "meta": { "requestUuid": "fibc-t1", "timestamp": "2026-07-27T10:00:00.000Z",
                        "source": { "appId": "acme-app" }, "destination": { "desktopAgent": "zenith" } } }
            """), CancellationToken.None);

        var forwarded = await WaitForFrame(peerCh, "findIntentsByContextRequest");
        await registry.DeliverAsync(peer, Frames.Utf8($$"""
            { "type": "findIntentsByContextResponse",
              "payload": { "appIntents": [ { "intent": { "name": "ViewChart" }, "apps": [ { "appId": "blotter", "instanceId": "i-1" } ] } ] },
              "meta": { "requestUuid": "{{RequestUuid(forwarded)}}", "responseUuid": "r-1", "timestamp": "2026-07-27T10:00:00.000Z" } }
            """), CancellationToken.None);

        var response = await WaitForFrame(askerCh, "findIntentsByContextResponse");
        Assert.Equal("fibc-t1", RequestUuid(response));
        var sources = response.GetProperty("meta").GetProperty("sources");
        Assert.Equal("zenith", Assert.Single(sources.EnumerateArray()).GetProperty("desktopAgent").GetString());
        Assert.Empty(otherCh.SentOfType(IntentMessageTypes.FindIntentsByContextRequest));
    }

    /// <summary>
    /// The raise case where the two routing keys come apart, and it is legal on both counts:
    /// <c>desktopAgent</c> is optional on <c>AppIdentifier</c>, and <c>meta.destination</c> is the
    /// field the spec's pseudo-code actually reads. Before <c>meta.destination</c> was honoured this
    /// raise resolved against the CONTAINER's registry — so a caller addressing a remote agent got
    /// either NoAppsFound or, worse, a silent delivery to a local app of the same appId.
    /// </summary>
    [Fact]
    public async Task A_raise_routed_by_meta_destination_alone_reaches_that_agent()
    {
        await using var registry = Build();
        var (origin, _) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (_, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(origin, Frames.Utf8("""
            { "type": "raiseIntentRequest",
              "payload": { "intent": "ViewChart", "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } },
                           "app": { "appId": "blotter" } },
              "meta": { "requestUuid": "raise-d1", "timestamp": "2026-07-27T10:00:00.000Z",
                        "source": { "appId": "acme-app" }, "destination": { "appId": "blotter", "desktopAgent": "zenith" } } }
            """), CancellationToken.None);

        var forwarded = await WaitForFrame(targetCh, "raiseIntentRequest");
        Assert.Equal("blotter", forwarded.GetProperty("payload").GetProperty("app").GetProperty("appId").GetString());
    }

    /// <summary>
    /// A destination that names an app but no agent reads as ABSENT, not as a route. The spec tells
    /// the SENDER that such a call "relates to a local application" (:531); a frame like that
    /// arriving anyway is honoured the way its sender was told to read it, so the container answers.
    /// </summary>
    [Fact]
    public async Task A_destination_without_a_desktopAgent_is_treated_as_local()
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (_, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(origin, Frames.Utf8("""
            { "type": "raiseIntentRequest",
              "payload": { "intent": "ViewChart", "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } },
                           "app": { "appId": "blotter" } },
              "meta": { "requestUuid": "raise-d2", "timestamp": "2026-07-27T10:00:00.000Z",
                        "source": { "appId": "acme-app" }, "destination": { "appId": "blotter" } } }
            """), CancellationToken.None);

        // EmptyCatalog is the container, so the local path refuses — the assertion that matters is
        // that it was the local path at all.
        var response = await WaitForFrame(originCh, "raiseIntentResponse");
        Assert.Equal("NoAppsFound", response.GetProperty("payload").GetProperty("error").GetString());
        Assert.Empty(targetCh.SentOfType(IntentMessageTypes.RaiseIntentRequest));
    }

    /// <summary>
    /// The uniform failure backstop. Every ordinary path answers a raise on one of its own exits,
    /// which is exactly why the gap was invisible: it looked as though every exit was covered, and
    /// an exception escaping between them cost the origin its response ENTIRELY — the one outcome a
    /// request/response protocol must never produce, since the agent then waits out its own timeout
    /// learning nothing, and the exception goes unobserved on a fire-and-forget task.
    ///
    /// Asserted through the wire rather than through a log: what matters is that the socket gets a
    /// terminal frame on the request's own correlation, which is the only thing that unblocks a
    /// waiting client.
    /// </summary>
    [Fact]
    public async Task A_raise_whose_broker_throws_still_answers_the_origin()
    {
        await using var registry = Build(peerBroker: new ThrowingBroker());
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(origin, RaiseReq("ViewChart", "blotter", "zenith", "raise-boom"), CancellationToken.None);

        var response = await WaitForFrame(originCh, "raiseIntentResponse");
        Assert.Equal("raise-boom", RequestUuid(response));
        // ResolverUnavailable, not IntentDeliveryFailed: from the caller's side this IS "not
        // currently able to handle the request", and it is the literal the other capacity-shaped
        // refusals already use, so a client's backoff branch covers it without a new case.
        Assert.Equal("ResolverUnavailable", response.GetProperty("payload").GetProperty("error").GetString());

        // And exactly one terminal frame: the backstop must never double-answer a raise, which is
        // what the settle latch is for.
        Assert.Single(originCh.SentOfType(IntentMessageTypes.RaiseIntentResponse));
    }

    [Fact]
    public async Task A_forwarded_raise_fails_fast_when_the_target_disconnects_mid_flight()
    {
        await using var registry = Build();
        var (origin, originCh) = await Frames.ConnectAsync(registry, "acme", "req-a");
        var (target, targetCh) = await Frames.ConnectAsync(registry, "zenith", "req-b");

        await registry.DeliverAsync(origin, RaiseReq("ViewChart", "blotter", "zenith", "raise-1"), CancellationToken.None);
        // Ensure the raise has been forwarded (the waiter is registered on the target) before it drops.
        await WaitForFrame(targetCh, "raiseIntentRequest");

        // The target drops before answering → the origin fails fast with AgentDisconnected rather
        // than waiting out the forward budget.
        await registry.RemoveAsync(target, AgentCloseReason.Unresponsive, "gone", CancellationToken.None);

        var response = await WaitForFrame(originCh, "raiseIntentResponse");
        Assert.Equal("AgentDisconnected", response.GetProperty("payload").GetProperty("error").GetString());
    }
}
