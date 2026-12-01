using System.Text.Json;
using Mcp.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Platform.Core.Bus;
using Platform.Core.Protocol;

namespace Platform.Server.Tests;

/// <summary>
/// The hub-backed verifier's cache, on its own: what is cached, for how long, and what ends an
/// entry early. A fake bus stands in for the provider so each answer and each push is the test's
/// to time, and a fake clock moves the expiry.
/// </summary>
public sealed class BusApiKeyVerifierTests
{
    private sealed class FakeBus : IBusConnection
    {
        private readonly List<(string Topic, Func<Envelope, ValueTask> Handler)> _subscriptions = [];

        public Func<KernelQueryApiKeyVerify, Task<object>> Answer { get; set; } =
            _ => Task.FromResult<object>(new KernelQueryApiKeyVerifyResponse { Valid = false });

        public int Asked;

        public Participant Identity { get; } = new("mcp-bridge", "bridge-1");
        public bool IsConnected => true;
        public event Action<bool>? Connected;

        public void RaiseConnected(bool reconnected) => Connected?.Invoke(reconnected);

        public async Task PushAsync(string topic, object payload)
        {
            var envelope = Envelope.Create(MessageKind.Publish, topic, new Participant("platform-kernel", "kernel-1"), payload);
            foreach (var (t, handler) in _subscriptions.ToList())
            {
                if (t == topic) await handler(envelope);
            }
        }

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public IDisposable Subscribe(string topic, Func<Envelope, ValueTask> handler)
        {
            var entry = (topic, handler);
            _subscriptions.Add(entry);
            return new Unsubscriber(() => _subscriptions.Remove(entry));
        }

        public IDisposable HandleRequests(string topic, Func<Envelope, CancellationToken, ValueTask<object?>> handler) => throw new NotSupportedException();

        public void Publish(string topic, object? payload) => throw new NotSupportedException();

        public Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, CancellationToken ct) =>
            RequestAsync(topic, payload, timeout, null, ct);

