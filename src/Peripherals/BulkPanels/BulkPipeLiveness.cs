using System;
using System.Collections.Generic;
using System.Threading;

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
    internal const int ErrorSemTimeout = 121;

    /// <summary>WinUSB transfer timeout the Windows pipe sets on its bulk pipes.</summary>
    internal const int TransferTimeoutMs = 5000;

    private static int _removals;

    /// <summary>Counts every USB removal observed, so a waiter can tell that something was unplugged or re-enumerated since it looked.</summary>
    public static int RemovalCount => Volatile.Read(ref _removals);
    internal const int MaxTrackedKeys = 256;

    private static readonly object EpochLock = new();
    private static readonly Dictionary<string, int> RemovalEpochs = new(StringComparer.OrdinalIgnoreCase);
    private static int _nextEpoch;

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
        var instanceId = ExtractUsbDeviceInstanceId(symbolicLink);
        Interlocked.Increment(ref _removals);
        lock (EpochLock)
        {
            BumpLocked(symbolicLink);
            if (instanceId.Length > 0)
            {
                BumpLocked(instanceId);
            }
        }
    }

    private static void BumpLocked(string key)
    {
        var epoch = unchecked(++_nextEpoch);
        if (epoch == 0)
        {
            epoch = ++_nextEpoch;
        }
        if (!RemovalEpochs.ContainsKey(key) && RemovalEpochs.Count >= MaxTrackedKeys)
        {
            // Epochs only increase, so the minimum is the least recently removed key.
            var oldest = "";
            var oldestEpoch = int.MaxValue;
            foreach (var (k, e) in RemovalEpochs)
            {
                if (e < oldestEpoch)
                {
                    oldest = k;
                    oldestEpoch = e;
                }
            }
            RemovalEpochs.Remove(oldest);
        }
        RemovalEpochs[key] = epoch;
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

    /// <summary>Last-removal sequence stamp from a global counter for a symbolic link or USB device instance id (0 = none observed); a change since open means a removal happened.</summary>
    public static int RemovalEpoch(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return 0;
        }
        lock (EpochLock)
        {
            return RemovalEpochs.TryGetValue(key, out var epoch) ? epoch : 0;
        }
    }

    /// <summary>
    /// Combined Windows bulk-pipe liveness check shared by <see cref="WindowsBulkUsbPipe"/>
    /// and cross-platform tests: checks path removal epoch, parent USB device removal epoch,
    /// and devnode arrival FILETIME staleness.
    /// </summary>
    internal static bool IsPipeGone(
        string devicePath,
        int openedPathEpoch,
        string usbDeviceInstanceId,
        int openedUsbEpoch,
        string instanceId,
        long openedArrival,
        Func<string, (bool Present, long Arrival)> probeArrival)
    {
        if (RemovalEpoch(devicePath) != openedPathEpoch
            || (usbDeviceInstanceId.Length > 0 && RemovalEpoch(usbDeviceInstanceId) != openedUsbEpoch))
        {
            return true;
        }
        if (openedArrival != 0)
        {
            var (present, currentArrival) = probeArrival(instanceId);
            if (IsArrivalStale(openedArrival, present, currentArrival))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Log text for a pipe's last write error.</summary>
    public static string DescribeWriteError(int win32Error) => win32Error switch
    {
        0 => "no OS error recorded",
        ErrorSemTimeout => "timed out",
        _ => $"error {win32Error}",
    };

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
