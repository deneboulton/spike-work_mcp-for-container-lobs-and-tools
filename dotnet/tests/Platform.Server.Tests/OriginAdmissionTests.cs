using System.Net;
using System.Text.Json;
using Fdc3.Core.Connection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Platform.Server.Tests;

/// <summary>
/// Origin admission on <c>/fdc3</c>, driven through the assembled host.
///
/// <para>Why this belongs in the server suite and not only beside <c>OriginPolicy</c>'s unit
/// tests: the rule is a pure function, but the CONSEQUENCE under test is that a refusal happens
/// before the WebSocket upgrade. A unit test cannot tell the difference between refusing at the
/// handshake and refusing after accepting the socket, and only one of those gives a browser a
/// status code it can read.</para>
/// </summary>
public sealed class OriginAdmissionTests
{
    private const string Portal = "https://portal.example.com";

    private static Dictionary<string, string?> AllowingPortal() => new(StringComparer.Ordinal)
    {
        // Configuration binds an array from indexed keys; this is the same shape appsettings.json
        // produces, so the test exercises the real binding path rather than a service override.
        ["Fdc3:AllowedOrigins:0"] = Portal,
    };

    /// <summary>
    /// Open <c>/fdc3</c> with an explicit <c>Origin</c> header, or none at all when
    /// <paramref name="origin"/> is null — the distinction the whole feature turns on.
    /// </summary>
    private static async Task<Exception?> TryConnectAsync(BridgeHost host, string? origin)
    {
        var client = host.Server.CreateWebSocketClient();
        if (origin is not null)
        {
            client.ConfigureRequest = request => request.Headers.Origin = origin;
        }

        try
        {
            using var socket = await client.ConnectAsync(new Uri(host.Server.BaseAddress, "/fdc3"), CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Fact]
    public async Task A_native_agent_sending_no_origin_connects_even_under_a_configured_allowlist()
    {
        // THE HEADLINE GUARANTEE. Turning the allowlist on is a browser-scoping decision and must
        // cost a local desk nothing: native Desktop Agents open raw sockets and send no Origin.
        // If this ever fails, enabling the option silently disconnects every native agent.
        using var host = BridgeHost.Create(AllowingPortal());

        Assert.Null(await TryConnectAsync(host, origin: null));
    }

    [Fact]
    public async Task An_allowed_browser_origin_connects()
    {
        using var host = BridgeHost.Create(AllowingPortal());

        Assert.Null(await TryConnectAsync(host, Portal));
    }

    [Fact]
    public async Task A_browser_origin_outside_the_allowlist_is_refused_before_the_upgrade()
    {
        using var host = BridgeHost.Create(AllowingPortal());

        var failure = await TryConnectAsync(host, "https://example.com");

        // Refused at the HTTP handshake, so the status is visible to the caller. Asserting on the
        // code rather than the exception type: what matters to a browser is that it got a 403 and
        // not an opaque socket close, and the client's wrapper type is an implementation detail.
        Assert.NotNull(failure);
        Assert.Contains("403", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_no_allowlist_configured_a_browser_origin_is_refused_and_a_native_agent_is_not()
    {
        // The shipped default, asserted so that a future change to it is a deliberate act with a
        // failing test attached. Empty admits no browser origin: an allowlist that admits every
        // page until someone configures it protects nothing on the day it matters.
        using var host = BridgeHost.Create();

        var failure = await TryConnectAsync(host, "https://anything.test");
        Assert.NotNull(failure);
        Assert.Contains("403", failure.Message, StringComparison.Ordinal);
        Assert.Null(await TryConnectAsync(host, origin: null));
    }

    /// <summary>
    /// The MCP transport's own rule, on <c>/mcp</c>: "Servers **MUST** validate the <c>Origin</c>
    /// header on all incoming connections to prevent DNS rebinding attacks", and "If the <c>Origin</c>
    /// header is present and invalid, servers **MUST** respond with HTTP 403 Forbidden"
    /// (spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/transports/streamable-http.mdx).
    /// The same policy as <c>/fdc3</c>: a native MCP client sends no Origin and is admitted; a
    /// browser origin must be listed in <c>Bridge:McpAllowedOrigins</c>.
    /// </summary>
    [Theory]
    [InlineData(null, null, false)]
    [InlineData("https://anything.test", null, true)]
    [InlineData("https://host.example.com", "https://host.example.com", false)]
    [InlineData("https://other.example.com", "https://host.example.com", true)]
    public async Task The_mcp_endpoint_refuses_an_unlisted_browser_origin_with_403(string? origin, string? allowed, bool refused)
    {
        var settings = McpHarness.Settings();
        if (allowed is not null) settings["Bridge:McpAllowedOrigins:0"] = allowed;
        using var host = BridgeHost.Create(settings);
        using var client = host.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (origin is not null) request.Headers.Add("Origin", origin);

        using var response = await client.SendAsync(request);

        if (refused) Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        else Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Readyz_reports_the_origin_policy_actually_in_force()
    {
        using var host = BridgeHost.Create(AllowingPortal());
        using var client = host.CreateClient();

        using var response = await client.GetAsync("/readyz");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var origins = body.GetProperty("fdc3Limits").GetProperty("allowedOrigins");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Portal, Assert.Single(origins.EnumerateArray()).GetString());
    }

    [Fact]
    public void The_shipped_configuration_binds_supported_versions_exactly_once()
    {
        // REGRESSION, and it cost a live capture to notice. `Fdc3BridgeOptions` used to carry an
        // in-code default of ["2.2"] while appsettings.json configured the same key, and
        // ConfigurationBinder APPENDS to a pre-populated collection instead of replacing it — so
        // every `hello` this bridge had ever sent advertised ["2.2","2.2"], contradicting the
        // published wire spec. The unit suites all missed it because they construct the record
        // directly and never bind configuration; only the assembled host can catch this class.
        using var host = BridgeHost.Create();

        var options = host.Services.GetRequiredService<Fdc3BridgeOptions>();

        Assert.Equal(["2.2"], options.SupportedFdc3Versions);
    }

    [Fact]
    public void Configuring_a_version_replaces_the_default_rather_than_adding_to_it()
    {
        // The sharper half of the same bug: with an in-code default present, an operator who
        // configured ["2.1"] got ["2.2","2.1"] — a value they never asked for, could not remove,
        // and would have advertised to every connecting agent.
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:SupportedFdc3Versions:0"] = "2.1",
        });

        var options = host.Services.GetRequiredService<Fdc3BridgeOptions>();

        Assert.Equal(["2.1"], options.SupportedFdc3Versions);
    }
}
