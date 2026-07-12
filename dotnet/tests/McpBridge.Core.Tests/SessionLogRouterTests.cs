using McpBridge.Core.Observability;

namespace McpBridge.Core.Tests;

/// <summary>
/// The SDK-free core of the MCP logging channel: per-session minimum levels, default
/// until the client sets one, and drop-not-queue fan-out. The Server-layer forwarder is
/// a thin adapter over this, so these are the tests that pin the filtering behaviour.
/// </summary>
public class SessionLogRouterTests
{
    private static (SessionLogRouter router, List<(string Session, BridgeLogRecord Record)> sent) NewRouter(
        BridgeLogLevel defaultLevel = BridgeLogLevel.Warning)
    {
        var sent = new List<(string, BridgeLogRecord)>();
        var router = new SessionLogRouter((s, r) => sent.Add((s, r)), defaultLevel);
        return (router, sent);
    }

    [Fact]
    public void Sends_only_to_sessions_whose_minimum_admits_the_level()
    {
        var (router, sent) = NewRouter();
        router.Register("verbose");
        router.SetLevel("verbose", BridgeLogLevel.Info);
        router.Register("quiet"); // stays at default (warning)

        router.Emit("bridge.tools", BridgeLogLevel.Info, "tool call dispatched: create-fx-order");

        // Info clears the verbose session's bar (info) but not the quiet one's (warning).
        Assert.Equal(["verbose"], sent.Select(x => x.Item1));
    }

    [Fact]
    public void A_warning_reaches_a_session_still_at_the_default_level()
    {
        var (router, sent) = NewRouter();
        router.Register("quiet");

        router.Emit("bridge.registry", BridgeLogLevel.Warning, "app evicted: fx-sales");

        var one = Assert.Single(sent);
        Assert.Equal("quiet", one.Session);
        Assert.Equal(BridgeLogLevel.Warning, one.Record.Level);
        Assert.Equal("bridge.registry", one.Record.Logger);
    }

    [Fact]
    public void Lowering_a_session_level_lets_previously_filtered_lines_through()
    {
        var (router, sent) = NewRouter();
        router.Register("s");
        router.Emit("bridge.tools", BridgeLogLevel.Info, "before"); // filtered (default warning)
        router.SetLevel("s", BridgeLogLevel.Debug);
        router.Emit("bridge.tools", BridgeLogLevel.Info, "after"); // now admitted

        Assert.Equal(["after"], sent.Select(x => x.Record.Message));
    }

    [Fact]
    public void A_forgotten_session_receives_nothing()
    {
        var (router, sent) = NewRouter(BridgeLogLevel.Debug);
        router.Register("s");
        router.Forget("s");

        router.Emit("bridge.session", BridgeLogLevel.Emergency, "should not arrive");

        Assert.Empty(sent);
        Assert.Equal(0, router.SessionCount);
    }

    [Fact]
    public void EmitTo_targets_one_session_and_still_honours_its_level()
    {
        var (router, sent) = NewRouter();
        router.Register("a");
        router.Register("b");

        // Below a's default level → dropped even though addressed.
        router.EmitTo("a", "bridge.session", BridgeLogLevel.Info, "session facts");
        Assert.Empty(sent);

        router.SetLevel("a", BridgeLogLevel.Info);
        router.EmitTo("a", "bridge.session", BridgeLogLevel.Info, "session facts");
        var one = Assert.Single(sent);
        Assert.Equal("a", one.Session); // never leaks to b
    }

    [Theory]
    [InlineData(BridgeLogLevel.Debug, BridgeLogLevel.Warning, false)]
    [InlineData(BridgeLogLevel.Warning, BridgeLogLevel.Warning, true)]
    [InlineData(BridgeLogLevel.Error, BridgeLogLevel.Warning, true)]
    [InlineData(BridgeLogLevel.Info, BridgeLogLevel.Debug, true)]
    [InlineData(BridgeLogLevel.Emergency, BridgeLogLevel.Emergency, true)]
    public void Admits_compares_severity_ordinally(BridgeLogLevel level, BridgeLogLevel minimum, bool expected)
    {
        Assert.Equal(expected, SessionLogRouter.Admits(level, minimum));
    }
}
