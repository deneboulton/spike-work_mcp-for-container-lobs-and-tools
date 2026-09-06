using System.Text;
using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fdc3.Core.Tests;

/// <summary>
/// A recording <see cref="IAgentChannel"/>. Everything the bridge sends lands in
/// <see cref="Sent"/> as parsed JSON, so assertions read against the wire rather than against
/// our own record types — which is the whole point when the contract under test is an
/// external schema.
///
/// <para>And every frame is held to that external schema on arrival. What the bridge emits is
/// what an integrator parses, and the golden tests pin bytes against OUR expectations — which is
/// how a stray serialized <c>type</c> inside a <c>PrivateChannel.broadcast</c> payload survived
/// until a human wrote the wire doc and noticed. So each send is evaluated against the vendored
/// bridge-direction schema for its <c>type</c> (<see cref="BridgingSchemas"/>), and the first
/// violation fails the test the moment it next looks at <see cref="Sent"/>. Recorded rather than
/// thrown from <see cref="SendAsync"/>, because a throw there reads to the session as a dead
/// socket and turns a conformance finding into a teardown test.</para>
///
/// <see cref="Block"/> makes it a slow consumer: sends park until <see cref="Release"/>,
/// which is how the bounded-queue behaviour is exercised without a sleep anywhere. The park
/// observes the cancellation token, so disposing a session never hangs a test.
/// </summary>
internal sealed class FakeAgentChannel : IAgentChannel
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _sendCount = new(0);
    private readonly List<JsonElement> _sent = [];
    private readonly List<string> _violations = [];
    private readonly Lock _gate = new();

    public bool Block { get; init; }
    public bool IsOpen { get; private set; } = true;
    public AgentCloseReason? ClosedWith { get; private set; }

    public IReadOnlyList<JsonElement> Sent
    {
        get
        {
            AssertConformant();
            lock (_gate) return [.. _sent];
        }
    }

    public IReadOnlyList<JsonElement> SentOfType(string type) =>
        [.. Sent.Where(e => e.GetProperty("type").GetString() == type)];

    /// <summary>Every schema violation among the frames sent so far, in send order.</summary>
    public IReadOnlyList<string> SchemaViolations
    {
        get { lock (_gate) return [.. _violations]; }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken ct)
    {
        if (Block) await _released.Task.WaitAsync(ct).ConfigureAwait(false);
        // Clone out of the document so the element outlives it, exactly as production code
        // must when it holds onto anything a frame carried.
        var element = JsonDocument.Parse(utf8).RootElement.Clone();
        var violation = BridgingSchemas.Check(element);
        lock (_gate)
        {
            _sent.Add(element);
            if (violation is not null) _violations.Add(violation);
        }
        _sendCount.Release();
    }

    private void AssertConformant()
    {
        string[] violations;
        lock (_gate) violations = [.. _violations];
        if (violations.Length == 0) return;
        throw new Xunit.Sdk.XunitException(
            "the bridge sent a frame that violates the vendored FDC3 bridging schema:\n  " + string.Join("\n  ", violations));
    }

    /// <summary>
    /// Await the pump having written <paramref name="count"/> frames. Sends are asynchronous by
    /// design (one writer draining a queue), so an assertion that read <see cref="Sent"/>
    /// immediately would be racing the pump rather than testing it.
    ///
    /// Note the semantics: this CONSUMES <paramref name="count"/> send-signals, which may already
    /// have accumulated from earlier frames. So it means "at least this many sends have happened by
    /// now", NOT "the next frame I care about has arrived". When an assertion targets a specific
    /// frame, use <see cref="WaitForFrameAsync"/> instead — waiting for a count that earlier frames
    /// already satisfy returns immediately and races the pump.
    /// </summary>
    public async Task WaitForSendsAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.True(await _sendCount.WaitAsync(TimeSpan.FromSeconds(5)), $"only {Sent.Count} of {count} frames were sent");
        }
        AssertConformant();
    }

    /// <summary>
    /// Await the socket actually being closed, and return the reason.
    ///
    /// The counterpart to the warning on <see cref="WaitForSendsAsync"/>, for the other half of a
    /// refusal. A refusal is two facts on two paths — the frame explaining it, then the close —
    /// and the frame lands first. So a test that waits for sends and then asserts on
    /// <see cref="ClosedWith"/> is reading a fact it never waited for: it passes whenever the
    /// close happens to win, which is almost always, and fails on a cold run. Assert on what this
    /// returns rather than on the property.
    /// </summary>
    public async Task<AgentCloseReason?> WaitForCloseAsync()
    {
        for (var i = 0; i < 250; i++)
        {
            if (ClosedWith is { } reason)
            {
                AssertConformant();
                return reason;
            }
            await Task.Delay(20);
        }
        Assert.Fail("the socket was never closed");
        return null;
    }

    /// <summary>
    /// Await a frame of <paramref name="type"/> that satisfies <paramref name="where"/>, and return
    /// it. Deterministic regardless of how many frames preceded it — which is what makes it the
    /// right tool for "the departure was announced" style assertions, where counting sends is
    /// fragile because joins and hellos have already banked signals.
    /// </summary>
    public async Task<JsonElement> WaitForFrameAsync(string type, Func<JsonElement, bool>? where = null)
    {
        for (var i = 0; i < 250; i++)
        {
            var match = SentOfType(type).Where(f => where is null || where(f)).ToList();
            if (match.Count > 0) return match[^1];
            await Task.Delay(20);
        }
        var seen = string.Join(", ", Sent.Select(e => e.GetProperty("type").GetString()));
        throw new Xunit.Sdk.XunitException($"no matching `{type}` frame arrived; saw: {seen}");
    }

    /// <summary>Await a <c>connectedAgentsUpdate</c> carrying the given payload key (addAgent / removeAgent).</summary>
    public Task<JsonElement> WaitForAgentUpdateAsync(string key, string agentName) =>
        WaitForFrameAsync(
            Fdc3.Core.Protocol.ConnectionStepTypes.ConnectedAgentsUpdate,
            f => f.GetProperty("payload").TryGetProperty(key, out var v) && v.GetString() == agentName);

    public void Release() => _released.TrySetResult();

    /// <summary>Simulate a socket that died without a close frame — the half-open case.</summary>
    public void KillSocket() => IsOpen = false;

    /// <summary>
    /// When set, <see cref="CloseAsync"/> blocks until the session's own token cancels it —
    /// which is what a real WebSocket does when the peer has stopped reading, because
    /// <c>CloseAsync</c> queues behind the frame-send lock a parked <c>SendAsync</c> is holding.
    /// Teardown must survive it.
    /// </summary>
    public bool BlockOnClose { get; init; }

    public async ValueTask CloseAsync(AgentCloseReason reason, string description, CancellationToken ct)
    {
        if (BlockOnClose) await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        IsOpen = false;
        ClosedWith = reason;
    }
}

