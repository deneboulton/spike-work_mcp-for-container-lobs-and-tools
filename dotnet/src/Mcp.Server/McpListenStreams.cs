using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Platform.Core.Bridge;
using Platform.Core.Protocol;

namespace Mcp.Server;

// ============================================================================
// [MCP 2026-07-28] subscriptions/listen — the modern era's only server→client channel.
//
// TWO REVISIONS, TWO DELIVERY MODELS. A 2025-11-25 client holds a session, and a session
// is a channel the server may write to whenever it likes: `resources/subscribe` records
// interest, and `notifications/resources/updated` and the `*/list_changed` family are
// pushed down that channel unsolicited (BridgeNotifier over McpSessionRegistry). The
// 2026-07-28 revision removed the session, and with it every unsolicited message: "Remove
// protocol-level sessions and the `Mcp-Session-Id` header" (changelog.mdx, SEP-2567). What
// replaced them is a request the CLIENT holds open — "`subscriptions/listen` opens a
// long-lived notification stream from the server to the client… It replaces the former
// `resources/subscribe` RPC and the HTTP GET endpoint" (basic/patterns/subscriptions.mdx).
// The subscription is therefore the request itself: it starts when the POST arrives,
// carries exactly the kinds the client asked for, and ends when either side closes it.
//
// WHY THE BRIDGE OWNS THE STREAM RATHER THAN THE SDK. The SDK ships a built-in listen
// handler, but it grants nothing this bridge can deliver: its resource subscriptions are
// an unimplemented TODO in 2.3.0, its list-change fan-out is keyed to the per-request
// server instance that only a custom handler can reach, and — measured by the conformance
// suite — it drops the `listChanged` capability flags for a modern client altogether, so a
// client would never be told the stream exists. `WithSubscriptionsListenHandler` is a full
// replacement ("the handler is solely responsible for the entire lifetime of the stream"),
// which is the honest shape here: the demand-driven producer lifecycle that makes a
// subscription mean something to a desk lives in ResourceCoordinator, and only a handler
// that calls it can tell the desk a listener arrived.
//
// WHAT DID NOT CHANGE, deliberately. The coordinator's subscriber set is one set, keyed by
// an opaque subscriber key that is a session id for the legacy era and a stream key here.
// The desk sees one audience — 0→1 starts its producer, →0 stops it — whichever revisions
// the listeners speak, because a producer's lifecycle is about whether anyone is listening,
// not about how they said so.
// ============================================================================

/// <summary>One open <c>subscriptions/listen</c> stream: who to send to, what they asked for, and when it is safe to start.</summary>
public sealed class McpListenStream
{
    /// <summary>The coordinator's subscriber key for this stream — unique per stream, never the request id, which two clients may reuse.</summary>
    public required string Key { get; init; }

    /// <summary>The JSON-RPC id of the listen request: by the spec, the subscription id every frame carries.</summary>
    public required RequestId Id { get; init; }

    /// <summary>The per-request server whose response stream is the subscription.</summary>
    public required McpServer Server { get; init; }

    /// <summary>The filter the bridge agreed to honour — the ack's contents and the fan-out's gate.</summary>
    public required SubscriptionsListenNotifications Granted { get; init; }

    /// <summary>
    /// Completed once the acknowledgement has been written. Every other send awaits it, which is
    /// how "the server MUST NOT send any notification on the subscription before it" is kept
    /// even when a resource update races the handler between subscribing and acknowledging.
    /// </summary>
    public TaskCompletionSource Acknowledged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The API key id the stream was opened under, or null with keys off.</summary>
    public string? ApiKeyId { get; init; }

    /// <summary>
    /// Completed to end the stream from the server side: the client closed it, the host is
    /// stopping, or the stream's key was revoked. The handler holds the request open until then.
    /// </summary>
    public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The subscription id as JSON — a request id is a string or a number, and the tag must echo whichever it was.</summary>
    public JsonNode? SubscriptionIdNode => Id.Id switch
    {
        string text => JsonValue.Create(text),
        long number => JsonValue.Create(number),
        _ => null,
    };
}

