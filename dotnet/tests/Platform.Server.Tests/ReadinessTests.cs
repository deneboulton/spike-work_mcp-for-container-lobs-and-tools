using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Platform.Hosting;
using Platform.Core.Bus;
using Platform.Core.Protocol;

namespace Platform.Server.Tests;

/// <summary>
/// <c>/readyz</c> as an operational contract rather than a status page.
///
/// The property under test is that every answer is ACTIONABLE: a 200 tells an operator what
/// limits the process is really running with, and every 503 names the one thing that is wrong.
/// The failure this guards against is the one readiness endpoints usually have — a single
/// undifferentiated "not ready" that is true of a bridge waiting for its container to start, of
/// a bridge on its way out, and of a bridge whose authentication can never admit anybody, three
/// situations whose correct responses are wait, wait, and page someone.
/// </summary>
public sealed class ReadinessTests
{
    private static async Task<(HttpStatusCode Status, JsonElement Body)> ReadyzAsync(BridgeHost host)
    {
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/readyz");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
        return (response.StatusCode, body);
    }

    private static string? Str(JsonElement body, string key) =>
        body.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [Fact]
    public async Task Healthz_stays_pure_liveness_and_says_nothing_about_readiness()
    {
        // Deliberately asserted alongside the readiness cases: the moment /healthz starts
        // consulting the bus, a supervisor restarts a bridge that was only waiting for its
        // container — the classic conflation these two endpoints exist to avoid.
        using var host = BridgeHost.Create();
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.False(body.TryGetProperty("fdc3Agents", out _));
    }

