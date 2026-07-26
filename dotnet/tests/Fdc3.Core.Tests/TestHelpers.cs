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
/// <see cref="Block"/> makes it a slow consumer: sends park until <see cref="Release"/>,
/// which is how the bounded-queue behaviour is exercised without a sleep anywhere. The park
/// observes the cancellation token, so disposing a session never hangs a test.
/// </summary>
internal sealed class FakeAgentChannel : IAgentChannel
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _sendCount = new(0);
    private readonly List<JsonElement> _sent = [];
    private readonly Lock _gate = new();

    public bool Block { get; init; }
    public bool IsOpen { get; private set; } = true;
    public AgentCloseReason? ClosedWith { get; private set; }

    public IReadOnlyList<JsonElement> Sent
    {
        get { lock (_gate) return [.. _sent]; }
    }

    public IReadOnlyList<JsonElement> SentOfType(string type) =>
        [.. Sent.Where(e => e.GetProperty("type").GetString() == type)];

    public async ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken ct)
    {
        if (Block) await _released.Task.WaitAsync(ct).ConfigureAwait(false);
        // Clone out of the document so the element outlives it, exactly as production code
        // must when it holds onto anything a frame carried.
        var element = JsonDocument.Parse(utf8).RootElement.Clone();
        lock (_gate) _sent.Add(element);
        _sendCount.Release();
    }

    /// <summary>
    /// Await the pump having written <paramref name="count"/> frames. Sends are asynchronous by
    /// design (one writer draining a queue), so an assertion that read <see cref="Sent"/>
    /// immediately would be racing the pump rather than testing it.
    /// </summary>
    public async Task WaitForSendsAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.True(await _sendCount.WaitAsync(TimeSpan.FromSeconds(5)), $"only {Sent.Count} of {count} frames were sent");
        }
    }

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

internal static class Frames
{
    public static AgentSessionRegistry Registry(Fdc3BridgeOptions options, TimeProvider time, IAgentAuthenticator? auth = null) =>
        new(options, auth ?? new DevOpenAgentAuthenticator(options), time, NullLogger<AgentSessionRegistry>.Instance);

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
    public static Fdc3BridgeOptions Default => new() { DrainTimeoutMs = 0 };
}
