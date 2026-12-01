using System.Security.Cryptography;
using System.Text;
using Platform.Core.Bus;
using Platform.Core.Protocol;

namespace Mcp.Server;

// ============================================================================
// [MCP 2026-07-28] User-issued API keys on /mcp: the verification seam and its hub-backed
// implementation. Both revisions' clients present the key the same way (an HTTP header, below the
// JSON-RPC layer), so the keys reach both eras; the label is the revision whose authorization page
// the deviation is measured against.
//
// WHAT THE SPEC ASKS, AND WHAT THIS IS. "Authorization is OPTIONAL for MCP implementations. When
// supported: Implementations using an HTTP-based transport SHOULD conform to this specification"
// (spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/authorization/index.mdx) — that is,
// OAuth 2.1: an authorization server, protected-resource metadata, audience-bound tokens. A key a
// user pastes into a client has none of that, so this is a labelled DEVIATION from the SHOULD,
// never conformance. It keeps what still applies: the token rides `Authorization: Bearer <key>`
// on every request, a missing or invalid one is a 401, and a scope refusal a 403 (see
// McpApiKeyAuthentication.cs and McpScopeGate.cs).
//
// WHO DECIDES. The platform provider (the kernel window) mints the keys, stores only their
// SHA-256, and answers `kernel.query.apiKeyVerify { sha256 }` on platform/kernel/query — a
// question its bus hub accepts from the bridge role only. The bridge never holds the key list.
// ============================================================================

/// <summary>The two scopes a key carries. A <c>read</c> key sees and calls only tools annotated <c>readOnlyHint: true</c>.</summary>
public static class ApiKeyScopes
{
    public const string Read = "read";
    public const string ReadWrite = "read-write";

    /// <summary>Whether a scope string is one this build knows; anything else is the provider misbehaving.</summary>
    public static bool IsKnown(string? scope) => scope is Read or ReadWrite;
}

/// <summary>Who a valid key is: its public id (never the secret), the label its user gave it, and its scope.</summary>
public sealed record ApiKeyIdentity(string KeyId, string Label, string Scope);

public enum ApiKeyVerdictKind
{
    /// <summary>A live key.</summary>
    Valid,

    /// <summary>The provider says no such live key: the client's key is wrong, revoked or never issued.</summary>
    Invalid,

    /// <summary>
    /// The provider could not be asked (bus down, no answer, a malformed answer). Kept apart from
    /// <see cref="Invalid"/> because the two need opposite responses from the user: an invalid key
    /// must be replaced, while an unreachable provider means "wait" — and a 401 for the second would
    /// send the user off to regenerate a key that was fine.
    /// </summary>
    Unavailable,
}

public sealed record ApiKeyVerdict(ApiKeyVerdictKind Kind, ApiKeyIdentity? Identity = null)
{
    public static readonly ApiKeyVerdict Invalid = new(ApiKeyVerdictKind.Invalid);
    public static readonly ApiKeyVerdict Unavailable = new(ApiKeyVerdictKind.Unavailable);
    public static ApiKeyVerdict Valid(ApiKeyIdentity identity) => new(ApiKeyVerdictKind.Valid, identity);
}

/// <summary>
/// Is this key, presented by an MCP client, a live one? The seam the authentication scheme verifies
/// through: the hub-backed <see cref="BusApiKeyVerifier"/> in production, a fake in tests.
/// </summary>
public interface IApiKeyVerifier
{
    ValueTask<ApiKeyVerdict> VerifyAsync(string presentedKey, CancellationToken ct);
}

/// <summary>
/// Keys the platform provider has revoked, as they happen: the key id of each. The seam the MCP
/// surface ends open sessions and listen streams through, because a cache drop only refuses the
/// NEXT request — a 2025-11-25 session's GET stream or a 2026-07-28 listen stream opened under the
/// key would otherwise keep receiving the desks' data. Implemented by <see cref="BusApiKeyVerifier"/>
/// over the provider's <c>kernel.apiKeyRevoked</c> push; a fake in tests.
/// </summary>
public interface IApiKeyRevocations
{
    event Action<string>? Revoked;
}

/// <summary>
/// The production verifier: hashes the presented key, asks the provider over the bus, and caches
/// the verdict by hash.
///
/// <para><b>The cache, and why it is shaped like this.</b> Every /mcp request is authenticated, and a
/// client calls in bursts, so asking the provider each time would put a bus round trip in front of
/// every tools/list. A valid verdict is kept for <see cref="ValidFor"/> and an invalid one for
/// <see cref="InvalidFor"/> (both tuning, not protocol): long enough to absorb a burst, short
/// enough that a revocation whose push was lost still takes effect soon. An unreachable provider is
/// never cached, so the first request after the bus returns is answered properly.</para>
///
/// <para><b>Revocation is pushed, and the expiry is only the backstop.</b> The provider publishes
/// <see cref="ApiKeyRevokedMessage"/> on <c>platform/kernel/bridge</c> when the user revokes a key;
/// every cached entry for that key id is dropped at once. On every (re)connect the whole cache is
/// dropped, because pushes sent while the bridge was away are gone. A forged push could only make
/// the bridge ask again, so a push is honoured from any sender.</para>
///
/// <para><b>The edge that bites a reimplementation:</b> a verdict in flight when a revocation lands.
/// The provider said "valid" a moment before the user revoked; the answer arrives after the push.
/// Caching it would honour a revoked key for the whole <see cref="ValidFor"/>, which is exactly what
/// the push exists to prevent. So every drop advances an epoch, and an answer is cached only if no
/// drop happened while it was outstanding. That request itself is still answered with what the
/// provider said — it was asked before the revoke.</para>
///
/// <para>Never logs the key or its hash; the key id and label are what a log line may carry.</para>
/// </summary>
public sealed class BusApiKeyVerifier : IApiKeyVerifier, IApiKeyRevocations, IDisposable
{
    /// <summary>How long a valid verdict is reused (tuning).</summary>
    public static readonly TimeSpan ValidFor = TimeSpan.FromSeconds(30);