/// <summary>
/// The active listen streams, and the one way to send on them. Beside <see cref="McpSessionRegistry"/>
/// as <see cref="BridgeNotifier"/>'s second audience: sessions receive unsolicited notifications,
/// streams receive only the kinds they were granted, each tagged with its subscription id —
/// "All notifications delivered on the stream carry `io.modelcontextprotocol/subscriptionId` in
/// `_meta`, identifying the `subscriptions/listen` request that opened the stream."
/// </summary>
public sealed class McpListenStreams
{
    private readonly ConcurrentDictionary<string, McpListenStream> _streams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _revokedKeys = new(StringComparer.Ordinal);

    public int Count => _streams.Count;

    public void Add(McpListenStream stream)
    {
        _streams[stream.Key] = stream;
        // A stream authenticated a moment before its key was revoked and registered a moment after:
        // ended on arrival rather than slipping past the revocation.
        if (stream.ApiKeyId is { } keyId && _revokedKeys.ContainsKey(keyId)) stream.Ended.TrySetResult();
    }

    /// <summary>
    /// [MCP 2026-07-28 keys] The key was revoked: every stream opened under it is ended now. It
    /// leaves this set at once, so the notifier cannot send on it again, and its handler answers the
    /// listen request with the tagged empty result — the same graceful closure as a host shutdown,
    /// which is the spec's shape for the server ending a stream. Its handler's exit releases the
    /// demand it held. Returns how many streams were ended.
    /// </summary>
    public int CloseKey(string keyId)
    {
        _revokedKeys[keyId] = 0;
        var closed = 0;
        foreach (var (key, stream) in _streams)
        {
            if (stream.ApiKeyId != keyId || !_streams.TryRemove(key, out _)) continue;
            closed++;
            stream.Ended.TrySetResult();
        }
        return closed;
    }

    public void Remove(string key) => _streams.TryRemove(key, out _);

    public McpListenStream? Find(string key) => _streams.GetValueOrDefault(key);

    public IReadOnlyCollection<McpListenStream> All() => [.. _streams.Values];

