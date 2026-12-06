using System;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Peripherals.LogitechAudio;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// The HID++ 2.0 pieces the battery reader needs, on a Lightspeed receiver's long collection: a request to one paired
/// device (index 1 through 6) under our software id, the reply match (device index, feature index, function and software
/// id), and the two battery feature layouts. Read-only: root GetFeature, device-name reads and the two battery getters.
/// </summary>
public static class LogitechHidppBatteryProtocol
{
    public const int VendorId = 0x046D;
    public const int HidppUsagePage = 0xFF00;
    public const int MaxDeviceIndex = 6;

    public const ushort FeatureUnifiedBattery = 0x1004;
    public const ushort FeatureBatteryVoltage = 0x1001;
    public const ushort FeatureDeviceName = 0x0005;

    /// <summary>Unified battery GetStatus.</summary>
    public const byte FnUnifiedStatus = 1;
    public const byte FnVoltage = 0;

    public const byte ShortReportId = 0x10;
    public const byte Hidpp10ErrorFeature = 0x8F;

    /// <summary>Lightspeed receivers: the two seen on customer machines first, then the other known Lightspeed ids.</summary>
    public static readonly int[] ReceiverProductIds = { 0xC539, 0xC541, 0xC53A, 0xC53D, 0xC53F, 0xC545, 0xC547, 0xC54D };

    public enum ReplyKind
    {
        /// <summary>Not an answer to this request (another app's traffic, a broadcast).</summary>
        Unrelated,
        Answer,
        /// <summary>HID++ 2.0 error (feature index 0xFF).</summary>
        Error20,
        /// <summary>HID++ 1.0 error (0x8F), what a receiver returns for a slot that is empty or a device that is asleep.</summary>
        Error10,
    }

    /// <summary>A long request to <paramref name="deviceIndex"/>: feature index, function (0 to 15) and up to 16 parameter bytes.</summary>
    public static byte[] Request(byte deviceIndex, byte featureIndex, byte function, ReadOnlySpan<byte> parameters)
    {
        var report = Hidpp20.Request(featureIndex, function, parameters);
        report[1] = deviceIndex;
        return report;
    }

    /// <summary>Root GetFeature: the reply's first parameter is the feature's index, zero when the device lacks it.</summary>
    public static byte[] GetFeature(byte deviceIndex, ushort featureId) =>
        Request(deviceIndex, 0x00, 0, new[] { (byte)(featureId >> 8), (byte)featureId });

    public static ReplyKind Classify(ReadOnlySpan<byte> request, ReadOnlySpan<byte> report)
    {
        if (report.Length < 7 || (report[0] != Hidpp20.LongReportId && report[0] != ShortReportId) || report[1] != request[1])
        {
            return ReplyKind.Unrelated;
        }
        if (report[0] == Hidpp20.LongReportId && report[2] == request[2] && report[3] == request[3])
        {
            return ReplyKind.Answer;
        }
        if (report[0] == Hidpp20.LongReportId && report[2] == Hidpp20.ErrorFeatureIndex && report[3] == request[2] && report[4] == request[3])
        {
            return ReplyKind.Error20;
        }
        if (report[0] == ShortReportId && report[2] == Hidpp10ErrorFeature && report[3] == request[2] && report[4] == request[3])
        {
            return ReplyKind.Error10;
        }
        return ReplyKind.Unrelated;
    }

    /// <summary>0x1004 GetStatus (and its broadcast): percent in byte 4, charging status in byte 6, external power in byte 7.</summary>
    public static bool TryParseUnifiedStatus(ReadOnlySpan<byte> report, out int percent, out int chargingStatus, out int externalPower)
    {
        percent = 0;
        chargingStatus = 0;
        externalPower = 0;
        if (report.Length < 8)
        {
            return false;
        }
        percent = report[4];
        chargingStatus = report[6];
        externalPower = report[7];
        return percent is >= 1 and <= 100;
    }

    /// <summary>
    /// Charging state from the 0x1004 charging status: 0 discharging, 1 charging, 2 charging slowly, 3 charge complete,
    /// 4 error, 5 wireless charging (the layout OpenRGB's HID++ 2.0 controller documents). Complete is not charging; an error
    /// or an unknown status says nothing, so null leaves the published state alone.
    /// </summary>
    public static bool? Charging(int chargingStatus) => chargingStatus switch
    {
        0 or 3 => false,
        1 or 2 or 5 => true,
        _ => null,
    };

    /// <summary>The long HID++ collection of a receiver: vendor page FF00, usage 0x0002, 20-byte output report. The short collection (usage 0x0001, 7 bytes) is not it.</summary>
    public static bool IsLongCollection(int usagePage, int usage, int outputReportByteLength) =>
        usagePage == HidppUsagePage && usage == 0x0002 && outputReportByteLength == Hidpp20.LongReportLength;

    /// <summary>0x1001 voltage: millivolts in bytes 4 and 5 (big endian), flags in byte 6.</summary>
    public static bool TryParseVoltage(ReadOnlySpan<byte> report, out int millivolts, out int flags)
    {
        millivolts = 0;
        flags = 0;
        if (report.Length < 7)
        {
            return false;
        }
        millivolts = (report[4] << 8) | report[5];
        flags = report[6];
        return millivolts > 0;
    }

    /// <summary>Component name from the device's own name: "Logitech" is prefixed unless it is already there.</summary>
    public static string DisplayName(string deviceName)
    {
        var name = deviceName.Trim();
        if (name.Length == 0)
        {
            return "Logitech wireless device";
        }
        if (name.Length > 40)
        {
            name = name[..40].TrimEnd();
        }
        return name.StartsWith("Logitech", StringComparison.OrdinalIgnoreCase) ? name : "Logitech " + name;
    }

    /// <summary>Stable store key: receiver product id plus a hash of the device name (never the slot index), plus the receiver's serial hash when it has one.</summary>
    public static string DeviceKey(int receiverProductId, string deviceName, string? receiverSerial)
    {
        var key = $"logitech-{receiverProductId:x4}-{ShortHash(deviceName)}";
        return string.IsNullOrEmpty(receiverSerial) ? key : key + "-" + ShortHash(receiverSerial);
    }

    private static string ShortHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 4).ToLowerInvariant();
}
