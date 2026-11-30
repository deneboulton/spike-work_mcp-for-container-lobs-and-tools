using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Platform.Core.Protocol;

namespace Platform.Core.Registry;

public sealed record RegisteredApp
{
    public required CapabilityRegistration Registration { get; init; }
    public required DateTimeOffset LastSeen { get; init; }

    /// <summary>
    /// When this INSTANCE first registered, kept across its re-registrations. Which instance of an
    /// app is visible is decided by this, not by <see cref="LastSeen"/>: heartbeats and the
    /// re-registration every app sends on each bridge hello refresh liveness, and if they also chose
    /// the visible instance, two live windows of one app would alternate at every heartbeat.
    /// </summary>
    public required DateTimeOffset RegisteredAt { get; init; }
}

public sealed record RegistryChange(bool ToolsChanged, bool ResourcesChanged);

/// <summary>What happened to an instance's registration.</summary>
public enum RegistryLifecycleKind { Registered, Unregistered, Evicted }

/// <summary>
/// A granular registration-lifecycle event, distinct from <see cref="RegistryChange"/>
/// (which only says "the MCP surface moved"). This one names the app, the instance, and
/// what happened, so the MCP logging channel can narrate "app registered / unregistered
/// / evicted" without the hot-path registry needing to know the SDK exists. Counts are
/// the accepted tool/resource totals at the moment of the event.
/// </summary>
public sealed record RegistryLifecycleEvent(
    RegistryLifecycleKind Kind,
    string AppId,
    string InstanceId,
    int ToolCount,
    int ResourceCount);

/// <summary>
/// Live capability state as its consumers see it. The seam exists for the same
/// reason as <see cref="Bus.IBusConnection"/>: the catalog, coordinator and control
/// plane care about *what is registered*, never about how liveness bookkeeping is
/// implemented — and unit tests get to substitute a canned registry without
/// standing up heartbeat machinery.
/// </summary>
public interface ICapabilityRegistry
{
    /// <summary>Raised whenever a mutation actually alters the MCP surface.</summary>
    event Action<RegistryChange>? Changed;

    /// <summary>
    /// Raised alongside <see cref="Changed"/> with the granular register/unregister/evict
    /// detail the MCP logging channel narrates. Advisory: unlike <see cref="Changed"/>,
    /// nothing structural depends on it, so a missed subscriber loses a log line, not state.
    /// </summary>
    event Action<RegistryLifecycleEvent>? Lifecycle;

    RegistrationAck Register(CapabilityRegistration registration, string bridgeSessionId);

    /// <summary>Refresh liveness. Unknown instances return false — the app must (re)register.</summary>
    bool Heartbeat(string appId, string instanceId);

    void Unregister(string appId, string instanceId);

    /// <summary>Evict instances whose heartbeats lapsed. Returns the number evicted.</summary>
    int Sweep(TimeSpan ttl);

    /// <summary>Live registrations, newest instance per appId winning.</summary>
    IReadOnlyList<CapabilityRegistration> LiveByApp();

    CapabilityRegistration? FindInstance(string instanceId);
}

/// <summary>
/// Live capability state, keyed by app instance. Instances that stop heartbeating
/// are evicted by <see cref="Sweep"/>; every mutation that alters the MCP surface
/// raises <see cref="Changed"/> so the server can emit listChanged notifications.
/// </summary>
public sealed partial class CapabilityRegistry(ILogger<CapabilityRegistry> log, TimeProvider? time = null) : ICapabilityRegistry
{
    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$")]
    private static partial Regex ToolNamePattern();

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, RegisteredApp> _byInstance = new();

    public event Action<RegistryChange>? Changed;
    public event Action<RegistryLifecycleEvent>? Lifecycle;

