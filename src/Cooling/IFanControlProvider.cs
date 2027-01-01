using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Cooling;

namespace Nexus.Service.Cooling;

/// <summary>
/// Write-path interface for fan control. Discovers controllable fan channels,
/// reads temperatures, and sets fan speeds via the hardware abstraction layer.
///
/// On Windows this is backed by LibreHardwareMonitor (motherboard SuperIO +
/// GPU fan headers). On macOS/Linux this returns empty data (no kernel-level
/// fan control APIs available).
/// </summary>
public interface IFanControlProvider
{
    /// <summary>All controllable fan channels discovered from hardware.</summary>
    IReadOnlyList<FanChannel> GetFanChannels();

    /// <summary>All available temperature sensors that can serve as curve input.</summary>
    IReadOnlyList<TemperatureSource> GetTemperatureSources();

    /// <summary>
    /// Only the sources owned by an external device (hub probes), for callers that must not pay
    /// for a platform sensor refresh. The default filters the full list; the composite overrides
    /// it to skip the motherboard provider entirely.
    /// </summary>
    IReadOnlyList<TemperatureSource> GetDeviceTemperatureSources()
    {
        var result = new List<TemperatureSource>();
        foreach (var s in GetTemperatureSources())
            if (!string.IsNullOrEmpty(s.DeviceId)) result.Add(s);
        return result;
    }

    /// <summary>Pump heads on an external device. The composite overrides it to skip the motherboard provider.</summary>
    IReadOnlyList<FanChannel> GetDevicePumpChannels()
    {
        var result = new List<FanChannel>();
        foreach (var c in GetFanChannels())
            if (c.Kind == FanKinds.Pump && !string.IsNullOrEmpty(c.DeviceId)) result.Add(c);
        return result;
    }

    /// <summary>
    /// Pump heads and fans on an external device from one channel read. GPU fans and the fans
    /// <see cref="IFanSensorOmissions"/> names are left out of the fans.
    /// </summary>
    DeviceCoolingChannels GetDeviceCoolingChannels()
    {
        var pumps = new List<FanChannel>();
        var fans = new List<FanChannel>();
        DeviceCoolingChannels.Split(GetFanChannels(), this as IFanSensorOmissions, pumps, fans);
        return new DeviceCoolingChannels(pumps, fans);
    }

    /// <summary>Read current temperature by sensor ID. Returns null if sensor not found.</summary>
    float? ReadTemperature(string sensorId);

    /// <summary><see cref="ReadTemperature(string)"/>, with <paramref name="ramReadsBlocked"/> true when it is null because reads of that RAM stick are refused, failed or paused, not because the sensor is missing.</summary>
    float? ReadTemperature(string sensorId, out bool ramReadsBlocked)
    {
        ramReadsBlocked = false;
        return ReadTemperature(sensorId);
    }

    /// <summary>Set duty cycle (0-100) on a fan channel as a user-intent manual
    /// override. Recorded in Cooling.ManualSpeeds so it survives a restart and
    /// counts toward "user broke out of the preset" detection.</summary>
    int SetFanSpeed(string channelId, int dutyPercent);

    /// <summary>Engine-driven duty write (curve engine). Drives the hardware
    /// the same way as <see cref="SetFanSpeed"/> but does NOT record to
    /// Cooling.ManualSpeeds - those entries are reserved for explicit user
    /// overrides. Otherwise the curve engine's per-tick writes would pollute
    /// the override dict and trip preset-derivation logic.</summary>
    void DriveFanSpeed(string channelId, int dutyPercent);

    /// <summary>
    /// Channels whose last duty write failed without throwing, each reported once. The curve engine skips a duty it
    /// already wrote, so without this a lost speed increase stays lost until the duty changes again.
    /// </summary>
    IReadOnlyCollection<string> TakeUnsentWrites() => Array.Empty<string>();

    /// <summary>Release fan channel back to BIOS/automatic control and drop
    /// its Cooling.ManualSpeeds entry - the user's explicit per-fan choice.</summary>
    void ReleaseFan(string channelId);

