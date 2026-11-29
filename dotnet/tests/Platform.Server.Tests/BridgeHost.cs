using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Platform.Server.Tests;

// ============================================================================
// The assembled bridge, in-process, driven through its real endpoints.
//
// WHY THIS SUITE EXISTS AT ALL. Every claim in this project's other three test suites is a
// claim about one layer: a codec, a state machine, a catalog. The claim this batch has to
// defend is not one of those — it is that a HOSTILE agent cannot degrade a HEALTHY one, and
// that property does not live in any single class. It emerges from how the host assembles
// them: one connection per socket with its own receive loop, one bounded outbound queue per
// session, per-peer deadlines strictly inside the caller's, and a teardown that is bulk and
// announced. A unit test can prove each mechanism; only the assembled host can prove they add
// up, because "agent B was unaffected" is a statement about a component the test did not touch.
//
// So this fixture starts the real Program — the same composition root the desktop runs — on
// TestServer, and every fake agent below speaks the same bytes over the same /fdc3 endpoint a
// real Desktop Agent would. Nothing is stubbed except the clock, and that only where a
// deadline is the thing under test.
// ============================================================================

/// <summary>
/// One configured bridge host. Tests take one per scenario rather than sharing: the subject is
/// a whole process's cross-agent behaviour, and a shared host would let one scenario's wedged
/// agent become the next scenario's unexplained flake — which is precisely the failure this
/// suite is supposed to detect, not exhibit.
/// </summary>
internal sealed class BridgeHost : WebApplicationFactory<Program>
{
    private readonly IReadOnlyDictionary<string, string?> _settings;
    private readonly FakeTimeProvider? _time;
    private readonly Action<IServiceCollection>? _overrides;

    private BridgeHost(IReadOnlyDictionary<string, string?> settings, FakeTimeProvider? time, Action<IServiceCollection>? overrides)
    {
        _settings = settings;
        _time = time;
        _overrides = overrides;
    }

    /// <summary>
    /// A host with the FDC3 knobs a scenario needs. Limits are passed per-scenario rather than
    /// waiting on production defaults: a chaos test that takes 60 seconds to prove a timeout is
    /// a chaos test nobody runs, and shrinking the configured bound exercises the same code path
    /// the shipped value does.
    /// </summary>
    /// <param name="fakeTime">
    /// Substitutes <see cref="TimeProvider"/> for the whole host. Only for scenarios whose
    /// subject IS a deadline — the sweep worker, the peer deadline and the drain budget all read
    /// the injected provider, so a fake clock moves them. Note what it does NOT move: the real
    /// sockets and the real receive loops keep running on real time, so a test that advances the
    /// clock before a frame has actually been processed proves nothing. Every use here therefore
    /// advances only after polling an observable fact.
    /// </param>
    /// <param name="overrides">
    /// Last-resort service substitution, for the states a configured host cannot be driven into.
    /// Used by scenarios that are about the HOST rather than data paths: the disconnected bus
    /// (which otherwise needs a real OpenFin runtime to be absent in a way TestServer cannot
    /// arrange), the draining host (the generic host refuses to have IHostApplicationLifetime
    /// replaced, and StopApplication() on a TestServer disposes the provider before a request can
    /// land), and the start order (a recording registry and a last-registered probe service). Nothing in the FDC3 data path is ever stubbed through
    /// here — the isolation, slow-consumer, failure and shutdown suites all drive the real
    /// composition, which is what makes them evidence.
    /// </param>
    public static BridgeHost Create(IDictionary<string, string?>? settings = null, FakeTimeProvider? fakeTime = null, Action<IServiceCollection>? overrides = null)
    {
        var merged = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            // The dev bus hub, in-process: no OpenFin runtime, no external fabric. The FDC3
            // surface under test does not depend on the bus having any participants.
            ["Bridge:Transport"] = "wshub",
            // Nothing in this suite reads a metric backend; the pipeline would only add export
            // timers to a host that several tests deliberately shut down mid-flight.
            ["Telemetry:Enabled"] = "false",
        };
        if (settings is not null)
        {
            foreach (var (key, value) in settings) merged[key] = value;
        }
        return new BridgeHost(merged, fakeTime, overrides);
    }

    public Fdc3Diagnostics Diagnostics => Services.GetRequiredService<Fdc3Diagnostics>();

    public IAgentSessionRegistry Agents => Services.GetRequiredService<IAgentSessionRegistry>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in _settings) builder.UseSetting(key, value);
        if (_time is not null)
        {
            // TryAddSingleton in Program.cs is what makes this possible without a host change:
            // the composition root states a default rather than asserting one.
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(_time));
        }
        if (_overrides is not null)
        {
            builder.ConfigureTestServices(_overrides);
        }
    }

    /// <summary>
    /// Connect one agent over the host's real WebSocket endpoint and take it through the
    /// connection protocol to Active. The returned agent is already named by the bridge.
    /// </summary>
    public async Task<FakeAgent> ConnectAsync(string requestedName, AgentBehaviour? behaviour = null, CancellationToken ct = default)
    {
        var agent = await OpenAsync(requestedName, behaviour, ct).ConfigureAwait(false);
        await agent.HandshakeAsync(ct).ConfigureAwait(false);
        return agent;
    }

    /// <summary>
    /// Accept the socket and read <c>hello</c>, but stop short of the handshake — the state a
    /// handshake-timeout or a pre-Active abuse scenario needs.
    /// </summary>
    public async Task<FakeAgent> OpenAsync(string requestedName, AgentBehaviour? behaviour = null, CancellationToken ct = default)
    {
        var client = Server.CreateWebSocketClient();
        var socket = await client.ConnectAsync(new Uri(Server.BaseAddress, "/fdc3"), ct).ConfigureAwait(false);
        var agent = new FakeAgent(requestedName, socket, behaviour ?? AgentBehaviour.Responsive);
        await agent.StartAsync().ConfigureAwait(false);
        return agent;
    }

    /// <summary>
    /// Poll <paramref name="until"/> against real time. The synchronisation primitive of this
    /// suite: never a sleep sized to "long enough", always a condition with a bound, so a pass
    /// means the condition held and a failure names what did not.
    /// </summary>
    public static async Task WaitUntilAsync(Func<bool> until, string what, TimeSpan? budget = null)
    {
        var deadline = DateTime.UtcNow + (budget ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            if (until()) return;
            await Task.Delay(10).ConfigureAwait(false);
        }
        throw new Xunit.Sdk.XunitException($"timed out waiting for: {what}");
    }

    private IHost? _host;

    protected override IHost CreateHost(IHostBuilder builder)
    {
        _host = base.CreateHost(builder);
        return _host;
    }

    /// <summary>
    /// Stop the host the way a real shutdown does — <see cref="IHost.StopAsync"/>, which is what
    /// runs each hosted service's shutdown path and therefore what runs the FDC3 drain. Deliberately
    /// not <c>IHostApplicationLifetime.StopApplication()</c>: that signals the stopping token, but
    /// with a host started rather than run there is nobody awaiting it to call StopAsync, so the
    /// drain would never happen and the test would "prove" a shutdown behaviour that never ran.
    /// </summary>
    public Task ShutdownAsync()
    {
        _ = Server; // force host creation if a test shuts down before connecting anything
        return _host!.StopAsync();
    }
}
