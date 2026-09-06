using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Platform.Server.Tests;

/// <summary>
/// <c>POST /fdc3/validate</c> — the schema's verdict on a frame, for a team building an agent.
/// Tested over HTTP because that is the contract: a body in, a JSON verdict out, and the
/// status codes that separate "your frame is wrong" (200 with <c>valid: false</c>) from "your
/// request is wrong" (400).
/// </summary>
public sealed class ValidateEndpointTests
{
    private const string ConformantHandshake = """
        { "type": "handshake",
          "payload": { "implementationMetadata": { "fdc3Version": "2.2", "provider": "acme", "providerVersion": "1.0",
                         "optionalFeatures": { "OriginatingAppMetadata": false, "UserChannelMembershipAPIs": false, "DesktopAgentBridging": true } },
                       "requestedName": "acme", "channelsState": {} },
          "meta": { "requestUuid": "h-1", "timestamp": "2026-09-06T10:00:00Z" } }
        """;

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(BridgeHost host, string path, string body)
    {
        using var client = host.CreateClient();
        using var response = await client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        var json = response.Content.Headers.ContentType?.MediaType == "application/json"
            ? JsonDocument.Parse(text).RootElement.Clone()
            : JsonDocument.Parse(JsonSerializer.Serialize(text)).RootElement.Clone();
        return (response.StatusCode, json);
    }

    [Fact]
    public async Task A_conformant_frame_is_valid_and_names_the_schema_it_was_held_to()
    {
        using var host = BridgeHost.Create();
        var (status, body) = await PostAsync(host, "/fdc3/validate", ConformantHandshake);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("valid").GetBoolean());
        Assert.Equal("agent-to-bridge", body.GetProperty("direction").GetString());
        Assert.Equal("handshake", body.GetProperty("type").GetString());
        Assert.Equal("bridging/connectionStep3Handshake.schema.json", Assert.Single(body.GetProperty("schemas").EnumerateArray()).GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("detail").ValueKind);
    }

    [Fact]
    public async Task A_malformed_frame_is_200_with_the_violation_spelled_out()
    {
        using var host = BridgeHost.Create();
        // `requestedName` is required by connectionStep3Handshake.schema.json.
        var (status, body) = await PostAsync(host, "/fdc3/validate", ConformantHandshake.Replace("\"requestedName\": \"acme\", ", ""));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("valid").GetBoolean());
        Assert.Contains("requestedName", body.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task The_other_direction_is_selectable_so_a_client_can_check_what_it_parses()
    {
        using var host = BridgeHost.Create();
        const string hello = """
            { "type": "hello", "payload": { "desktopAgentBridgeVersion": "0.1.0", "supportedFDC3Versions": ["2.2"], "authRequired": false },
              "meta": { "timestamp": "2026-09-06T10:00:00Z" } }
            """;

        var (_, asAgentFrame) = await PostAsync(host, "/fdc3/validate", hello);
        var (_, asBridgeFrame) = await PostAsync(host, "/fdc3/validate?direction=bridge-to-agent", hello);

        // `hello` is something only the bridge sends: a finding in one direction, conformant in the other.
        Assert.False(asAgentFrame.GetProperty("valid").GetBoolean());
        Assert.True(asBridgeFrame.GetProperty("valid").GetBoolean());
    }

    [Theory]
    [InlineData("/fdc3/validate", "not json at all")]
    [InlineData("/fdc3/validate", "[1, 2, 3]")]
    [InlineData("/fdc3/validate?direction=sideways", "{}")]
    public async Task A_request_that_is_not_a_frame_or_names_no_direction_is_400(string path, string body)
    {
        using var host = BridgeHost.Create();
        var (status, _) = await PostAsync(host, path, body);
        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task The_endpoint_goes_away_with_the_surface()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?> { ["Fdc3:Enabled"] = "false" });
        var (status, _) = await PostAsync(host, "/fdc3/validate", ConformantHandshake);
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Readyz_reports_the_inbound_check_posture()
    {
        using var host = BridgeHost.Create();
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/readyz");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal("warn", body.GetProperty("fdc3Limits").GetProperty("inboundSchemaCheck").GetString());
    }
}