    /// <summary>
    /// True when <see cref="ReleaseFan"/> on this channel genuinely hands it back to the board or
    /// firmware (a wire write or a SuperIO default), so the thermal guard may take over a channel
    /// that is on hardware control and give it back afterwards. False for providers whose release
    /// only flips a software flag and leaves the last duty on the fan.
    /// </summary>
    bool ReleaseRestoresHardwareControl(string channelId) => false;

    /// <summary>Release all fans back to BIOS/automatic control. Preserves
    /// Cooling.ManualSpeeds: this runs on shutdown and profile switch, where
    /// the persisted intent must survive for CurveEngine's replay.</summary>
    void ReleaseAll();

    /// <summary>
    /// <see cref="ReleaseAll"/> for shutdown: a channel whose release would stop the fan for want of a
    /// board signal (a Lian Li wireless port) keeps the duty Nexus last gave it. Defaults to <see cref="ReleaseAll"/>.
    /// </summary>
    void ReleaseAllKeepingDrivenPorts() => ReleaseAll();

    /// <summary>
    /// Service stop: leaves every channel Nexus drove under hardware control, or at a safe duty where the
    /// device has no control mode of its own (<see cref="ShutdownHandBack"/>), with the write on the wire
    /// before this returns, since no worker tick follows. Defaults to <see cref="ReleaseAllKeepingDrivenPorts"/>,
    /// which is right for a provider whose release is already a synchronous write.
    /// </summary>
    void HandBackForShutdown(TimeSpan budget) => ReleaseAllKeepingDrivenPorts();

    /// <summary>The system just resumed from sleep. A provider that keeps a header in software control by
    /// writing only the duty must take control back on the next write, because firmware can reset the mode
    /// during sleep. Default: nothing to do.</summary>
    void RetakeControlAfterResume() { }

    /// <summary>
    /// Cooling mode: drives each channel to full speed without recording a manual duty. A channel
    /// that fails does not stop the rest.
    /// </summary>
    void DriveFansToFull(IReadOnlyList<string> channelIds)
    {
        foreach (var id in channelIds)
        {
            try { DriveFanSpeed(id, 100); }
            catch (Exception ex) { Console.Error.WriteLine($"[cooling] cooling-mode write to {id} failed: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Calibrate the given fans by ramping duty 100%→0% and measuring RPM at
    /// each step. Empty fanIds = calibrate all discovered fans. Results are
    /// persisted to IConfigStore. Runs all fans in parallel.
    /// </summary>
    Task<IReadOnlyList<FanCalibration>> CalibrateAsync(
        IReadOnlyList<string> fanIds,
        IProgress<FanCalibrationProgress> progress,
        CancellationToken ct);
}

/// <summary>Device-owned pumps and fans for the monitoring bridge.</summary>
/// <param name="FanNames">A copy of the Cooling-page renames keyed by channel or device id; null when none apply.</param>
public readonly record struct DeviceCoolingChannels(
    IReadOnlyList<FanChannel> Pumps,
    IReadOnlyList<FanChannel> Fans,
    IReadOnlyDictionary<string, string>? FanNames = null)
{
    internal static void Split(IReadOnlyList<FanChannel> channels, IFanSensorOmissions? omissions, List<FanChannel> pumps, List<FanChannel> fans)
    {
        foreach (var c in channels)
        {
            if (string.IsNullOrEmpty(c.DeviceId)) continue;
            if (c.Kind == FanKinds.Pump) pumps.Add(c);
            else if (c.Kind == FanKinds.Fan && !c.IsGpu && omissions?.OmitsFanSensor(c) != true) fans.Add(c);
        }
    }
}

/// <summary>
/// A fan source with fans the monitoring sensor list must not show: the platform list already
/// shows them, or no fan stands behind the channel. Their Cooling channels are unaffected.
/// </summary>
public interface IFanSensorOmissions
{
    bool OmitsFanSensor(FanChannel channel);
}
