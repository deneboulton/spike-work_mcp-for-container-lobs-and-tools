using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace Fdc3.Core.Intents;

// ============================================================================
// IntentRequestRouter — the wire face of the intent surface.
//
// AgentSessionRegistry owns the connection state machine and, in the Active state, hands any
// intent-typed frame here. This class binds the FDC3 request payload, drives IntentCatalog,
// and sends the bridge responses back on the same session — turning the catalog's neutral
// answers into `{ type, payload, meta }` envelopes with the bridge stamping `meta.sources`
// (this container's assigned Desktop Agent name) so a connected agent can tell who answered.
//
// findIntent / findIntentsByContext are synchronous registry reads and answer inline. A
// raiseIntent is two-phase and potentially slow (a human may need to approve), so it is driven
// on a background task and MUST NOT hold the receive loop: several raises from one agent can be
// in flight at once, and the session's outbound channel serializes the sends. The frame's
// JsonDocument is disposed the moment DeliverAsync returns, so anything the background task
// needs — the context especially — is CLONED out before the task starts.
// ============================================================================

/// <summary>Handles the intent-surface request frames an Active agent sends.</summary>
public interface IIntentRequestRouter
{
    /// <summary>True if <paramref name="type"/> is an intent-surface request this router answers.</summary>
    bool Handles(string type);

    /// <summary>
    /// Bind and answer one intent-surface frame. Returns once the request has been *accepted*
    /// (a synchronous find answers fully; a raise has queued phase 1 or a background task), never
    /// blocking on a slow handler.
    /// </summary>
    ValueTask HandleAsync(AgentSession session, BridgingFrame frame, CancellationToken ct);
}