/// <summary>Where the vendored spec tree is, for tests that read it straight off disk.</summary>
internal static class Spec
{
    /// <summary>The repository root — the directory that contains <c>spec/fdc3/v2.2.3</c>.</summary>
    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "spec", "fdc3", "v2.2.3")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    /// <summary><c>spec/fdc3/v2.2.3</c> itself.</summary>
    public static string Fdc3Root() => Path.Combine(RepoRoot(), "spec", "fdc3", "v2.2.3");
}

/// <summary>
/// The vendored Desktop Agent Bridging schemas, as a checker for what the BRIDGE emits.
///
/// <para>Loaded from the spec tree on disk rather than embedded, because nothing in production
/// evaluates them yet — inbound frame validation is a parked TASKS item with three open decisions,
/// and until it lands there is no reason to ship a hundred schema files in <c>Fdc3.Core.dll</c>.
/// The loader is the production one (<see cref="SpecSchemaSet"/>), so moving to embedded
/// resources later is a change of source, not of code.</para>
///
/// <para>The map is BRIDGE-DIRECTION ONLY, by construction: each <c>type</c> the bridge can put on
/// a socket names the <c>*Bridge{Request,Response,ErrorResponse}</c> or <c>connectionStep*</c>
/// schema that governs it, never the <c>*Agent*</c> twin. A frame whose type is not in the map is
/// a violation in itself — the bridge emitting a type it has no schema for is exactly the
/// finding this exists to make.</para>
/// </summary>
internal static class BridgingSchemas
{
    private static readonly Lazy<SpecSchemaSet> Set = new(Load, LazyThreadSafetyMode.ExecutionAndPublication);

