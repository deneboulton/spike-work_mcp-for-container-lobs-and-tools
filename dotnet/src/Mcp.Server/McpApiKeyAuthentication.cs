using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Platform.Core.Bridge;

namespace Mcp.Server;

/// <summary>The scheme name and the claims a verified key puts on <see cref="HttpContext.User"/>.</summary>
public static class McpApiKeyDefaults
{
    public const string AuthenticationScheme = "McpApiKey";

    /// <summary>The label the key's user gave it. For logs and audit, never for decisions.</summary>
    public const string LabelClaim = "mcp.key.label";

    /// <summary>The key's scope, <see cref="ApiKeyScopes.Read"/> or <see cref="ApiKeyScopes.ReadWrite"/>.</summary>
    public const string ScopeClaim = "mcp.key.scope";

    /// <summary>
    /// The key id of the caller, when it was authenticated by key. It is the
    /// <see cref="ClaimTypes.NameIdentifier"/>, which is what the MCP SDK binds a session to.
    /// </summary>
    public static string? KeyIdOf(ClaimsPrincipal? user) =>
        user?.Identity is { IsAuthenticated: true, AuthenticationType: AuthenticationScheme }
            ? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            : null;

    /// <summary>Whether the caller holds a read-only key. False when keys are off: then there is no scope to narrow.</summary>
    public static bool IsReadOnly(ClaimsPrincipal? user) =>
        KeyIdOf(user) is not null && user!.FindFirst(ScopeClaim)?.Value != ApiKeyScopes.ReadWrite;
}

/// <summary>
/// [MCP 2026-07-28] The <c>McpApiKey</c> authentication scheme: reads <c>Authorization: Bearer &lt;key&gt;</c>,
/// verifies it through <see cref="IApiKeyVerifier"/>, and on success sets the caller to a principal
/// whose <see cref="ClaimTypes.NameIdentifier"/> is the key id, with <c>mcp.key.label</c> and
/// <c>mcp.key.scope</c> beside it.
///
/// <para><b>Why the NameIdentifier is the key id.</b> The SDK's streamable-HTTP handler takes the
/// authenticated user's <c>NameIdentifier</c> (else <c>sub</c>, else <c>upn</c>) when a
/// <c>2025-11-25</c> session is created, and refuses any later request on that session from a
/// different user with 403 "the currently authenticated user does not match the user who initiated
/// the session" (ModelContextProtocol.AspNetCore 2.3.0, <c>StreamableHttpHandler.GetUserIdClaim</c>).
/// So setting the key id here binds every session to its key with no code of ours.</para>
///
/// <para><b>The answers, from the vendored authorization page</b> (spec/mcp/2026-07-28/docs/
/// specification/2026-07-28/basic/authorization/index.mdx), which maps 401 to "Authorization
/// required or token invalid":</para>
/// <list type="bullet">
/// <item>No Bearer credentials: 401 with <c>WWW-Authenticate: Bearer</c>.</item>
/// <item>A key the provider does not know: 401 with <c>Bearer error="invalid_token"</c>; "Invalid or
/// expired tokens MUST receive a HTTP 401 response".</item>
/// <item>The provider could not be asked: <b>503</b> with <c>Retry-After: 5</c>, deliberately not 401.
/// A 401 tells a client its credential is bad, and its user would go and regenerate a key that was
/// fine; the truth is "the container is not answering yet", which is a 503.</item>
/// </list>
/// <para>Every challenge OMITS the <c>resource_metadata</c> parameter the page attaches to its 401s:
/// it is the URI of an OAuth protected-resource metadata document, and a user-issued key has none to
/// point at. That omission is part of the labelled deviation, not an oversight.</para>
///
/// <para><b>Where it runs.</b> The <c>/mcp</c> endpoint wrapper in <see cref="McpProtocolSurface"/>
/// calls this scheme explicitly AFTER the Origin check, rather than through
/// <c>RequireAuthorization</c> metadata, because the authorization middleware runs before any
/// endpoint code and would answer a disallowed browser origin with 401, where the transport says
/// "servers MUST respond with HTTP 403 Forbidden". One consequence a reimplementation should know:
/// with one scheme registered, ASP.NET makes it the default, so the host's authentication middleware
/// also runs it on every request. That costs nothing without a Bearer header, is skipped entirely
/// when <c>Bridge:McpAuth</c> is not <c>ApiKey</c>, and on <c>/mcp</c> the second call returns the
/// same per-request result, so the provider is asked at most once per request.</para>
/// </summary>
internal sealed class McpApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    BridgeOptions bridgeOptions) : AuthenticationHandler<AuthenticationSchemeOptions>(options, loggerFactory, encoder)
{
    private static readonly object OutcomeKey = new();

