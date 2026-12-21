#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper.Domains;

// Payload for perfoverlay.state. Service-to-helper push on connect and whenever the
// overlay switch changes, so the tray item's checkmark follows it without polling.
public sealed class PerfOverlayStatePayload
{
    public string Mode { get; set; } = Nexus.Service.PerfOverlay.PerfOverlayRules.ModeOff;
}

// Payload for perfoverlay.toggle. Helper-to-service when the user picks the tray item.
public sealed class PerfOverlayTogglePayload
{
}

[SupportedOSPlatform("windows")]
public static class PerfOverlayCommands
{
    public const string StateType = "perfoverlay.state";
    public const string ToggleType = "perfoverlay.toggle";

    public static Task PushStateAsync(HelperRegistry registry, string mode, CancellationToken ct = default)
    {
        var conn = registry.GetAny();
        if (conn is null)
        {
            return Task.CompletedTask;
        }
        return conn.SendAsync(
            type: StateType,
            payload: new PerfOverlayStatePayload { Mode = mode },
            payloadType: AppJsonContext.Default.PerfOverlayStatePayload,
            ct: ct);
    }
}

[SupportedOSPlatform("windows")]
public sealed class PerfOverlayStateHandler
{
    private readonly Action<string> _onState;

    public PerfOverlayStateHandler(Action<string> onState)
    {
        _onState = onState;
    }

    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register(PerfOverlayCommands.StateType, (env, _) =>
        {
            if (env.Payload is null)
            {
                return Task.FromResult(env.Ok());
            }
            var p = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.PerfOverlayStatePayload);
            if (p is not null)
            {
                _onState(p.Mode);
            }
            return Task.FromResult(env.Ok());
        });
    }
}
#endif