    // Format assertions ON: the only `format` on this wire is `date-time` on every timestamp, and a
    // timestamp an agent cannot parse is as much a defect as a missing member.
    private static readonly Json.Schema.EvaluationOptions Options = new()
    {
        OutputFormat = Json.Schema.OutputFormat.List,
        RequireFormatValidation = true,
    };

    /// <summary>
    /// The schema(s) governing each frame type the bridge sends. A response type lists its success
    /// and error shapes, since <c>payload.error</c> selects between two different meta contracts
    /// (<c>bridgeResponse</c> permits partial collation, <c>bridgeErrorResponse</c> requires the
    /// error arrays and forbids <c>sources</c>).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> ByType = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        [ConnectionStepTypes.Hello] = ["bridging/connectionStep2Hello.schema.json"],
        [ConnectionStepTypes.AuthenticationFailed] = ["bridging/connectionStep4AuthenticationFailed.schema.json"],
        [ConnectionStepTypes.ConnectedAgentsUpdate] = ["bridging/connectionStep6ConnectedAgentsUpdate.schema.json"],

        [IntentMessageTypes.FindIntentRequest] = ["bridging/findIntentBridgeRequest.schema.json"],
        [IntentMessageTypes.FindIntentsByContextRequest] = ["bridging/findIntentsByContextBridgeRequest.schema.json"],
        [IntentMessageTypes.RaiseIntentRequest] = ["bridging/raiseIntentBridgeRequest.schema.json"],

        [IntentMessageTypes.FindIntentResponse] = ["bridging/findIntentBridgeResponse.schema.json", "bridging/findIntentBridgeErrorResponse.schema.json"],
        [IntentMessageTypes.FindIntentsByContextResponse] = ["bridging/findIntentsByContextBridgeResponse.schema.json", "bridging/findIntentsByContextBridgeErrorResponse.schema.json"],
        [IntentMessageTypes.RaiseIntentResponse] = ["bridging/raiseIntentBridgeResponse.schema.json", "bridging/raiseIntentBridgeErrorResponse.schema.json"],
        [IntentMessageTypes.RaiseIntentResultResponse] = ["bridging/raiseIntentResultBridgeResponse.schema.json", "bridging/raiseIntentResultBridgeErrorResponse.schema.json"],

        // The three exchanges the bridge refuses rather than implements (UnsupportedExchanges).
        ["openResponse"] = ["bridging/openBridgeResponse.schema.json", "bridging/openBridgeErrorResponse.schema.json"],
        ["findInstancesResponse"] = ["bridging/findInstancesBridgeResponse.schema.json", "bridging/findInstancesBridgeErrorResponse.schema.json"],
        ["getAppMetadataResponse"] = ["bridging/getAppMetadataBridgeResponse.schema.json", "bridging/getAppMetadataBridgeErrorResponse.schema.json"],

