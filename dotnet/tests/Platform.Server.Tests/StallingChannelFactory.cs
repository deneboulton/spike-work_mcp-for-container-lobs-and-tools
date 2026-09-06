using System.Net.WebSockets;
using Fdc3.Core.Connection;
using Fdc3.Server;

namespace Platform.Server.Tests;

/// <summary>
/// The assembled host's answer to a peer that stops reading. TestServer's socket pair applies no
/// backpressure, so a client that never calls ReceiveAsync leaves the server-side pump free to
/// write forever; this factory wraps the real channel in one whose sends PARK when told to, which
/// is what a wedged TCP peer does to a real socket once its receive window closes. Registered
/// over <see cref="IAgentChannelFactory"/> through the host's service overrides.
///
/// <para>Arm it with <see cref="StallNext"/> immediately before opening the socket that should
/// wedge: tests in a class run sequentially and each host has its own factory, so "the next
/// channel created" is unambiguous.</para>
/// </summary>
internal sealed class StallingChannelFactory : IAgentChannelFactory
{
    private readonly WebSocketAgentChannelFactory _real = new();

    /// <summary>When true, the next channel created parks every send until the session is torn down.</summary>
    public bool StallNext { get; set; }

    public IAgentChannel Create(WebSocket socket)
    {
        var channel = _real.Create(socket);
        if (!StallNext) return channel;
        StallNext = false;
        return new Stalled(channel);
    }

    private sealed class Stalled(IAgentChannel inner) : IAgentChannel
    {
        public bool IsOpen => inner.IsOpen;

        // Honours the session's token: teardown cancels the pump, and the park must let go the
        // same way a real socket's send would on cancellation.
        public async ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken ct) =>
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);

        public ValueTask CloseAsync(AgentCloseReason reason, string description, CancellationToken ct) =>
            inner.CloseAsync(reason, description, ct);
    }
}