    [Fact]
    public async Task A_healthy_bridge_reports_ready_with_the_limits_it_is_actually_running()
    {
        // Non-default values, because the claim is "what this PROCESS is running", not "what the
        // options record defaults to" — a report built from defaults would pass a test that used
        // them and mislead every operator who had overridden anything.
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:MaxInFlightRequestsPerAgent"] = "7",
            ["Fdc3:MaxRequestsPerSecondPerAgent"] = "11",
            ["Bridge:DefaultSamplingMaxTokens"] = "512",
        });

        var (status, body) = await ReadyzAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ready", Str(body, "status"));
        Assert.False(body.TryGetProperty("reason", out _));

        // Host-owned keys.
        Assert.Equal("wshub", Str(body, "transport"));
        Assert.Equal(15_000, body.GetProperty("limits").GetProperty("webSocketKeepAliveMs").GetInt32());
        // A licence key is reported as a fact about configuration, never as a value.
        Assert.True(body.GetProperty("limits").TryGetProperty("openFinLicenseKeyConfigured", out var licence));
        Assert.True(licence.ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.DoesNotContain("mcp-demo-dev-license", body.ToString(), StringComparison.Ordinal);

        // Surface-owned keys, with the overrides showing through.
        Assert.Equal(7, body.GetProperty("fdc3Limits").GetProperty("maxInFlightRequestsPerAgent").GetInt32());
        Assert.Equal(11, body.GetProperty("fdc3Limits").GetProperty("maxRequestsPerSecondPerAgent").GetInt32());
        Assert.Equal(512, body.GetProperty("mcpLimits").GetProperty("defaultSamplingMaxTokens").GetInt32());
        Assert.Equal(100, body.GetProperty("mcpLimits").GetProperty("maxCompletionValues (spec-fixed)").GetInt32());

        // docs/FDC3-WIRE-SPEC.md tells a client that `fdc3Limits` reports EVERY bound and timeout
        // in its limits table. That is a promise about a set, so it is asserted as one: a bound
        // added to the options without being surfaced here makes the published spec wrong, and
        // nothing else in this suite would notice. (`sweepIntervalMs` was exactly that, found by
        // checking the doc against a live body rather than by any test.)
        var limits = body.GetProperty("fdc3Limits");
        foreach (var bound in new[]
        {
            "maxFrameBytes", "outboundQueueDepth", "maxInFlightRequestsPerAgent",
            "maxRequestsPerSecondPerAgent", "handshakeTimeoutMs", "agentTtlMs",
            "degradedGraceMs", "sweepIntervalMs", "peerRequestTimeoutMs", "forwardRaiseTimeoutMs",
            "drainTimeoutMs",
        })
        {
            Assert.True(limits.TryGetProperty(bound, out _), $"`fdc3Limits` is missing `{bound}`, which FDC3-WIRE-SPEC §6 documents");
        }
    }

    [Fact]
    public async Task A_degraded_agent_is_reported_but_does_not_make_the_bridge_not_ready()
    {
        // Degraded-but-serving is a real state and it is READY. Gating on it would flap the whole
        // process out of rotation every time one peer had a slow second — a worse outcome than
        // the condition being reported. The state still appears in the body, because "one of
        // three is degraded" is exactly what an operator came here to find out.
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:OutboundQueueDepth"] = "1",
        });

        await using var wedged = await host.OpenAsync("wedged", AgentBehaviour.Wedged);
        await wedged.SendAsync(FakeAgent.HandshakeFrame("wedged"));
        await BridgeHost.WaitUntilAsync(
            () => host.Agents.Connected.Any(a => a.Name == "wedged"),
            "the wedged agent to be named");

        var (status, body) = await ReadyzAsync(host);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ready", Str(body, "status"));
        Assert.Contains(body.GetProperty("fdc3Agents").EnumerateArray(), a => a.GetProperty("name").GetString() == "wedged");
    }

    [Fact]
    public async Task A_draining_host_reports_not_ready_and_says_so()
    {
        // Shutdown already begun — the window a rolling restart cares about: the process is on
        // its way out and must stop being handed work while its pipeline still answers.
        // Substituted through IHostDrainSignal rather than driven through the real lifetime,
        // which is exactly why that seam exists: the generic host refuses to have
        // IHostApplicationLifetime replaced, and signalling the real one disposes the service
        // provider before a request can reach the endpoint.
        using var host = BridgeHost.Create(
            overrides: services => services.AddSingleton<IHostDrainSignal>(new DrainingHost()));

        var (status, body) = await ReadyzAsync(host);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("draining", Str(body, "status"));
        Assert.Contains("shutting down", Str(body, "reason")!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bridge_that_is_not_joined_to_its_fabric_reports_not_ready_and_names_the_fabric()
    {
        // The state CLAUDE.md's live-verification recipe tells operators to check here rather than
        // assume: configured for the container's own bus, endpoints up, and nothing behind them.
        using var host = BridgeHost.Create(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Bridge:Transport"] = "openfin", ["Bridge:Topology"] = "kernel", ["Bridge:BusKey"] = "s3cret-key" },
            overrides: services => services.AddSingleton<IBusConnection>(new DisconnectedBus()));

        var (status, body) = await ReadyzAsync(host);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("bus disconnected", Str(body, "status"));
        Assert.Contains("platform-bus", Str(body, "reason")!, StringComparison.Ordinal);
        Assert.Contains("Bridge:BusKey", Str(body, "reason")!, StringComparison.Ordinal);
        // The report is still complete — an operator debugging a 503 needs the configuration more
        // than one reading a 200 does.
        Assert.Equal("openfin", Str(body, "transport"));
        Assert.True(body.TryGetProperty("fdc3Limits", out _));
        // Whether a key is configured, never the key.
        Assert.True(body.GetProperty("limits").GetProperty("busKeyConfigured").GetBoolean());
        Assert.DoesNotContain("s3cret-key", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_container_transport_without_a_bus_key_fails_at_startup()
    {
        // ValidateOnStart: the misconfiguration is a process that will not start, naming the
        // option, rather than a bridge that runs and is refused by the hub on every reconnect.
        using var host = BridgeHost.Create(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Bridge:Transport"] = "openfin" },
            overrides: services => services.AddSingleton<IBusConnection>(new DisconnectedBus()));

        var ex = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains("Bridge:BusKey", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_container_transport_in_the_app_direct_topology_fails_at_startup()
    {
        // The container bus is the kernel window's hub, so an app-direct bridge on it would have
        // nothing to be app-direct with. Refused before anything starts, naming both options.
        using var host = BridgeHost.Create(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Bridge:Transport"] = "openfin",
                ["Bridge:Topology"] = "app-direct",
                ["Bridge:BusKey"] = "issued-key",
            },
            overrides: services => services.AddSingleton<IBusConnection>(new DisconnectedBus()));

        var ex = Assert.ThrowsAny<Exception>(() => host.CreateClient());
        Assert.Contains("Bridge:Topology=kernel", ex.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The development hub is a fabric of its own, and it accepts any local WebSocket client with
    /// no Origin check. On the container's fabric nothing should ever join it, and the bridge is
    /// not on it either, so an endpoint left mapped there is attack surface with no user.
    /// </summary>
    [Theory]
    [InlineData("wshub", HttpStatusCode.BadRequest)] // mapped: a plain GET is refused as "expected a websocket upgrade"
    [InlineData("openfin", HttpStatusCode.NotFound)]  // not mapped at all
    public async Task The_development_hub_endpoint_exists_only_with_the_development_transport(string transport, HttpStatusCode expected)
    {
        using var host = BridgeHost.Create(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Bridge:Transport"] = transport, ["Bridge:Topology"] = "kernel", ["Bridge:BusKey"] = "issued-key" },
            overrides: transport == "openfin" ? services => services.AddSingleton<IBusConnection>(new DisconnectedBus()) : null);

        using var client = host.CreateClient();
        var response = await client.GetAsync("/bus");

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Auth_demanded_with_no_verifier_is_a_surface_verdict_not_a_healthy_bridge()
    {
        // The configuration that looks secure and is not: the endpoint is mapped, sockets are
        // accepted, `hello` advertises authRequired — and DevOpenAgentAuthenticator fails closed,
        // so every handshake is refused. Every other signal about this bridge looks fine, which
        // is precisely why the readiness verdict has to come from the surface that knows.
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:AuthRequired"] = "true",
        });

        var (status, body) = await ReadyzAsync(host);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("surface not ready", Str(body, "status"));
        // The WHOLE reason, not a substring: the host owns the "<surface>: " prefix and the
        // surface owns the condition, so a surface that also named itself would read
        // "fdc3: fdc3 requires…" on the wire and every looser assertion would still pass.
        Assert.Equal(
            "fdc3: requires authentication but no verifier is configured — every agent handshake will be refused",
            Str(body, "reason"));
    }

    /// <summary>A host that has already begun shutting down.</summary>
    private sealed class DrainingHost : IHostDrainSignal
    {
        public bool IsDraining => true;
    }

    /// <summary>
    /// A bus seat that never connects. The only service this suite substitutes: a real
    /// never-joining transport means a real OpenFin runtime, which TestServer cannot arrange and
    /// a unit run must not require.
    /// </summary>
    private sealed class DisconnectedBus : IBusConnection
    {
        public Participant Identity { get; } = new("mcp-bridge", "test");
        public bool IsConnected => false;
        public event Action<bool>? Connected { add { } remove { } }
        public Task StartAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
        public IDisposable Subscribe(string topic, Func<Envelope, ValueTask> handler) => new Noop();
        public IDisposable HandleRequests(string topic, Func<Envelope, CancellationToken, ValueTask<object?>> handler) => new Noop();
        public void Publish(string topic, object? payload) { }
        public Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, CancellationToken ct) =>
            RequestAsync(topic, payload, timeout, null, ct);
        public Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, Action<JsonElement>? onProgress, CancellationToken ct) =>
            Task.FromException<JsonElement>(new InvalidOperationException("bus disconnected"));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }
}
