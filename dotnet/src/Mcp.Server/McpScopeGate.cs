using System.Text.Json;
using Mcp.Core.Bridge;
using Microsoft.AspNetCore.Http;

namespace Mcp.Server;

/// <summary>
/// [MCP 2026-07-28] What a <c>read</c> key may call, decided at HTTP level, after authentication and
/// before the SDK sees the request.
///
/// <para><b>The rule.</b> A read key may call a tool name only if EVERY live provider of it annotates it
/// <c>readOnlyHint: true</c> and no launchable desk could answer it (<see cref="ReadKeyMayCall"/>); any other <c>tools/call</c> — a write tool, and a name no live app
/// provides, so the refusal says nothing about which names exist — is answered 403 with
/// <c>WWW-Authenticate: Bearer error="insufficient_scope", scope="read-write"</c>. That is the
/// authorization page's runtime scope answer: the server "SHOULD respond with: HTTP 403 Forbidden
/// … WWW-Authenticate header with the Bearer scheme and additional parameters:
/// error="insufficient_scope" … scope="required_scope1 required_scope2"" (spec/mcp/2026-07-28/docs/
/// specification/2026-07-28/basic/authorization/index.mdx). <c>resource_metadata</c> is omitted, as
/// on every challenge here (see McpApiKeyAuthentication.cs). Resource reads and listen streams are
/// open to both scopes, and the list a read key sees is filtered the same way in the tools/list
/// handler.</para>
///
/// <para><b>An annotation is the app's own word.</b> <c>readOnlyHint</c> is a hint the app declares
/// about itself, so a read key is exactly as strict as the apps' annotations, and no stricter. That
/// is stated wherever a person chooses a scope. Writes still wait for approval on the app's own
/// screen either way.</para>
///
/// <para><b>Why the body, and why it is restored.</b> A 2025-11-25 session sends no <c>Mcp-Method</c>
/// or <c>Mcp-Name</c> header, so the method and tool name are read from the JSON-RPC body. The body
/// is buffered and rewound for the SDK, which reads it again. A body this cannot parse is passed
/// through untouched: the SDK refuses it, and the tools/call handler applies the same rule again,
/// which is what closes a parser differential (a body with two <c>method</c> members, one per
/// reader) that a gate in front of a different parser always invites.</para>
/// </summary>
internal static class McpScopeGate
{
    /// <summary>The challenge a refused call carries.</summary>
    public const string InsufficientScopeChallenge = "Bearer error=\"insufficient_scope\", scope=\"read-write\"";

    /// <summary>
    /// Whether a read key may call this tool name: it is live and <see cref="CatalogTool.ReadOnlyEverywhere"/>
    /// — every live provider annotates it read-only and no launchable desk could also answer it. Not the
    /// listing's <c>Annotations</c>, which are the primary provider's alone: a call can be routed by
    /// <c>targetAppId</c> or the elicited pick to any provider, or launch a latent whose annotations are
    /// unknowable before it runs. The one rule the list filter and both call-time checks use.
    /// </summary>
    public static bool ReadKeyMayCall(IToolCatalog catalog, string? toolName) =>
        toolName is not null
        && catalog.List(clientRendersViews: true).Any(t => t.Name == toolName && t.ReadOnlyEverywhere);

    /// <summary>
    /// True to let the request through. False when it has answered the request itself (403).
    /// </summary>
    public static async Task<bool> AdmitAsync(HttpContext context, IToolCatalog catalog, ILogger log)
    {
        if (!McpApiKeyDefaults.IsReadOnly(context.User) || !HttpMethods.IsPost(context.Request.Method)) return true;

        context.Request.EnableBuffering();
        string? method = null;
        string? toolName = null;
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            if (body.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (body.RootElement.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String) method = m.GetString();
                if (body.RootElement.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
                    && p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                {
                    toolName = n.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Not ours to refuse: the SDK answers a malformed body, and the handler re-checks.
        }
        finally
        {
            context.Request.Body.Position = 0;
        }

        if (method != "tools/call" || ReadKeyMayCall(catalog, toolName)) return true;

        log.LogWarning(
            "MCP tools/call {Tool} refused for read-only API key {KeyId} ({Label})",
            toolName, McpApiKeyDefaults.KeyIdOf(context.User), context.User.FindFirst(McpApiKeyDefaults.LabelClaim)?.Value);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.Headers.WWWAuthenticate = InsufficientScopeChallenge;
        await context.Response.WriteAsync("this API key is read-only; the tool needs a read-write key").ConfigureAwait(false);
        return false;
    }
}