    /// <summary>
    /// Send one notification on a stream, tagged with its subscription id, after its acknowledgement.
    /// The frame goes "through the request's server… which routes them over the request's own
    /// response stream" (SDK), so the per-request server instance is the address.
    /// </summary>
    public static async Task SendAsync(McpListenStream stream, string method, JsonObject? parameters, CancellationToken ct)
    {
        await stream.Acknowledged.Task.WaitAsync(ct).ConfigureAwait(false);
        await stream.Server.SendMessageAsync(new JsonRpcNotification
        {
            Method = method,
            Params = Tagged(stream, parameters),
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Stamp <c>_meta[io.modelcontextprotocol/subscriptionId]</c> onto a params object (creating one when there are no params).</summary>
    public static JsonObject Tagged(McpListenStream stream, JsonObject? parameters)
    {
        parameters ??= new JsonObject();
        if (parameters["_meta"] is not JsonObject meta)
        {
            meta = new JsonObject();
            parameters["_meta"] = meta;
        }
        meta[MetaKeys.SubscriptionId] = stream.SubscriptionIdNode;
        return parameters;
    }
}

/// <summary>
/// The <c>subscriptions/listen</c> handler: grant, subscribe, acknowledge, hold, release.
/// Constructed once per request by the SDK's delegate; everything it needs comes from the
/// request's services so the composition root stays a one-line registration.
/// </summary>
internal static class McpListenHandler
{
    public static async ValueTask<EmptyResult> HandleAsync(RequestContext<SubscriptionsListenRequestParams> request, CancellationToken ct)
    {
        var services = request.Services!;
        var streams = services.GetRequiredService<McpListenStreams>();
        var coordinator = services.GetRequiredService<IResourceCoordinator>();
        var log = services.GetRequiredService<ILogger<McpListenStreams>>();
        var lifetime = services.GetRequiredService<IHostApplicationLifetime>();
        var requested = request.Params?.Notifications ?? new SubscriptionsListenNotifications();

        // The key is minted here, not derived from the request id: "Each subscription is
        // identified by the JSON-RPC request ID of its `subscriptions/listen` request" is a
        // per-client fact, and two clients may both open their first stream as id 1.
        var key = $"listen:{Guid.NewGuid():N}";

        // Grant only what this bridge has a source for. Prompts are asked for by filters that
        // request everything, and this server has none to change: "Notification types the
        // server does not support are omitted."
        var granted = new SubscriptionsListenNotifications
        {
            ToolsListChanged = requested.ToolsListChanged == true ? true : null,
            ResourcesListChanged = requested.ResourcesListChanged == true ? true : null,
        };

        var stream = new McpListenStream
        {
            Key = key,
            Id = request.JsonRpcRequest.Id,
            Server = request.Server,
            Granted = granted,
            ApiKeyId = McpApiKeyDefaults.KeyIdOf(request.User),
        };

        // Registered BEFORE subscribing, so an update that lands between the two finds the
        // stream and parks on its acknowledgement gate rather than being dropped as unknown.
        streams.Add(stream);
        try
        {
            // A resource nobody provides is left out of the grant rather than failing the whole
            // stream: the client asked for a set and is told which of it the bridge honours, and
            // the honoured half is a real subscription — the desk learns it has a listener now.
            var honoured = new List<string>();
            foreach (var uri in requested.ResourceSubscriptions ?? [])
            {
                try
                {
                    coordinator.Subscribe(uri, key);
                    honoured.Add(uri);
                }
                catch (PlatformBusException ex)
                {
                    log.LogInformation("listen stream {Stream} asked for {Uri}, which is not subscribable: {Code}", key[..15], uri, ex.Code);
                }
            }
            if (honoured.Count > 0) granted.ResourceSubscriptions = honoured;

            // "The server MUST send `notifications/subscriptions/acknowledged` as the first
            // message carrying the subscription's ID in `_meta`". Written directly rather than
            // through SendAsync, which would wait for the very gate this is about to open.
            await request.Server.SendMessageAsync(new JsonRpcNotification
            {
                Method = NotificationMethods.SubscriptionsAcknowledgedNotification,
                Params = McpListenStreams.Tagged(stream, new JsonObject
                {
                    ["notifications"] = JsonSerializerHelper.ToNode(granted),
                }),
            }, ct).ConfigureAwait(false);
            stream.Acknowledged.TrySetResult();
            log.LogInformation("listen stream {Stream} open: tools={Tools} resources={Resources} uris={Uris}",
                key[..15], granted.ToolsListChanged == true, granted.ResourcesListChanged == true, honoured.Count);

            // Hold the request open until the client closes the stream or this host goes down.
            // The client's close arrives as cancellation ("close the SSE stream (HTTP)"); the
            // host's shutdown arrives through the application lifetime, and is the one case the
            // spec asks us to answer: "it SHOULD respond to the original `subscriptions/listen`
            // request with an empty result before closing the stream". A revoked key ends it the
            // same way (McpListenStreams.CloseKey completes the same source).
            var ended = stream.Ended;
            using var onClientClosed = ct.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), ended);
            using var onHostStopping = lifetime.ApplicationStopping.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), ended);
            await ended.Task.ConfigureAwait(false);
        }
        finally
        {
            // →0 for every resource this stream held: a listener that vanished is the normal end
            // of an agent's stream, and it never sends an unsubscribe.
            streams.Remove(key);
            coordinator.DropSubscriber(key);
            // A send that was parked on the acknowledgement gate (an update that raced a stream
            // whose ack never got written) must not wait forever for an ack that is now never
            // coming; cancelling the gate turns it into the notifier's ordinary "dead client"
            // warning. A no-op on the normal path, where the ack already opened the gate.
            stream.Acknowledged.TrySetCanceled();
            log.LogInformation("listen stream {Stream} closed", key[..15]);
        }

        // The graceful-closure response, tagged like every other frame: "Like every other
        // message on the stream, the response carries `io.modelcontextprotocol/subscriptionId`".
        // On a client-initiated close the SDK has nobody to write this to, and drops it.
        return new EmptyResult { Meta = new JsonObject { [MetaKeys.SubscriptionId] = stream.SubscriptionIdNode } };
    }
}

/// <summary>Serialises SDK protocol records to <see cref="JsonNode"/> with the SDK's own options, so the wire shape is the SDK's, not ours.</summary>
internal static class JsonSerializerHelper
{
    public static JsonNode? ToNode<T>(T value) =>
        System.Text.Json.JsonSerializer.SerializeToNode(value, ModelContextProtocol.McpJsonUtilities.DefaultOptions);
}
