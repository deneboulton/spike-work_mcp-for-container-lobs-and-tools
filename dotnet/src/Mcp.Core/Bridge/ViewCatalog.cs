using System.Text.Json;
using Microsoft.Extensions.Logging;
using Platform.Core.Bridge;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Mcp.Core.Bridge;

// ============================================================================
// MCP Apps — the MCP projection of the neutral ViewDefinition.
//
// THE PROTOCOL IN ONE PARAGRAPH (spec/mcp-apps/v2.0.3/specification/2026-01-26/apps.mdx, the
// Stable revision, SEP-1865). A server declares a UI as an ordinary MCP resource whose URI uses
// the `ui://` scheme ("URI MUST start with `ui://` scheme") and whose content is one HTML5
// document ("`mimeType` MUST be `text/html;profile=mcp-app`"). A tool points at it through
// `_meta.ui.resourceUri`, and "Host MUST use `resources/read` to fetch the referenced resource
// URI". The host renders it in a sandboxed iframe under the CSP the resource declares, and the
// iframe talks back to the host over MCP's own JSON-RPC. When it wants the server to do
// something, the host relays an ordinary `tools/call`. The whole extension is negotiated as
// `io.modelcontextprotocol/ui` in the client's `extensions` capability, with a `mimeTypes` list
// that must include the profile above.
//
// WHAT THIS FILE OWNS. The parts that are MCP's but SDK-free, so they can be unit-tested
// without a server: the addressing (`ui://mcp-bridge/{appId}/{viewName}`), the live listing, and the read,
// which is dispatched to the app exactly like a resource-template read (the app answers on its
// own topic, through IInvocationDispatcher, so both topologies behave the same and the bridge
// never holds app content). The JSON that a host sees, i.e. the `_meta.ui` objects and the
// capability advertisement, is McpSurfaceMap's, and only that file names SDK types.
//
// WHY `ui://mcp-bridge/{appId}/{viewName}`. The spec only constrains the scheme. Its examples
// (`ui://weather-server/dashboard-template`) put the server's name in the authority and the view
// in the path, and this follows that shape, with the desk as a path segment. The path says WHICH
// desk a read goes to, so a read needs no lookup beyond the registry, and two desks can both
// declare a "ticket" without colliding. The app id stays OUT of the authority on purpose. An
// authority is case-insensitive and must be a valid host, so a standard parser such as
// System.Uri lowercases `ui://FX-Trader/…` and rejects an escaped id outright. A host or proxy
// built on such a parser would then read a different URI from the one we listed, or none at all.
// In the path, an escaped id survives any conforming parser. The view name needs no escaping,
// because the registry holds it to the tool-name pattern, which cannot leave a segment.
// ============================================================================

/// <summary>The MCP Apps constants and addressing, quoted from the vendored Stable spec.</summary>
public static class McpAppsProtocol
{
    /// <summary>"This extension is identified as: <c>io.modelcontextprotocol/ui</c>" (apps.mdx, <i>Extension Identifier</i>).</summary>
    public const string ExtensionId = "io.modelcontextprotocol/ui";

    /// <summary>
    /// The one content type the Stable revision defines: "<c>mimeType</c> MUST be
    /// <c>text/html;profile=mcp-app</c> (other types reserved for future extensions)" (apps.mdx,
    /// <i>Content Requirements</i>). A client must list it in its capability's <c>mimeTypes</c>
    /// for the bridge to treat it as able to render views.
    /// </summary>
    public const string HtmlMimeType = "text/html;profile=mcp-app";

    private const string SchemePrefix = "ui://";

    /// <summary>
    /// The authority every view URI carries: a fixed name for this bridge, in the place the
    /// spec's examples put a server's name. Lowercase, so a parser that normalises an authority
    /// changes nothing.
    /// </summary>
    public const string ViewAuthority = "mcp-bridge";

    /// <summary>The URI a view is listed and read under. See the file header for why this shape.</summary>
    public static string ViewUri(string appId, string viewName) =>
        $"{SchemePrefix}{ViewAuthority}/{Uri.EscapeDataString(appId)}/{viewName}";

