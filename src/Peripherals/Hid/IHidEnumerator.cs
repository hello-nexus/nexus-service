using System.Collections.Generic;

namespace Nexus.Service.Peripherals.Hid;

/// <summary>
/// Enumerates HID devices matching a VID/PID filter and opens them for vendor-protocol
/// communication. Platform-specific (Windows uses SetupAPI + hid.dll).
/// </summary>
public interface IHidEnumerator
{
    /// <summary>Returns metadata for all HID interfaces matching (vendorId, productId). Does not open.</summary>
    IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId);

    /// <summary>
    /// <see cref="Find(int, int)"/> narrowed to the interfaces whose path contains <paramref name="pathMarker"/> (such as a USB interface
    /// number). The Windows enumerator applies the marker before opening anything, so the device's other interfaces are not touched.
    /// </summary>
    IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId, string pathMarker)
    {
        var all = Find(vendorId, productId);
        var matched = new List<HidDeviceInfo>(all.Count);
        foreach (var i in all)
        {
            if (i.Path.Contains(pathMarker, System.StringComparison.OrdinalIgnoreCase)) matched.Add(i);
        }
        return matched;
    }

    /// <summary>
    /// <see cref="Find(int, int)"/> for a rescan: reports every matching path (<c>Paths</c>) but reads details only for the
    /// ones not in <paramref name="knownPaths"/> (<c>Fresh</c>), so a live controller is not reopened just to prove it is still there.
    /// The default reads everything.
    /// </summary>
    (IReadOnlyList<string> Paths, IReadOnlyList<HidDeviceInfo> Fresh) Scan(int vendorId, int productId, IReadOnlyCollection<string> knownPaths)
    {
        var all = Find(vendorId, productId);
        var paths = new List<string>(all.Count);
        var fresh = new List<HidDeviceInfo>(all.Count);
        foreach (var i in all)
        {
            paths.Add(i.Path);
            if (!knownPaths.Contains(i.Path)) fresh.Add(i);
        }
        return (paths, fresh);
    }

    /// <summary>
    /// Opens the device at the given path. Returns null if open fails. Set
    /// <paramref name="forInput"/> for a handle used with <see cref="IHidDevice.Read"/>:
    /// on Windows this opens for overlapped I/O so the read honors its timeout instead
    /// of busy-spinning. No-op on Linux (poll() already bounds the read).
    /// </summary>
    IHidDevice? Open(string path, bool forInput = false);

    /// <summary><see cref="Open"/> without the per-open log line, for a caller that opens on every exchange.</summary>
    IHidDevice? OpenQuiet(string path, bool forInput = false) => Open(path, forInput);
}

/// <summary>
/// Whole-bus HID enumeration, split off <see cref="IHidEnumerator"/> so a worker that polls cannot reach it by accident:
/// on Windows it opens every HID interface on the PC, and a USB audio dongle on the same machine can glitch from it.
/// Only the one-shot startup diagnostics dump may call it (enforced by a source-scan test).
/// </summary>
public interface IHidWholeBusEnumerator
{
    /// <summary>Metadata for every present HID interface, no VID/PID filter.</summary>
    IReadOnlyList<HidDeviceInfo> FindAllForDiagnostics();
}

public sealed class HidDeviceInfo
{
    public int VendorId { get; init; }
    public int ProductId { get; init; }
    public string Path { get; init; } = "";
    public string? Serial { get; init; }
    public int UsagePage { get; init; }
    public int Usage { get; init; }
    public int InputReportByteLength { get; init; }
    public int OutputReportByteLength { get; init; }
    public int FeatureReportByteLength { get; init; }
}