    /// <summary>How long an invalid verdict is reused (tuning): short, so a key minted a moment ago starts working.</summary>
    public static readonly TimeSpan InvalidFor = TimeSpan.FromSeconds(5);

    /// <summary>How long the provider has to answer before the request is answered 503 (tuning).</summary>
    public static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Above this many entries, an insert first sweeps the expired ones, so a client spraying random keys cannot grow the cache without bound.</summary>
    private const int SweepAbove = 1024;

    private sealed record Entry(ApiKeyVerdict Verdict, DateTimeOffset ExpiresAt);

    private readonly IBusConnection _bus;
    private readonly TimeProvider _time;
    private readonly ILogger<BusApiKeyVerifier> _log;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _cache = new(StringComparer.Ordinal);
    private long _epoch;
    private readonly IDisposable _revocations;
    private readonly Action<bool> _onConnected;

    public BusApiKeyVerifier(IBusConnection bus, TimeProvider time, ILogger<BusApiKeyVerifier> log)
    {
        _bus = bus;
        _time = time;
        _log = log;
        _revocations = bus.Subscribe(Topics.KernelBridge, OnBridgeLinkAsync);
        // A named delegate, so Dispose detaches exactly what was attached.
        _onConnected = OnConnected;
        bus.Connected += _onConnected;
    }

    public async ValueTask<ApiKeyVerdict> VerifyAsync(string presentedKey, CancellationToken ct)
    {
        var hash = Sha256Hex(presentedKey);
        long epoch;
        lock (_gate)
        {
            if (_cache.TryGetValue(hash, out var hit) && hit.ExpiresAt > _time.GetUtcNow()) return hit.Verdict;
            epoch = _epoch;
        }

        KernelQueryApiKeyVerifyResponse? answer;
        try
        {
            var reply = await _bus.RequestAsync(Topics.KernelQuery, new KernelQueryApiKeyVerify { Sha256 = hash }, AskTimeout, ct).ConfigureAwait(false);
            answer = PlatformJson.Deserialize<KernelQueryApiKeyVerifyResponse>(reply);
        }
        catch (PlatformBusException ex)
        {
            _log.LogWarning("API key could not be verified: the platform provider did not answer ({Code}: {Message})", ex.Code, ex.Message);
            return ApiKeyVerdict.Unavailable;
        }
        catch (System.Text.Json.JsonException)
        {
            answer = null;
        }

        var verdict = answer switch
        {
            { Valid: false } => ApiKeyVerdict.Invalid,
            { Valid: true, KeyId: { Length: > 0 } keyId, Label: { } label, Scope: var scope } when ApiKeyScopes.IsKnown(scope)
                => ApiKeyVerdict.Valid(new ApiKeyIdentity(keyId, label, scope!)),
            _ => null,
        };
        if (verdict is null)
        {
            _log.LogWarning("API key could not be verified: the platform provider's answer was malformed");
            return ApiKeyVerdict.Unavailable;
        }

        lock (_gate)
        {
            if (_epoch == epoch)
            {
                var now = _time.GetUtcNow();
                if (_cache.Count >= SweepAbove) SweepExpired(now);
                _cache[hash] = new Entry(verdict, now + (verdict.Kind == ApiKeyVerdictKind.Valid ? ValidFor : InvalidFor));
            }
        }
        return verdict;
    }

    private ValueTask OnBridgeLinkAsync(Envelope envelope)
    {
        if (PayloadType.Of(envelope.Payload) != KernelMessageTypes.ApiKeyRevoked) return ValueTask.CompletedTask;
        var revoked = PlatformJson.Deserialize<ApiKeyRevokedMessage>(envelope.Payload);
        if (revoked is null) return ValueTask.CompletedTask;
        var dropped = 0;
        lock (_gate)
        {
            _epoch++;
            foreach (var (hash, entry) in _cache.ToList())
            {
                if (entry.Verdict.Identity?.KeyId == revoked.KeyId && _cache.Remove(hash)) dropped++;
            }
        }
        _log.LogInformation("API key {KeyId} revoked by the platform provider; {Dropped} cached verdict(s) dropped", revoked.KeyId, dropped);

        // Then tell the surface, outside the lock, so it ends what the key already has open. A
        // failing subscriber is logged, never allowed to stop the bus delivery this runs inside.
        try
        {
            Revoked?.Invoke(revoked.KeyId);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "closing what API key {KeyId} had open failed", revoked.KeyId);
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Raised once per <c>kernel.apiKeyRevoked</c> push, after the key's cached verdicts are gone.</summary>
    public event Action<string>? Revoked;

    private void OnConnected(bool reconnected)
    {
        lock (_gate)
        {
            _epoch++;
            _cache.Clear();
        }
        if (reconnected) _log.LogInformation("bus reconnected: cached API-key verdicts dropped (revocations may have been missed)");
    }

    private void SweepExpired(DateTimeOffset now)
    {
        foreach (var (hash, entry) in _cache.ToList())
        {
            if (entry.ExpiresAt <= now) _cache.Remove(hash);
        }
    }

    /// <summary>SHA-256 of the key's UTF-8 bytes as 64 lower-case hex characters: the wire form the provider stored.</summary>
    public static string Sha256Hex(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private int _disposed;

    /// <summary>
    /// Idempotent: the one instance is registered under both of its seams, and the container
    /// disposes what each factory registration returned, so this can be called more than once.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _bus.Connected -= _onConnected;
        _revocations.Dispose();
    }
}
