using System.Text.Json;

namespace Fdc3.Core.Protocol;

/// <summary>
/// Step 5 of the Bridge Connection Protocol: "Synchronize the Bridge's Channel State".
///
/// This is a pure data merge, and it lives here — rather than waiting for the batch that
/// implements channel messaging — because it is *part of the connection*, not part of
/// broadcast. An agent's <c>handshake</c> is required to carry <c>channelsState</c>, and the
/// <c>connectedAgentsUpdate</c> that answers it is required to carry the merged result; a
/// connection layer that dropped it on the floor would be a connection layer that does not
/// connect. Nothing in this file knows what a channel *does*.
///
/// The rule, quoted from agent-bridging/spec.md step 5, is "merge state, with existing state
/// taking precedence": for a channel the bridge already knows, only previously unseen context
/// *types* are added, and they are appended — "add to end of array to avoid setting most
/// recent context type at the beginning". A joining agent may contribute types nobody had; it
/// may never reorder what the desktop already considers current.
/// </summary>
public static class ChannelsState
{
    /// <summary>The state of every channel the bridge currently knows: channel id → contexts, most recent first.</summary>
    public sealed class Snapshot
    {
        private readonly Dictionary<string, List<JsonElement>> _channels = new(StringComparer.Ordinal);

        public bool IsEmpty => _channels.Count == 0;

        /// <summary>
        /// Merge one agent's declared state in, per the spec's algorithm. Contexts are cloned
        /// out of the incoming <see cref="JsonDocument"/> because that document dies with the
        /// frame that carried it, and this snapshot outlives every frame.
        /// </summary>
        public void Merge(IReadOnlyDictionary<string, IReadOnlyList<JsonElement>> incoming)
        {
            foreach (var (channelId, contexts) in incoming)
            {
                if (!_channels.TryGetValue(channelId, out var current))
                {
                    // "unknown channels: just adopt its state"
                    _channels[channelId] = contexts.Select(c => c.Clone()).ToList();
                    continue;
                }

                foreach (var context in contexts)
                {
                    // "only add previously unknown context types to the state"
                    var type = ContextType(context);
                    if (type is null || current.Any(existing => ContextType(existing) == type)) continue;
                    current.Add(context.Clone());
                }
            }
        }

        public IReadOnlyDictionary<string, IReadOnlyList<JsonElement>> ToPayload() =>
            _channels.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<JsonElement>)kv.Value, StringComparer.Ordinal);

        /// <summary>
        /// Step 7: "if the last agent disconnects the bridge SHOULD discard its internal
        /// `channelState`". Held state with no agents to hold it for is stale by construction —
        /// the next agent to connect would be told to adopt contexts from a desktop session
        /// that ended.
        /// </summary>
        public void Discard() => _channels.Clear();
    }

    /// <summary>
    /// The discriminating field of every FDC3 context object (<c>context/context.schema.json</c>
    /// requires <c>type</c>). Null for anything that is not a context-shaped object, which the
    /// merge then declines to adopt rather than guessing.
    /// </summary>
    private static string? ContextType(JsonElement context) =>
        context.ValueKind == JsonValueKind.Object
        && context.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
            ? type.GetString()
            : null;
}
