using System.Text.Json;
using McpBridge.Core.Bridge;
using McpBridge.Core.Protocol;
using static McpBridge.Core.Tests.TestHelpers;

namespace McpBridge.Core.Tests;

/// <summary>
/// Progress at the delivery seam: the kernel dispatcher surfaces upstream narration,
/// the direct dispatcher emits none by design. These stand up a real bus pair and a fake
/// kernel/app that narrates, proving the JsonElement → InvocationProgress adaptation and
/// the app-direct asymmetry.
/// </summary>
public class InvocationDispatcherTests
{
    private static ResolvedInvocation Intent(string appId = "fx-sales", string? instanceId = "sales-1") => new()
    {
        Binding = new ToolBinding { Type = "intent", Intent = "CreateFxOrder", ContextType = "demo.fx.order" },
        Arguments = JsonOf("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
        TargetAppId = appId,
        TargetInstanceId = instanceId,
        Timeout = TimeSpan.FromMilliseconds(500),
    };

    [Fact]
    public async Task Kernel_dispatcher_surfaces_interim_progress_then_the_result()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        // Stand in for the kernel: answer ingress, but narrate two frames on the way.
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        kernelBus.HandleRequests(Topics.KernelIngress, (env, _) =>
        {
            kernelBus.ReportProgress(env, new InvocationProgress { Progress = 1, Message = "launching fx-sales…" });
            kernelBus.ReportProgress(env, new InvocationProgress { Progress = 2, Message = "raising intent" });
            return ValueTask.FromResult<object?>(new { status = "QUOTED" });
        });

        var dispatcher = new KernelIngressDispatcher(bridgeBus);
        var frames = new List<InvocationProgress>();
        var progress = new Progress<InvocationProgress>(f => { lock (frames) frames.Add(f); });

        var result = await dispatcher.DispatchAsync(Intent(), progress, CancellationToken.None);

        Assert.Equal("QUOTED", result.GetProperty("status").GetString());
        // Progress<T> marshals to the captured context; give it a beat to flush.
        await Eventually(() => frames.Count == 2);
        Assert.Equal(["launching fx-sales…", "raising intent"], frames.Select(f => f.Message));
        Assert.Equal([1d, 2d], frames.Select(f => f.Progress));
    }

    [Fact]
    public async Task Kernel_dispatcher_works_when_no_progress_sink_is_supplied()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        kernelBus.HandleRequests(Topics.KernelIngress, (env, _) =>
        {
            kernelBus.ReportProgress(env, new InvocationProgress { Progress = 1, Message = "ignored" });
            return ValueTask.FromResult<object?>(new { status = "QUOTED" });
        });

        var dispatcher = new KernelIngressDispatcher(bridgeBus);
        var result = await dispatcher.DispatchAsync(Intent(), progress: null, CancellationToken.None);
        Assert.Equal("QUOTED", result.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Direct_dispatcher_emits_no_progress_by_design()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-sales");
        appBus.HandleRequests(Topics.Intent("CreateFxOrder"), (_, _) =>
            ValueTask.FromResult<object?>(new { status = "QUOTED" }));

        var dispatcher = new DirectInvocationDispatcher(bridgeBus);
        var frames = new List<InvocationProgress>();
        var progress = new Progress<InvocationProgress>(f => { lock (frames) frames.Add(f); });

        var result = await dispatcher.DispatchAsync(Intent(instanceId: "sales-1"), progress, CancellationToken.None);

        Assert.Equal("QUOTED", result.GetProperty("status").GetString());
        // App-direct has no hops to narrate — the sink is never invoked.
        await Task.Delay(50);
        Assert.Empty(frames);
    }
}