        [PrivateChannelMessageTypes.Broadcast] = ["bridging/privateChannelBroadcastBridgeRequest.schema.json"],
        [PrivateChannelMessageTypes.OnAddContextListener] = ["bridging/privateChannelOnAddContextListenerBridgeRequest.schema.json"],
        [PrivateChannelMessageTypes.OnUnsubscribe] = ["bridging/privateChannelOnUnsubscribeBridgeRequest.schema.json"],
        [PrivateChannelMessageTypes.OnDisconnect] = ["bridging/privateChannelOnDisconnectBridgeRequest.schema.json"],
    };

    /// <summary>The built schema for a <c>directory/file.schema.json</c> name under the vendored schema tree.</summary>
    public static Json.Schema.JsonSchema Get(string name) => Set.Value.Get(name);

    /// <summary>
    /// Build every mapped schema before any test runs. Without this the first frame any test sends
    /// pays for reading ~150 files and resolving their <c>$ref</c> graph — inside a send pump, under
    /// the set's lock, while every other test class's pump queues behind it. On a cold run that
    /// held long enough for a <see cref="FakeAgentChannel.WaitForSendsAsync"/> budget to expire in a
    /// test that had nothing to do with schemas. A module initializer runs once, synchronously, at
    /// assembly load: the cost is paid where no timer is running.
    /// </summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void WarmUp()
    {
        // Build AND evaluate: the first evaluation through a schema JIT-compiles the keyword
        // handlers it reaches, and that too used to land on a pump thread. A hello-shaped frame
        // is enough to touch the evaluator; every schema being evaluated here is the point, not
        // the verdicts (some will fail — the frame is not their type).
        var probe = JsonDocument.Parse("""
            { "type": "hello", "payload": { "desktopAgentBridgeVersion": "0", "supportedFDC3Versions": ["2.2"], "authRequired": false },
              "meta": { "timestamp": "2026-01-01T00:00:00Z" } }
            """).RootElement;
        foreach (var name in ByType.Values.SelectMany(n => n).Distinct())
        {
            _ = Platform.Core.Bridge.SchemaCheck.Validate(Get(name), probe, Options);
        }
    }

    /// <summary>
    /// Null when <paramref name="frame"/> satisfies a bridge-direction schema for its <c>type</c>,
    /// else a detail naming the type and every schema it failed.
    /// </summary>
    public static string? Check(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object
            || !frame.TryGetProperty("type", out var t)
            || t.ValueKind != JsonValueKind.String)
        {
            return "frame is not an object with a string `type`";
        }
        var type = t.GetString()!;
        if (!ByType.TryGetValue(type, out var candidates))
        {
            return $"`{type}` is not a type the bridge has a bridge-direction schema for";
        }

        var failures = new List<string>();
        foreach (var name in candidates)
        {
            string? detail;
            try
            {
                detail = Platform.Core.Bridge.SchemaCheck.Validate(Get(name), frame, Options);
            }
            catch (Exception ex)
            {
                // A schema set that will not load or build is a finding about the checker, and it
                // has to surface as one: thrown from the send pump it would read as a dead socket.
                return $"`{type}` could not be checked against {name}: {ex.Message}{(ex.InnerException is { } inner ? " — " + inner.Message : "")}";
            }
            if (detail is null) return IdentityNodesAreClosed(frame);
            failures.Add($"{name}: {detail}");
        }
        return $"`{type}` frame {frame.GetRawText()} failed " + string.Join(" | ", failures);
    }

    /// <summary>
    /// The members `api.schema.json#/definitions/AppIdentifier` declares — <c>appId</c>,
    /// <c>instanceId</c>, <c>desktopAgent</c> — which is also the superset of
    /// <c>DesktopAgentIdentifier</c>'s one. Both close themselves with <c>unevaluatedProperties</c>,
    /// which normalisation (1) drops, so this is that closedness restored by hand on the three
    /// nodes that are typed as one of the pair.
    /// </summary>
    private static readonly HashSet<string> IdentifierMembers = new(StringComparer.Ordinal) { "appId", "instanceId", "desktopAgent" };

    private static string? IdentityNodesAreClosed(JsonElement frame)
    {
        foreach (var (parent, member) in new[] { ("meta", "source"), ("meta", "destination"), ("payload", "app") })
        {
            if (!frame.TryGetProperty(parent, out var p) || p.ValueKind != JsonValueKind.Object) continue;
            if (!p.TryGetProperty(member, out var node) || node.ValueKind != JsonValueKind.Object) continue;
            var stray = node.EnumerateObject().Select(x => x.Name).Where(n => !IdentifierMembers.Contains(n)).ToList();
            if (stray.Count > 0)
            {
                return $"`{frame.GetProperty("type").GetString()}` frame carries undeclared member(s) [{string.Join(", ", stray)}] in `{parent}.{member}`, " +
                       "which the schema closes with unevaluatedProperties: false";
            }
        }
        return null;
    }

    /// <summary>The vendored text of one document, untouched — for tests that pin the defects below.</summary>
    public static string RawText(string name)
    {
        var parts = name.Split('/');
        return File.ReadAllText(Path.Combine(Spec.Fdc3Root(), DirectoryOf(parts[0]), parts[1]));
    }

    /// <summary>
    /// Every schema the bridging set reaches: the bridging directory, the api directory its
    /// <c>$ref</c>s cross into, and the context base schema that <c>channelsState</c> and every
    /// context-bearing payload lean on. Keyed by <c>directory/file</c> because both bridging and
    /// api have a <c>common.schema.json</c>.
    /// </summary>
    private static SpecSchemaSet Load()
    {
        var root = Spec.Fdc3Root();
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in new[] { "bridging", "api", "context" })
        {
            foreach (var file in Directory.GetFiles(Path.Combine(root, DirectoryOf(key)), "*.schema.json"))
            {
                texts[$"{key}/{Path.GetFileName(file)}"] = Normalise(File.ReadAllText(file));
            }
        }
        return new SpecSchemaSet(texts, "in spec/fdc3/v2.2.3");
    }

    private static string DirectoryOf(string key) => key switch
    {
        "bridging" => Path.Combine("packages", "fdc3-schema", "schemas", "bridging"),
        "api" => Path.Combine("packages", "fdc3-schema", "schemas", "api"),
        "context" => Path.Combine("packages", "fdc3-context", "schemas", "context"),
        _ => throw new ArgumentException($"unknown schema directory '{key}'"),
    };

    // ------------------------------------------------------------------------
    // NORMALISATION — three constructs in the vendored v2.2.3 schemas that a 2020-12 evaluator
    // cannot honour as written, and what a draft-07 one would have done with them.
    //
    // The documents declare `$schema: draft-07`; JsonSchema.Net 9 evaluates every document under
    // 2020-12 rules and has no draft-07 mode. Three places where the two disagree make a
    // CONFORMANT frame unvalidatable, so each is rewritten at load, once, here — never in the
    // vendored files, which stay verbatim. `OutboundFrameSchemaTests` pins that every construct is
    // still present in the raw text, so a spec bump that fixes one fails a test and the rewrite
    // is deleted rather than silently outliving its reason.
    //
    //   1. `unevaluatedProperties` is DROPPED. It is a 2019-09 keyword; a draft-07 validator does
    //      not know it and ignores it. Evaluated, it closes `DesktopAgentIdentifier` to its one
    //      member — and the schema's own `allOf [DesktopAgentIdentifier, AppIdentifier]` merges
    //      (`AppDestination`, `BridgeParticipantIdentifier`) can then never be satisfied, because
    //      `appId` is unevaluated from inside the first branch. The authors plainly meant the
    //      merge to work; the draft-07 reading is the one under which it does. The cost is that
    //      `AppIdentifier` and `DesktopAgentIdentifier` stop being closed — and those ARE the
    //      shapes of `meta.source`, `meta.destination` and `payload.app`, which carry no
    //      `additionalProperties` of their own. So the schema alone would wave a stray member
    //      through exactly there; `IdentityNodesAreClosed` below checks those three nodes by hand
    //      against the identifiers' declared members, so the rewrite costs nothing.
    //
    //   2. `oneOf` becomes `anyOf`. Two unions have overlapping branches: `ErrorMessages` lists
    //      five error enums that share literals (`ResolverUnavailable` is in both OpenError and
    //      ResolveError — the very fact `UnsupportedExchanges` relies on; `MalformedContext` is
    //      in three), and `BridgeParticipantIdentifier`'s second branch is a superset of its
    //      first once (1) applies. `oneOf` rejects a value that matches twice, so a literal the
    //      spec's prose permits fails the spec's schema. Nothing the bridge emits relies on
    //      exclusivity, so for an emit-side check `anyOf` loses nothing.
    //
    //   3. A single-element tuple `items: [S]` becomes `items: S`. Draft-07's array form is
    //      tuple validation — only element 0 is checked — which JsonSchema.Net 9 refuses to build
    //      at all. `BridgeResponseSources` and `BridgeResponseErrorSources` are described as
    //      "Array of DesktopAgentIdentifiers", so every element is held to it. Stricter than the
    //      letter of the tuple form, and the only reading under which the description is true.
    // ------------------------------------------------------------------------
    private static string Normalise(string text)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        Normalise(node);
        return node.ToJsonString();
    }

    private static void Normalise(System.Text.Json.Nodes.JsonNode node)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                obj.Remove("unevaluatedProperties");
                if (obj.Remove("oneOf", out var union)) obj["anyOf"] = union;
                if (obj["items"] is System.Text.Json.Nodes.JsonArray { Count: 1 } tuple)
                {
                    var only = tuple[0]!;
                    tuple.RemoveAt(0);
                    obj["items"] = only;
                }
                foreach (var child in obj.Select(p => p.Value).ToList())
                {
                    if (child is not null) Normalise(child);
                }
                break;
            case System.Text.Json.Nodes.JsonArray arr:
                foreach (var child in arr)
                {
                    if (child is not null) Normalise(child);
                }
                break;
        }
    }
}