public sealed class IntentRequestRouter(
    IIntentCatalog catalog,
    Fdc3BridgeOptions options,
    TimeProvider time,
    ILogger<IntentRequestRouter> log) : IIntentRequestRouter
{
    public bool Handles(string type) => type is
        IntentMessageTypes.FindIntentRequest or
        IntentMessageTypes.FindIntentsByContextRequest or
        IntentMessageTypes.RaiseIntentRequest;

    public ValueTask HandleAsync(AgentSession session, BridgingFrame frame, CancellationToken ct)
    {
        switch (frame.Type)
        {
            case IntentMessageTypes.FindIntentRequest:
                HandleFindIntent(session, frame);
                break;
            case IntentMessageTypes.FindIntentsByContextRequest:
                HandleFindIntentsByContext(session, frame);
                break;
            case IntentMessageTypes.RaiseIntentRequest:
                HandleRaiseIntent(session, frame, ct);
                break;
        }
        return ValueTask.CompletedTask;
    }

    private void HandleFindIntent(AgentSession session, BridgingFrame frame)
    {
        var req = frame.Bind<AgentRequestMessage>();
        var payload = frame.Payload.Deserialize<FindIntentRequestPayload>(Fdc3Json.Options);
        var requestUuid = req?.Meta.RequestUuid;
        if (payload is null || requestUuid is null)
        {
            log.LogWarning("fdc3 session {Session} sent a malformed findIntentRequest", session.SessionId);
            SendError(session, IntentMessageTypes.FindIntentResponse, BridgingError.MalformedMessage, requestUuid ?? "unknown", "malformed findIntentRequest");
            return;
        }

        var appIntent = catalog.FindIntent(payload.Intent, payload.Context, payload.ResultType);
        if (appIntent is null)
        {
            SendError(session, IntentMessageTypes.FindIntentResponse, ResolveError.NoAppsFound, requestUuid, $"no app registers intent '{payload.Intent}'");
            return;
        }
        SendSuccess(session, IntentMessageTypes.FindIntentResponse, new FindIntentSuccessResponsePayload { AppIntent = appIntent }, requestUuid);
    }

    private void HandleFindIntentsByContext(AgentSession session, BridgingFrame frame)
    {
        var req = frame.Bind<AgentRequestMessage>();
        var payload = frame.Payload.Deserialize<FindIntentsByContextRequestPayload>(Fdc3Json.Options);
        var requestUuid = req?.Meta.RequestUuid;
        if (payload is null || requestUuid is null)
        {
            log.LogWarning("fdc3 session {Session} sent a malformed findIntentsByContextRequest", session.SessionId);
            SendError(session, IntentMessageTypes.FindIntentsByContextResponse, BridgingError.MalformedMessage, requestUuid ?? "unknown", "malformed findIntentsByContextRequest");
            return;
        }

        var appIntents = catalog.FindIntentsByContext(payload.Context, payload.ResultType);
        SendSuccess(session, IntentMessageTypes.FindIntentsByContextResponse,
            new FindIntentsByContextSuccessResponsePayload { AppIntents = appIntents }, requestUuid);
    }

    private void HandleRaiseIntent(AgentSession session, BridgingFrame frame, CancellationToken ct)
    {
        var req = frame.Bind<AgentRequestMessage>();
        var payload = frame.Payload.Deserialize<RaiseIntentRequestPayload>(Fdc3Json.Options);
        var requestUuid = req?.Meta.RequestUuid;
        if (payload is null || requestUuid is null || string.IsNullOrEmpty(payload.App.AppId))
        {
            // A bridged raiseIntent MUST carry `app` (raiseIntentAgentRequest requires it); a
            // payload that won't bind or names no app is malformed, answered on phase 1.
            log.LogWarning("fdc3 session {Session} sent a malformed raiseIntentRequest", session.SessionId);
            SendError(session, IntentMessageTypes.RaiseIntentResponse, BridgingError.MalformedMessage, requestUuid ?? "unknown", "malformed raiseIntentRequest (missing app target?)");
            return;
        }

        // CLONE the context out of the frame: the JsonDocument backing `frame` is disposed the
        // instant DeliverAsync returns, and the raise runs on a background task that outlives it.
        var context = payload.Context.Clone();
        var intent = payload.Intent;
        var app = payload.App;

        _ = Task.Run(() => RunRaiseAsync(session, requestUuid, intent, context, app, ct), ct);
    }

    private async Task RunRaiseAsync(
        AgentSession session, string requestUuid, string intent, JsonElement context, AppIdentifier app, CancellationToken ct)
    {
        try
        {
            var outcome = await catalog.RaiseAsync(intent, context, app, ct).ConfigureAwait(false);
            switch (outcome)
            {
                case RaiseOutcome.Failed failed:
                    // Resolution failed before dispatch — a phase-1 (raiseIntentResponse) error.
                    SendError(session, IntentMessageTypes.RaiseIntentResponse, failed.Fdc3Error, requestUuid, failed.Detail);
                    return;

                case RaiseOutcome.Accepted accepted:
                    // Phase 1 early when the instance is already known (a live provider).
                    if (accepted.EarlyResolution is not null)
                    {
                        SendResolution(session, requestUuid, accepted.EarlyResolution);
                    }
                    try
                    {
                        var result = await accepted.Result.ConfigureAwait(false);
                        // A launch target's resolution was not known up front; answer it now,
                        // before the result, so the agent still sees the two phases in order.
                        if (accepted.EarlyResolution is null)
                        {
                            SendResolution(session, requestUuid, result.Resolution);
                        }
                        SendResult(session, requestUuid, result.Result);
                    }
                    catch (Fdc3IntentException ex)
                    {
                        // A failure after resolution is a result-phase (raiseIntentResultResponse)
                        // error; before it (a launch that never delivered) is still phase 1.
                        var type = accepted.EarlyResolution is null
                            ? IntentMessageTypes.RaiseIntentResponse
                            : IntentMessageTypes.RaiseIntentResultResponse;
                        SendError(session, type, ex.Fdc3Error, requestUuid, ex.Message);
                    }
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            // Bridge shutting down; the socket teardown will inform the agent.
        }
        catch (Exception ex)
        {
            log.LogError(ex, "fdc3 raise of '{Intent}' on session {Session} failed unexpectedly", intent, session.SessionId);
            SendError(session, IntentMessageTypes.RaiseIntentResponse, ResolveError.IntentDeliveryFailed, requestUuid, "internal error");
        }
    }

    private void SendResolution(AgentSession session, string requestUuid, IntentResolution resolution) =>
        SendSuccess(session, IntentMessageTypes.RaiseIntentResponse,
            new RaiseIntentSuccessResponsePayload { IntentResolution = resolution }, requestUuid);

    private void SendResult(AgentSession session, string requestUuid, IntentResult result) =>
        SendSuccess(session, IntentMessageTypes.RaiseIntentResultResponse,
            new RaiseIntentResultSuccessResponsePayload { IntentResult = result }, requestUuid);

    /// <summary>
    /// Send a bridge success response: the bridge stamps <c>meta.sources</c> with this
    /// container's assigned Desktop Agent name — a single-source response, since the container
    /// is the one agent that answered.
    /// </summary>
    private void SendSuccess<T>(AgentSession session, string type, T payload, string requestUuid) =>
        session.TrySend(new BridgeResponseMessage
        {
            Type = type,
            Payload = JsonSerializer.SerializeToElement(payload, Fdc3Json.Options),
            Meta = new BridgeResponseMeta
            {
                RequestUuid = requestUuid,
                ResponseUuid = Guid.NewGuid().ToString(),
                Timestamp = time.GetUtcNow(),
                Sources = [ContainerAgent],
            },
        });

    /// <summary>
    /// Send a bridge error response. Same <c>type</c> as the success message (the schemas keep
    /// the discriminator and swap only the payload/meta shape), with the FDC3 error literal in
    /// <c>payload.error</c> and the detail in <c>meta.errorDetails</c>.
    /// </summary>
    private void SendError(AgentSession session, string type, string fdc3Error, string requestUuid, string detail) =>
        session.TrySend(new BridgeErrorResponseMessage
        {
            Type = type,
            Payload = new ErrorResponsePayload { Error = fdc3Error },
            Meta = new BridgeErrorResponseMeta
            {
                RequestUuid = requestUuid,
                ResponseUuid = Guid.NewGuid().ToString(),
                Timestamp = time.GetUtcNow(),
                ErrorSources = [ContainerAgent],
                ErrorDetails = [detail],
            },
        });

    private DesktopAgentIdentifier ContainerAgent => new() { DesktopAgent = options.ContainerAgentName };
}