    public RegistrationAck Register(CapabilityRegistration registration, string bridgeSessionId)
    {
        // Views are validated FIRST because tools link to them by name: a tool may only present
        // through a view that survived validation, so the set of admitted names has to exist
        // before any tool is judged. Like templates, views are not acked per item (the ack shape
        // stays tools + resources). A bad view is stripped and logged, it drags Accepted down,
        // and every tool that named it is refused in the ack, which is where the app sees it.
        //
        // Every list is read with `?? []` and every element may be null: a peer can send
        // `"views": null` or `"tools": [null]`, and either must cost the registration nothing but
        // the item (or the empty list) it describes.
        var acceptedViews = new List<ViewDefinition>();
        var viewNames = new HashSet<string>(StringComparer.Ordinal);
        var allViewsAccepted = true;
        foreach (var view in registration.Views ?? [])
        {
            var error = ValidateView(view) ?? (viewNames.Add(view!.Name) ? null : $"duplicate view name '{view.Name}'");
            if (error is null) acceptedViews.Add(view!);
            else
            {
                allViewsAccepted = false;
                log.LogWarning("rejected view {View} from {AppId}: {Error}", view?.Name, registration.AppId, error);
            }
        }

        // Resources before tools: the one cross-item rule on tools (a result channel must not be a
        // resource's channel, see ValidateResultChannel) is judged against the resources that were
        // ACCEPTED, so a resource refused for its own reasons cannot also cost a tool its place.
        var resourceResults = new List<RegistrationItemResult>();
        var acceptedResources = new List<ResourceDefinition>();
        foreach (var resource in registration.Resources ?? [])
        {
            var error = ValidateResource(resource);
            resourceResults.Add(new RegistrationItemResult { Name = resource?.Uri ?? "(no uri)", Accepted = error is null, Error = error });
            if (error is null) acceptedResources.Add(resource!);
            else log.LogWarning("rejected resource {Uri} from {AppId}: {Error}", resource?.Uri, registration.AppId, error);
        }
        var resourceChannels = acceptedResources.Select(r => r.Binding.ChannelId).ToHashSet(StringComparer.Ordinal);

        var toolResults = new List<RegistrationItemResult>();
        var acceptedTools = new List<ToolDefinition>();
        foreach (var tool in registration.Tools ?? [])
        {
            var error = ValidateTool(tool) ?? ValidatePresentation(tool!, viewNames) ?? ValidateResultChannel(tool!, resourceChannels);
            toolResults.Add(new RegistrationItemResult { Name = tool?.Name ?? "(unnamed)", Accepted = error is null, Error = error });
            if (error is null) acceptedTools.Add(tool!);
            else log.LogWarning("rejected tool {Tool} from {AppId}: {Error}", tool?.Name, registration.AppId, error);
        }

        // Resource templates ride the same bulk registration. They validate but are not
        // acked per-item (the RegistrationAck shape stays tools+resources): a bad template
        // is stripped and logged, and drags the overall Accepted flag down like any other
        // rejected item, so a client still learns its registration wasn't wholly clean.
        var acceptedTemplates = new List<ResourceTemplateDefinition>();
        var allTemplatesAccepted = true;
        foreach (var template in registration.ResourceTemplates ?? [])
        {
            var error = ValidateResourceTemplate(template);
            if (error is null) acceptedTemplates.Add(template!);
            else
            {
                allTemplatesAccepted = false;
                log.LogWarning("rejected resource template {Uri} from {AppId}: {Error}", template?.UriTemplate, registration.AppId, error);
            }
        }

        var sanitized = registration with { Tools = acceptedTools, Resources = acceptedResources, ResourceTemplates = acceptedTemplates, Views = acceptedViews };

        // Registration is idempotent and apps re-send their full set on every
        // reconnect and bridge hello — which under churn can be often. Only raise
        // Changed (→ MCP listChanged notifications) when the surface actually
        // differs from what this instance already registered; otherwise clients get
        // notification-spammed into pointless tools/list refetches.
        var isNoOp = _byInstance.TryGetValue(registration.InstanceId, out var existing)
                     && RegistrationsEquivalent(existing.Registration, sanitized);

        var now = _time.GetUtcNow();
        _byInstance[registration.InstanceId] = new RegisteredApp
        {
            Registration = sanitized,
            LastSeen = now,
            // Kept only for the SAME app: an instance id reused by another app is a new instance to it.
            RegisteredAt = existing is { } prior && prior.Registration.AppId == registration.AppId ? prior.RegisteredAt : now,
        };

        if (isNoOp)
        {
            log.LogDebug("idempotent re-registration from {AppId}/{InstanceId}; surface unchanged",
                registration.AppId, Shorten(registration.InstanceId));
        }
        else
        {
            log.LogInformation(
                "registered {AppId}/{InstanceId}: {Tools} tool(s), {Resources} resource(s)",
                registration.AppId, Shorten(registration.InstanceId), acceptedTools.Count, acceptedResources.Count);
            Changed?.Invoke(new RegistryChange(true, true));
            Lifecycle?.Invoke(new RegistryLifecycleEvent(
                RegistryLifecycleKind.Registered, registration.AppId, registration.InstanceId,
                acceptedTools.Count, acceptedResources.Count));
        }

        return new RegistrationAck
        {
            Accepted = toolResults.All(r => r.Accepted) && resourceResults.All(r => r.Accepted) && allTemplatesAccepted && allViewsAccepted,
            BridgeSessionId = bridgeSessionId,
            Tools = toolResults,
            Resources = resourceResults,
        };
    }

