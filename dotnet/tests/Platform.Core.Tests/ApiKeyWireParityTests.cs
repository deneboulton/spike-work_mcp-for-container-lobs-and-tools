using System.Text.Json;
using Platform.Core.Protocol;

namespace Platform.Core.Tests;

/// <summary>
/// The two API-key messages the bridge is a party to, against the same golden JSON the TypeScript
/// twin parses (packages/interop/test/apiKeys.test.ts): the bridge's verify request and the
/// provider's answer to it on <c>platform/kernel/query</c>, and the revocation push on
/// <c>platform/kernel/bridge</c>. Create, list and revoke are router ↔ provider only and are not
/// modelled here.
/// </summary>
public class ApiKeyWireParityTests
{
    private static readonly string Sha = new('a', 64);

    [Fact]
    public void The_verify_request_serializes_to_the_ts_wire_shape()
    {
        var json = JsonSerializer.Serialize(new KernelQueryApiKeyVerify { Sha256 = Sha }, PlatformJson.Options);
        Assert.Equal($$"""{"type":"kernel.query.apiKeyVerify","sha256":"{{Sha}}"}""", json);
    }

    [Fact]
    public void A_valid_verdict_from_the_provider_reads_with_its_identity()
    {
        // Golden sample: what ApiKeyService.verify answers through the kernel's query handler.
        const string wire = """{ "valid": true, "keyId": "0a1b2c3d", "label": "claude desktop", "scope": "read" }""";
        var verdict = JsonSerializer.Deserialize<KernelQueryApiKeyVerifyResponse>(wire, PlatformJson.Options);
        Assert.NotNull(verdict);
        Assert.True(verdict.Valid);
        Assert.Equal("0a1b2c3d", verdict.KeyId);
        Assert.Equal("claude desktop", verdict.Label);
        Assert.Equal("read", verdict.Scope);
    }

    [Fact]
    public void An_invalid_verdict_reads_with_nothing_else()
    {
        var verdict = JsonSerializer.Deserialize<KernelQueryApiKeyVerifyResponse>("""{ "valid": false }""", PlatformJson.Options);
        Assert.NotNull(verdict);
        Assert.False(verdict.Valid);
        Assert.Null(verdict.KeyId);
        Assert.Null(verdict.Scope);
    }

    [Fact]
    public void The_verdict_record_writes_the_shapes_the_ts_schema_accepts()
    {
        // The reverse direction: the record's own serialization is what the TS
        // KernelQueryApiKeyVerifyResponseSchema parses, nulls omitted.
        Assert.Equal(
            """{"valid":true,"keyId":"0a1b2c3d","label":"cli","scope":"read-write"}""",
            JsonSerializer.Serialize(new KernelQueryApiKeyVerifyResponse { Valid = true, KeyId = "0a1b2c3d", Label = "cli", Scope = "read-write" }, PlatformJson.Options));
        Assert.Equal("""{"valid":false}""", JsonSerializer.Serialize(new KernelQueryApiKeyVerifyResponse { Valid = false }, PlatformJson.Options));
    }

    [Fact]
    public void The_revocation_push_round_trips_with_its_discriminator()
    {
        const string wire = """{ "type": "kernel.apiKeyRevoked", "keyId": "0a1b2c3d" }""";
        var element = JsonDocument.Parse(wire).RootElement;
        Assert.Equal(KernelMessageTypes.ApiKeyRevoked, PayloadType.Of(element));
        var revoked = PlatformJson.Deserialize<ApiKeyRevokedMessage>(element);
        Assert.Equal("0a1b2c3d", revoked!.KeyId);
        Assert.Equal(
            """{"type":"kernel.apiKeyRevoked","keyId":"0a1b2c3d"}""",
            JsonSerializer.Serialize(revoked, PlatformJson.Options));
    }

    [Fact]
    public void The_query_topic_matches_the_ts_constant()
    {
        Assert.Equal("platform/kernel/query", Topics.KernelQuery);
    }
}