    private enum Outcome
    {
        InvalidKey,
        ProviderUnavailable,
    }

    /// <summary>"Retry-After: 5" on a 503 — how long the client should wait for the provider (tuning).</summary>
    private const string RetryAfterSeconds = "5";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (bridgeOptions.EffectiveMcpAuth != BridgeOptions.McpAuthApiKey) return AuthenticateResult.NoResult();
        if (!TryReadBearer(Request.Headers.Authorization.ToString(), out var key)) return AuthenticateResult.NoResult();
        if (key.Length == 0)
        {
            Context.Items[OutcomeKey] = Outcome.InvalidKey;
            return AuthenticateResult.Fail("empty bearer token");
        }

        // Resolved here, after the mode check, rather than injected: the host's authentication
        // middleware builds this handler for every request (see the remarks), and a verifier built
        // in a process that runs without keys would subscribe to the bridge link for nothing.
        var verifier = Context.RequestServices.GetRequiredService<IApiKeyVerifier>();
        var verdict = await verifier.VerifyAsync(key, Context.RequestAborted).ConfigureAwait(false);
        switch (verdict.Kind)
        {
            case ApiKeyVerdictKind.Valid when verdict.Identity is { } identity:
                var claims = new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, identity.KeyId),
                        new Claim(McpApiKeyDefaults.LabelClaim, identity.Label),
                        new Claim(McpApiKeyDefaults.ScopeClaim, identity.Scope),
                    ],
                    McpApiKeyDefaults.AuthenticationScheme);
                Logger.LogDebug("MCP request authenticated by API key {KeyId} ({Label}, {Scope})", identity.KeyId, identity.Label, identity.Scope);
                return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(claims), McpApiKeyDefaults.AuthenticationScheme));
            case ApiKeyVerdictKind.Unavailable:
                Context.Items[OutcomeKey] = Outcome.ProviderUnavailable;
                return AuthenticateResult.Fail("the platform provider could not verify the API key");
            default:
                Context.Items[OutcomeKey] = Outcome.InvalidKey;
                Logger.LogWarning("MCP request refused: the API key is not a live key ({RemoteIp})", Context.Connection.RemoteIpAddress);
                return AuthenticateResult.Fail("unknown or revoked API key");
        }
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        // resource_metadata is omitted from every challenge: there is no protected-resource
        // metadata document for a user-issued key (see the class remarks).
        switch (Context.Items[OutcomeKey])
        {
            case Outcome.ProviderUnavailable:
                Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                Response.Headers.RetryAfter = RetryAfterSeconds;
                await Response.WriteAsync("the platform provider cannot verify API keys right now; retry shortly").ConfigureAwait(false);
                break;
            case Outcome.InvalidKey:
                Response.StatusCode = StatusCodes.Status401Unauthorized;
                Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
                await Response.WriteAsync("unknown or revoked API key").ConfigureAwait(false);
                break;
            default:
                Response.StatusCode = StatusCodes.Status401Unauthorized;
                Response.Headers.WWWAuthenticate = "Bearer";
                await Response.WriteAsync("an API key is required: Authorization: Bearer <key>").ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// RFC 6750's header form, "Authorization: Bearer &lt;token&gt;": the scheme name is
    /// case-insensitive and separated by whitespace. Anything else (no header, another scheme) is
    /// "no Bearer credentials", which is the plain challenge.
    /// </summary>
    private static bool TryReadBearer(string header, out string token)
    {
        token = string.Empty;
        const string scheme = "Bearer";
        if (header.Length < scheme.Length || !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return false;
        if (header.Length > scheme.Length && !char.IsWhiteSpace(header[scheme.Length])) return false;
        token = header[scheme.Length..].Trim();
        return true;
    }
}
