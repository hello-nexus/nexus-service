using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Nexus.Service.Sensors;

internal readonly record struct AmdDllEntry(
    string FullPath,
    string? FileVersion,
    DateTime? LastWriteUtc);

internal readonly record struct AmdDllSnapshot(
    AmdDllEntry? Loaded,
    IReadOnlyList<AmdDllEntry> SystemCopies,
    IReadOnlyList<AmdDllEntry> InstallCopies);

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
    private bool _dllLogged;

    public bool TryFormatDllInfoOnce(Func<AmdDllSnapshot> probe, out string message)
    {
        lock (_lock)
        {
            if (_dllLogged)
            {
                message = string.Empty;
                return false;
            }

            _dllLogged = true;
        }

        message = FormatDllInfo(probe());
        return true;
    }

    internal static string FormatDllInfo(AmdDllSnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.Append("[amd-dll] loaded=");
        sb.Append(snapshot.Loaded is { } loaded ? FormatDllEntry(loaded) : "none");

        var loadedPath = snapshot.Loaded?.FullPath;
        sb.Append(" other=[");
        AppendDllList(sb, snapshot.SystemCopies, excludePath: loadedPath);
        sb.Append("] install=[");
        AppendDllList(sb, snapshot.InstallCopies, excludePath: null);
        sb.Append(']');
        return sb.ToString();
    }

    private static void AppendDllList(StringBuilder sb, IReadOnlyList<AmdDllEntry>? entries, string? excludePath)
    {
        if (entries is null || entries.Count == 0)
        {
            sb.Append("none");
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(excludePath))
        {
            seen.Add(excludePath);
        }

        var count = 0;
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.FullPath) || !seen.Add(entry.FullPath))
            {
                continue;
            }

            if (count > 0)
            {
                sb.Append("; ");
            }

            sb.Append(FormatDllEntry(entry));
            count++;
        }

        if (count == 0)
        {
            sb.Append("none");
        }
    }

    private static string FormatDllEntry(AmdDllEntry entry)
    {
        var ver = string.IsNullOrWhiteSpace(entry.FileVersion) ? "unknown" : entry.FileVersion.Trim();
        var mtime = entry.LastWriteUtc is { } utc
            ? utc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            : "unknown";
        return $"{entry.FullPath} (ver={ver}, mtime={mtime})";
    }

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

/// <summary>Inspects the loaded AMD ADL DLL in this process and any copies in Windows system folders or the service install tree.</summary>
internal static partial class AmdAdlDllProbe
{
    private static readonly string[] DllNames = ["atiadlxx.dll", "atiadlxy.dll"];

    public static AmdDllSnapshot Probe(string? windowsDir = null, string? installDir = null)
    {
        AmdDllEntry? loaded = null;
        if (OperatingSystem.IsWindows())
        {
            var loadedPath = TryGetLoadedModulePath();
            if (!string.IsNullOrEmpty(loadedPath))
            {
                loaded = InspectFile(loadedPath);
            }
        }

        var systemCopies = new List<AmdDllEntry>();
        var windir = !string.IsNullOrWhiteSpace(windowsDir)
            ? windowsDir
            : Environment.GetEnvironmentVariable("WINDIR");
        if (string.IsNullOrWhiteSpace(windir) && OperatingSystem.IsWindows())
        {
            windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        }

        if (!string.IsNullOrWhiteSpace(windir))
        {
            foreach (var sub in new[] { "System32", "SysWOW64" })
            {
                var dir = Path.Combine(windir, sub);
                foreach (var name in DllNames)
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                    {
                        systemCopies.Add(InspectFile(candidate));
                    }
                }
            }
        }

        var installCopies = new List<AmdDllEntry>();
        var baseDir = !string.IsNullOrWhiteSpace(installDir) ? installDir : AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir) && Directory.Exists(baseDir))
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                MatchCasing = MatchCasing.CaseInsensitive,
            };

            foreach (var file in Directory.EnumerateFiles(baseDir, "atiadl*.dll", opts))
            {
                var fileName = Path.GetFileName(file);
                if (string.Equals(fileName, "atiadlxx.dll", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileName, "atiadlxy.dll", StringComparison.OrdinalIgnoreCase))
                {
                    installCopies.Add(InspectFile(file));
                }
            }
        }

        return new AmdDllSnapshot(loaded, systemCopies, installCopies);
    }

    internal static AmdDllEntry InspectFile(string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch
        {
            fullPath = path;
        }

        string? version = null;
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(fullPath);
            if (!string.IsNullOrWhiteSpace(fvi.FileVersion))
            {
                version = fvi.FileVersion.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(fvi.ProductVersion))
            {
                version = fvi.ProductVersion.Trim();
            }
            else if (fvi.FileMajorPart != 0 || fvi.FileMinorPart != 0 || fvi.FileBuildPart != 0 || fvi.FilePrivatePart != 0)
            {
                version = $"{fvi.FileMajorPart}.{fvi.FileMinorPart}.{fvi.FileBuildPart}.{fvi.FilePrivatePart}";
            }
        }
        catch
        {
            // Keep null so the entry still logs path and timestamp.
        }

        DateTime? lastWriteUtc = null;
        try
        {
            if (File.Exists(fullPath))
            {
                lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);
            }
        }
        catch
        {
            // Keep null so the entry still logs path and version.
        }

        return new AmdDllEntry(fullPath, version, lastWriteUtc);
    }

    [SupportedOSPlatform("windows")]
    private static unsafe string? TryGetLoadedModulePath()
    {
        foreach (var name in DllNames)
        {
            var handle = GetModuleHandleW(name);
            if (handle == 0)
            {
                continue;
            }

            var size = 1024;
            while (size <= 32768)
            {
                var buffer = new char[size];
                uint copied;
                fixed (char* ptr = buffer)
                {
                    copied = GetModuleFileNameW(handle, ptr, (uint)buffer.Length);
                }

                if (copied == 0)
                {
                    return null;
                }

                if (copied < buffer.Length)
                {
                    return new string(buffer, 0, (int)copied);
                }

                size *= 2;
            }
        }

        return null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint GetModuleHandleW(string moduleName);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleFileNameW", SetLastError = true)]
    private static unsafe partial uint GetModuleFileNameW(nint hModule, char* lpFilename, uint nSize);
}
