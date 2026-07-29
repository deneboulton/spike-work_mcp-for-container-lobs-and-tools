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
          "route": [ "openfin-container" ]
        }
        """;

        var request = Bind<RemoteFindIntentRequest>(json);
        Assert.Equal(RemoteIntentMessageTypes.FindIntent, request.Type);
        Assert.Equal("ViewChart", request.Intent);
        Assert.Equal("fdc3.instrument", request.Context!.Value.GetProperty("type").GetString());
        Assert.Equal("fdc3.chart", request.ResultType);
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
    public void RaiseIntent_response_relays_the_Channel_arm_to_the_container()
    {
        // A remote handler's result may be a channel, and this link carries the arm rather than
        // flattening it — the container is told the truth about what came back. What the container
        // can then DO with it is the documented asymmetry (docs/FDC3-COVERAGE.md): the id is
        // relayed, and driving its lifecycle from a container app is not yet wired.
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
