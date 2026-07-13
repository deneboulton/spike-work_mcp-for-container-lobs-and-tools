using McpBridge.Core.Bus;
using McpBridge.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace McpBridge.Core.Bridge;

/// <summary>
/// The bridge side of the inverted-arrow sampling flow: it receives an app-initiated
/// <c>sampling.createMessage</c> request, hands it to the <see cref="ISamplingBroker"/> seam
/// (which asks a connected client's LLM), and returns the completion on the correlated
/// response — or a clean structured error when no connected client supports sampling.
///
/// <para><b>Topology decides only which topic it listens on</b> — the same shape as
/// <see cref="ControlPlane"/> choosing its control topic:</para>
/// <list type="bullet">
///   <item>app-direct: the app requests on <see cref="Topics.Sampling"/> and the bridge
///     answers directly.</item>
///   <item>kernel: the app requests on <see cref="Topics.Sampling"/>, the KERNEL forwards it
///     to the bridge on <see cref="Topics.KernelBridge"/> (mirroring how it forwards control
///     traffic) and relays the bridge's answer back along the same correlation. So the bridge
///     listens on the kernel-bridge link, alongside the control plane; both use
///     <c>HandleRequests</c> and decline requests that aren't theirs with
///     <see cref="IgnoreRequest"/>, the established shared-topic pattern.</item>
/// </list>
/// The correlation is honest and needs no new machinery: app→kernel and kernel→bridge are
/// each an ordinary correlated <c>request</c>, and the answer unwinds back through both,
/// exactly like a kernel-ingress invocation but in the opposite direction.
///
/// <para><b>Sampling has its own deadline.</b> A completion can take many seconds, so the
/// broker call is bounded by <see cref="BridgeOptions.SamplingTimeoutMs"/> — never a tool
/// raise deadline. The app's request timeout and (in kernel mode) the kernel's forward
/// timeout are the outer bounds; the bridge owns the real one.</para>
/// </summary>
public interface ISamplingCoordinator : IDisposable
{
    void Attach();
}

/// <inheritdoc cref="ISamplingCoordinator"/>
public sealed class SamplingCoordinator(
    IBusConnection bus,
    ISamplingBroker broker,
    BridgeOptions options,
    ILogger<SamplingCoordinator> log) : ISamplingCoordinator
{
    private readonly List<IDisposable> _subscriptions = [];
    private readonly bool _kernelMode = options.Topology == "kernel";

    /// <summary>Where the bridge listens for sampling requests (topology-dependent).</summary>
    private string ListenTopic => _kernelMode ? Topics.KernelBridge : Topics.Sampling;

    public void Attach()
    {
        _subscriptions.Add(bus.HandleRequests(ListenTopic, HandleAsync));
    }

    private async ValueTask<object?> HandleAsync(Envelope env, CancellationToken ct)
    {
        // Only our message on a possibly-shared topic (the kernel-bridge link also carries
        // capabilities.register). Decline anything else so the control plane can answer it.
        if (PayloadType.Of(env.Payload) != SamplingMessageTypes.CreateMessage)
        {
            return IgnoreRequest.Instance;
        }

        var message = PlatformJson.Deserialize<SamplingCreateMessage>(env.Payload);
        if (message?.Messages is null || message.Messages.Count == 0)
        {
            throw new PlatformBusException(ErrorCodes.ProtocolError, "malformed sampling.createMessage payload");
        }

        var request = new SamplingRequest(
            message.AppId,
            [.. message.Messages.Select(m => new SamplingChatTurn(m.Role, m.Text))],
            message.SystemPrompt,
            message.MaxTokens);

        // Sampling's own deadline — decoupled from any tool raise budget. A slow model
        // completion fails here as a clean TIMEOUT rather than hanging the desk.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(options.SamplingTimeoutMs));

        SamplingOutcome outcome;
        try
        {
            outcome = await broker.CompleteAsync(request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("sampling for {AppId} timed out after {Timeout}ms", message.AppId, options.SamplingTimeoutMs);
            throw new PlatformBusException(
                ErrorCodes.Timeout,
                $"the sampling request timed out after {options.SamplingTimeoutMs / 1000}s waiting for the client's LLM");
        }

        if (outcome.Kind == SamplingResultKind.NoCapableClient)
        {
            // Honest, capability-gated error the desk renders in-UI. NO_HANDLER is the taxonomy's
            // "nothing can serve this" — precisely the case: no connected MCP session declared
            // the sampling capability, so there is no LLM for the bridge to ask.
            log.LogInformation("sampling for {AppId} declined: no connected client supports sampling", message.AppId);
            throw new PlatformBusException(
                ErrorCodes.NoHandler,
                "no connected agent client supports sampling — connect an MCP client that declares the sampling capability (e.g. MCP Inspector) and try again");
        }

        log.LogInformation("sampling for {AppId} completed via {Model}", message.AppId, outcome.Model ?? "(unspecified model)");
        return new SamplingResultMessage
        {
            Text = outcome.Text ?? string.Empty,
            Model = outcome.Model,
            StopReason = outcome.StopReason,
        };
    }

    public void Dispose()
    {
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}
