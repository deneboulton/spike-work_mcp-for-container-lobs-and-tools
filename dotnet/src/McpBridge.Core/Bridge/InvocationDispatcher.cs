using System.Text.Json;
using System.Text.Json.Nodes;
using McpBridge.Core.Bus;
using McpBridge.Core.Protocol;

namespace McpBridge.Core.Bridge;

/// <summary>
/// A fully resolved tool call, ready to execute: ToolCatalog has already picked
/// the provider, validated the arguments, and computed the deadline. What remains
/// is pure delivery — and delivery is the one thing that differs by topology,
/// which is why it hides behind this seam.
/// </summary>
public sealed record ResolvedInvocation
{
    public required ToolBinding Binding { get; init; }
    /// <summary>Validated tool arguments (a JSON object).</summary>
    public required JsonElement Arguments { get; init; }
    public required string TargetAppId { get; init; }
    /// <summary>
    /// Null when the target is a launchable (not currently running) app — only the
    /// kernel topology can honour that, by having the Interop Router start it.
    /// </summary>
    public string? TargetInstanceId { get; init; }
    public required TimeSpan Timeout { get; init; }
}

public interface IInvocationDispatcher
{
    /// <summary>
    /// Deliver the resolved invocation and await the correlated reply.
    ///
    /// <paramref name="progress"/> is an optional, advisory sink for interim hop
    /// narration (the neutral <see cref="InvocationProgress"/> shape — no MCP SDK here;
    /// the Server layer maps it to <c>notifications/progress</c>). Only the kernel
    /// topology has hops to narrate, so only <see cref="KernelIngressDispatcher"/> ever
    /// reports; <see cref="DirectInvocationDispatcher"/> ignores it by design (app-direct
    /// raises the intent itself — there is no launch, no router, nothing to report). A
    /// null sink, or a caller that never wired one, is the exact pre-progress behaviour.
    /// </summary>
    Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct);
}

/// <summary>
/// App-direct delivery: the bridge is a first-class peer on the platform bus and
/// raises the intent (or hits the request topic) itself. This was the only
/// dispatcher before the kernel topology existed — extracting it unchanged is the
/// proof that the topology swap is a delivery concern, not a re-architecture.
/// </summary>
public sealed class DirectInvocationDispatcher(IBusConnection bus) : IInvocationDispatcher
{
    public Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct)
    {
        // App-direct emits NO progress by design: there is no kernel/router hop to
        // narrate — the bridge raises the intent or hits the request topic itself, in
        // one bus round-trip. That asymmetry with the kernel topology is intentional and
        // documented (ARCHITECTURE.md), so `progress` is deliberately unused here.
        return invocation.Binding.Type switch
        {
            "intent" => RaiseIntentAsync(invocation, ct),
            "request" => bus.RequestAsync(invocation.Binding.Topic!, invocation.Arguments, invocation.Timeout, ct),
            _ => throw new PlatformBusException(ErrorCodes.Internal, $"unsupported binding '{invocation.Binding.Type}'"),
        };
    }

    private Task<JsonElement> RaiseIntentAsync(ResolvedInvocation invocation, CancellationToken ct)
    {
        if (invocation.TargetInstanceId is null)
        {
            // A launch target needs someone able to open windows; the bridge can't.
            throw new PlatformBusException(
                ErrorCodes.NoHandler,
                $"'{invocation.TargetAppId}' is not running, and launching apps requires the kernel topology");
        }

        // Tool arguments become the FDC3-style context, stamped with the registered type.
        var context = JsonNode.Parse(invocation.Arguments.GetRawText())!.AsObject();
        context["type"] = invocation.Binding.ContextType;
        var payload = new IntentRaiseMessage
        {
            Intent = invocation.Binding.Intent!,
            Context = JsonSerializer.SerializeToElement(context, PlatformJson.Options),
            Target = new IntentTarget { AppId = invocation.TargetAppId, InstanceId = invocation.TargetInstanceId },
        };
        return bus.RequestAsync(Topics.Intent(invocation.Binding.Intent!), payload, invocation.Timeout, ct);
    }
}

/// <summary>
/// Kernel-topology delivery: the bridge behaves as a satellite and submits the
/// invocation through the kernel's validated ingress; the Interop Router carries
/// it the rest of the way (raising on the platform topics, or launching the
/// target app first when it isn't running).
///
/// Deadline layering: the invocation carries the tool's timeout for the inner
/// hops to budget against (kernel −250ms → router −500ms → app), while the outer
/// bus wait gets a small grace on top — so when a deadline is truly blown, the
/// most specific error (the app's, then the router's) is the one that wins the
/// race back to the MCP client, not an opaque outer-hop timeout.
/// </summary>
public sealed class KernelIngressDispatcher(IBusConnection bus) : IInvocationDispatcher
{
    private static readonly TimeSpan OuterGrace = TimeSpan.FromMilliseconds(500);

    public Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct)
    {
        var message = new KernelIngressMessage
        {
            Invocation = new Invocation
            {
                Type = invocation.Binding.Type,
                Intent = invocation.Binding.Intent,
                ContextType = invocation.Binding.ContextType,
                Topic = invocation.Binding.Topic,
                Payload = invocation.Arguments,
                Target = new IntentTarget
                {
                    AppId = invocation.TargetAppId,
                    InstanceId = invocation.TargetInstanceId,
                },
                TimeoutMs = (int)invocation.Timeout.TotalMilliseconds,
            },
        };

        // When no one is listening for progress, use the plain overload — zero added
        // work on the hot path. Otherwise adapt the bus's JsonElement progress frames
        // into the neutral InvocationProgress shape the caller wants. Progress arrives
        // on the SAME ingress correlation as the eventual response (kernel → bridge),
        // and the bus routes it to this onProgress sink without settling the request.
        if (progress is null)
        {
            return bus.RequestAsync(Topics.KernelIngress, message, invocation.Timeout + OuterGrace, ct);
        }
        return bus.RequestAsync(
            Topics.KernelIngress,
            message,
            invocation.Timeout + OuterGrace,
            onProgress: frame =>
            {
                var parsed = PlatformJson.Deserialize<InvocationProgress>(frame);
                if (parsed is not null) progress.Report(parsed);
            },
            ct);
    }
}
