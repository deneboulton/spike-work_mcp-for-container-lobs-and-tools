namespace Platform.Core.Admission;

/// <summary>
/// The <c>Origin</c> admission rule for the bridge's loopback front doors (<c>/mcp</c> and
/// <c>/fdc3</c>), kept as a pure function so the decision is testable without a socket — the
/// interesting cases are all about a header's ABSENCE or its exact spelling.
///
/// <para>Why it lives in the neutral core: both front doors need it, and neither may reference the
/// other. The MCP transport requires it outright — "Servers **MUST** validate the <c>Origin</c>
/// header on all incoming connections to prevent DNS rebinding attacks", and "If the <c>Origin</c> header
/// is present and invalid, servers **MUST** respond with HTTP 403 Forbidden"
/// (spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/transports/streamable-http.mdx).
/// Desktop Agent Bridging says nothing about origins; it assumes agents are desktop processes and
/// leans on loopback binding, and a browser-hosted Desktop Agent breaks that assumption without
/// breaking the spec. The threat is the same for both: loopback does not contain a browser. A
/// page served over <c>https</c> reaches <c>http://localhost</c> and <c>ws://localhost</c> (both
/// potentially trustworthy origins, so no mixed-content block), and a WebSocket handshake is not
/// subject to CORS. Without this check, any page the user visits could drive either surface.</para>
/// </summary>
public static class OriginPolicy
{
    /// <summary>
    /// Whether a request bearing <paramref name="origin"/> is admitted.
    ///
    /// <para>A NULL or empty <paramref name="origin"/> is "not a browser": native clients (an AI
    /// host's MCP client, a native Desktop Agent opening a raw socket) send no such header, so they
    /// are always admitted. That is also why this is scoping, not authentication — any local
    /// process can omit the header — and why it is safe to have on by default: it never costs a
    /// native client its connection.</para>
    ///
    /// <para>A PRESENT origin is admitted only if it is listed, and an empty list admits none. A
    /// browser origin is the case this rule exists for, so the default must be the safe one: an
    /// allowlist that admits every page until someone remembers to configure it protects nothing
    /// on the day it matters.</para>
    /// </summary>
    public static bool IsAllowed(string? origin, IReadOnlyList<string> allowedOrigins)
    {
        ArgumentNullException.ThrowIfNull(allowedOrigins);

        if (string.IsNullOrWhiteSpace(origin))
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
