using System.Collections.Concurrent;
using McpBridge.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace McpBridge.Core.Bus;

/// <summary>
/// A member of the dev-mode bus hub — one WebSocket client, or the bridge's own
/// in-process transport.
/// </summary>
public interface IHubMember
{
    Guid MemberId { get; }
    ValueTask DeliverAsync(WsFrame frame, CancellationToken ct);
}

/// <summary>
/// Dev-mode message fabric: routes envelopes between members by topic subscription,
/// excluding the sender (no loopback — the same rule as every other transport).
/// The WebSocket endpoint in McpBridge.Server adapts sockets to members; the bridge
/// itself participates through <see cref="LocalHubTransport"/>.
/// </summary>
public sealed class BusHub(ILogger<BusHub> log)
{
    private sealed class Member(IHubMember sink)
    {
        public IHubMember Sink { get; } = sink;
        public HashSet<string> Topics { get; } = [];
        public readonly Lock Gate = new();
    }

    private readonly ConcurrentDictionary<Guid, Member> _members = new();

    public int MemberCount => _members.Count;

    public void Attach(IHubMember member)
    {
        _members[member.MemberId] = new Member(member);
        log.LogInformation("hub member attached ({MemberId}); {Count} member(s)", member.MemberId, _members.Count);
    }

    public void Detach(Guid memberId)
    {
        if (_members.TryRemove(memberId, out _))
        {
            log.LogInformation("hub member detached ({MemberId}); {Count} member(s)", memberId, _members.Count);
        }
    }

    public async ValueTask HandleFrameAsync(Guid fromMemberId, WsFrame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case WsFrameTypes.Sub when frame.Topics is not null:
                MutateTopics(fromMemberId, frame.Topics, add: true);
                break;
            case WsFrameTypes.Unsub when frame.Topics is not null:
                MutateTopics(fromMemberId, frame.Topics, add: false);
                break;
            case WsFrameTypes.Env when frame.Envelope is not null:
                await RouteAsync(frame.Envelope, fromMemberId, ct).ConfigureAwait(false);
                break;
            case WsFrameTypes.Ping:
                if (_members.TryGetValue(fromMemberId, out var member))
                {
                    await SafeDeliverAsync(member, new WsFrame { Type = WsFrameTypes.Pong, Ts = frame.Ts }, ct).ConfigureAwait(false);
                }
                break;
            case WsFrameTypes.Pong:
                break;
            default:
                log.LogWarning("dropping malformed hub frame of type {Type} from {MemberId}", frame.Type, fromMemberId);
                break;
        }
    }

    private void MutateTopics(Guid memberId, List<string> topics, bool add)
    {
        if (!_members.TryGetValue(memberId, out var member)) return;
        lock (member.Gate)
        {
            foreach (var topic in topics)
            {
                if (add) member.Topics.Add(topic);
                else member.Topics.Remove(topic);
            }
        }
    }

    private async ValueTask RouteAsync(Envelope envelope, Guid fromMemberId, CancellationToken ct)
    {
        var frame = new WsFrame { Type = WsFrameTypes.Env, Envelope = envelope };
        foreach (var (id, member) in _members)
        {
            if (id == fromMemberId) continue;
            bool subscribed;
            lock (member.Gate)
            {
                subscribed = member.Topics.Contains(envelope.Topic);
            }
            if (!subscribed) continue;
            await SafeDeliverAsync(member, frame, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask SafeDeliverAsync(Member member, WsFrame frame, CancellationToken ct)
    {
        try
        {
            await member.Sink.DeliverAsync(frame, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // A dying socket must never break routing for everyone else.
            log.LogWarning("delivery to member {MemberId} failed ({Error}); detaching", member.Sink.MemberId, ex.Message);
            Detach(member.Sink.MemberId);
        }
    }
}

/// <summary>
/// The bridge's own seat on the dev hub: an in-process transport that is always
/// "connected" while the hub exists.
/// </summary>
public sealed class LocalHubTransport(BusHub hub) : IBusTransport, IHubMember
{
    private IBusTransportSession? _session;

    public string Name => "local-hub";
    public Guid MemberId { get; } = Guid.NewGuid();

    public Task ConnectAsync(IBusTransportSession session, CancellationToken ct)
    {
        _session = session;
        hub.Attach(this);
        return Task.CompletedTask;
    }

    public Task SubscribeAsync(string topic, CancellationToken ct) =>
        hub.HandleFrameAsync(MemberId, new WsFrame { Type = WsFrameTypes.Sub, Topics = [topic] }, ct).AsTask();

    public Task UnsubscribeAsync(string topic, CancellationToken ct) =>
        hub.HandleFrameAsync(MemberId, new WsFrame { Type = WsFrameTypes.Unsub, Topics = [topic] }, ct).AsTask();

    public Task SendAsync(Envelope envelope, CancellationToken ct) =>
        hub.HandleFrameAsync(MemberId, new WsFrame { Type = WsFrameTypes.Env, Envelope = envelope }, ct).AsTask();

    public Task CloseAsync()
    {
        hub.Detach(MemberId);
        return Task.CompletedTask;
    }

    ValueTask IHubMember.DeliverAsync(WsFrame frame, CancellationToken ct)
    {
        if (frame.Type == WsFrameTypes.Env && frame.Envelope is not null)
        {
            _session?.OnEnvelope(frame.Envelope);
        }
        return ValueTask.CompletedTask;
    }
}
