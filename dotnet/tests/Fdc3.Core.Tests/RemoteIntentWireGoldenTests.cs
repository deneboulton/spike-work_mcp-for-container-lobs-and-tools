using System.Text.Json;
using Fdc3.Core.Protocol;
using Platform.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// Golden-JSON parity for the kernel↔bridge remote-intent link — the C# half of the pair whose TS
/// half is packages/interop/test/fdc3Remote.test.ts. The SAME fixtures are asserted on both
/// sides, so a drift between the C# records and the zod schemas fails one suite or the other.
///
/// Note which serializer is under test: these payloads ride the PLATFORM bus, so they are
/// PlatformJson's (camelCase, nulls omitted), not the FDC3 bridging wire's — even though the
/// vocabulary inside them is FDC3's own.
/// </summary>
public sealed class RemoteIntentWireGoldenTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static T Bind<T>(string json) where T : class
    {
        var bound = PlatformJson.Deserialize<T>(Parse(json));
        Assert.NotNull(bound);
        return bound!;
    }

    [Fact]
    public void FindIntent_request_round_trips()
    {
        const string json = """
        {
          "type": "fdc3.remote.findIntent",
          "intent": "ViewChart",
          "context": { "type": "fdc3.instrument", "ticker": "AAPL" },
          "resultType": "fdc3.chart",
          "source": { "appId": "fx-trader" },
          "route": [ "openfin-container" ]
        }
        """;

        var request = Bind<RemoteFindIntentRequest>(json);
        Assert.Equal(RemoteIntentMessageTypes.FindIntent, request.Type);
        Assert.Equal("ViewChart", request.Intent);
        Assert.Equal("fdc3.instrument", request.Context!.Value.GetProperty("type").GetString());
        Assert.Equal("fdc3.chart", request.ResultType);
        Assert.Equal("fx-trader", request.Source!.AppId);
        Assert.Equal("openfin-container", Assert.Single(request.Route!));
    }

    [Fact]
    public void FindIntent_response_round_trips_with_the_provenance_trio()
    {
        const string json = """
        {
          "appIntent": {
            "intent": { "name": "ViewChart" },
            "apps": [ { "appId": "blotter", "instanceId": "i-1", "desktopAgent": "zenith" } ]
          },
          "sources": [ { "desktopAgent": "zenith" } ],
          "errorSources": [ { "desktopAgent": "acme" } ],
          "errorDetails": [ "ResponseToBridgeTimedOut" ]
        }
        """;

        var response = Bind<RemoteFindIntentResponse>(json);
        Assert.Equal("blotter", Assert.Single(response.AppIntent.Apps).AppId);
        Assert.Equal("zenith", Assert.Single(response.Sources!).DesktopAgent);
        // The pair the spec says is "ordered the same" — a caller can tell "no apps" from "we
        // could not ask everyone", and name which peer was missing. This link mirrors the spec's
        // trio, so it mirrors the spec's VOCABULARY: `acme` was silent, and the member for that
        // is BridgingError.ResponseToBridgeTimedOut — note the wire value, which is not the
        // `ResponseTimedOut` key the bridging prose uses.
        Assert.Equal("acme", Assert.Single(response.ErrorSources!).DesktopAgent);
        Assert.Equal(BridgingError.ResponseToBridgeTimedOut, Assert.Single(response.ErrorDetails!));
    }

    [Fact]
    public void FindIntentsByContext_round_trips_both_ways()
    {
        const string requestJson = """
        {
          "type": "fdc3.remote.findIntentsByContext",
          "context": { "type": "fdc3.instrument", "ticker": "AAPL" }
        }
        """;
        var request = Bind<RemoteFindIntentsByContextRequest>(requestJson);
        Assert.Equal("fdc3.instrument", request.Context.GetProperty("type").GetString());
        Assert.Null(request.Route);

        const string responseJson = """
        {
          "appIntents": [
            { "intent": { "name": "ViewChart" }, "apps": [ { "appId": "blotter", "instanceId": "i-1", "desktopAgent": "zenith" } ] }
          ],
          "sources": [ { "desktopAgent": "zenith" } ]
        }
        """;
        var response = Bind<RemoteFindIntentsByContextResponse>(responseJson);
        Assert.Equal("ViewChart", Assert.Single(response.AppIntents).Intent.Name);
    }

    [Fact]
    public void RaiseIntent_request_carries_the_target_agent_the_raiser_and_the_route()
    {
        const string json = """
        {
          "type": "fdc3.remote.raiseIntent",
          "intent": "ViewChart",
          "context": { "type": "fdc3.instrument", "ticker": "AAPL" },
          "app": { "appId": "blotter", "desktopAgent": "zenith" },
          "source": { "appId": "fx-trader", "instanceId": "inst-1" },
          "route": [ "openfin-container" ]
        }
        """;

        var request = Bind<RemoteRaiseIntentRequest>(json);
        Assert.Equal("zenith", request.App.DesktopAgent); // what makes the raise remote
        Assert.Equal("fx-trader", request.Source!.AppId); // the loop guard's input, not addressing
        Assert.Equal("openfin-container", Assert.Single(request.Route!));
    }

    [Fact]
    public void RaiseIntent_response_carries_BOTH_phases()
    {
        const string json = """
        {
          "resolution": { "intent": "ViewChart", "source": { "appId": "blotter", "instanceId": "i-1", "desktopAgent": "zenith" } },
          "result": { "context": { "type": "fdc3.chart", "status": "shown" } },
          "source": { "desktopAgent": "zenith" }
        }
        """;

        var response = Bind<RemoteRaiseIntentResponse>(json);
        // The collapse: on the socket these are two messages; on the single-settling bus they are
        // one answer, because an IntentResolution must not ride an advisory progress frame.
        Assert.Equal("i-1", response.Resolution!.Source.InstanceId);
        Assert.Equal("fdc3.chart", response.Result!.Context!.Value.GetProperty("type").GetString());
        Assert.Null(response.Error);
    }

    [Fact]
    public void RaiseIntent_response_carries_the_Channel_arm_to_the_container()
    {
        // A remote handler's result may be a channel, and this link carries the arm rather than
        // flattening it. `source.desktopAgent` is load-bearing on this message and not merely
        // provenance: it is half the key the kernel fronts the channel under, because a channel id is
        // unique only within the agent that minted it.
        const string json = """
        {
          "resolution": { "intent": "QuoteStream", "source": { "appId": "blotter", "instanceId": "i-1", "desktopAgent": "zenith" } },
          "result": { "channel": { "id": "pc-remote-1", "type": "private" } },
          "source": { "desktopAgent": "zenith" }
        }
        """;

        var response = Bind<RemoteRaiseIntentResponse>(json);

        Assert.Equal("pc-remote-1", response.Result!.Channel!.Id);
        Assert.Equal("private", response.Result.Channel.Type);
        Assert.Null(response.Result.Context);
        Assert.Equal("zenith", response.Source!.DesktopAgent);
    }

    [Fact]
    public void ChannelEvent_request_round_trips_with_the_pair_and_the_required_nullable_contextType()
    {
        const string json = """
        {
          "type": "fdc3.remote.channelEvent",
          "event": "addContextListener",
          "channelId": "pc-remote-1",
          "desktopAgent": "zenith",
          "contextType": null
        }
        """;

        var request = Bind<RemoteChannelEventRequest>(json);
        Assert.Equal(RemoteIntentMessageTypes.ChannelEvent, request.Type);
        Assert.Equal(RemoteChannelEvents.AddContextListener, request.Event);
        // The pair, not the id alone: an id is unique only within the agent that minted it.
        Assert.Equal("pc-remote-1", request.ChannelId);
        Assert.Equal("zenith", request.DesktopAgent);
        // `null` is the VALUE for an untyped listener, mirroring the spec's own payload; binding must
        // not confuse it with "absent".
        Assert.Null(request.ContextType);
    }

    [Fact]
    public void ChannelEvent_and_its_ack_serialize_to_the_names_the_zod_mirror_parses()
    {
        var element = PlatformJson.ToElement(new RemoteChannelEventRequest
        {
            Event = RemoteChannelEvents.Disconnect,
            ChannelId = "pc-remote-1",
            DesktopAgent = "zenith",
        });
        Assert.Equal("fdc3.remote.channelEvent", element.GetProperty("type").GetString());
        Assert.Equal("disconnect", element.GetProperty("event").GetString());
        // A disconnect ends every listener the holder had, so it says nothing about types — and
        // PlatformJson omits nulls, which is exactly right for an absent optional here.
        Assert.False(element.TryGetProperty("contextType", out _));

        var refused = PlatformJson.ToElement(RemoteChannelEventAck.Refused("no result channel 'pc-x' is tracked"));
        Assert.False(refused.GetProperty("accepted").GetBoolean());
        Assert.Equal("no result channel 'pc-x' is tracked", refused.GetProperty("reason").GetString());
        Assert.True(PlatformJson.ToElement(RemoteChannelEventAck.Ok()).GetProperty("accepted").GetBoolean());
    }

    [Fact]
    public void The_inbound_channel_pushes_carry_the_pair_and_their_own_discriminators()
    {
        // Publish/subscribe, not request/response — so the discriminator is the whole of the routing:
        // a payload without it is silently dropped at the topic.
        var broadcast = PlatformJson.ToElement(new RemoteChannelBroadcastMessage
        {
            ChannelId = "pc-remote-1",
            DesktopAgent = "zenith",
            Context = Parse("""{ "type": "demo.fx.quote", "pair": "EURUSD" }"""),
        });
        Assert.Equal("fdc3.remote.channel.broadcast", broadcast.GetProperty("type").GetString());
        Assert.Equal("EURUSD", broadcast.GetProperty("context").GetProperty("pair").GetString());

        var closed = PlatformJson.ToElement(new RemoteChannelClosedMessage
        {
            ChannelId = "pc-remote-1",
            DesktopAgent = "zenith",
            Reason = "creating agent disconnected",
        });
        Assert.Equal("fdc3.remote.channel.closed", closed.GetProperty("type").GetString());
        Assert.Equal("creating agent disconnected", closed.GetProperty("reason").GetString());

        var bound = Bind<RemoteChannelBroadcastMessage>("""
        {
          "type": "fdc3.remote.channel.broadcast",
          "channelId": "pc-remote-1",
          "desktopAgent": "zenith",
          "context": { "type": "demo.fx.quote", "pair": "EURUSD" }
        }
        """);
        Assert.Equal("zenith", bound.DesktopAgent);
    }

    [Fact]
    public void RaiseIntent_failure_keeps_the_FDC3_error_literal_and_its_phase()
    {
        const string json = """
        {
          "error": "IntentHandlerRejected",
          "errorDetail": "the handler threw",
          "errorPhase": "result",
          "source": { "desktopAgent": "zenith" }
        }
        """;

        var response = Bind<RemoteRaiseIntentResponse>(json);
        Assert.Equal(ResultError.IntentHandlerRejected, response.Error);
        Assert.Equal(RemoteRaisePhase.Result, response.ErrorPhase);
        Assert.Null(response.Resolution);
    }

    [Fact]
    public void Constructed_records_serialize_to_the_expected_field_names()
    {
        // The other direction: what the bridge BUILDS must emit the names the zod mirror parses,
        // including the discriminator (a payload with no `type` is silently dropped at the topic).
        var request = new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Parse("""{ "type": "fdc3.instrument" }"""),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
        };
        var element = PlatformJson.ToElement(request);
        Assert.Equal("fdc3.remote.raiseIntent", element.GetProperty("type").GetString());
        Assert.Equal("zenith", element.GetProperty("app").GetProperty("desktopAgent").GetString());
        // Nulls are omitted, so an absent raiser/route is absent rather than explicitly null.
        Assert.False(element.TryGetProperty("source", out _));
        Assert.False(element.TryGetProperty("route", out _));

        var failure = PlatformJson.ToElement(RemoteRaiseIntentResponse.Failed(
            ResolveError.DesktopAgentNotFound, "no connected agent 'ghost'", RemoteRaisePhase.Resolution));
        Assert.Equal("DesktopAgentNotFound", failure.GetProperty("error").GetString());
        Assert.Equal("resolution", failure.GetProperty("errorPhase").GetString());
        Assert.False(failure.TryGetProperty("resolution", out _));
    }
}
