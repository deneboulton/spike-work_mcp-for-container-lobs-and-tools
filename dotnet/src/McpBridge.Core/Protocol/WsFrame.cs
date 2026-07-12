namespace McpBridge.Core.Protocol;

/// <summary>
/// Frames used by the dev-mode WebSocket hub.
/// Keep in sync with packages/interop/src/transport/wsFrames.ts.
/// </summary>
public sealed record WsFrame
{
    /// <summary>"sub" | "unsub" | "env" | "ping" | "pong".</summary>
    public required string Type { get; init; }
    public List<string>? Topics { get; init; }
    public Envelope? Envelope { get; init; }
    public long? Ts { get; init; }
}

public static class WsFrameTypes
{
    public const string Sub = "sub";
    public const string Unsub = "unsub";
    public const string Env = "env";
    public const string Ping = "ping";
    public const string Pong = "pong";
}