        public async Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, Action<JsonElement>? onProgress, CancellationToken ct)
        {
            Assert.Equal(Topics.KernelQuery, topic);
            Interlocked.Increment(ref Asked);
            var answer = await Answer((KernelQueryApiKeyVerify)payload!);
            return PlatformJson.ToElement(answer);
        }

        public int SubscriptionCount => _subscriptions.Count;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Unsubscriber(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private static KernelQueryApiKeyVerifyResponse Valid(string keyId = "0000000a") =>
        new() { Valid = true, KeyId = keyId, Label = "claude", Scope = ApiKeyScopes.ReadWrite };

    private static (BusApiKeyVerifier Verifier, FakeBus Bus, FakeTimeProvider Time) Create()
    {
        var bus = new FakeBus();
        var time = new FakeTimeProvider();
        return (new BusApiKeyVerifier(bus, time, NullLogger<BusApiKeyVerifier>.Instance), bus, time);
    }

    [Fact]
    public async Task It_asks_with_the_hash_never_the_key()
    {
        var (verifier, bus, _) = Create();
        using var _v = verifier;
        string? sent = null;
        bus.Answer = q => { sent = q.Sha256; return Task.FromResult<object>(Valid()); };
        await verifier.VerifyAsync("mcpk_secret", CancellationToken.None);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("mcpk_secret"u8)), sent);
    }

    [Fact]
    public async Task A_valid_verdict_is_reused_for_30_seconds()
    {
        var (verifier, bus, time) = Create();
        using var _v = verifier;
        bus.Answer = _ => Task.FromResult<object>(Valid());
        var first = await verifier.VerifyAsync("k", CancellationToken.None);
        Assert.Equal(ApiKeyVerdictKind.Valid, first.Kind);
        Assert.Equal("0000000a", first.Identity!.KeyId);
        time.Advance(TimeSpan.FromSeconds(29));
        await verifier.VerifyAsync("k", CancellationToken.None);
        Assert.Equal(1, bus.Asked);
        time.Advance(TimeSpan.FromSeconds(1));
        await verifier.VerifyAsync("k", CancellationToken.None);
        Assert.Equal(2, bus.Asked);
    }

    [Fact]
    public async Task An_invalid_verdict_is_reused_for_5_seconds_only()
    {
        var (verifier, bus, time) = Create();
        using var _v = verifier;
        Assert.Equal(ApiKeyVerdictKind.Invalid, (await verifier.VerifyAsync("k", CancellationToken.None)).Kind);
        time.Advance(TimeSpan.FromSeconds(4));
        await verifier.VerifyAsync("k", CancellationToken.None);
        Assert.Equal(1, bus.Asked);
        time.Advance(TimeSpan.FromSeconds(1));
        await verifier.VerifyAsync("k", CancellationToken.None);
        Assert.Equal(2, bus.Asked);
    }

    [Fact]
    public async Task An_unreachable_provider_is_never_cached()
    {
        var (verifier, bus, _) = Create();
        using var _v = verifier;
        bus.Answer = _ => throw new PlatformBusException(ErrorCodes.Timeout, "no answer", retryable: true);
        Assert.Equal(ApiKeyVerdictKind.Unavailable, (await verifier.VerifyAsync("k", CancellationToken.None)).Kind);
        bus.Answer = _ => Task.FromResult<object>(Valid());
        Assert.Equal(ApiKeyVerdictKind.Valid, (await verifier.VerifyAsync("k", CancellationToken.None)).Kind);
        Assert.Equal(2, bus.Asked);
    }

    [Fact]
    public async Task A_malformed_answer_is_unavailable_not_invalid()
    {
        // A valid:true with no identity, or a scope this build does not know, is the provider
        // misbehaving, not the client's key being wrong.
        var (verifier, bus, _) = Create();
        using var _v = verifier;
        bus.Answer = _ => Task.FromResult<object>(new { valid = true, keyId = "0000000a", label = "x", scope = "admin" });
        Assert.Equal(ApiKeyVerdictKind.Unavailable, (await verifier.VerifyAsync("k", CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task A_revocation_push_drops_that_keys_entries_and_no_others()
    {
        var (verifier, bus, _) = Create();
        using var _v = verifier;
        bus.Answer = q => Task.FromResult<object>(Valid(q.Sha256 == Hash("a") ? "0000000a" : "0000000b"));
        await verifier.VerifyAsync("a", CancellationToken.None);
        await verifier.VerifyAsync("b", CancellationToken.None);
        Assert.Equal(2, bus.Asked);

        await bus.PushAsync(Topics.KernelBridge, new ApiKeyRevokedMessage { KeyId = "0000000a" });
        await verifier.VerifyAsync("a", CancellationToken.None);
        await verifier.VerifyAsync("b", CancellationToken.None);
        Assert.Equal(3, bus.Asked);
    }

    [Fact]
    public async Task A_revocation_push_is_announced_to_the_surface_with_its_key_id()
    {
        var (verifier, bus, _) = Create();
        using var _v = verifier;
        var announced = new List<string>();
        ((IApiKeyRevocations)(object)verifier).Revoked += announced.Add;
        await bus.PushAsync(Topics.KernelBridge, new ApiKeyRevokedMessage { KeyId = "0000000a" });
        await bus.PushAsync(Topics.KernelBridge, new { type = "kernel.registry", apps = Array.Empty<object>() });
        Assert.Equal(["0000000a"], announced);
    }

    [Fact]
    public async Task A_reconnect_clears_everything_because_pushes_may_have_been_missed()
    {
        var (verifier, bus, _) = Create();
        using var _v = verifier;
        bus.Answer = _ => Task.FromResult<object>(Valid());
        await verifier.VerifyAsync("k", CancellationToken.None);
        bus.RaiseConnected(true);
        await verifier.VerifyAsync("k", CancellationToken.None);
        Assert.Equal(2, bus.Asked);
    }

    [Fact]
    public async Task A_verdict_in_flight_when_a_revocation_lands_is_not_cached()
    {
        // The race a reimplementation will hit: the provider answered "valid" a moment before the
        // user revoked, and the answer reaches the bridge after the push. Caching it would honour a
        // revoked key for the full 30 seconds the push exists to avoid.
        var (verifier, bus, _) = Create();
        using var _v = verifier;
        var gate = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.Answer = _ => gate.Task;
        var inFlight = verifier.VerifyAsync("k", CancellationToken.None).AsTask();
        await bus.PushAsync(Topics.KernelBridge, new ApiKeyRevokedMessage { KeyId = "0000000a" });
        gate.SetResult(Valid());
        Assert.Equal(ApiKeyVerdictKind.Valid, (await inFlight).Kind);

        bus.Answer = _ => Task.FromResult<object>(new KernelQueryApiKeyVerifyResponse { Valid = false });
        Assert.Equal(ApiKeyVerdictKind.Invalid, (await verifier.VerifyAsync("k", CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task Disposing_detaches_from_the_bus()
    {
        var (verifier, bus, _) = Create();
        Assert.Equal(1, bus.SubscriptionCount);
        verifier.Dispose();
        Assert.Equal(0, bus.SubscriptionCount);
        await Task.CompletedTask;
    }

    private static string Hash(string key) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
}
