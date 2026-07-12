using System.Text.Json;
using McpBridge.Core.Protocol;

namespace McpBridge.Core.Registry;

/// <summary>
/// The bridge's copy of the kernel's launch metadata (`kernel.registry` pushes):
/// apps the container could START to handle a named intent, as declared by the
/// hosted app registry.
///
/// This is intentionally a separate store from <see cref="CapabilityRegistry"/>
/// rather than a "latent" flag on registrations, because the two hold different
/// kinds of truth. The capability registry holds contracts — schemas a running
/// app actually declared, which the bridge validates against. This directory
/// holds hints — an intent name and a launchable appId, nothing more. Merging
/// them would invite exactly the mistake the design forbids: exposing tools whose
/// schemas nobody has seen. Launchable apps only ever surface as extra
/// `targetAppId` candidates on tools that a LIVE provider already defines.
///
/// Empty in app-direct topology (nothing pushes to it), which lets ToolCatalog
/// treat both topologies identically.
/// </summary>
public interface ILaunchDirectory
{
    /// <summary>Raised only on a real content change — same spam-avoidance rule as the registry.</summary>
    event Action? Changed;

    void Set(IReadOnlyList<LaunchableApp> apps);
    IReadOnlyList<LaunchableApp> All();
    LaunchableApp? Get(string appId);
    IReadOnlyList<LaunchableApp> DeclaringIntent(string intent);
}

public sealed class LaunchDirectory : ILaunchDirectory
{
    private readonly Lock _gate = new();
    private IReadOnlyList<LaunchableApp> _apps = [];
    private string _fingerprint = "[]";

    /// <summary>Raised only on a real content change — same spam-avoidance rule as the registry.</summary>
    public event Action? Changed;

    public void Set(IReadOnlyList<LaunchableApp> apps)
    {
        var fingerprint = JsonSerializer.Serialize(apps, PlatformJson.Options);
        lock (_gate)
        {
            if (fingerprint == _fingerprint) return;
            _apps = [.. apps];
            _fingerprint = fingerprint;
        }
        Changed?.Invoke();
    }

    public IReadOnlyList<LaunchableApp> All()
    {
        lock (_gate) return _apps;
    }

    public LaunchableApp? Get(string appId)
    {
        lock (_gate) return _apps.FirstOrDefault(a => a.AppId == appId);
    }

    public IReadOnlyList<LaunchableApp> DeclaringIntent(string intent)
    {
        lock (_gate) return [.. _apps.Where(a => a.Intents.Contains(intent))];
    }
}
