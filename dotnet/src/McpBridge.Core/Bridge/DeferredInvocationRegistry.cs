using System.Collections.Concurrent;
using System.Text.Json;

namespace McpBridge.Core.Bridge;

/// <summary>
/// A handle for one registered deferral: await <see cref="Completion"/> for the terminal
/// result, and <see cref="IDisposable.Dispose"/> to unregister (on timeout, cancellation,
/// or normal completion). Disposing is idempotent and only removes THIS registration, so a
/// late resolve for a re-used key can never be stolen by a stale handle.
/// </summary>
public interface IDeferredHandle : IDisposable
{
    /// <summary>Completes when a matching <c>task.complete</c> arrives; never faults on its own.</summary>
    Task<JsonElement> Completion { get; }
}

/// <summary>
/// The correlation table between a deferred invocation awaiting its terminal result and
/// the out-of-band <c>task.complete</c> frame that carries it. The key is
/// <c>appId:deferralId</c> — app-scoped so two desks minting the same order id can't
/// collide.
///
/// <para>Why a keyed table and not a closure: the invocation that registers the deferral
/// (a background task started by a <c>tools/call</c>) and the frame that resolves it (a
/// control-plane publish handled by the ControlPlane) run on entirely different call
/// stacks, possibly seconds or minutes apart. The only thing tying them is the id.</para>
///
/// <para>Best-effort by contract: a resolve for a key nobody registered is a silent no-op
/// (a manual, non-agent draft settling into nothing), and a registration that is never
/// resolved simply times out at the awaiter (the approval window). Nothing here blocks or
/// throws — the deferral machinery is advisory plumbing, not a correctness gate.</para>
/// </summary>
public interface IDeferredInvocationRegistry
{
    /// <summary>Register a deferral and get a handle to await/unregister it.</summary>
    IDeferredHandle Register(string deferralKey);

    /// <summary>
    /// Deliver a terminal result to a waiting deferral. Returns true if one was waiting
    /// (and is now completed), false if the key was unknown/already-settled — dropped.
    /// </summary>
    bool TryResolve(string deferralKey, JsonElement result);

    /// <summary>The app-scoped key a deferral is filed under.</summary>
    static string Key(string appId, string deferralId) => $"{appId}:{deferralId}";
}

/// <inheritdoc cref="IDeferredInvocationRegistry"/>
public sealed class DeferredInvocationRegistry : IDeferredInvocationRegistry
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _waiters = new();

    public IDeferredHandle Register(string deferralKey)
    {
        // RunContinuationsAsynchronously so completing the TCS from the ControlPlane's
        // bus-handler stack never re-enters awaiter continuations inline (which could run
        // catalog validation on the bus thread).
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Last registration wins if a key is somehow re-used; the handle only ever removes
        // its own tcs, so an overwritten older handle disposing is harmless.
        _waiters[deferralKey] = tcs;
        return new Handle(this, deferralKey, tcs);
    }

    public bool TryResolve(string deferralKey, JsonElement result)
    {
        if (_waiters.TryRemove(deferralKey, out var tcs))
        {
            return tcs.TrySetResult(result);
        }
        return false; // unknown/already-settled deferral — dropped, by design
    }

    private void Remove(string deferralKey, TaskCompletionSource<JsonElement> tcs)
    {
        // Only remove if the current entry is still ours — never evict a newer registration.
        ((System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<string, TaskCompletionSource<JsonElement>>>)_waiters)
            .Remove(new(deferralKey, tcs));
    }

    private sealed class Handle(DeferredInvocationRegistry owner, string key, TaskCompletionSource<JsonElement> tcs) : IDeferredHandle
    {
        private int _disposed;
        public Task<JsonElement> Completion => tcs.Task;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            owner.Remove(key, tcs);
        }
    }
}
