using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Models.Update;
using Nexus.Service.Serialization;
using Nexus.Service.Update;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read-only diagnostics tool: Nexus app update status backing GET /update/status, plus per-device firmware status backing GET /devices/firmware/status.</summary>
public sealed class GetUpdateStatusTool : IMcpTool
{
    private readonly UpdateService _update;
    private readonly DeviceManager _devices;
    private readonly BundledFirmwareCatalog _catalog;
    private long _lastCheckTicks = long.MinValue;

    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(10);
    internal Func<long> NowTicks { get; set; } = () => Environment.TickCount64;

    public GetUpdateStatusTool(UpdateService update, DeviceManager devices, BundledFirmwareCatalog catalog)
    {
        _update = update;
        _devices = devices;
        _catalog = catalog;
    }

    public string Name => "get_update_status";
    public string Title => "Update Status";

    public string Description =>
        "Returns the Nexus app's own update state (current and available version, whether an update " +
        "is available, the last check error if any, and the update mode) plus firmware status for " +
        "every connected device that has a bundled firmware image (device, current version, available " +
        "version, whether an update is available). Call this when asked whether Nexus or a device's " +
        "firmware is up to date. Pass check:true to ask the update server again first, at most once every 10 minutes (checkThrottled says it was skipped). " +
        "It is the Check now button: in the user's download or always mode a newer version may be downloaded and staged, as it would be anyway; it never installs or restarts.";

    public McpCapability Capability => McpCapability.Telemetry;
    public bool ReadOnly => true;
    public bool IsAudited(JsonElement? args) => McpArgs.BoolArg(args, "check");

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{\"check\":{\"type\":\"boolean\",\"description\":\"true checks for a new Nexus version now before answering.\"}},\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        if (McpArgs.CheckBool(args, "check") is { } wrongCheck)
        {
            return McpToolExecutionResult.Error(wrongCheck);
        }
        var throttled = false;
        UpdateStatusResponse status;
        if (McpArgs.BoolArg(args, "check"))
        {
            var now = NowTicks();
            var last = Interlocked.Read(ref _lastCheckTicks);
            // Only the caller whose swap wins runs the check, so two at once cannot both go out.
            if ((last != long.MinValue && now - last < (long)CheckInterval.TotalMilliseconds)
                || Interlocked.CompareExchange(ref _lastCheckTicks, now, last) != last)
            {
                throttled = true;
                status = _update.Status;
            }
            else
            {
                status = await _update.CheckNowAsync(ct).ConfigureAwait(false);
            }
        }
        else
        {
            status = _update.Status;
        }
        var devices = new List<McpFirmwareStatus>();
        foreach (var d in _devices.GetAll())
        {
            if (!d.Connected)
            {
                continue;
            }

            var available = _catalog.GetLatestVersion(d.FirmwareType);
            if (string.IsNullOrEmpty(available))
            {
                continue;
            }

            devices.Add(new McpFirmwareStatus
            {
                Device = d.Name,
                CurrentVersion = d.FirmwareVersion,
                AvailableVersion = available,
                UpdateAvailable = BundledFirmwareCatalog.IsNewer(available, d.FirmwareVersion),
            });
        }

        var result = new McpUpdateStatusResult
        {
            CurrentVersion = status.CurrentVersion,
            AvailableVersion = status.LatestVersion,
            UpdateAvailable = status.UpdateAvailable,
            LastCheckError = status.LastCheckError,
            UpdateMode = status.UpdateMode,
            Devices = devices,
            CheckThrottled = throttled,
        };
        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpUpdateStatusResult);
        return McpToolExecutionResult.Ok(json);
    }
}