internal static class Frames
{
    public static AgentSessionRegistry Registry(
        Fdc3BridgeOptions options,
        TimeProvider time,
        IAgentAuthenticator? auth = null,
        Fdc3.Core.Intents.IResultChannelRegistry? resultChannels = null) =>
        new(options, auth ?? new DevOpenAgentAuthenticator(options), time, NullLogger<AgentSessionRegistry>.Instance,
            resultChannels: resultChannels);

    /// <summary>A schema-valid handshake, built the way an agent would send it.</summary>
    public static ReadOnlyMemory<byte> Handshake(
        string requestedName,
        string requestUuid = "req-1",
        string? authToken = null,
        string channelsState = "{}")
    {
        var token = authToken is null ? "" : $"\"authToken\": \"{authToken}\",";
        return Utf8($$"""
        {
          "type": "handshake",
          "payload": {
            {{token}}
            "implementationMetadata": {
              "fdc3Version": "2.2",
              "provider": "test-agent",
              "providerVersion": "1.0.0",
              "optionalFeatures": {
                "OriginatingAppMetadata": false,
                "UserChannelMembershipAPIs": false,
                "DesktopAgentBridging": true
              }
            },
            "requestedName": "{{requestedName}}",
            "channelsState": {{channelsState}}
          },
          "meta": { "requestUuid": "{{requestUuid}}", "timestamp": "2026-07-26T10:00:00.000Z" }
        }
        """);
    }

