using McpBridge.Core.Bridge;
using static McpBridge.Core.Tests.TestHelpers;

namespace McpBridge.Core.Tests;

/// <summary>
/// The deferral correlation table: register → await, resolve delivers, and every
/// off-nominal path (unknown key, unregistered handle) drops silently rather than faulting.
/// </summary>
public class DeferredInvocationRegistryTests
{
    [Fact]
    public async Task Register_then_resolve_completes_the_awaiter_with_the_result()
    {
        var registry = new DeferredInvocationRegistry();
        var key = IDeferredInvocationRegistry.Key("fx-trader", "ORD-1");
        using var handle = registry.Register(key);

        Assert.False(handle.Completion.IsCompleted);
        Assert.True(registry.TryResolve(key, JsonOf("""{ "status": "FILLED" }""")));

        var result = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("FILLED", result.GetProperty("status").GetString());
    }

    [Fact]
    public void Resolving_an_unknown_key_is_a_dropped_no_op()
    {
        var registry = new DeferredInvocationRegistry();
        Assert.False(registry.TryResolve(IDeferredInvocationRegistry.Key("fx-trader", "nope"), JsonOf("{}")));
    }

    [Fact]
    public void A_resolve_after_the_handle_is_disposed_is_dropped()
    {
        var registry = new DeferredInvocationRegistry();
        var key = IDeferredInvocationRegistry.Key("fx-trader", "ORD-2");
        var handle = registry.Register(key);

        // Dispose models the awaiter giving up (timeout / cancel) and unregistering.
        handle.Dispose();

        Assert.False(registry.TryResolve(key, JsonOf("{}")));
    }

    [Fact]
    public async Task Keys_are_independent_across_apps_and_ids()
    {
        var registry = new DeferredInvocationRegistry();
        using var a = registry.Register(IDeferredInvocationRegistry.Key("fx-trader", "ORD-1"));
        using var b = registry.Register(IDeferredInvocationRegistry.Key("fx-sales", "ORD-1"));

        Assert.True(registry.TryResolve(IDeferredInvocationRegistry.Key("fx-sales", "ORD-1"), JsonOf("""{ "who": "sales" }""")));

        Assert.False(a.Completion.IsCompleted); // the trader deferral is untouched
        var resolved = await b.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("sales", resolved.GetProperty("who").GetString());
    }
}