    /// <summary>
    /// The inverse of <see cref="ViewUri"/>: this bridge's authority, then exactly two non-empty
    /// path segments. The authority is compared case-insensitively, as an authority is, so a URI a
    /// host normalised still parses. Anything else is refused rather than guessed at, because a
    /// read routed to the wrong app would hand one desk's HTML to a request meant for another.
    /// </summary>
    public static bool TryParseViewUri(string uri, out string appId, out string viewName)
    {
        appId = viewName = string.Empty;
        if (!uri.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase)) return false;
        var parts = uri[SchemePrefix.Length..].Split('/');
        if (parts.Length != 3
            || !string.Equals(parts[0], ViewAuthority, StringComparison.OrdinalIgnoreCase)
            || parts[1].Length == 0
            || parts[2].Length == 0)
        {
            return false;
        }
        appId = Uri.UnescapeDataString(parts[1]);
        viewName = parts[2];
        return true;
    }
}

/// <summary>A live view as the MCP surface lists it: its minted URI, its app, and the neutral declaration.</summary>
public sealed record CatalogView(string Uri, string AppId, ViewDefinition View);

/// <summary>One view read: the HTML, plus the declaration whose CSP and permissions travel with it.</summary>
public sealed record ViewReadResult(string Uri, string Html, ViewDefinition View);

/// <summary>
/// Live views, projected as <c>ui://mcp-bridge/{appId}/{viewName}</c> resources. Views are registration METADATA, so listing
/// reads the registry. A read is an INVOCATION and reaches the live app. An app that has gone
/// is simply absent from the registry, so a read of its view fails fast instead of hanging.
/// </summary>
public interface IViewCatalog
{
    IReadOnlyList<CatalogView> List();

    /// <summary>True when <paramref name="uri"/> is a view URI that some live app currently declares.</summary>
    bool Handles(string uri);

    Task<ViewReadResult> ReadAsync(string uri, CancellationToken ct);
}

public sealed class ViewCatalog(
    ICapabilityRegistry registry,
    IInvocationDispatcher dispatcher,
    BridgeOptions options,
    ILogger<ViewCatalog> log) : IViewCatalog
{
    /// <summary>
    /// Ordinal by URI for the same reason <c>ProviderResolver.Groups</c> is ordinal: this is a
    /// published order, and a client's cached listing must not move because the process started
    /// under a different locale.
    /// </summary>
    public IReadOnlyList<CatalogView> List() =>
        registry.LiveByApp()
            .SelectMany(app => app.Views.Select(v => new CatalogView(McpAppsProtocol.ViewUri(app.AppId, v.Name), app.AppId, v)))
            .OrderBy(v => v.Uri, StringComparer.Ordinal)
            .ToList();

    public bool Handles(string uri) => Find(uri) is not null;

    public async Task<ViewReadResult> ReadAsync(string uri, CancellationToken ct)
    {
        if (Find(uri) is not { } found)
        {
            throw new PlatformBusException(ErrorCodes.NoHandler, $"no live app declares a view at {uri}");
        }
        var (app, view) = found;

        var raw = await dispatcher.DispatchAsync(new ResolvedInvocation
        {
            // A request binding is point-to-point, which is exactly a read: the app owns the topic.
            // DirectInvocationDispatcher hits it; KernelIngressDispatcher wraps it in one
            // kernel.ingress, and the router dispatches it to the same topic.
            Binding = new ToolBinding { Type = "request", Topic = view.ReadTopic },
            Arguments = JsonSerializer.SerializeToElement(new ViewReadRequest { Name = view.Name }, PlatformJson.Options),
            TargetAppId = app.AppId,
            TargetInstanceId = app.InstanceId,
            Timeout = TimeSpan.FromMilliseconds(view.TimeoutMs ?? options.SnapshotTimeoutMs),
        }, progress: null, ct).ConfigureAwait(false);

        // The contract is checked HERE, not passed through. A host renders whatever `text` it is
        // given inside an iframe, so a desk that answered with the wrong shape would otherwise
        // reach the host as a blank or JSON-shaped "document" with nothing to say why.
        var html = raw.ValueKind == JsonValueKind.Object
                   && raw.TryGetProperty("html", out var value)
                   && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : null;
        if (html is null)
        {
            log.LogWarning("view {Uri} from {AppId} answered without an html string", uri, app.AppId);
            throw new PlatformBusException(
                ErrorCodes.HandlerError, $"'{app.AppId}' answered the read of {uri} without an html string");
        }
        return new ViewReadResult(uri, html, view);
    }

    private (CapabilityRegistration App, ViewDefinition View)? Find(string uri)
    {
        if (!McpAppsProtocol.TryParseViewUri(uri, out var appId, out var viewName)) return null;
        var app = registry.LiveByApp().FirstOrDefault(a => a.AppId == appId);
        var view = app?.Views.FirstOrDefault(v => v.Name == viewName);
        return view is null ? null : (app!, view);
    }
}
