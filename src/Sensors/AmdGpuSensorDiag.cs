using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Nexus.Service.Sensors;

/// <summary>Snapshot of an AMD GPU after LHM initialization, free of LHM types so gating and formatting test on every platform.</summary>
internal readonly record struct AmdGpuDiagInput(
    string HardwareId,
    string Name,
    string? PnpDeviceId,
    uint PciDeviceId,
    long DriverUmdVersion,
    int OverdriveApiLevel,
    bool OverdriveApiSupported,
    int AsicFamilyId,
    bool PmLogStarted,
    bool HasTemperatureSensor,
    int TotalSensorCount,
    string? InitDiagnostics);

/// <summary>
/// Formats a one-time [amd-sensors] diagnostic log line when an AMD GPU ends up with no Temperature sensors.
/// Never repeats for the same GPU id within a service run.
/// </summary>
internal sealed class AmdGpuSensorDiag
{
    private const uint AmdVendorId = 0x1002;
    private static readonly Regex PnpDevIdRegex = new(@"DEV_([0-9A-Fa-f]{4})", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _lock = new();
    private readonly HashSet<string> _logged = new(StringComparer.Ordinal);
    private bool _adapterListLogged;

    public bool TryFormatAdapterListOnce(string? adapterListDiagnostics, out string message)
    {
        if (string.IsNullOrWhiteSpace(adapterListDiagnostics))
        {
            message = string.Empty;
            return false;
        }

        lock (_lock)
        {
            if (_adapterListLogged)
            {
                message = string.Empty;
                return false;
            }

            _adapterListLogged = true;
        }

        message = $"[amd-adapters] {adapterListDiagnostics.Trim()}";
        return true;
    }

    public bool TryFormatOnce(AmdGpuDiagInput input, out string message)
    {
        if (input.HasTemperatureSensor)
        {
            message = string.Empty;
            return false;
        }

        var key = string.IsNullOrEmpty(input.HardwareId) ? input.Name : input.HardwareId;
        lock (_lock)
        {
            if (!_logged.Add(key))
            {
                message = string.Empty;
                return false;
            }
        }

        var pciDevice = FormatPciDeviceId(input.PciDeviceId, input.PnpDeviceId);
        var driver = FormatUmdVersion(input.DriverUmdVersion);
        var calls = string.IsNullOrWhiteSpace(input.InitDiagnostics) ? "none" : input.InitDiagnostics;
        var name = string.IsNullOrWhiteSpace(input.Name) ? "unknown" : input.Name.Trim();
        var hwId = string.IsNullOrWhiteSpace(input.HardwareId) ? "unknown" : input.HardwareId;

        message =
            $"[amd-sensors] {hwId} name=\"{name}\" pciDevice={pciDevice} driver={driver} " +
            $"overdrive=v{input.OverdriveApiLevel}(supported={input.OverdriveApiSupported}) " +
            $"family={input.AsicFamilyId} pmLog={input.PmLogStarted} sensors={input.TotalSensorCount} tempSensors=0 " +
            $"calls=[{calls}]";
        return true;
    }

    internal static string FormatUmdVersion(long umdVersion)
    {
        if (umdVersion <= 0) return "unknown";
        var v = (ulong)umdVersion;
        return $"{v >> 48}.{(v >> 32) & 0xFFFF}.{(v >> 16) & 0xFFFF}.{v & 0xFFFF}";
    }

    internal static string FormatPciDeviceId(uint pciDeviceId, string? pnpDeviceId)
    {
        if (pciDeviceId != 0)
        {
            return $"0x{pciDeviceId:X4}";
        }

        return ParsePciDeviceId(pnpDeviceId) ?? "unknown";
    }

    internal static string? ParsePciDeviceId(string? pnpDeviceId)
    {
        if (string.IsNullOrWhiteSpace(pnpDeviceId)) return null;
        var m = PnpDevIdRegex.Match(pnpDeviceId);
        if (!m.Success) return null;
        return $"0x{m.Groups[1].Value.ToUpperInvariant()}";
    }

    /// <summary>Matches an AMD GPU to its DXGI adapter for PCI device id and UMD driver version.</summary>
    internal static GpuAdapterLuids.Adapter? MatchDxgiAdapter(
        IReadOnlyList<GpuAdapterLuids.Adapter> adapters,
        string gpuName,
        string? pnpDeviceId)
    {
        if (adapters.Count == 0) return null;

        uint? pnpDevId = null;
        var parsed = ParsePciDeviceId(pnpDeviceId);
        if (parsed is not null && uint.TryParse(parsed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedId))
        {
            pnpDevId = parsedId;
        }

        // Exact PCI device id match among AMD adapters is unambiguous when multiple AMD GPUs (dGPU + iGPU) are present.
        if (pnpDevId is { } devId)
        {
            foreach (var a in adapters)
            {
                if (a.VendorId == AmdVendorId && a.DeviceId == devId)
                {
                    return a;
                }
            }
        }

        var trimmedName = gpuName.Trim();
        foreach (var a in adapters)
        {
            if (a.VendorId == AmdVendorId && string.Equals(a.Description.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase))
            {
                return a;
            }
        }

        GpuAdapterLuids.Adapter? singleAmd = null;
        int amdCount = 0;
        foreach (var a in adapters)
        {
            if (a.VendorId == AmdVendorId)
            {
                singleAmd = a;
                amdCount++;
            }
        }

        return amdCount == 1 ? singleAmd : null;
    }
}
