namespace Fdc3.Core.Connection;

/// <summary>
/// The verdict on one agent's credentials. <see cref="Subject"/> is the JWT's <c>sub</c> when
/// there was one — the spec says it "SHOULD be a UUID that does NOT need to match the name
/// requested by the Desktop Agent. It will be used to identify the key pair that should be
/// used to validate the JWT token" — so it identifies a *key pair*, not an agent, and several
/// agents may legitimately share one.
///
/// <see cref="FailureMessage"/> is for our logs and for the human-readable
/// <c>authenticationFailed.payload.message</c>. It must never distinguish "unknown key" from
/// "bad signature" from "name refused": on a loopback socket any local process can probe, and
/// a precise failure is a free oracle.
/// </summary>
public readonly record struct AgentAuthResult(bool Succeeded, string? Subject, string? FailureMessage)
{
    public static AgentAuthResult Ok(string? subject = null) => new(true, subject, null);
    public static AgentAuthResult Failed(string message) => new(false, null, message);
}

/// <summary>
/// The authentication seam. A seam rather than a policy, because the spec deliberately leaves
/// this open: JWT auth is optional, the bridge advertises whether it wants one via
/// <c>hello.payload.authRequired</c>, and the token's verification is "against any public key
/// it has been configured with" — i.e. a deployment concern.
///
/// <see cref="BridgeAuthToken"/> is the other direction, and it is easy to miss: the bridge
/// MAY put its own JWT in <c>hello</c> so the *agent* can verify the *bridge*. "Verification
/// of the supplied JWT by the DA is optional but recommended." Mutual doubt on a socket any
/// process can open is the correct default posture.
/// </summary>
public interface IAgentAuthenticator
{
    /// <summary>Drives <c>hello.payload.authRequired</c>, so an agent knows to send a token.</summary>
    bool AuthRequired { get; }

    /// <summary>
    /// Whether this implementation can actually verify a token — i.e. whether
    /// <see cref="AuthenticateAsync"/> has any means of saying yes.
    ///
    /// A property rather than something inferred from a type test, because it is the readiness
    /// surface that asks: <c>AuthRequired</c> true with <c>CanVerify</c> false is the fail-closed
    /// misconfiguration where the bridge advertises authentication, accepts sockets and refuses
    /// every one of them, and that is a state <c>/readyz</c> must report rather than one an
    /// operator discovers from someone else's connection logs.
    /// </summary>
    bool CanVerify { get; }

    /// <summary>The bridge's own token, offered in <c>hello</c>. Null when we cannot prove who we are.</summary>
    string? BridgeAuthToken { get; }

    /// <summary>Judge the <c>handshake</c>'s optional <c>authToken</c>.</summary>
    ValueTask<AgentAuthResult> AuthenticateAsync(string? authToken, CancellationToken ct);
}

/// <summary>
/// The default: open when <c>AuthRequired</c> is false, and **fail-closed** when it is true.
///
/// That second half is the important one. Turning the switch on with no verifier registered
/// does not silently keep admitting everyone — it refuses everyone, loudly, until a real
/// <see cref="IAgentAuthenticator"/> is composed in. The dangerous configuration is the one
/// that looks secure and is not, so this implementation declines to be it.
///
/// **The open mode is not fit for production.** The FDC3 bridge websocket is bound to
/// loopback ("ensuring that the websocket is not exposed to wider networks"), but loopback is
/// not an authorisation boundary: every process on the desktop can reach it, which is exactly
/// why the spec offers JWT at all. This matches the stance the dev platform hub already takes,
/// and carries the same warning.
/// </summary>
public sealed class DevOpenAgentAuthenticator(Fdc3BridgeOptions options) : IAgentAuthenticator
{
    public bool AuthRequired => options.AuthRequired;

    /// <summary>Never: this implementation has no keys. See the type doc — that is the point.</summary>
    public bool CanVerify => false;

    public string? BridgeAuthToken => null;

    public ValueTask<AgentAuthResult> AuthenticateAsync(string? authToken, CancellationToken ct) =>
        ValueTask.FromResult(options.AuthRequired
            ? AgentAuthResult.Failed("authentication is required but no verifier is configured")
            : AgentAuthResult.Ok());
}
