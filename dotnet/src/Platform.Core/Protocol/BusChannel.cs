using System.Text.RegularExpressions;

namespace Platform.Core.Protocol;

/// <summary>
/// The container bus wire: how a participant talks to the bus hub the platform provider window
/// hosts as the OpenFin Channel <c>platform-bus</c>. Keep in sync with
/// packages/interop/src/protocol/busChannel.ts (golden-JSON parity tests on both sides).
///
/// <para><b>Why a hub.</b> The InterApplicationBus is topic fan-out: anything in the security
/// realm that subscribes to a topic receives it, so a reply inbox or a resource stream was
/// readable by any participant. A Channel is point to point: a client connects to one provider
/// by name, the provider is handed the client's identity by the runtime core, and it can dispatch
/// to one endpoint. So every envelope goes to the provider window, and it delivers per recipient
/// (the policy lives in <c>@platform/kernel</c>, <c>busPolicy.ts</c>).</para>
///
/// <para><b>The shapes.</b> The ACTION NAME is the discriminator (<see cref="BusChannelActions"/>),
/// so none of these records carries a <c>type</c>: the runtime routes a dispatch to the handler
/// registered for its action, and a payload <c>type</c> would be a second discriminator that could
/// disagree with the first.</para>
/// </summary>
public static class BusChannelActions
{
    /// <summary>The channel name the provider creates and every client connects to.</summary>
    public const string ChannelName = "platform-bus";

    /// <summary>client → hub: <see cref="BusTopics"/> to add to this connection's subscriptions.</summary>
    public const string Sub = "sub";

    /// <summary>client → hub: <see cref="BusTopics"/> to remove.</summary>
    public const string Unsub = "unsub";

    /// <summary>client → hub: <see cref="BusSend"/>; hub → client: <see cref="BusDelivery"/>.</summary>
    public const string Env = "env";
}

/// <summary>
/// The connect payload. <c>Key</c> is the platform-issued bus key that gives an OUTSIDE process
/// (this bridge) the bridge role. An outside process cannot be identified by the runtime — the
/// .NET adapter connects under a uuid the process chose (<c>RuntimeOptions.UUID</c>) — so the
/// platform issues a secret instead. A key that does not match is refused outright.
/// </summary>
public sealed record BusConnectPayload
{
    public string? Key { get; init; }
}

/// <summary><c>sub</c> / <c>unsub</c> payload.</summary>
public sealed record BusTopics
{
    public required IReadOnlyList<string> Topics { get; init; }
}

/// <summary>client → hub <c>env</c>: an envelope to route.</summary>
public sealed record BusSend
{
    public required Envelope Envelope { get; init; }
}

/// <summary>
/// The hub's record of the sending connection: the runtime's <c>(uuid, name)</c> for a window or
/// view, the process's self-chosen uuid for an outside connection. <see cref="EntityType"/> (the
/// runtime's kind of entity) and <see cref="Role"/> (<c>provider</c>, <c>router</c> or
/// <c>bridge</c>, the role the hub gave the connection) are the hub's own classification, optional
/// because a sender record need not carry them. The .NET bridge reads neither; they exist for the
/// kernel, which believes a launched window's name only for the entity type the router created and
/// accepts launch reports only from the router role.
/// </summary>
public sealed record BusSender(string Uuid, string Name)
{
    public string? EntityType { get; init; }
    public string? Role { get; init; }
}

/// <summary>hub → client <c>env</c>: an envelope plus the hub's record of who sent it.</summary>
public sealed record BusDelivery
{
    public required Envelope Envelope { get; init; }
    public required BusSender Sender { get; init; }
}

/// <summary>
/// A hub refusal, recovered from text. A Channel handler's rejection reaches the dispatching
/// client as a message only: the renderer's provider nacks with <c>reason = error.message</c>
/// (<c>renderer-injectables/out/main.js</c>, <c>processServiceMessage</c>), and the .NET adapter
/// surfaces a nack on <c>DispatchAsync</c> as <c>Exception("SendActionAsync exception: " +
/// reason)</c> and on <c>ConnectAsync</c> as a <c>RuntimeApiException</c> whose message is the
/// reason. So the hub writes <c>"&lt;CODE&gt;: &lt;message&gt;"</c> and this finds it wherever an
/// adapter put it — the same rule as <c>decodeBusRefusal</c> in busChannel.ts.
/// </summary>
public static partial class BusRefusal
{
    // Every code the hub can throw: UNAUTHORIZED (policy), PROTOCOL_ERROR (malformed payload) and
    // INTERNAL (the hub faulted). Each answers one message; a code missing here would read as a
    // retryable transport fault and be re-queued for a reconnect that is never coming.
    [GeneratedRegex(@"\b(UNAUTHORIZED|PROTOCOL_ERROR|INTERNAL): ([\s\S]*)$")]
    private static partial Regex Pattern();

    public static string Encode(string code, string message) => $"{code}: {message}";

    public static bool TryDecode(string text, out string code, out string message)
    {
        var match = Pattern().Match(text);
        if (!match.Success)
        {
            code = message = "";
            return false;
        }
        code = match.Groups[1].Value;
        message = match.Groups[2].Value;
        return true;
    }
}
