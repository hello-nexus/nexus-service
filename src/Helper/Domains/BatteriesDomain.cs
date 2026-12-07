#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.Battery;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper.Domains;

// Service-to-helper push of the peripheral battery rows, on connect and whenever they change, so the tray
// tooltip and Batteries submenu follow without polling. JSON registration lives in AppJsonContext.
[SupportedOSPlatform("windows")]
public static class BatteriesCommands
{
    public static Task PushSnapshotAsync(HelperRegistry registry, TrayBatteriesPayload payload, CancellationToken ct = default)
    {
        return registry.SendToAllAsync(conn => conn.SendAsync(
            type: TrayBatterySnapshot.Type,
            payload: payload,
            payloadType: AppJsonContext.Default.TrayBatteriesPayload,
            ct: ct));
    }
}

[SupportedOSPlatform("windows")]
public sealed class BatteriesSnapshotHandler
{
    private readonly Action<TrayBatteriesPayload> _onSnapshot;

    public BatteriesSnapshotHandler(Action<TrayBatteriesPayload> onSnapshot)
    {
        _onSnapshot = onSnapshot;
    }

    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register(TrayBatterySnapshot.Type, (env, _) =>
        {
            if (env.Payload is null)
            {
                return Task.FromResult(env.Ok());
            }
            var p = JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.TrayBatteriesPayload);
            if (p is not null)
            {
                _onSnapshot(p);
            }
            return Task.FromResult(env.Ok());
        });
    }
}
#endif
