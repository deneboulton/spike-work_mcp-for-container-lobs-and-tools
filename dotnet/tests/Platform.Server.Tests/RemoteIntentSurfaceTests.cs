using System.Text.Json;
using Fdc3.Core.Protocol;
using Platform.Core.Protocol;

namespace Platform.Server.Tests;

/// <summary>
/// The container's remote-intent topic, as the provider's broker meets it. The broker asks whenever
/// it is installed — in the container topology, and beside an app-direct bridge too — and waits on
/// its own deadlines for an answer, so the topic is answered in every topology and with the
/// bridging surface on or off: silence would cost every container discovery that wait. Who may ask
/// is the rule that matters, and it is the provider only.
/// </summary>
public sealed class RemoteIntentSurfaceTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(750);

    [Theory]
    [InlineData("kernel", "true")]
    [InlineData("kernel", "false")]
    [InlineData("app-direct", "true")]
    public async Task The_provider_is_answered_in_every_topology_and_with_bridging_on_or_off(string topology, string fdc3Enabled)
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Bridge:Topology"] = topology,
            ["Fdc3:Enabled"] = fdc3Enabled,
        });
        _ = host.Server;
        await using var provider = await FakeApp.ConnectAsync(host, "platform-kernel");

        var reply = await AskUntilAnsweredAsync(provider);

        // No agents are connected, so the honest answer is an empty one, given at once.
        Assert.Equal(0, reply.GetProperty("appIntent").GetProperty("apps").GetArrayLength());
    }

    [Fact]
    public async Task Anyone_but_the_provider_is_refused_unauthorized()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal) { ["Bridge:Topology"] = "kernel" });
        _ = host.Server;
        await using var provider = await FakeApp.ConnectAsync(host, "platform-kernel");
        await AskUntilAnsweredAsync(provider); // the bridge's seat is attached
        await using var stranger = await FakeApp.ConnectAsync(host, "some-desk");

        var refusal = await Assert.ThrowsAsync<PlatformBusException>(() =>
            stranger.RequestAsync(Fdc3RemoteTopics.Remote, new RemoteFindIntentRequest { Intent = "ViewChart" }, Short));

        Assert.Equal(ErrorCodes.Unauthorized, refusal.Code);
    }

    /// <summary>
    /// The bridge's own seat attaches during host start, so the first ask can race it; an answer at
    /// all is the fact under test, and a refusal would surface at once rather than be retried.
    /// </summary>
    private static async Task<JsonElement> AskUntilAnsweredAsync(FakeApp provider)
    {
        JsonElement? reply = null;
        await BridgeHost.WaitUntilAsync(() =>
        {
            try
            {
                reply = provider.RequestAsync(Fdc3RemoteTopics.Remote, new RemoteFindIntentRequest { Intent = "ViewChart" }, Short)
                    .GetAwaiter().GetResult();
                return true;
            }
            catch (PlatformBusException ex) when (ex.Code == ErrorCodes.Timeout)
            {
                return false;
            }
        }, "the remote-intent topic answered");
        return reply!.Value;
    }
}
