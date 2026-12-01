using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcp.Core.Diagnostics;
using Mcp.Server;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Platform.Core.Protocol;

namespace Platform.Server.Tests;

// ============================================================================
// /mcp behind user-issued API keys (Bridge:McpAuth=ApiKey), as a client observes it.
//
// The status codes are the vendored authorization page's: "Invalid or expired tokens MUST receive
// a HTTP 401 response", 403 is "Invalid scopes or insufficient permissions", and a runtime
// insufficient scope SHOULD be "HTTP 403 Forbidden" with `WWW-Authenticate: Bearer
// error="insufficient_scope"` and a `scope` parameter (spec/mcp/2026-07-28/docs/specification/
// 2026-07-28/basic/authorization/index.mdx). The keys themselves are a labelled deviation from
// that page's OAuth SHOULD; these tests pin the parts of it the bridge keeps.
//
// Most scenarios replace the verifier with a fake (the provider's answer is not their subject);
// the cache-and-revocation scenario drives the real hub-backed verifier against a fake provider
// on the dev bus, because the push it depends on is a bus behaviour.
//
// HOW A KEYED HOST IS BUILT HERE, AND WHY. `Bridge:McpAuth=ApiKey` is a container setting: the
// options refuse it on the dev hub at start (pinned by BridgeOptionsTests and
// `Api_keys_on_the_dev_hub_stop_the_process_at_startup` below). These scenarios are about the MCP
// surface, which reads only the effective mode and never the transport, and the container's own
// fabric needs a real OpenFin runtime TestServer cannot provide. So the host is configured as a
// valid dev bridge, and the BridgeOptions the services receive is that same object with
// `McpAuth = ApiKey` — the surface under test is the shipped one; only the startup rule is
// stepped around, and it has its own tests.
// ============================================================================

public sealed class McpApiKeyTests
{
    private const string ReadWriteKey = "mcpk_read-write-key";
    private const string OtherReadWriteKey = "mcpk_other-read-write-key";
    private const string ReadKey = "mcpk_read-key";

    /// <summary>
    /// A provider stand-in: a fixed key table, a switch for "the bus is down", and the revocation
    /// push (<see cref="Revoke"/>) the hub-backed verifier raises when the provider publishes one.
    /// Counts its revocation subscribers, so a test can see who listens and when.
    /// </summary>
    private sealed class FakeVerifier : IApiKeyVerifier, IApiKeyRevocations
    {
        private readonly ConcurrentDictionary<string, ApiKeyIdentity> _keys = new(StringComparer.Ordinal)
        {
            [ReadWriteKey] = new("0000000a", "claude desktop", ApiKeyScopes.ReadWrite),
            [OtherReadWriteKey] = new("0000000b", "another client", ApiKeyScopes.ReadWrite),
            [ReadKey] = new("0000000c", "reporting", ApiKeyScopes.Read),
        };

        private Action<string>? _revoked;
        public int RevocationSubscribers;

        public event Action<string>? Revoked
        {
            add { _revoked += value; Interlocked.Increment(ref RevocationSubscribers); }
            remove { _revoked -= value; Interlocked.Decrement(ref RevocationSubscribers); }
        }

        public volatile bool Unreachable;

        public ValueTask<ApiKeyVerdict> VerifyAsync(string presentedKey, CancellationToken ct) =>
            ValueTask.FromResult(
                Unreachable ? ApiKeyVerdict.Unavailable
                : _keys.TryGetValue(presentedKey, out var identity) ? ApiKeyVerdict.Valid(identity)
                : ApiKeyVerdict.Invalid);

        /// <summary>The user revoked the key whose id this is: it stops verifying, and the push goes out.</summary>
        public void Revoke(string keyId)
        {
            foreach (var (key, identity) in _keys)
            {
                if (identity.KeyId == keyId) _keys.TryRemove(key, out _);
            }
            _revoked?.Invoke(keyId);
        }
    }

