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

    /// <summary>Records a PnP device-interface removal for <paramref name="symbolicLink"/>.</summary>
    public static void ObserveUsbRemoval(string symbolicLink)
    {
        if (string.IsNullOrEmpty(symbolicLink))
        {
            return;
        }
        RemovalEpochs.AddOrUpdate(symbolicLink, 1, static (_, prev) => unchecked(prev + 1));
    }

    /// <summary>Current removal count for <paramref name="symbolicLink"/>; comparing against the count at open detects any intervening removal.</summary>
    public static int RemovalEpoch(string symbolicLink) =>
        !string.IsNullOrEmpty(symbolicLink) && RemovalEpochs.TryGetValue(symbolicLink, out var epoch) ? epoch : 0;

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
