using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Fdc3.Core.Protocol;

namespace Platform.Server.Tests;

/// <summary>
/// How a fake agent behaves once it is connected. The members are named for the failure they
/// model, not for the flag they set: a reader has to be able to tell a DELIBERATE hostile
/// scenario from an accidentally broken test agent, and "ReadsItsSocket = false" says which one
/// this is far better than a comment would.
/// </summary>
internal sealed record AgentBehaviour
{
    /// <summary>Answers a fanned-out <c>findIntent</c> / <c>findIntentsByContext</c> with one app.</summary>
    public bool AnswersDiscovery { get; init; }

    /// <summary>Answers a forwarded <c>raiseIntent</c> with both spec phases (resolution, then result).</summary>
    public bool AnswersRaises { get; init; }

    /// <summary>
    /// Whether the agent drains its socket at all. False models the slow consumer: a peer that
    /// holds a connection open and never reads a byte of what the bridge sends it.
    /// </summary>
    public bool ReadsItsSocket { get; init; } = true;

    /// <summary>A conforming peer: answers everything the bridge asks it, promptly.</summary>
    public static AgentBehaviour Responsive => new() { AnswersDiscovery = true, AnswersRaises = true };

    /// <summary>
    /// Connected, reading, and answering nothing. The peer that spends every budget it is given —
    /// the case the spec's per-peer timeout and <c>errorSources</c> collation exist for.
    /// </summary>
    public static AgentBehaviour Silent => new();

    /// <summary>A peer that never reads what the bridge sends it. Also, necessarily, silent.</summary>
    public static AgentBehaviour Wedged => new() { ReadsItsSocket = false };
}

