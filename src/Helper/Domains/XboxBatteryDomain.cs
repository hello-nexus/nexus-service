#if WINDOWS
using System;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.Battery;
using Nexus.Service.Serialization;

namespace Nexus.Service.Helper.Domains;

/// <summary>Service-side facade for arming the helper's Xbox battery polling.</summary>
[SupportedOSPlatform("windows")]
public static class XboxBatteryCommands
{
    public static Task SetWatchAsync(HelperConnection conn, bool enabled, CancellationToken ct = default)
    {
        return conn.SendAsync(
            type: XboxBatteryMapping.WatchType,
            payload: new XboxBatteryWatchPayload { Enabled = enabled },
            payloadType: AppJsonContext.Default.XboxBatteryWatchPayload,
            ct: ct);
    }
}

/// <summary>Helper-side handler binding <c>battery.xboxWatch</c> to the pusher's arm switch.</summary>
[SupportedOSPlatform("windows")]
public sealed class XboxBatteryHandler
{
    private readonly Action<bool> _onWatchChanged;

    public XboxBatteryHandler(Action<bool> onWatchChanged) => _onWatchChanged = onWatchChanged;

    public void Register(HelperHandlerRegistry registry)
    {
        registry.Register(XboxBatteryMapping.WatchType, (env, _) =>
        {
            try
            {
                var enabled = env.Payload is not null
                    && JsonSerializer.Deserialize(env.Payload.Value, AppJsonContext.Default.XboxBatteryWatchPayload)?.Enabled == true;
                _onWatchChanged(enabled);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[xbox-battery] arm failed: {ex.Message}");
            }
            return Task.FromResult(env.Ok());
        });
    }
}
#endif
