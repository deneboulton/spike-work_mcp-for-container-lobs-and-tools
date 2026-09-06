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

    private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Resolves once the pump has entered its first send and parked there (requires
    /// <see cref="Block"/>). A test that fills the queue behind a parked pump must wait for this
    /// first: the pump is a background task, and on a slow runner it can still be between
    /// AcceptAsync and its first dequeue when the test delivers the handshake — at which point
    /// `hello` is still IN the queue, the announcement the handshake provokes is refused as
    /// overflow, and every count the test goes on to assert is off by one.
    /// </summary>
    public async Task WaitForParkAsync()
    {
        Assert.True(Block, "WaitForParkAsync is only meaningful on a blocking channel");
        Assert.True(await Task.WhenAny(_parked.Task, Task.Delay(TimeSpan.FromSeconds(5))) == _parked.Task, "the pump never parked in its first send");
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken ct)
    {
        if (Block)
        {
            _parked.TrySetResult();
            await _released.Task.WaitAsync(ct).ConfigureAwait(false);
        }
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
/// The production <see cref="BridgingSchemaCatalog"/>, as the checker <see cref="FakeAgentChannel"/>
/// holds every sent frame to. A thin wrapper on purpose: the tests must exercise the catalog the
/// bridge ships with, not a test-side twin of it — a twin was how the loader and the dialect
/// normalisation first lived here, and moving them into the product is what made them a
/// guarantee rather than a test fixture.
/// </summary>
internal static class BridgingSchemas
{
    /// <summary>
    /// One catalog for the suite. Its constructor builds and evaluates every mapped schema, which
    /// is deliberately the expensive part: done here, once, at assembly load, no send pump or
    /// receive loop ever pays for it under a timer — on a cold run that used to expire a
    /// <see cref="FakeAgentChannel.WaitForSendsAsync"/> budget in a test that never mentioned schemas.
    /// </summary>
    public static readonly BridgingSchemaCatalog Catalog = new();

    /// <summary>The schema(s) governing each frame type the bridge sends.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ByType => Catalog.SchemasFor(FrameDirection.BridgeToAgent);

    /// <summary>The built schema for a <c>directory/file.schema.json</c> name in the embedded set.</summary>
    public static Json.Schema.JsonSchema Get(string name) => Fdc3SpecSchemas.Embedded.Get(name);

    /// <summary>Null when <paramref name="frame"/> is a conformant bridge → agent frame, else the detail.</summary>
    public static string? Check(JsonElement frame)
    {
        try
        {
            return Catalog.Validate(frame, FrameDirection.BridgeToAgent);
        }
        catch (Exception ex)
        {
            // A catalog fault is a finding about the checker, and it has to surface as one:
            // thrown from the send pump it would read as a dead socket.
            return $"could not be checked: {ex.Message}{(ex.InnerException is { } inner ? " — " + inner.Message : "")}";
        }
    }

    /// <summary>The VENDORED text of one document, verbatim from the checkout — for the tests that pin the dialect's defects.</summary>
    public static string RawText(string name)
    {
        var parts = name.Split('/');
        var dir = parts[0] switch
        {
            "bridging" => Path.Combine("packages", "fdc3-schema", "schemas", "bridging"),
            "api" => Path.Combine("packages", "fdc3-schema", "schemas", "api"),
            "context" => Path.Combine("packages", "fdc3-context", "schemas", "context"),
            var other => throw new ArgumentException($"unknown schema directory '{other}'"),
        };
        return File.ReadAllText(Path.Combine(Spec.Fdc3Root(), dir, parts[1]));
    }

    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void WarmUp() => _ = Catalog;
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