    public static ReadOnlyMemory<byte> Utf8(string json) => Encoding.UTF8.GetBytes(json);

    /// <summary>Connect one agent all the way to Active, and hand back its session and channel.</summary>
    public static async Task<(AgentSession Session, FakeAgentChannel Channel)> ConnectAsync(
        AgentSessionRegistry registry, string requestedName, string requestUuid = "req-1", string channelsState = "{}")
    {
        var channel = new FakeAgentChannel();
        var session = await registry.AcceptAsync(channel, CancellationToken.None);
        await registry.DeliverAsync(session, Handshake(requestedName, requestUuid, channelsState: channelsState), CancellationToken.None);
        return (session, channel);
    }
}

/// <summary>
/// Builds an options record from only the knobs a test cares about. One default deliberately
/// differs from production: the drain budget is zero, so teardown never waits on a fake clock
/// nobody advanced.
/// </summary>
internal sealed record TestOptions
{
    /// <summary>
    /// <c>SupportedFdc3Versions</c> is stated here rather than inherited, because the record
    /// itself no longer carries a default — configuration owns that value so that binding
    /// cannot append to a pre-populated list (see <see cref="Fdc3BridgeOptions"/>). Tests are
    /// the other composition root, so they supply it the same way appsettings.json does.
    /// </summary>
    public static Fdc3BridgeOptions Default => new() { DrainTimeoutMs = 0, SupportedFdc3Versions = ["2.2"] };
}
