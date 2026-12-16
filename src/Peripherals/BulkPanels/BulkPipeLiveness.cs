using System;
using System.Collections.Concurrent;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Tracks Windows USB removal/re-enumeration signals for open bulk pipes so a fast
/// sleep/resume or replug cycle never leaves a driver holding a dead WinUSB handle.
/// Kept platform-neutral so the decision rules are exercised by the cross-platform test suite.
/// </summary>
internal static class BulkPipeLiveness
{
    private const int ErrorFileNotFound = 2;
    private const int ErrorInvalidHandle = 6;
    private const int ErrorNoSuchDevice = 433;
    private const int ErrorDeviceNotConnected = 1167;

    private static readonly ConcurrentDictionary<string, int> RemovalEpochs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records a PnP device-interface removal for <paramref name="symbolicLink"/> under both
    /// the raw link and its parent USB device instance id, so composite &amp;MI_xx interface
    /// handles match removals reported on GUID_DEVINTERFACE_USB_DEVICE.
    /// </summary>
    public static void ObserveUsbRemoval(string symbolicLink)
    {
        if (string.IsNullOrEmpty(symbolicLink))
        {
            return;
        }
        RemovalEpochs.AddOrUpdate(symbolicLink, 1, static (_, prev) => unchecked(prev + 1));
        var instanceId = ExtractUsbDeviceInstanceId(symbolicLink);
        if (instanceId.Length > 0)
        {
            RemovalEpochs.AddOrUpdate(instanceId, 1, static (_, prev) => unchecked(prev + 1));
        }
    }

    /// <summary>
    /// Extracts the USB device instance id (<c>USB\VID_xxxx&amp;PID_yyyy\instance</c>) from a
    /// GUID_DEVINTERFACE_USB_DEVICE symbolic link (<c>\\?\USB#VID_xxxx&amp;PID_yyyy#instance#{guid}</c>),
    /// or "" when the link is not a hub-port USB device interface.
    /// </summary>
    internal static string ExtractUsbDeviceInstanceId(string symbolicLink)
    {
        if (string.IsNullOrEmpty(symbolicLink))
        {
            return "";
        }
        var span = symbolicLink.AsSpan();
        if (span.StartsWith(@"\\?\") || span.StartsWith(@"\\.\"))
        {
            span = span[4..];
        }
        var first = span.IndexOf('#');
        if (first <= 0) return "";
        var enumerator = span[..first];
        if (!enumerator.Equals("USB", StringComparison.OrdinalIgnoreCase)) return "";
        var rest = span[(first + 1)..];
        var second = rest.IndexOf('#');
        if (second <= 0) return "";
        var hwId = rest[..second];
        if (hwId.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0) return "";
        var afterHw = rest[(second + 1)..];
        var third = afterHw.IndexOf('#');
        var instance = third >= 0 ? afterHw[..third] : afterHw;
        if (instance.Length == 0 || instance[0] == '{') return "";
        return $"{enumerator}\\{hwId}\\{instance}";
    }

    /// <summary>Current removal count for a symbolic link or USB device instance id; comparing against the count at open detects any intervening removal.</summary>
    public static int RemovalEpoch(string key) =>
        !string.IsNullOrEmpty(key) && RemovalEpochs.TryGetValue(key, out var epoch) ? epoch : 0;

    /// <summary>True for unambiguous Win32 errors that mean the device handle is gone, never for timeouts or cancellations.</summary>
    public static bool IsDeviceGoneError(int win32Error) =>
        win32Error is ErrorFileNotFound or ErrorInvalidHandle or ErrorNoSuchDevice or ErrorDeviceNotConnected;

    /// <summary>
    /// True when a devnode whose arrival FILETIME was recorded at open is now absent or
    /// carries a different arrival timestamp (re-enumerated). Unknown at open (0) never flags stale.
    /// </summary>
    public static bool IsArrivalStale(long openedArrival, bool currentlyPresent, long currentArrival) =>
        openedArrival != 0 && (!currentlyPresent || currentArrival != openedArrival);
}