    /// <summary>Refresh liveness. Unknown instances return false — the app must (re)register.</summary>
    public bool Heartbeat(string appId, string instanceId)
    {
        if (!_byInstance.TryGetValue(instanceId, out var existing) || existing.Registration.AppId != appId)
        {
            return false;
        }
        _byInstance[instanceId] = existing with { LastSeen = _time.GetUtcNow() };
        return true;
    }

    public void Unregister(string appId, string instanceId)
    {
        if (_byInstance.TryRemove(instanceId, out var removed))
        {
            log.LogInformation("unregistered {AppId}/{InstanceId}", appId, Shorten(instanceId));
            Changed?.Invoke(new RegistryChange(true, true));
            Lifecycle?.Invoke(new RegistryLifecycleEvent(
                RegistryLifecycleKind.Unregistered, appId, instanceId,
                removed.Registration.Tools.Count, removed.Registration.Resources.Count));
        }
    }

    /// <summary>Evict instances whose heartbeats lapsed. Returns the number evicted.</summary>
    public int Sweep(TimeSpan ttl)
    {
        var cutoff = _time.GetUtcNow() - ttl;
        var evicted = 0;
        foreach (var (instanceId, app) in _byInstance)
        {
            if (app.LastSeen < cutoff && _byInstance.TryRemove(instanceId, out _))
            {
                evicted++;
                log.LogWarning(
                    "evicted {AppId}/{InstanceId} (no heartbeat since {LastSeen:O})",
                    app.Registration.AppId, Shorten(instanceId), app.LastSeen);
                Lifecycle?.Invoke(new RegistryLifecycleEvent(
                    RegistryLifecycleKind.Evicted, app.Registration.AppId, instanceId,
                    app.Registration.Tools.Count, app.Registration.Resources.Count));
            }
        }
        if (evicted > 0)
        {
            Changed?.Invoke(new RegistryChange(true, true));
        }
        return evicted;
    }

    /// <summary>
    /// Live registrations, one instance per appId: the one that first registered most recently. A
    /// restarted app therefore replaces its dying predecessor at once (they coexist until the TTL
    /// sweep), and two live instances of one app (two windows) do not alternate, because
    /// heartbeats and hello re-registrations refresh an instance without making it newer.
    /// </summary>
    public IReadOnlyList<CapabilityRegistration> LiveByApp()
    {
        return _byInstance.Values
            .GroupBy(a => a.Registration.AppId)
            .Select(g => g.OrderByDescending(a => a.RegisteredAt).ThenBy(a => a.Registration.InstanceId, StringComparer.Ordinal).First().Registration)
            .ToList();
    }

