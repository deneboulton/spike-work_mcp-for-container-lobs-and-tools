namespace Fdc3.Core.Connection;

/// <summary>
/// The <c>Origin</c> admission rule for <c>/fdc3</c>, kept here rather than in the endpoint so
/// that the decision is testable as a pure function — the interesting cases are all about a
/// header's ABSENCE or its exact spelling, and neither deserves a WebSocket to exercise.
///
/// <para>Bridging itself says nothing about origins; it assumes agents are desktop processes and
/// leans on loopback binding. A browser-hosted Desktop Agent breaks that assumption without
/// breaking the spec, so this is a local admission control layered under the connection protocol,
/// applied before the socket is accepted and therefore before <c>hello</c> is spent on a caller
/// we are going to refuse.</para>
/// </summary>
public static class OriginPolicy
{
    /// <summary>
    /// Whether a request bearing <paramref name="origin"/> may open the FDC3 socket.
    ///
    /// <para>Two allow cases, and they are different in kind. An EMPTY <paramref name="allowedOrigins"/>
    /// is "no policy configured" — the dev-open default, everything admitted. A NULL or empty
    /// <paramref name="origin"/> is "not a browser": native Desktop Agents open raw sockets and send
    /// no such header, so they are admitted even under a configured policy. That second case is the
    /// reason this cannot be an authorisation boundary (any local process can simply omit the
    /// header) and equally the reason it is safe to switch on — turning the allowlist on never
    /// costs a local desk its connection.</para>
    /// </summary>
    public static bool IsAllowed(string? origin, IReadOnlyList<string> allowedOrigins)
    {
        ArgumentNullException.ThrowIfNull(allowedOrigins);

        if (allowedOrigins.Count == 0 || string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }

        // Compared as whole origins: a substring or prefix match would make
        // "https://portal.example.com" admit "https://portal.example.com.attacker.test".
        var candidate = Normalise(origin);
        foreach (var allowed in allowedOrigins)
        {
            if (string.Equals(candidate, Normalise(allowed), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Trailing slashes only. Everything else is compared verbatim: an origin is already a
    /// normalised production of the URL parser that emitted it, and "helpfully" reinterpreting
    /// one — resolving a host, inferring a default port — would let two spellings of the same
    /// text disagree about admission.
    /// </summary>
    private static string Normalise(string origin) => origin.Trim().TrimEnd('/');
}
