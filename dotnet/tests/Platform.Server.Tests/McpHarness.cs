using System.Collections.Concurrent;
using System.Text.Json;
using Mcp.Core.Bridge;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Platform.Core.Bus;
using Platform.Core.Protocol;

namespace Platform.Server.Tests;

// ============================================================================
// The assembled bridge, driven through /mcp by a real MCP client, with a real app
// on the bus behind it.
//
// WHY THIS EXISTS. Every other MCP test in this repo proves one layer: ToolCatalog
// picks a provider, SessionLogRouter filters by level, InMemoryTaskStore retains for a
// window. None of them speaks MCP. The ~1600 lines in Mcp.Server that actually MAKE this
// process an MCP server — the dynamic list/call/read/subscribe handlers, the session
// registry the notification fan-out keys off, the elicitation gate, the task store adapter
// behind the SDK's tasks extension — would otherwise be exercised only by a human pointing
// MCP Inspector at a running desktop. That is not a gate; it is a habit.
//
// So this suite drives the SAME composition root Platform.Server.Tests already starts on
// TestServer, but through the SDK's own McpClient over streamable HTTP, with a FakeApp
// taking a second in-process seat on the bridge's own bus hub. Both ends are real: the
// client is the code a Claude/Inspector session runs, the app is the code an fx-trader
// desk runs, and everything between them is the shipped composition.
//
// THE RULE THAT SHAPES EVERY TEST HERE: pin only what a CLIENT CAN OBSERVE. This suite is
// the red/green gate for the SDK 2.x / MCP 2026-07-28 migration, and that migration is
// allowed — expected — to move every internal it likes. A test that asserts on a catalog
// outcome or a session-registry field would go red for a refactor and green for a broken
// wire, which is the exact inversion of what a conformance gate is for. So: tools/list
// content, tools/call results, notifications actually delivered, task states retrieved by
// id, /readyz. Nothing else.
// ============================================================================

/// <summary>
/// Shared plumbing for the MCP conformance suite: host settings, the SDK client, and the
/// bounded waits every asynchronous expectation goes through.
/// </summary>
internal static class McpHarness
{
    /// <summary>
    /// Host settings every MCP scenario wants. The TTL is deliberately far longer than any
    /// test runs: eviction is a liveness behaviour with its own suite, and a FakeApp that
    /// does not heartbeat must not silently vanish mid-assertion and turn an MCP-surface
    /// failure into an unexplained "tool disappeared". The approval window is likewise long
    /// — a task test that raced its own deadline would fail on the two-core CI runner and
    /// nowhere else.
    /// </summary>
    public static Dictionary<string, string?> Settings() => new(StringComparer.Ordinal)
    {
        ["Bridge:AppTtlMs"] = "300000",
        ["Bridge:TaskApprovalTimeoutMs"] = "600000",
        // Tool calls in this suite are answered in-process; a long default deadline would
        // only mean a broken dispatch hangs the run instead of failing it.
        ["Bridge:DefaultToolTimeoutMs"] = "5000",
        ["Bridge:SnapshotTimeoutMs"] = "2000",
    };

    /// <summary>
    /// The revision a client pinned to <see cref="ConnectClientAsync"/> speaks: a session,
    /// negotiated by <c>initialize</c>, with the server able to call back into it.
    /// </summary>
    public const string LegacyRevision = "2025-11-25";