    public CapabilityRegistration? FindInstance(string instanceId) =>
        _byInstance.TryGetValue(instanceId, out var app) ? app.Registration : null;

    // ---- Per-item checks. ------------------------------------------------------------------
    //
    // These are the shared wire schema's rules (packages/interop/src/protocol/capabilities.ts)
    // restated, because the two must agree on what a valid item is: in the container topology
    // the provider parses the registration with that zod schema before forwarding it, while an app-direct registration
    // reaches only these checks, so a rule missing here is an item app-direct accepts and the
    // container refuses. Where this side is stricter (an absolute resource URI, a template with a
    // placeholder, a whitespace-only description) it is on purpose, and noted at the check.
    //
    // Null is checked explicitly for every required reference member. `required` stops a C#
    // caller omitting a member, not a peer sending JSON `null` for one, and this registry is the
    // boundary that must survive whatever the wire carries: an exception here would fail the
    // WHOLE registration, where a refusal costs only the one item.

    /// <summary>The ceiling every <c>timeoutMs</c> shares: <c>z.number().int().positive().max(120_000)</c>.</summary>
    private const int MaxTimeoutMs = 120_000;

    private static string? CheckTimeout(int? timeoutMs) =>
        timeoutMs is { } t && (t <= 0 || t > MaxTimeoutMs)
            ? $"timeoutMs must be a positive integer of at most {MaxTimeoutMs} (omit it for the default)"
            : null;

    /// <summary><c>title: z.string().min(1).optional()</c>: absent is fine, empty is a mistake.</summary>
    private static string? CheckTitle(string? title) =>
        title is { Length: 0 } ? "title must not be empty (omit it instead)" : null;

    /// <summary><c>icons: z.array(IconSchema)</c> with <c>src: z.string().min(1)</c>.</summary>
    private static string? CheckIcons(List<IconDefinition>? icons) =>
        icons?.Any(i => i is null || string.IsNullOrEmpty(i.Src)) == true ? "every icon needs a non-empty src" : null;

    private static string? ValidateTool(ToolDefinition? tool)
    {
        if (tool is null) return "a tool must not be null";
        if (tool.Name is null || !ToolNamePattern().IsMatch(tool.Name)) return "tool name must match ^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$";
        // Stricter than min(1) on purpose: a description of only spaces tells a model nothing.
        if (string.IsNullOrWhiteSpace(tool.Description)) return "description is required";
        if (CheckTitle(tool.Title) is { } badTitle) return badTitle;
        if (tool.InputSchema.ValueKind != JsonValueKind.Object) return "inputSchema must be a JSON Schema object";
        if (!tool.InputSchema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "object")
            return "inputSchema must describe an object";
        if (tool.OutputSchema is { ValueKind: not JsonValueKind.Object and not JsonValueKind.Null })
            return "outputSchema must be a JSON Schema object";
        if (CheckTimeout(tool.TimeoutMs) is { } badTimeout) return badTimeout;
        if (CheckIcons(tool.Icons) is { } badIcons) return badIcons;
        if (tool.Binding is null) return "binding is required";
        return tool.Binding.Type switch
        {
            // Before the pairing rule below, which reads "present" as non-null and would let an
            // empty id pass as a channel to stream over.
            "intent" when tool.Binding.ResultChannelId is { Length: 0 } => "intent binding resultChannelId must not be empty",
            "intent" when string.IsNullOrWhiteSpace(tool.Binding.Intent) => "intent binding requires an intent name",
            "intent" when string.IsNullOrWhiteSpace(tool.Binding.ContextType) => "intent binding requires a contextType",
            "intent" when tool.Binding.ResultType is { } rt && string.IsNullOrWhiteSpace(rt)
                => "intent binding resultType must not be blank (omit it instead)",
            // A CHANNEL result type — "channel" or "channel<contextType>" (api/spec.md) — is
            // accepted only WITH the channel it streams over, and that channel only with such a
            // type. The pairing is what keeps the declaration checkable: the platform answers the
            // Channel arm of IntentResult by minting a PrivateChannel id over the named channel,
            // so a binding that declares `channel<X>` is one whose raise returns a channel by
            // construction rather than by the handler remembering to. Either half alone is a
            // registration that could not be honoured: a channel result type with nowhere to
            // stream from, or a stream nothing will ever be handed out for.
            "intent" when ResultTypes.IsChannel(tool.Binding.ResultType) != (tool.Binding.ResultChannelId is not null)
                => "intent binding: a channel resultType requires resultChannelId, and resultChannelId requires a channel resultType",
            "request" when string.IsNullOrWhiteSpace(tool.Binding.Topic) => "request binding requires a topic",
            "intent" or "request" => null,
            _ => $"unknown binding type '{tool.Binding.Type}'",
        };
    }