/// <summary>
/// One Desktop Agent, faked at the wire. It speaks the same bytes over the same endpoint a real
/// agent does — the connection protocol from <c>hello</c> to the <c>connectedAgentsUpdate</c>
/// that names it, then whichever of the intent-surface exchanges its behaviour opts into.
///
/// Assertions read against parsed JSON rather than against our own record types, for the same
/// reason <c>Fdc3.Core.Tests</c> does it: the contract under test is an external schema, and a
/// test that deserializes with the production types can only ever agree with them.
/// </summary>
internal sealed class FakeAgent : IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly AgentBehaviour _behaviour;
    private readonly List<JsonElement> _received = [];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<string> _named = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _pump = Task.CompletedTask;

    public FakeAgent(string requestedName, WebSocket socket, AgentBehaviour behaviour)
    {
        RequestedName = requestedName;
        _socket = socket;
        _behaviour = behaviour;
    }

    public string RequestedName { get; }

    /// <summary>The name the BRIDGE assigned — never the requested one (they differ under `derive`).</summary>
    public string AssignedName { get; private set; } = "";

    /// <summary>Everything the bridge has sent this agent, in order.</summary>
    public IReadOnlyList<JsonElement> Received
    {
        get { lock (_gate) return [.. _received]; }
    }

    /// <summary>How the bridge closed this socket, once it has. Null while the socket is live.</summary>
    public WebSocketCloseStatus? ClosedWith { get; private set; }

    public string? CloseDescription { get; private set; }

    /// <summary>Set when the receive loop ends for a reason other than a clean close — an aborted socket.</summary>
    public bool Aborted { get; private set; }

    /// <summary>
    /// Begin reading, and wait for the bridge's opening move. A behaviour that does not read its
    /// socket starts nothing at all — which is the honest model of a wedged consumer, since a real
    /// one is not politely declining to read, it simply never calls receive.
    /// </summary>
    public async Task StartAsync()
    {
        if (!_behaviour.ReadsItsSocket) return;
        _pump = Task.Run(() => ReceiveLoopAsync(_cts.Token), CancellationToken.None);
        // The bridge speaks first: nothing this agent does is valid until `hello` has arrived.
        await WaitForAsync(f => TypeOf(f) == ConnectionStepTypes.Hello, "hello").ConfigureAwait(false);
    }

    /// <summary>Step 3, and then wait to be named by step 6.</summary>
    public async Task HandshakeAsync(CancellationToken ct = default)
    {
        await SendAsync(HandshakeFrame(RequestedName), ct).ConfigureAwait(false);
        AssignedName = await _named.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    /// <summary>Send an already-serialized frame. Raw, because half of this suite is about frames no type could produce.</summary>
    public Task SendAsync(string json, CancellationToken ct = default) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, ct);

    public Task SendBytesAsync(byte[] utf8, CancellationToken ct = default) =>
        _socket.SendAsync(new ArraySegment<byte>(utf8), WebSocketMessageType.Text, endOfMessage: true, ct);

    /// <summary>Drop the socket without a close handshake — a process that died, not one that left.</summary>
    public void Abort() => _socket.Abort();

    /// <summary>
    /// Close our own half and keep reading, which is what an agent shutting down politely does.
    /// The half-close is the point: it ends the bridge's receive loop while leaving this socket
    /// able to take the bridge's answering close frame, so
    /// <see cref="ClosedWith"/>/<see cref="CloseDescription"/> capture what the bridge actually
    /// sent rather than what we sent it. <see cref="Abort"/> is the opposite case and is why both
    /// exist: one leaves, the other dies.
    ///
    /// <para>Only safe for an agent nobody is still fanning out to. A frame that arrives after the
    /// half-close and calls for an answer would try to send on a <c>CloseSent</c> socket, and the
    /// pump's catch clauses do not cover what that throws — the failure would surface as a
    /// timeout waiting for the close rather than as itself.</para>
    /// </summary>
    public Task CloseOutputAsync(CancellationToken ct = default) =>
        _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "agent closing", ct);

    /// <summary>Await the first received frame satisfying <paramref name="match"/>.</summary>
    public async Task<JsonElement> WaitForAsync(Func<JsonElement, bool> match, string what, TimeSpan? budget = null)
    {
        var deadline = DateTime.UtcNow + (budget ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            var hit = Received.Where(match).ToList();
            if (hit.Count > 0) return hit[^1];
            await Task.Delay(10).ConfigureAwait(false);
        }
        var seen = string.Join(", ", Received.Select(TypeOf));
        throw new Xunit.Sdk.XunitException($"`{RequestedName}` never received {what}; saw: [{seen}]");
    }

    /// <summary>Await a response of <paramref name="type"/> quoting <paramref name="requestUuid"/>.</summary>
    public Task<JsonElement> WaitForResponseAsync(string type, string requestUuid, TimeSpan? budget = null) =>
        WaitForAsync(
            f => TypeOf(f) == type && Meta(f, "requestUuid") == requestUuid,
            $"a `{type}` for {requestUuid}",
            budget);

    public bool Has(Func<JsonElement, bool> match) => Received.Any(match);

    // --- the intent surface, as a client -------------------------------------

    /// <summary>Ask the bridge to find handlers for an intent. Returns the requestUuid to correlate on.</summary>
    public async Task<string> FindIntentAsync(string intent, string? requestUuid = null, CancellationToken ct = default)
    {
        var uuid = requestUuid ?? Guid.NewGuid().ToString();
        await SendAsync($$"""
            { "type": "findIntentRequest",
              "payload": { "intent": "{{intent}}" },
              "meta": { "requestUuid": "{{uuid}}", "timestamp": "{{Now}}", "source": { "appId": "{{RequestedName}}-app" } } }
            """, ct).ConfigureAwait(false);
        return uuid;
    }

    /// <summary>Raise an intent pre-targeted at an app on another connected agent (the forwarded path).</summary>
    public async Task<string> RaiseAtAgentAsync(string intent, string desktopAgent, string appId, string? requestUuid = null, CancellationToken ct = default)
    {
        var uuid = requestUuid ?? Guid.NewGuid().ToString();
        await SendAsync($$"""
            { "type": "raiseIntentRequest",
              "payload": { "intent": "{{intent}}",
                           "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } },
                           "app": { "appId": "{{appId}}", "desktopAgent": "{{desktopAgent}}" } },
              "meta": { "requestUuid": "{{uuid}}", "timestamp": "{{Now}}", "source": { "appId": "{{RequestedName}}-app" }, "destination": { "appId": "{{appId}}", "desktopAgent": "{{desktopAgent}}" } } }
            """, ct).ConfigureAwait(false);
        return uuid;
    }

    /// <summary>
    /// A well-formed frame of a type this bridge does not implement. It is dropped, but it still
    /// marks the session seen — which is the only keepalive the bridging protocol affords, since
    /// it defines no heartbeat message at all.
    /// </summary>
    public Task KeepAliveAsync(CancellationToken ct = default) => SendAsync($$"""
        { "type": "broadcastRequest",
          "payload": { "channelId": "fdc3.channel.1", "context": { "type": "fdc3.nothing" } },
          "meta": { "requestUuid": "{{Guid.NewGuid()}}", "timestamp": "{{Now}}", "source": { "appId": "{{RequestedName}}-app" } } }
        """, ct);

    // --- answering the bridge -------------------------------------------------

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        try
        {
            // CloseSent as well as Open, so a HALF-closed socket (see CloseOutputAsync) keeps
            // reading long enough to receive the bridge's answering close frame. Stopping at Open
            // would have made the polite-departure case unobservable: we would close, the bridge
            // would answer, and nothing would be listening.
            while (_socket.State is WebSocketState.Open or WebSocketState.CloseSent && !ct.IsCancellationRequested)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        ClosedWith = _socket.CloseStatus;
                        CloseDescription = _socket.CloseStatusDescription;
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var frame = JsonDocument.Parse(message.ToArray()).RootElement.Clone();
                lock (_gate) _received.Add(frame);
                Observe(frame);
                await AnswerAsync(frame, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* the test disposed us */ }
        catch (WebSocketException)
        {
            Aborted = true;
        }
    }

    /// <summary>Learn our assigned name from step 6 — the message that answers the handshake.</summary>
    private void Observe(JsonElement frame)
    {
        if (TypeOf(frame) != ConnectionStepTypes.ConnectedAgentsUpdate) return;
        if (frame.GetProperty("payload").TryGetProperty("addAgent", out var added)
            && added.ValueKind == JsonValueKind.String
            && added.GetString() is { Length: > 0 } name)
        {
            _named.TrySetResult(name);
        }
    }

    private async Task AnswerAsync(JsonElement frame, CancellationToken ct)
    {
        var uuid = Meta(frame, "requestUuid");
        if (uuid is null) return;
        switch (TypeOf(frame))
        {
            case IntentMessageTypes.FindIntentRequest when _behaviour.AnswersDiscovery:
                await SendAsync(FindIntentResponse(uuid, frame.GetProperty("payload").GetProperty("intent").GetString()!), ct).ConfigureAwait(false);
                break;
            case IntentMessageTypes.FindIntentsByContextRequest when _behaviour.AnswersDiscovery:
                await SendAsync($$"""
                    { "type": "findIntentsByContextResponse",
                      "payload": { "appIntents": [ { "intent": { "name": "ViewChart" },
                                                     "apps": [ { "appId": "{{RequestedName}}-chart" } ] } ] },
                      "meta": { "requestUuid": "{{uuid}}", "responseUuid": "{{Guid.NewGuid()}}", "timestamp": "{{Now}}" } }
                    """, ct).ConfigureAwait(false);
                break;
            case IntentMessageTypes.RaiseIntentRequest when _behaviour.AnswersRaises:
                await SendAsync(RaiseResolution(uuid, frame.GetProperty("payload").GetProperty("intent").GetString()!), ct).ConfigureAwait(false);
                await SendAsync(RaiseResult(uuid), ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Phase 1 of a raise: which instance took it. The schema is emphatic that `source.instanceId` MUST be set.</summary>
    public string RaiseResolution(string requestUuid, string intent) => $$"""
        { "type": "raiseIntentResponse",
          "payload": { "intentResolution": { "intent": "{{intent}}",
                                             "source": { "appId": "{{RequestedName}}-handler", "instanceId": "inst-1" } } },
          "meta": { "requestUuid": "{{requestUuid}}", "responseUuid": "{{Guid.NewGuid()}}", "timestamp": "{{Now}}" } }
        """;

    /// <summary>Phase 2: the answer itself, quoting the same requestUuid.</summary>
    public string RaiseResult(string requestUuid) => $$"""
        { "type": "raiseIntentResultResponse",
          "payload": { "intentResult": { "context": { "type": "fdc3.nothing" } } },
          "meta": { "requestUuid": "{{requestUuid}}", "responseUuid": "{{Guid.NewGuid()}}", "timestamp": "{{Now}}" } }
        """;

    public string FindIntentResponse(string requestUuid, string intent) => $$"""
        { "type": "findIntentResponse",
          "payload": { "appIntent": { "intent": { "name": "{{intent}}" },
                                      "apps": [ { "appId": "{{RequestedName}}-handler", "instanceId": "inst-1" } ] } },
          "meta": { "requestUuid": "{{requestUuid}}", "responseUuid": "{{Guid.NewGuid()}}", "timestamp": "{{Now}}" } }
        """;

    // --- frame helpers --------------------------------------------------------

    /// <summary>
    /// A schema-valid handshake. `channelsState` is required by
    /// <c>connectionStep3Handshake.schema.json</c> even when empty, which is exactly the kind of
    /// detail a hand-rolled agent gets wrong and then blames the bridge for.
    /// </summary>
    public static string HandshakeFrame(string requestedName, string? requestUuid = null) => $$"""
        { "type": "handshake",
          "payload": { "implementationMetadata": { "fdc3Version": "2.2",
                                                   "provider": "chaos-suite",
                                                   "providerVersion": "1.0.0",
                                                   "optionalFeatures": { "OriginatingAppMetadata": false,
                                                                         "UserChannelMembershipAPIs": false,
                                                                         "DesktopAgentBridging": true } },
                       "requestedName": "{{requestedName}}",
                       "channelsState": {} },
          "meta": { "requestUuid": "{{requestUuid ?? Guid.NewGuid().ToString()}}", "timestamp": "{{Now}}" } }
        """;

    public static string? TypeOf(JsonElement frame) =>
        frame.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

    public static string? Meta(JsonElement frame, string property) =>
        frame.TryGetProperty("meta", out var meta) && meta.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    /// <summary>The FDC3 error literal on a `bridgeErrorResponse`-shaped frame, or null if it is a success.</summary>
    public static string? ErrorOf(JsonElement frame) =>
        frame.TryGetProperty("payload", out var p) && p.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String
            ? e.GetString()
            : null;

    /// <summary>The agent names in a collated response's <c>meta.errorSources</c>.</summary>
    public static IReadOnlyList<string> ErrorSources(JsonElement frame) =>
        frame.TryGetProperty("meta", out var meta) && meta.TryGetProperty("errorSources", out var sources) && sources.ValueKind == JsonValueKind.Array
            ? [.. sources.EnumerateArray().Select(s => s.GetProperty("desktopAgent").GetString()!)]
            : [];

    /// <summary>The agent names in a collated response's <c>meta.sources</c>.</summary>
    public static IReadOnlyList<string> Sources(JsonElement frame) =>
        frame.TryGetProperty("meta", out var meta) && meta.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array
            ? [.. sources.EnumerateArray().Select(s => s.GetProperty("desktopAgent").GetString()!)]
            : [];

    private static string Now => DateTimeOffset.UtcNow.ToString("O");

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _pump.ConfigureAwait(false);
        }
        catch
        {
            // The socket's fate is the test's subject, never a reason for teardown to throw.
        }
        _socket.Dispose();
        _cts.Dispose();
    }
}
