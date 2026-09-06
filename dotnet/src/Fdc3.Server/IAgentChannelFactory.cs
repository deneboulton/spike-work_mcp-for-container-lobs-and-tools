using System.Net.WebSockets;
using Fdc3.Core.Connection;

namespace Fdc3.Server;

/// <summary>
/// How an accepted WebSocket becomes the <see cref="IAgentChannel"/> a session writes to. A seam
/// because the transport's behaviour under a peer that stops reading is exactly the thing the
/// connection layer's bulkheads exist for, and the one thing an in-process test host cannot
/// reproduce: TestServer's socket pair has an unbounded receive buffer, so a client that never
/// reads applies no backpressure and the server-side pump never parks. A factory lets the
/// assembled-host suite wrap the real channel in one that does park, and prove the outbound
/// bound as a deterministic fact rather than as a race the producer usually wins.
///
/// <para>Composition root registers the real one; nothing in production composes a second.</para>
/// </summary>
public interface IAgentChannelFactory
{
    IAgentChannel Create(WebSocket socket);
}

/// <summary>The production factory: one <see cref="WebSocketAgentChannel"/> per socket, nothing more.</summary>
public sealed class WebSocketAgentChannelFactory : IAgentChannelFactory
{
    public IAgentChannel Create(WebSocket socket) => new WebSocketAgentChannel(socket);
}