    private static string? ValidateResource(ResourceDefinition? resource)
    {
        if (resource is null) return "a resource must not be null";
        if (string.IsNullOrWhiteSpace(resource.Uri)) return "uri is required";
        if (!Uri.TryCreate(resource.Uri, UriKind.Absolute, out _)) return "uri must be a valid absolute URI";
        if (string.IsNullOrWhiteSpace(resource.Name)) return "name is required";
        if (CheckIcons(resource.Icons) is { } badIcons) return badIcons;
        if (resource.Binding is null) return "binding is required";
        if (resource.Binding.Type != "channel") return $"unknown binding type '{resource.Binding.Type}'";
        if (string.IsNullOrWhiteSpace(resource.Binding.ChannelId)) return "channel binding requires a channelId";
        return null;
    }

    private static string? ValidateResourceTemplate(ResourceTemplateDefinition? template)
    {
        if (template is null) return "a resource template must not be null";
        if (string.IsNullOrWhiteSpace(template.UriTemplate)) return "uriTemplate is required";
        // A template must declare at least one `{variable}` — a template with none is just a
        // resource, and would match nothing through the level-1 expansion matcher.
        if (!template.UriTemplate.Contains('{') || !template.UriTemplate.Contains('}'))
            return "uriTemplate must contain at least one {variable} placeholder";
        if (string.IsNullOrWhiteSpace(template.Name)) return "name is required";
        if (string.IsNullOrWhiteSpace(template.ReadTopic)) return "readTopic is required";
        if (CheckTitle(template.Title) is { } badTitle) return badTitle;
        if (CheckTimeout(template.TimeoutMs) is { } badTimeout) return badTimeout;
        if (CheckIcons(template.Icons) is { } badIcons) return badIcons;
        // completions: z.array({ variable: z.string().min(1), topic: z.string().min(1) })
        if (template.Completions?.Any(c => c is null || string.IsNullOrEmpty(c.Variable) || string.IsNullOrEmpty(c.Topic)) == true)
            return "every completion needs a variable and a topic";
        return null;
    }

