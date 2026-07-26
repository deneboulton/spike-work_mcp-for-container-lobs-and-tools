using System.Text;

namespace Fdc3.Core.Connection;

/// <summary>
/// Agent-name assignment and remote-identity namespacing — the two rules that keep a
/// connected agent from becoming something it is not.
///
/// The first is the spec's, quoted from agent-bridging/spec.md (Bridge Connection Protocol):
///
///   "The bridge is ultimately responsible for assigning each Desktop Agent a name and for
///    routing messages using those names. Desktop Agents MUST accept the name they are
///    assigned by the bridge."
///
/// and, on collisions (step 4):
///
///   "the Desktop Agent Bridge should assign the Desktop Agent the name requested in the
///    `handshake` message, unless another agent is already connected with that name in which
///    case it should generate a new name which MAY be derived from the requested name."
///
/// So a client PROPOSES (<c>requestedName</c>) and the bridge DECIDES (<c>addAgent</c>).
/// Impersonation is not prevented by validating the request; it is prevented by the request
/// not being authoritative in the first place.
///
/// The second rule is ours, and it is the outward face of the container's attested-identity
/// posture: an agent's apps are addressed under a structural prefix applied at the boundary,
/// so no remote appId can ever collide with — let alone impersonate or unregister — a
/// container app. The prefix comes from the plane, never from the claim.
/// </summary>
public static class AgentNames
{
    /// <summary>
    /// Namespace every remote app identity carries. Container appIds are plain
    /// (<c>fx-trader</c>); a remote one cannot be, because this prefix is applied by the
    /// bridge and never parsed off anything a client sent.
    /// </summary>
    public const string RemotePrefix = "ext:";

    /// <summary>Longest assigned name. Bounded because it is used as a dictionary key and logged.</summary>
    public const int MaxNameLength = 64;

    private const string Fallback = "agent";

    /// <summary>
    /// Reduce a requested name to the character set we are willing to route on.
    ///
    /// The spec states no charset or length rule for agent names, so this is a local choice,
    /// made deliberately narrow: names appear in log lines, dictionary keys and — once apps
    /// arrive — qualified identifiers with <c>/</c> and <c>:</c> as structure. Admitting those
    /// characters into a name would make a name capable of forging structure.
    /// </summary>
    public static string Sanitize(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return Fallback;

        var builder = new StringBuilder(MaxNameLength);
        foreach (var c in requested.Trim())
        {
            if (builder.Length == MaxNameLength) break;
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-');
        }

        var sanitized = builder.ToString().Trim('-');
        return sanitized.Length == 0 ? Fallback : sanitized;
    }

    /// <summary>
    /// The bridge's decision. Returns null when the name cannot be granted and the policy is
    /// to refuse — the caller then answers <c>authenticationFailed</c> and closes.
    ///
    /// Note what "taken" includes: the container's own agent name is permanently taken,
    /// because our process is co-hosting the Bridge role and one Desktop Agent role. A remote
    /// agent that asked to be called <c>openfin-container</c> gets <c>openfin-container-2</c>
    /// (or a refusal) — never the container's identity.
    /// </summary>
    public static string? Assign(string? requestedName, Func<string, bool> isTaken, bool deriveOnCollision)
    {
        var candidate = Sanitize(requestedName);
        if (!isTaken(candidate)) return candidate;
        if (!deriveOnCollision) return null;

        // Derived names stay recognisably related to the request — an operator reading
        // `acme-2` in a log can tell which agent asked for `acme`. The suffix is bounded so a
        // client cannot make us search indefinitely by reconnecting under one name.
        for (var n = 2; n <= 99; n++)
        {
            var suffix = $"-{n}";
            var stem = candidate.Length + suffix.Length > MaxNameLength
                ? candidate[..(MaxNameLength - suffix.Length)]
                : candidate;
            var derived = stem + suffix;
            if (!isTaken(derived)) return derived;
        }

        return null;
    }

    /// <summary>
    /// The appId a remote app is known by *inside* the platform — <c>ext:acme/blotter</c>.
    /// The registry and dispatcher never see the three-level FDC3 address; they see one
    /// namespaced appId that no container app can produce.
    /// </summary>
    public static string QualifyRemoteAppId(string agentName, string appId) =>
        $"{RemotePrefix}{agentName}/{appId}";

    /// <summary>
    /// Whether an identifier belongs to the remote namespace. The guard that keeps the
    /// boundary one-way: a registration arriving from inside the container carrying this
    /// prefix is a forgery attempt, not a remote app.
    /// </summary>
    public static bool IsRemote(string appId) => appId.StartsWith(RemotePrefix, StringComparison.Ordinal);
}