    /// <summary>
    /// One MCP client against the host's real <c>/mcp</c> endpoint, over streamable HTTP —
    /// the same transport a desktop agent uses, initialize handshake and all. Capabilities
    /// are a parameter because half of this suite's subject is what the bridge does
    /// DIFFERENTLY for a client that cannot elicit or sample.
    ///
    /// <para>The revision is PINNED rather than left to the client's default, and that pin is
    /// what makes this suite a two-era gate rather than a moving target: the bridge serves both
    /// revisions on one endpoint, so a client that quietly negotiated the newer one would turn
    /// every legacy assertion here into an assertion about something else. Pass null for
    /// <paramref name="protocolVersion"/> to get the client's own choice — the modern era —
    /// which is what <see cref="ConnectModernClientAsync"/> does.</para>
    /// </summary>
    public static async Task<McpClient> ConnectClientAsync(
        BridgeHost host,
        ClientCapabilities? capabilities = null,
        McpClientHandlers? handlers = null,
        string? protocolVersion = LegacyRevision,
        CancellationToken ct = default)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(host.Server.BaseAddress, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
            },
            host.CreateClient(),
            NullLoggerFactory.Instance,
            ownsHttpClient: true);

        return await McpClient.CreateAsync(
            transport,
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = "assembled-host-conformance", Version = "1.0.0" },
                Capabilities = capabilities,
                Handlers = handlers ?? new McpClientHandlers(),
                ProtocolVersion = protocolVersion,
            },
            NullLoggerFactory.Instance,
            ct);
    }

    /// <summary>
    /// The other era: a client that speaks 2026-07-28, so it has no session, no
    /// <c>Mcp-Session-Id</c>, and no server-initiated requests — the bridge answers each of its
    /// calls in isolation and can only ask it anything by returning <c>input_required</c> and
    /// being called again. Left at the client's own default version deliberately: this
    /// configuration's job is to be whatever the current SDK's clients actually send.
    /// </summary>
    public static Task<McpClient> ConnectModernClientAsync(
        BridgeHost host,
        ClientCapabilities? capabilities = null,
        McpClientHandlers? handlers = null,
        CancellationToken ct = default) =>
        ConnectClientAsync(host, capabilities, handlers, protocolVersion: null, ct);

    /// <summary>The MCP session count the host reports on <c>/readyz</c>.</summary>
    public static async Task<int> McpSessionsAsync(BridgeHost host)
    {
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/readyz");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("mcpSessions").GetInt32();
    }

    /// <summary>
    /// The async twin of <see cref="BridgeHost.WaitUntilAsync"/>, for conditions that are
    /// themselves a round trip (a tasks/get poll). Same contract: never a sleep sized to
    /// "long enough", always a bounded poll whose failure names what did not happen.
    /// </summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> until, string what, TimeSpan? budget = null)
    {
        var deadline = DateTime.UtcNow + (budget ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            if (await until().ConfigureAwait(false)) return;
            await Task.Delay(20).ConfigureAwait(false);
        }
        throw new Xunit.Sdk.XunitException($"timed out waiting for: {what}");
    }

    /// <summary>
    /// The negative counterpart: poll a bounded window and fail the moment the thing we are
    /// claiming will NOT happen happens. Written as a poll rather than a single delayed
    /// check so a violation is caught where it occurs, and so the window is a stated budget
    /// rather than an incantation.
    /// </summary>
    public static async Task StaysFalseAsync(Func<bool> happened, string what, TimeSpan? window = null)
    {
        var deadline = DateTime.UtcNow + (window ?? TimeSpan.FromSeconds(1.5));
        while (DateTime.UtcNow < deadline)
        {
            if (happened()) throw new Xunit.Sdk.XunitException($"expected this never to happen: {what}");
            await Task.Delay(20).ConfigureAwait(false);
        }
    }

    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>The first text content block of a tool result — where every error message lands.</summary>
    public static string TextOf(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
}

/// <summary>
/// A frontend app as the bridge sees one: a second seat on the very same in-process bus hub
/// the bridge took (<c>Bridge:Transport=wshub</c> makes the bridge a
/// <see cref="LocalHubTransport"/> member, and the hub routes by topic while excluding the
/// sender, so the two coexist). Nothing here is a stub of a bridge component — this speaks
/// the same control/intent/channel wire an fx-trader desk speaks from the browser, which is
/// what makes a passing assertion evidence about the shipped composition.
/// </summary>
internal sealed class FakeApp : IAsyncDisposable
{
    private readonly BusConnection _bus;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly ConcurrentDictionary<string, int> _listeners = new(StringComparer.Ordinal);

    public string AppId { get; }
    public string InstanceId { get; }