    /// <summary>
    /// A view is admissible when its name can be a URI path segment, it names the topic its HTML
    /// is read from, and everything it asks of a host is in the spec's vocabulary. The checks
    /// stop at shape. Whether a CSP origin is a well-formed origin is the HOST's call, because
    /// the spec gives hosts that authority ("Host MAY further restrict but MUST NOT allow
    /// undeclared domains", apps.mdx), and second-guessing it here would only refuse things a
    /// host might accept.
    /// </summary>
    private static string? ValidateView(ViewDefinition? view)
    {
        if (view is null) return "a view must not be null";
        // Null is checked explicitly throughout. `required` stops a C# caller omitting a member,
        // not a peer sending JSON `null` for one, and this registry is the boundary that must
        // survive whatever the wire carries.
        if (view.Name is null || !ToolNamePattern().IsMatch(view.Name)) return "view name must match ^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$";
        if (string.IsNullOrWhiteSpace(view.ReadTopic)) return "readTopic is required";
        if (CheckTitle(view.Title) is { } badTitle) return badTitle;
        if (CheckTimeout(view.TimeoutMs) is { } badTimeout) return badTimeout;
        if (view.Permissions is { } permissions)
        {
            // Empty is refused for the same reason as an empty visibility, and to match the TS
            // schema: the way to ask for nothing is to leave the field out.
            if (permissions.Count == 0) return "permissions must not be empty (omit it to request none)";
            // Any(), not FirstOrDefault() is { }: a null member is exactly the one FirstOrDefault
            // would hand back as "nothing found".
            if (permissions.Any(p => p is null || !ViewPermissions.All.Contains(p)))
                return $"unknown permission '{permissions.First(p => p is null || !ViewPermissions.All.Contains(p)) ?? "null"}' (expected one of {string.Join(", ", ViewPermissions.All)})";
            if (permissions.Distinct(StringComparer.Ordinal).Count() != permissions.Count) return "permissions must not repeat";
        }
        if (view.Csp is { } csp
            && new[] { csp.ConnectDomains, csp.ResourceDomains, csp.FrameDomains, csp.BaseUriDomains }
                .Any(list => list?.Any(string.IsNullOrWhiteSpace) == true))
            return "csp origins must not be blank";
        return null;
    }

    /// <summary>
    /// A tool's presentation fields: its view must be one this registration declared AND that
    /// survived validation (<paramref name="viewNames"/>), and its visibility must be a non-empty
    /// set drawn from the spec's two members. An empty visibility is refused rather than read as
    /// the default, because it would describe a tool nobody may call, which is a mistake rather
    /// than a choice. The app says "both" by leaving the field out.
    /// </summary>
    private static string? ValidatePresentation(ToolDefinition tool, IReadOnlySet<string> viewNames)
    {
        if (tool.View is { } view && !viewNames.Contains(view))
            return $"view '{view}' is not declared by this registration (or was rejected)";
        if (tool.Visibility is { } visibility)
        {
            if (visibility.Count == 0) return "visibility must not be empty (omit it to mean model and app)";
            // A null member would otherwise pass and then read as "not model", silently making the
            // tool app-only.
            if (visibility.Any(v => v is null || !ToolVisibility.All.Contains(v)))
                return $"unknown visibility '{visibility.First(v => v is null || !ToolVisibility.All.Contains(v)) ?? "null"}' (expected model and/or app)";
            if (visibility.Distinct(StringComparer.Ordinal).Count() != visibility.Count) return "visibility must not repeat";
        }
        return null;
    }

    /// <summary>
    /// A tool's result channel must be a channel of its own, not one a resource of the same
    /// registration streams over. Both front doors express demand on a channel as an ABSOLUTE
    /// <c>channel.listeners</c> count on that channel's topic: the result-channel registry counts
    /// listening holders, the resource coordinator counts MCP subscribers. One channel serving both
    /// would have each overwrite the other's count, and the app's producer would start and stop on
    /// whichever count was published last rather than on the demand that exists.
    /// </summary>
    private static string? ValidateResultChannel(ToolDefinition tool, IReadOnlySet<string> resourceChannels) =>
        tool.Binding?.ResultChannelId is { } channel && resourceChannels.Contains(channel)
            ? $"resultChannelId '{channel}' is also a resource's channel; a result channel must be a channel of its own"
            : null;

    /// <summary>
    /// Structural equality via the wire encoding: cheap (registrations are small,
    /// re-registration is not hot-path) and automatically covers every field —
    /// including nested JSON Schemas — without hand-maintained comparers.
    /// </summary>
    private static bool RegistrationsEquivalent(CapabilityRegistration a, CapabilityRegistration b) =>
        JsonSerializer.Serialize(a, PlatformJson.Options) == JsonSerializer.Serialize(b, PlatformJson.Options);

    private static string Shorten(string id) => id.Length > 8 ? id[..8] : id;
}
