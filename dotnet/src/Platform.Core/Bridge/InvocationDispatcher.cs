using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Platform.Core.Bus;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;

namespace Platform.Core.Bridge;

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
    /// null sink, or a caller that never wired one, simply gets no narration.
    /// </summary>
    Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct);
}

/// <summary>
/// The measurement both dispatchers share, written once so the two topologies cannot end up
/// reporting the same event under different tags — which would make "did the kernel hop cost
/// us anything?" unanswerable, the one comparison the topology split exists to allow.
///
/// The span wraps the delivery only, and it is the last span the BRIDGE records — but not the
/// end of the trace: the envelope that leaves under it carries the span as its
/// <c>traceparent</c> (see <c>BusConnection</c>), so the container legs (kernel → router →
/// app) can record theirs beneath it. Whether they do is the container side's business; the
/// bridge's half is to hand the context over, on every topology, and never to lose it. The
/// trace does still stop at the FDC3 socket — those frames are spec-fixed. See ARCHITECTURE.md
/// "Why the trace stops at the FDC3 boundary".
/// </summary>
internal static class DispatchInstrumentation
{
    public static async Task<JsonElement> MeasureAsync(
        BridgeDiagnostics? diagnostics,
        string topology,
        ResolvedInvocation invocation,
        Func<Task<JsonElement>> deliver)
    {
        if (diagnostics is null) return await deliver().ConfigureAwait(false);

        var binding = invocation.Binding.Type;
        var target = invocation.TargetAppId;
        var active = new KeyValuePair<string, object?>(DiagnosticTags.Topology, topology);
        using var activity = diagnostics.StartDispatch(topology, binding, target);
        var started = Stopwatch.GetTimestamp();
        var outcome = DiagnosticOutcomes.Ok;
        diagnostics.DispatchActive.Add(1, active);
        try
        {
            return await deliver().ConfigureAwait(false);
        }
        catch (PlatformBusException ex)
        {
            // A blown deadline and a handler that threw are different operational facts and the
            // p99 must not blur them: one says the container is slow, the other that it is broken.
            outcome = ex.Code == ErrorCodes.Timeout ? DiagnosticOutcomes.Timeout : DiagnosticOutcomes.Error;
            throw;
        }
        catch (OperationCanceledException)
        {
            // Ahead of the generic arm on purpose: a withdrawn call is not a broken one. This is
            // the ordinary shape of an MCP tasks/cancel, a client that hung up mid-call, and host
            // shutdown — all three would otherwise inflate the container's error rate.
            outcome = DiagnosticOutcomes.Cancelled;
            throw;
        }
        catch
        {
            outcome = DiagnosticOutcomes.Error;
            throw;
        }
        finally
        {
            diagnostics.DispatchActive.Add(-1, active);
            diagnostics.RecordDispatch(activity, topology, binding, target, outcome,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}

/// <summary>
/// App-direct delivery: the bridge is a first-class peer on the platform bus and
/// raises the intent (or hits the request topic) itself. This was the only
/// dispatcher before the kernel topology existed — extracting it unchanged is the
/// proof that the topology swap is a delivery concern, not a re-architecture.
/// </summary>
public sealed class DirectInvocationDispatcher(IBusConnection bus, BridgeDiagnostics? diagnostics = null) : IInvocationDispatcher
{
    /// <summary>The <see cref="DiagnosticTags.Topology"/> value this dispatcher reports under — the same literal <c>BridgeOptions.Topology</c> selects it by.</summary>
    private const string TopologyTag = "app-direct";

    public Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct)
    {
        // App-direct emits NO progress by design: there is no kernel/router hop to
        // narrate — the bridge raises the intent or hits the request topic itself, in
        // one bus round-trip. That asymmetry with the kernel topology is intentional and
        // documented (ARCHITECTURE.md), so `progress` is deliberately unused here.
        return DispatchInstrumentation.MeasureAsync(diagnostics, TopologyTag, invocation, () => invocation.Binding.Type switch
        {
            "intent" => RaiseIntentAsync(invocation, ct),
            "request" => bus.RequestAsync(invocation.Binding.Topic!, invocation.Arguments, invocation.Timeout, ct),
            _ => throw new PlatformBusException(ErrorCodes.Internal, $"unsupported binding '{invocation.Binding.Type}'"),
        });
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
public sealed class KernelIngressDispatcher(IBusConnection bus, BridgeDiagnostics? diagnostics = null) : IInvocationDispatcher
{
    private static readonly TimeSpan OuterGrace = TimeSpan.FromMilliseconds(500);

    /// <summary>The <see cref="DiagnosticTags.Topology"/> value this dispatcher reports under.</summary>
    private const string TopologyTag = "kernel";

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
        return DispatchInstrumentation.MeasureAsync(diagnostics, TopologyTag, invocation, () =>
        {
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
        });
    }
}