    private FakeApp(string appId, string instanceId, BusConnection bus)
    {
        AppId = appId;
        InstanceId = instanceId;
        _bus = bus;
    }

    public static async Task<FakeApp> ConnectAsync(BridgeHost host, string appId, string? instanceId = null, CancellationToken ct = default)
    {
        var id = instanceId ?? $"{appId}-instance";
        var bus = new BusConnection(
            appId,
            new LocalHubTransport(host.Services.GetRequiredService<BusHub>()),
            NullLogger<BusConnection>.Instance,
            new BusConnectionOptions
            {
                DefaultRequestTimeout = TimeSpan.FromSeconds(5),
                ReconnectBase = TimeSpan.FromMilliseconds(1),
                ReconnectCap = TimeSpan.FromMilliseconds(5),
            },
            id);
        await bus.StartAsync(ct).ConfigureAwait(false);
        return new FakeApp(appId, id, bus);
    }

    /// <summary>
    /// Register capabilities and wait for the bridge's ack.
    ///
    /// Retried rather than awaited-once because the bridge's own bus seat attaches
    /// asynchronously during host start (BridgeWorker), so the first attempt can genuinely
    /// arrive before anyone is serving <c>platform/control</c> — and the ack IS the
    /// observable fact that the control plane is up, which is exactly what a bounded poll
    /// should be keyed on. Only a deadline/disconnect is retried: a registration the bridge
    /// actively REFUSED (identity mismatch) must surface immediately, not after ten seconds
    /// of hopeful re-sending.
    /// </summary>
    public async Task<RegistrationAck> RegisterAsync(CapabilityRegistration registration, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            try
            {
                var reply = await _bus.RequestAsync(
                    Topics.Control,
                    new RegisterCapabilitiesMessage { Registration = registration },
                    TimeSpan.FromMilliseconds(500),
                    ct).ConfigureAwait(false);
                return PlatformJson.Deserialize<RegistrationAck>(reply)!;
            }
            catch (PlatformBusException ex)
                when (ex.Code is ErrorCodes.Timeout or ErrorCodes.Disconnected && DateTime.UtcNow < deadline)
            {
                // keep trying until the deadline
            }
        }
    }

    public void Unregister() =>
        _bus.Publish(Topics.Control, new UnregisterCapabilitiesMessage { AppId = AppId, InstanceId = InstanceId });

    /// <summary>
    /// Serve an intent-bound tool. The target filter mirrors <c>IntentRouter</c>
    /// (packages/interop/src/router/intents.ts) exactly, and it is load-bearing rather than
    /// cosmetic: the hub delivers a raise to EVERY subscriber of the intent topic, so an app
    /// that answered raises addressed to a sibling would make the ambiguity tests pass for
    /// the wrong reason.
    /// </summary>
    public void ServeIntent(string intent, Func<JsonElement, object?> handle) =>
        Track(_bus.HandleRequests(Topics.Intent(intent), (env, _) =>
        {
            var raise = PlatformJson.Deserialize<IntentRaiseMessage>(env.Payload);
            if (raise is null || raise.Intent != intent) return ValueTask.FromResult<object?>(IgnoreRequest.Instance);
            if (raise.Target is { } target)
            {
                if (target.AppId != AppId) return ValueTask.FromResult<object?>(IgnoreRequest.Instance);
                if (target.InstanceId is not null && target.InstanceId != InstanceId)
                {
                    return ValueTask.FromResult<object?>(IgnoreRequest.Instance);
                }
            }
            return ValueTask.FromResult(handle(raise.Context));
        }));

    /// <summary>Serve a request-bound tool, a template read, or a template completion — all one shape on the wire.</summary>
    public void ServeRequest(string topic, Func<JsonElement, object?> handle) =>
        Track(_bus.HandleRequests(topic, (env, _) => ValueTask.FromResult(handle(env.Payload))));

    /// <summary>
    /// Host a channel-backed resource: answer <c>channel.snapshot</c> reads and record the
    /// <c>channel.listeners</c> counts the bridge publishes. The count is the app's only view
    /// of MCP subscription demand, and it is what a real producer starts and stops on — so
    /// asserting on <see cref="Listeners"/> is asserting on the contract, not on a test double.
    /// </summary>
    public void HostChannel(string channelId, Func<object> snapshot)
    {
        _listeners[channelId] = 0;
        Track(_bus.HandleRequests(Topics.Channel(channelId), (env, _) =>
        {
            if (PayloadType.Of(env.Payload) != ChannelMessageTypes.Snapshot)
            {
                return ValueTask.FromResult<object?>(IgnoreRequest.Instance);
            }
            return ValueTask.FromResult<object?>(new ChannelSnapshotResponse
            {
                Data = PlatformJson.ToElement(snapshot()),
                AsOf = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
        }));
        Track(_bus.Subscribe(Topics.Channel(channelId), env =>
        {
            if (env.Kind != MessageKind.Publish || PayloadType.Of(env.Payload) != ChannelMessageTypes.Listeners)
            {
                return ValueTask.CompletedTask;
            }
            var message = PlatformJson.Deserialize<ChannelListenersMessage>(env.Payload);
            if (message is not null && message.ChannelId == channelId) _listeners[channelId] = message.Count;
            return ValueTask.CompletedTask;
        }));
    }

    /// <summary>How many MCP sessions the bridge has told this app are listening to a channel.</summary>
    public int Listeners(string channelId) => _listeners.TryGetValue(channelId, out var count) ? count : -1;

    public void PublishChannelData(string channelId, object data) =>
        _bus.Publish(Topics.Channel(channelId), new ChannelDataMessage
        {
            ChannelId = channelId,
            Data = PlatformJson.ToElement(data),
            PublishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });

    /// <summary>
    /// The out-of-band terminal result of a deferred invocation. <paramref name="claimedAppId"/>
    /// defaults to this app, and is a parameter only so a test can send one that LIES about who
    /// it is — the anti-spoof rule in ControlPlane is a client-visible guarantee (the resolved
    /// payload becomes the task result an agent trusts), so it deserves a test that attacks it.
    /// </summary>
    public void CompleteTask(string deferralId, object result, string? claimedAppId = null) =>
        _bus.Publish(Topics.Control, new TaskCompleteMessage
        {
            AppId = claimedAppId ?? AppId,
            DeferralId = deferralId,
            Result = PlatformJson.ToElement(result),
        });

    /// <summary>
    /// The inverted arrow: the app asks the connected client's LLM to complete some messages.
    /// A <see cref="PlatformBusException"/> out of here is the desk's honest in-UI error.
    /// </summary>
    public async Task<SamplingResultMessage> RequestSamplingAsync(
        IEnumerable<SamplingChatMessage> messages,
        string? systemPrompt = null,
        int? maxTokens = null,
        CancellationToken ct = default)
    {
        var reply = await _bus.RequestAsync(
            Topics.Sampling,
            new SamplingCreateMessage
            {
                AppId = AppId,
                Messages = [.. messages],
                SystemPrompt = systemPrompt,
                MaxTokens = maxTokens,
            },
            TimeSpan.FromSeconds(15),
            ct).ConfigureAwait(false);
        return PlatformJson.Deserialize<SamplingResultMessage>(reply)!;
    }

    private void Track(IDisposable subscription) => _subscriptions.Add(subscription);

    public async ValueTask DisposeAsync()
    {
        foreach (var subscription in _subscriptions) subscription.Dispose();
        _subscriptions.Clear();
        await _bus.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// The registrations this suite builds on, kept together so a test reads as the behaviour it
/// pins rather than as forty lines of schema. Shaped after the real fx-trader desk
/// (<c>apps/fx-trader/src/platform/boot.ts</c>) because the point of an assembled-host suite
/// is that the surface under test is the one that ships.
/// </summary>
internal static class Registrations
{
    public const string CreateOrderTool = "create-fx-order";
    public const string CreateOrderIntent = "CreateFxOrder";
    public const string OrderContextType = "demo.fx.order";
    public const string QuoteTool = "get-fx-quote";
    public const string BlotterUri = "fx://blotter";
    public const string BlotterChannel = "fx.blotter";
    public const string OrderTemplate = "fx://orders/{orderId}";

    public static readonly JsonElement OrderInputSchema = McpHarness.Json("""
        {
          "type": "object",
          "properties": {
            "pair": { "type": "string" },
            "side": { "enum": ["BUY", "SELL"] },
            "notional": { "type": "number" }
          },
          "required": ["pair", "side", "notional"],
          "additionalProperties": false
        }
        """);

    public static readonly JsonElement OrderOutputSchema = McpHarness.Json("""
        {
          "type": "object",
          "properties": {
            "orderId": { "type": "string" },
            "status": { "type": "string" }
          },
          "required": ["orderId", "status"],
          "additionalProperties": false
        }
        """);

    public static string ReadTopicFor(string appId) => $"platform/templates/{appId}/FX order/read";
    public static string CompleteTopicFor(string appId) => $"platform/templates/{appId}/FX order/complete/orderId";
    public static string QuoteTopicFor(string appId) => $"platform/tools/{appId}/{QuoteTool}";

    /// <summary>An intent-bound order tool, with everything a client can see on tools/list.</summary>
    public static ToolDefinition OrderTool(bool withOutputSchema = false) => new()
    {
        Name = CreateOrderTool,
        Title = "Create FX order",
        Description = "Populate the FX order ticket",
        InputSchema = OrderInputSchema,
        OutputSchema = withOutputSchema ? OrderOutputSchema : null,
        TimeoutMs = 4_000,
        Annotations = new Platform.Core.Protocol.ToolAnnotations
        {
            Title = "Create FX order",
            ReadOnlyHint = false,
            IdempotentHint = false,
        },
        Icons = [new IconDefinition { Src = "data:image/svg+xml;base64,PHN2Zy8+", MimeType = "image/svg+xml", Sizes = "48x48" }],
        Binding = new ToolBinding { Type = "intent", Intent = CreateOrderIntent, ContextType = OrderContextType },
    };

    /// <summary>A request-bound, read-only tool — the other binding kind, and the annotations pair.</summary>
    public static ToolDefinition QuoteToolFor(string appId) => new()
    {
        Name = QuoteTool,
        Title = "Get FX quote",
        Description = "Indicative quote",
        InputSchema = McpHarness.Json("""
            { "type": "object", "properties": { "pair": { "type": "string" } }, "required": ["pair"] }
            """),
        Annotations = new Platform.Core.Protocol.ToolAnnotations { ReadOnlyHint = true, IdempotentHint = true },
        Binding = new ToolBinding { Type = "request", Topic = QuoteTopicFor(appId) },
    };

    public static ResourceDefinition Blotter => new()
    {
        Uri = BlotterUri,
        Name = "FX blotter",
        Description = "Live order blotter",
        MimeType = "application/json",
        Binding = new ResourceBinding { Type = "channel", ChannelId = BlotterChannel },
    };

    public static ResourceTemplateDefinition OrderTemplateFor(string appId) => new()
    {
        UriTemplate = OrderTemplate,
        Name = "FX order",
        Title = "FX order detail",
        Description = "One desk order by id.",
        MimeType = "application/json",
        ReadTopic = ReadTopicFor(appId),
        Completions = [new ResourceTemplateCompletion { Variable = "orderId", Topic = CompleteTopicFor(appId) }],
    };

    public static CapabilityRegistration For(
        FakeApp app,
        IEnumerable<ToolDefinition>? tools = null,
        IEnumerable<ResourceDefinition>? resources = null,
        IEnumerable<ResourceTemplateDefinition>? templates = null,
        string? title = null) => new()
        {
            AppId = app.AppId,
            InstanceId = app.InstanceId,
            AppTitle = title ?? app.AppId,
            Tools = [.. tools ?? []],
            Resources = [.. resources ?? []],
            ResourceTemplates = [.. templates ?? []],
        };
}
