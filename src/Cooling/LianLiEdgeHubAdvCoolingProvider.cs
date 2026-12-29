using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.LianLiEdgeHubAdv;

namespace Nexus.Service.Cooling;

/// <summary>
/// Read-only temperature provider for the Lian Li EDGE Hub ADV. Exposes two Cooler-category
/// temperature sources (also usable as fan-curve inputs); provides no fan control.
/// </summary>
public sealed class LianLiEdgeHubAdvCoolingProvider : IFanControlProvider, ICoolingProvider
{
    private const string IdPrefix = LianLiEdgeHubAdvProtocol.DeviceId + ":";

    private readonly LianLiEdgeHubAdvHub _hub;

    public LianLiEdgeHubAdvCoolingProvider(LianLiEdgeHubAdvHub hub)
    {
        _hub = hub;
    }

    public static bool IsEdgeHubAdvId(string id) =>
        !string.IsNullOrEmpty(id) && id.StartsWith(IdPrefix, StringComparison.Ordinal);

    // ── IFanControlProvider ──

    public IReadOnlyList<FanChannel> GetFanChannels() => Array.Empty<FanChannel>();

    public IReadOnlyList<TemperatureSource> GetTemperatureSources()
    {
        if (_hub.CurrentReading is not { } reading)
        {
            return Array.Empty<TemperatureSource>();
        }

        return new[]
        {
            new TemperatureSource
            {
                Id = LianLiEdgeHubAdvProtocol.Temp1SensorId,
                Name = LianLiEdgeHubAdvProtocol.Temp1Name,
                Category = "Hub",
                Value = reading.Temp1C,
                DeviceId = LianLiEdgeHubAdvProtocol.DeviceId,
                DeviceName = LianLiEdgeHubAdvProtocol.ProductName,
            },
            new TemperatureSource
            {
                Id = LianLiEdgeHubAdvProtocol.Temp2SensorId,
                Name = LianLiEdgeHubAdvProtocol.Temp2Name,
                Category = "Hub",
                Value = reading.Temp2C,
                DeviceId = LianLiEdgeHubAdvProtocol.DeviceId,
                DeviceName = LianLiEdgeHubAdvProtocol.ProductName,
            },
        };
    }

    public float? ReadTemperature(string sensorId)
    {
        if (!IsEdgeHubAdvId(sensorId) || _hub.CurrentReading is not { } reading)
        {
            return null;
        }

        return sensorId switch
        {
            LianLiEdgeHubAdvProtocol.Temp1SensorId => reading.Temp1C,
            LianLiEdgeHubAdvProtocol.Temp2SensorId => reading.Temp2C,
            _ => null,
        };
    }

    public int SetFanSpeed(string channelId, int dutyPercent) => CoolingSafety.ClampDuty(dutyPercent);

    public void DriveFanSpeed(string channelId, int dutyPercent) { }

    public void ReleaseFan(string channelId) { }

    public void ReleaseAll() { }

    public Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
        IReadOnlyList<string> fanIds,
        IProgress<FanCalibrationProgress> progress,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FanCalibration>>(Array.Empty<FanCalibration>());

    // ── ICoolingProvider ──

    public IReadOnlyList<CoolingComponent> GetAll() => Array.Empty<CoolingComponent>();
}