    private static void KeyedServices(IServiceCollection services, FakeVerifier? verifier)
    {
        services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Platform.Core.Bridge.BridgeOptions>>().Value
            with { McpAuth = Platform.Core.Bridge.BridgeOptions.McpAuthApiKey });
        if (verifier is null) return;
        services.AddSingleton<IApiKeyVerifier>(verifier);
        services.AddSingleton<IApiKeyRevocations>(verifier);
    }

    private static BridgeHost KeyedHost(FakeVerifier? verifier = null)
    {
        var v = verifier ?? new FakeVerifier();
        return BridgeHost.Create(McpHarness.Settings(), overrides: services => KeyedServices(services, v));
    }

    /// <summary>A keyed host with the shipped, provider-backed verifier.</summary>
    private static BridgeHost KeyedHostWithRealVerifier() =>
        BridgeHost.Create(McpHarness.Settings(), overrides: services => KeyedServices(services, verifier: null));

    /// <summary>One 2026-07-28 request on the wire, so every header and status is the client's own observation.</summary>
    private static async Task<HttpResponseMessage> PostAsync(
        BridgeHost host,
        string method,
        object? parameters = null,
        string? key = null,
        string? origin = null,
        string? sessionId = null,
        string protocolVersion = ListenStream.ModernRevision)
    {
        using var http = host.CreateClient();
        var @params = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (parameters is not null)
        {
            foreach (var property in JsonSerializer.SerializeToElement(parameters).EnumerateObject())
            {
                @params[property.Name] = property.Value;
            }
        }
        if (protocolVersion == ListenStream.ModernRevision)
        {
            @params["_meta"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [MetaKeys.ProtocolVersion] = ListenStream.ModernRevision,
                [MetaKeys.ClientInfo] = new { name = "api-key-conformance", version = "1.0.0" },
                [MetaKeys.ClientCapabilities] = new { },
            };
        }
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add("MCP-Protocol-Version", protocolVersion);
        request.Headers.Add("Mcp-Method", method);
        if (method == "tools/call" && parameters is not null)
        {
            request.Headers.Add("Mcp-Name", JsonSerializer.SerializeToElement(parameters).GetProperty("name").GetString());
        }
        if (key is not null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (sessionId is not null) request.Headers.Add("Mcp-Session-Id", sessionId);
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        var response = await http.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private static string Challenge(HttpResponseMessage response) =>
        string.Join(", ", response.Headers.WwwAuthenticate.Select(h => h.ToString()));

    private static async Task<FakeApp> DeskAsync(BridgeHost host)
    {
        var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ => McpHarness.Json("""{ "orderId": "ORD-1", "status": "PENDING_APPROVAL" }"""));
        app.ServeRequest(Registrations.QuoteTopicFor(app.AppId), _ => new { pair = "EURUSD", bid = 1.08 });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool(), Registrations.QuoteToolFor(app.AppId)]));
        return app;
    }

    // ---- 401 / 503: who is calling ---------------------------------------------------------

    [Fact]
    public async Task A_request_with_no_key_is_401_with_a_plain_bearer_challenge()
    {
        using var host = KeyedHost();
        using var response = await PostAsync(host, "tools/list");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", Challenge(response));
    }

    [Fact]
    public async Task A_request_with_an_unknown_key_is_401_invalid_token()
    {
        using var host = KeyedHost();
        using var response = await PostAsync(host, "tools/list", key: "mcpk_nobody-issued-this");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer error=\"invalid_token\"", Challenge(response));
    }

    [Fact]
    public async Task A_provider_that_cannot_be_asked_is_503_with_a_retry_never_a_401()
    {
        var verifier = new FakeVerifier { Unreachable = true };
        using var host = KeyedHost(verifier);
        using var response = await PostAsync(host, "tools/list", key: ReadWriteKey);
        // A 401 would tell the client its good key is bad, and send the user off to mint another.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
        Assert.Empty(response.Headers.WwwAuthenticate);
    }

    [Fact]
    public async Task With_no_provider_on_the_bus_the_real_verifier_answers_503()
    {
        // The shipped hub-backed verifier, with nothing serving platform/kernel/query: the same
        // observable answer as a container whose provider is down.
        using var host = KeyedHostWithRealVerifier();
        using var response = await PostAsync(host, "tools/list", key: ReadWriteKey);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task The_origin_rule_still_comes_first()
    {
        // "If the Origin header is present and invalid, servers MUST respond with HTTP 403
        // Forbidden" (spec/mcp/2026-07-28 basic/transports/streamable-http.mdx) — whatever else is
        // wrong with the request, a key included.
        using var host = KeyedHost();
        using var response = await PostAsync(host, "tools/list", origin: "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(response.Headers.WwwAuthenticate);
    }

    [Fact]
    public async Task A_valid_key_reaches_the_surface_on_both_eras()
    {
        using var host = KeyedHost();
        await using var app = await DeskAsync(host);
        await using var legacy = await McpHarness.ConnectClientAsync(host, apiKey: ReadWriteKey);
        await using var modern = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadWriteKey);
        Assert.Equal(2, (await legacy.ListToolsAsync()).Count);
        Assert.Equal(2, (await modern.ListToolsAsync()).Count);
    }

    [Fact]
    public async Task A_2025_11_25_session_refuses_a_request_carrying_a_different_key()
    {
        using var host = KeyedHost();
        await using var app = await DeskAsync(host);
        await using var client = await McpHarness.ConnectClientAsync(host, apiKey: ReadWriteKey);
        var sessionId = client.SessionId;
        Assert.False(string.IsNullOrEmpty(sessionId));

        // The SDK binds a session to the authenticated user that initialized it (the NameIdentifier
        // the scheme sets to the key id), so the session is the key's, not the port's.
        using var own = await PostAsync(host, "tools/list", key: ReadWriteKey, sessionId: sessionId, protocolVersion: McpHarness.LegacyRevision);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        using var other = await PostAsync(host, "tools/list", key: OtherReadWriteKey, sessionId: sessionId, protocolVersion: McpHarness.LegacyRevision);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
    }

    // ---- 403: what a read key may do ---------------------------------------------------------

    [Fact]
    public async Task A_read_key_lists_only_the_tools_their_apps_mark_read_only()
    {
        using var host = KeyedHost();
        await using var app = await DeskAsync(host);
        await using var reader = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadKey);
        var tools = await reader.ListToolsAsync();
        Assert.Equal([Registrations.QuoteTool], tools.Select(t => t.Name));
    }

    [Fact]
    public async Task A_read_keys_call_of_a_write_tool_is_403_insufficient_scope()
    {
        using var host = KeyedHost();
        await using var app = await DeskAsync(host);
        using var response = await PostAsync(host, "tools/call",
            new { name = Registrations.CreateOrderTool, arguments = new { pair = "EURUSD", side = "BUY", notional = 1 } },
            key: ReadKey);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Bearer error=\"insufficient_scope\", scope=\"read-write\"", Challenge(response));
    }

    [Fact]
    public async Task A_read_key_is_refused_a_tool_that_does_not_exist_too_so_the_403_says_nothing_about_what_does()
    {
        using var host = KeyedHost();
        await using var app = await DeskAsync(host);
        using var response = await PostAsync(host, "tools/call", new { name = "close-fx-position", arguments = new { } }, key: ReadKey);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_read_key_calls_a_read_only_tool_and_the_same_call_from_a_write_key_works_too()
    {
        using var host = KeyedHost();
        await using var app = await DeskAsync(host);
        await using var reader = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadKey);
        var quote = await reader.CallToolAsync(Registrations.QuoteTool, new Dictionary<string, object?> { ["pair"] = "EURUSD" });
        Assert.NotEqual(true, quote.IsError);
        await using var writer = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadWriteKey);
        var order = await writer.CallToolAsync(Registrations.CreateOrderTool, new Dictionary<string, object?>
        {
            ["pair"] = "EURUSD",
            ["side"] = "BUY",
            ["notional"] = 1_000_000,
        });
        Assert.NotEqual(true, order.IsError);
    }

    // ---- task ownership ----------------------------------------------------------------------

    private static CallToolRequestParams OrderCall() => new()
    {
        Name = Registrations.CreateOrderTool,
        Arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["pair"] = McpHarness.Json("\"EURUSD\""),
            ["side"] = McpHarness.Json("\"BUY\""),
            ["notional"] = McpHarness.Json("1000000"),
        },
    };

    [Fact]
    public async Task Another_keys_task_is_answered_exactly_as_an_unknown_task_is()
    {
        using var host = KeyedHost();
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ => new DeferredResultEnvelope
        {
            DeferralId = "ORD-1",
            Immediate = McpHarness.Json("""{ "orderId": "ORD-1", "status": "PENDING_APPROVAL" }"""),
        });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool(withOutputSchema: true)]));
        await using var owner = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadWriteKey);
        await using var stranger = await McpHarness.ConnectModernClientAsync(host, apiKey: OtherReadWriteKey);

        var created = await owner.CallToolAsTaskAsync(OrderCall());
        var taskId = created.TaskCreated!.TaskId;
        Assert.Equal(McpTaskStatus.Working, (await owner.GetTaskAsync(taskId)).Status);

        // tasks/get: the same error, word for word bar the id it echoes, as for an id never issued.
        var foreign = await Assert.ThrowsAsync<McpProtocolException>(async () => await stranger.GetTaskAsync(taskId));
        var unknown = await Assert.ThrowsAsync<McpProtocolException>(async () => await stranger.GetTaskAsync("no-such-task"));
        Assert.Equal(unknown.ErrorCode, foreign.ErrorCode);
        Assert.Equal(unknown.Message.Replace("no-such-task", taskId, StringComparison.Ordinal), foreign.Message);

        // tasks/cancel: acknowledged, as for an unknown id — and the owner's task is untouched.
        await stranger.CancelTaskAsync(taskId);
        await McpHarness.StaysFalseAsync(
            () => owner.GetTaskAsync(taskId).GetAwaiter().GetResult().Status != McpTaskStatus.Working,
            "another key's tasks/cancel to cancel the owner's task",
            TimeSpan.FromMilliseconds(500));

        // And the owner can still cancel its own.
        await owner.CancelTaskAsync(taskId);
        await McpHarness.WaitUntilAsync(
            async () => (await owner.GetTaskAsync(taskId)).Status == McpTaskStatus.Cancelled,
            "the owner's own cancel to take effect");
    }

    // ---- audit -------------------------------------------------------------------------------

    [Fact]
    public async Task The_tool_call_span_names_the_key_and_readyz_names_the_mode()
    {
        using var host = KeyedHost();
        await using var app = await DeskAsync(host);
        await using var client = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadWriteKey);

        var stopped = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Platform.Core.Diagnostics.BridgeDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        const string traceId = "1af7651916cd43dd8448eb211c80319c";
        var call = new CallToolRequestParams
        {
            Name = Registrations.QuoteTool,
            Arguments = new Dictionary<string, JsonElement> { ["pair"] = McpHarness.Json("\"EURUSD\"") },
            Meta = new System.Text.Json.Nodes.JsonObject { ["traceparent"] = $"00-{traceId}-00f067aa0ba902b7-01" },
        };
        await client.CallToolAsync(call);
        var span = stopped.FirstOrDefault(a => a.OperationName == McpDiagnostics.ToolCallActivityName && a.TraceId.ToHexString() == traceId);
        Assert.NotNull(span);
        Assert.Equal("0000000a", span.GetTagItem(McpDiagnostics.ClientKeyIdTag));

        using var http = host.CreateClient();
        using var body = JsonDocument.Parse(await http.GetStringAsync("/readyz"));
        Assert.Equal("ApiKey", body.RootElement.GetProperty("mcpAuth").GetString());
    }

    [Fact]
    public async Task The_dev_hub_default_leaves_the_endpoint_open_and_says_so()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        using var response = await PostAsync(host, "tools/list");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var http = host.CreateClient();
        using var body = JsonDocument.Parse(await http.GetStringAsync("/readyz"));
        Assert.Equal("None", body.RootElement.GetProperty("mcpAuth").GetString());
    }

    // ---- the shipped verifier: cache and revocation -----------------------------------------

    private static string Sha256Hex(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    [Fact]
    public async Task The_shipped_verifier_caches_a_verdict_and_a_revocation_push_ends_it_at_once()
    {
        using var host = KeyedHostWithRealVerifier();
        await using var app = await DeskAsync(host);

        // A provider stand-in on the dev bus, answering verify the way ApiKeyService does.
        await using var provider = await FakeApp.ConnectAsync(host, "platform-kernel");
        var live = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal) { [Sha256Hex(ReadWriteKey)] = true };
        var asked = 0;
        provider.ServeRequest(Topics.KernelQuery, payload =>
        {
            Interlocked.Increment(ref asked);
            var sha = payload.GetProperty("sha256").GetString()!;
            return live.ContainsKey(sha)
                ? new KernelQueryApiKeyVerifyResponse { Valid = true, KeyId = "0000000a", Label = "claude", Scope = ApiKeyScopes.ReadWrite }
                : new KernelQueryApiKeyVerifyResponse { Valid = false };
        });

        // Bounded by the fake provider's own subscription landing on the hub.
        await McpHarness.WaitUntilAsync(async () =>
        {
            using var probe = await PostAsync(host, "tools/list", key: ReadWriteKey);
            return probe.StatusCode == HttpStatusCode.OK;
        }, "the fake provider to answer");
        var before = Volatile.Read(ref asked);

        for (var i = 0; i < 3; i++)
        {
            using var again = await PostAsync(host, "tools/list", key: ReadWriteKey);
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        }
        Assert.Equal(before, Volatile.Read(ref asked));

        // Revoked at the provider: the push drops the cached verdict, so the very next call asks
        // again and is refused, without waiting out the cache.
        live.TryRemove(Sha256Hex(ReadWriteKey), out _);
        provider.Publish(Topics.KernelBridge, new ApiKeyRevokedMessage { KeyId = "0000000a" });
        await McpHarness.WaitUntilAsync(async () =>
        {
            using var after = await PostAsync(host, "tools/list", key: ReadWriteKey);
            return after.StatusCode == HttpStatusCode.Unauthorized;
        }, "the revoked key to be refused", TimeSpan.FromSeconds(2));
    }

    // ---- the read scope against merged and launchable providers ------------------------------
    //
    // A tool name is a capability several desks may provide, and a call can be routed to any of
    // them (targetAppId, the elicited pick) or launch one that is not running. The annotations on
    // the merged listing are the PRIMARY provider's, so a rule that read them would let a read key
    // reach a desk that says its tool writes. The rule therefore fails closed: every live provider
    // annotates readOnlyHint: true, and no launchable candidate exists, whose annotations nobody
    // can know until it runs.

    private static ToolDefinition WritingQuoteToolFor(string appId) => Registrations.QuoteToolFor(appId) with
    {
        Annotations = new Platform.Core.Protocol.ToolAnnotations { ReadOnlyHint = false },
    };

    [Fact]
    public async Task A_read_key_is_refused_a_name_whose_providers_disagree_even_when_it_names_the_read_only_one()
    {
        using var host = KeyedHost();
        // The read-only desk sorts first, so it is the PRIMARY provider whose annotations the merged
        // listing shows: the case a primary-only rule gets wrong.
        await using var reader = await FakeApp.ConnectAsync(host, "fx-sales");
        reader.ServeRequest(Registrations.QuoteTopicFor(reader.AppId), _ => new { pair = "EURUSD" });
        await reader.RegisterAsync(Registrations.For(reader, tools: [Registrations.QuoteToolFor(reader.AppId)]));
        await using var writer = await FakeApp.ConnectAsync(host, "fx-trader");
        writer.ServeRequest(Registrations.QuoteTopicFor(writer.AppId), _ => new { pair = "EURUSD" });
        await writer.RegisterAsync(Registrations.For(writer, tools: [WritingQuoteToolFor(writer.AppId)]));

        await using var client = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadKey);
        Assert.DoesNotContain((await client.ListToolsAsync()).Select(t => t.Name), n => n == Registrations.QuoteTool);
        using var response = await PostAsync(host, "tools/call",
            new { name = Registrations.QuoteTool, arguments = new { pair = "EURUSD", targetAppId = reader.AppId } },
            key: ReadKey);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_read_key_is_refused_a_read_only_tool_a_launchable_desk_could_also_answer()
    {
        using var host = KeyedHost();
        await using var desk = await FakeApp.ConnectAsync(host, "fx-trader");
        desk.ServeIntent(Registrations.CreateOrderIntent, _ => new { orderId = "ORD-1", status = "PENDING_APPROVAL" });
        var readOnlyIntentTool = Registrations.OrderTool() with
        {
            Annotations = new Platform.Core.Protocol.ToolAnnotations { ReadOnlyHint = true },
        };
        await desk.RegisterAsync(Registrations.For(desk, tools: [readOnlyIntentTool]));
        // A desk that is not running but declares the same intent: a latent candidate.
        host.Services.GetRequiredService<Platform.Core.Registry.ILaunchDirectory>()
            .Set([new LaunchableApp { AppId = "fx-sales", Intents = [Registrations.CreateOrderIntent] }]);

        await using var client = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadKey);
        Assert.Empty(await client.ListToolsAsync());
        using var response = await PostAsync(host, "tools/call",
            new { name = Registrations.CreateOrderTool, arguments = new { pair = "EURUSD", side = "BUY", notional = 1, targetAppId = desk.AppId } },
            key: ReadKey);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_read_key_sees_and_calls_a_name_every_live_provider_marks_read_only()
    {
        using var host = KeyedHost();
        await using var a = await FakeApp.ConnectAsync(host, "fx-trader");
        a.ServeRequest(Registrations.QuoteTopicFor(a.AppId), _ => new { pair = "EURUSD", from = "trader" });
        await a.RegisterAsync(Registrations.For(a, tools: [Registrations.QuoteToolFor(a.AppId)]));
        await using var b = await FakeApp.ConnectAsync(host, "fx-sales");
        b.ServeRequest(Registrations.QuoteTopicFor(b.AppId), _ => new { pair = "EURUSD", from = "sales" });
        await b.RegisterAsync(Registrations.For(b, tools: [Registrations.QuoteToolFor(b.AppId)]));

        await using var client = await McpHarness.ConnectModernClientAsync(host, apiKey: ReadKey);
        Assert.Contains((await client.ListToolsAsync()).Select(t => t.Name), n => n == Registrations.QuoteTool);
        var result = await client.CallToolAsync(Registrations.QuoteTool,
            new Dictionary<string, object?> { ["pair"] = "EURUSD", ["targetAppId"] = b.AppId });
        Assert.NotEqual(true, result.IsError);
    }

    // ---- revocation ends what is open --------------------------------------------------------

    [Fact]
    public void Api_keys_on_the_dev_hub_stop_the_process_at_startup()
    {
        var settings = McpHarness.Settings();
        settings["Bridge:McpAuth"] = "ApiKey";
        using var host = BridgeHost.Create(settings);
        var ex = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains("Bridge:McpAuth=ApiKey requires Bridge:Transport=openfin", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_surface_listens_for_revocations_from_startup_not_from_the_first_keyed_request()
    {
        var verifier = new FakeVerifier();
        using var host = KeyedHost(verifier);
        _ = host.CreateClient(); // starts the host; no /mcp request is made
        Assert.True(Volatile.Read(ref verifier.RevocationSubscribers) >= 1, "nothing subscribed to revocations at startup");

        var open = new FakeVerifier();
        using var unkeyed = BridgeHost.Create(McpHarness.Settings(), overrides: services =>
        {
            services.AddSingleton<IApiKeyVerifier>(open);
            services.AddSingleton<IApiKeyRevocations>(open);
        });
        _ = unkeyed.CreateClient();
        Assert.Equal(0, Volatile.Read(ref open.RevocationSubscribers));
    }

    [Fact]
    public async Task Revoking_a_key_closes_its_session_and_releases_what_the_session_held()
    {
        var verifier = new FakeVerifier();
        using var host = KeyedHost(verifier);
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.HostChannel(Registrations.BlotterChannel, () => new { orders = Array.Empty<object>() });
        await app.RegisterAsync(Registrations.For(app, resources: [Registrations.Blotter]));
        await using var other = await McpHarness.ConnectClientAsync(host, apiKey: OtherReadWriteKey);
        var client = await McpHarness.ConnectClientAsync(host, apiKey: ReadWriteKey);
        await client.SubscribeToResourceAsync(Registrations.BlotterUri);
        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 1, "the session's subscription to reach the desk");
        Assert.Equal(2, await McpHarness.McpSessionsAsync(host));

        verifier.Revoke("0000000a");

        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 0, "the revoked session's subscription to be released");
        await McpHarness.WaitUntilAsync(async () => await McpHarness.McpSessionsAsync(host) == 1, "the revoked key's session to close, and only that one");
        try { await client.DisposeAsync(); } catch { /* its key no longer works, so its goodbye may be refused */ }
    }

    [Fact]
    public async Task Revoking_a_key_ends_its_listen_streams_and_no_others()
    {
        var verifier = new FakeVerifier();
        using var host = KeyedHost(verifier);
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.HostChannel(Registrations.BlotterChannel, () => new { orders = Array.Empty<object>() });
        await app.RegisterAsync(Registrations.For(app, resources: [Registrations.Blotter]));
        var filter = new { resourceSubscriptions = new[] { Registrations.BlotterUri } };
        await using var revoked = await ListenStream.OpenAsync(host, filter, apiKey: ReadWriteKey);
        await using var kept = await ListenStream.OpenAsync(host, filter, apiKey: OtherReadWriteKey);
        Assert.True(revoked.Opened && kept.Opened);
        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 2, "both streams to reach the desk");

        verifier.Revoke("0000000a");

        await revoked.Ended.WaitAsync(TimeSpan.FromSeconds(5));
        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 1, "only the revoked stream's demand to go");
        Assert.False(kept.Ended.IsCompleted);
    }

    [Fact]
    public async Task Sampling_never_asks_a_session_whose_key_was_revoked()
    {
        var verifier = new FakeVerifier();
        using var host = KeyedHost(verifier);
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));
        var asked = 0;
        var client = await McpHarness.ConnectClientAsync(
            host,
            new ClientCapabilities { Sampling = new SamplingCapability() },
            new McpClientHandlers
            {
                SamplingHandler = (_, _, _) =>
                {
                    Interlocked.Increment(ref asked);
                    return ValueTask.FromResult(new CreateMessageResult
                    {
                        Content = [new TextContentBlock { Text = "summary" }],
                        Model = "test-model",
                        Role = Role.Assistant,
                    });
                },
            },
            apiKey: ReadWriteKey);
        SamplingChatMessage[] ask = [new() { Role = "user", Text = "Summarise" }];
        Assert.Equal("summary", (await app.RequestSamplingAsync(ask)).Text);

        verifier.Revoke("0000000a");

        var refusal = await Assert.ThrowsAsync<PlatformBusException>(() => app.RequestSamplingAsync(ask));
        Assert.Equal(ErrorCodes.NoHandler, refusal.Code);
        Assert.Equal(1, Volatile.Read(ref asked));
        try { await client.DisposeAsync(); } catch { /* see above */ }
    }

    // ---- narration stays with the key that caused it -----------------------------------------

    [Fact]
    public async Task A_sessions_log_channel_never_narrates_another_keys_tool_calls()
    {
        using var host = KeyedHost();
        await using var app = await DeskAsync(host);
        var heard = new ConcurrentDictionary<string, ConcurrentQueue<string>>(StringComparer.Ordinal);
        async Task<McpClient> ListeningAsync(string key, string label)
        {
            var client = await McpHarness.ConnectClientAsync(host, apiKey: key);
            var queue = heard.GetOrAdd(label, _ => new ConcurrentQueue<string>());
            client.RegisterNotificationHandler(NotificationMethods.LoggingMessageNotification, (n, _) =>
            {
                if (n.Params?["logger"]?.GetValue<string>() == McpLogForwarder.LoggerTools) queue.Enqueue(n.Params?["data"]?.ToJsonString() ?? "");
                return ValueTask.CompletedTask;
            });
            await client.SetLoggingLevelAsync(LoggingLevel.Info);
            return client;
        }
        await using var caller = await ListeningAsync(ReadWriteKey, "caller");
        await using var sameKey = await ListeningAsync(ReadWriteKey, "same key");
        await using var bystander = await ListeningAsync(ReadKey, "bystander");

        await caller.CallToolAsync(Registrations.CreateOrderTool, new Dictionary<string, object?>
        {
            ["pair"] = "EURUSD",
            ["side"] = "BUY",
            ["notional"] = 1_000_000,
        });

        // Dispatch and completion, to the caller's session and to the other session of its key.
        await BridgeHost.WaitUntilAsync(
            () => heard["caller"].Count(m => m.Contains(Registrations.CreateOrderTool, StringComparison.Ordinal)) >= 2
                  && heard["same key"].Count(m => m.Contains(Registrations.CreateOrderTool, StringComparison.Ordinal)) >= 2,
            "both sessions of the calling key to hear the dispatch and the completion");
        await McpHarness.StaysFalseAsync(() => !heard["bystander"].IsEmpty, "another key's session to hear about the call");
    }
}
