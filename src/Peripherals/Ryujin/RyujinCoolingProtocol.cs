using System;

namespace Nexus.Service.Peripherals.Ryujin;

/// <summary>
/// Pump and pump-head fan control for the ASUS ROG Ryujin III Extreme over HID report 0xEC.
/// The duty report is taken from an Armoury Crate capture; the status and duty responses are
/// parsed per liquidctl's asus_ryujin driver, since the capture holds no device replies.
/// The external fan controller commands (0x21, 0xA0, 0xA1) are deliberately not used.
/// </summary>
internal static class RyujinCoolingProtocol
{
    /// <summary>The Nexus Control gate key and device id for the Extreme, apart from the 360's live-panel key.</summary>
    public const string HandlerId = "asus-ryujin-extreme";

    /// <summary>
    /// Prefix of the channel and sensor ids. It predates <see cref="HandlerId"/>, and curves and
    /// manual speeds saved under it stay bound to the channels.
    /// </summary>
    public const string ChannelPrefix = "asus-ryujin-lcd";

    public const int VendorId = 0x0B05;
    public const int ProductId = 0x1BCB;

    /// <summary>
    /// The White Edition. Taken to share the Extreme's protocol on the strength of its HID interface
    /// (the same vendor-defined page and usage, full-size reports) and a WinUSB bulk interface; no capture of it exists yet.
    /// </summary>
    public const int ProductIdWhite = 0x1ADA;
    public const int ProductIdRyujin2 = 0x1988;

    public const string ModelExtreme = "ROG Ryujin III Extreme";
    public const string ModelWhite = "ROG Ryujin III White Edition";
    public const string ModelRyujin2 = "ROG Ryujin II";

    /// <summary>Product ids this driver family handles, in probe order.</summary>
    public static readonly int[] ProductIds = { ProductId, ProductIdWhite, ProductIdRyujin2 };

    public static bool IsSupportedProduct(int productId) => Array.IndexOf(ProductIds, productId) >= 0;

    /// <summary>Marketed model name for a product id; the Extreme's for anything else.</summary>
    public static string ModelName(int productId) => productId switch
    {
        ProductIdWhite => ModelWhite,
        ProductIdRyujin2 => ModelRyujin2,
        _ => ModelExtreme,
    };

    public const int ReportLength = 65;
    public const byte ReportId = 0xEC;
    public const int Ryujin2UsagePage = 0xFF72;
    public const int Ryujin2Usage = 0x00A1;
    public const int Ryujin2Interface = 1;

    private const byte CmdSetDuty = 0x1A;
    private const byte DutyChannel = 1;
    private const byte DutyChannelRyujin2 = 0;
    private const byte CmdSetControllerDuty = 0x21;
    private const byte RequestStatus = 0x99;
    private const byte ResponseStatus = 0x19;
    private const byte RequestDuty = 0x9A;
    private const byte ResponseDuty = 0x1A;
    private const byte RequestControllerSpeed = 0xA0;
    private const byte ResponseControllerSpeed = 0x20;
    private const byte RequestControllerDuty = 0xA1;
    private const byte ResponseControllerDuty = 0x21;

    private const double MaxPlausibleTempC = 100;
    private const int TempOffset = 5;
    private const int PumpRpmOffset = 7;
    private const int FanRpmOffset = 10;
    private const int TempOffsetRyujin2 = 3;
    private const int PumpRpmOffsetRyujin2 = 5;
    private const int FanRpmOffsetRyujin2 = 7;

    /// <summary>Armoury Crate resends the duty on about this cadence, in a cycle with the two requests.</summary>
    public const int KeepaliveMs = 3500;

    /// <summary>Lowest pump duty ever written; Armoury Crate's lowest seen setting.</summary>
    public const int PumpDutyFloor = 20;

    /// <summary>Armoury Crate's default duty, handed back for a channel Nexus lets go of.</summary>
    public const int SafeDuty = 100;

    /// <summary>
    /// Stands in for a channel Nexus is not driving when the cooler never answers a duty request,
    /// so a write for the other channel still goes out without ever sending the safe duty to it.
    /// </summary>
    public const int FallbackDuty = 50;

    /// <summary>Polls without a parsed duty reply before the fallback applies.</summary>
    public const int DutyReplyGraceCycles = 3;

    public static byte[] EncodeSetDuty(int pumpPercent, int fanPercent, int productId)
    {
        var report = new byte[ReportLength];
        report[0] = ReportId;
        report[1] = CmdSetDuty;
        report[2] = productId == ProductIdRyujin2 ? DutyChannelRyujin2 : DutyChannel;
        report[3] = (byte)ClampPump(pumpPercent);
        report[4] = (byte)ClampFan(fanPercent);
        return report;
    }

    public static byte[] EncodeStatusRequest() => Request(RequestStatus);

    public static byte[] EncodeDutyRequest() => Request(RequestDuty);

    public static byte[] EncodeSetControllerDuty(int percent)
    {
        var report = new byte[ReportLength];
        report[0] = ReportId;
        report[1] = CmdSetControllerDuty;
        report[2] = 0x00;
        report[3] = 0x00;
        report[4] = (byte)Math.Round(ClampFan(percent) * 255.0 / 100.0, MidpointRounding.AwayFromZero);
        return report;
    }

    public static byte[] EncodeControllerSpeedRequest() => Request(RequestControllerSpeed);

    public static byte[] EncodeControllerDutyRequest() => Request(RequestControllerDuty);

    public static int ClampPump(int percent) => Math.Clamp(percent, PumpDutyFloor, 100);

    public static int ClampFan(int percent) => Math.Clamp(percent, 0, 100);

    /// <summary>Liquid temperature in degrees C and the two speeds in rpm.</summary>
    public static bool TryParseStatus(ReadOnlySpan<byte> report, out double liquidTempC, out int pumpRpm, out int fanRpm, int productId)
    {
        liquidTempC = 0;
        pumpRpm = 0;
        fanRpm = 0;
        bool isRyujin2 = productId == ProductIdRyujin2;
        int tempOffset = isRyujin2 ? TempOffsetRyujin2 : TempOffset;
        int pumpRpmOffset = isRyujin2 ? PumpRpmOffsetRyujin2 : PumpRpmOffset;
        int fanRpmOffset = isRyujin2 ? FanRpmOffsetRyujin2 : FanRpmOffset;
        if (report.Length < fanRpmOffset + 2 || report[0] != ReportId || report[1] != ResponseStatus)
        {
            return false;
        }
        double temp = report[tempOffset] + report[tempOffset + 1] / 10.0;
        if (temp > MaxPlausibleTempC)
        {
            return false;
        }
        liquidTempC = temp;
        pumpRpm = report[pumpRpmOffset] | (report[pumpRpmOffset + 1] << 8);
        fanRpm = report[fanRpmOffset] | (report[fanRpmOffset + 1] << 8);
        return true;
    }

    /// <summary>True when the report carries the header of the reply to a status or a duty request.</summary>
    public static bool IsReplyTo(ReadOnlySpan<byte> report, bool status) =>
        report.Length >= 2 && report[0] == ReportId && report[1] == (status ? ResponseStatus : ResponseDuty);

    public static bool IsControllerSpeedReply(ReadOnlySpan<byte> report) =>
        report.Length >= 2 && report[0] == ReportId && report[1] == ResponseControllerSpeed;

    public static bool IsControllerDutyReply(ReadOnlySpan<byte> report) =>
        report.Length >= 2 && report[0] == ReportId && report[1] == ResponseControllerDuty;

    /// <summary>Parses the 4 radiator fan speeds (port 4 at offset 3, ports 1..3 at offsets 5, 7, 9) and returns the average of active fans.</summary>
    public static bool TryParseControllerSpeeds(ReadOnlySpan<byte> report, out int[] rpms, out int effectiveRpm)
    {
        rpms = Array.Empty<int>();
        effectiveRpm = 0;
        if (report.Length < 11 || report[0] != ReportId || report[1] != ResponseControllerSpeed)
        {
            return false;
        }
        int speed1 = report[5] | (report[6] << 8);
        int speed2 = report[7] | (report[8] << 8);
        int speed3 = report[9] | (report[10] << 8);
        int speed4 = report[3] | (report[4] << 8);
        rpms = new[] { speed1, speed2, speed3, speed4 };
        int sum = 0;
        int active = 0;
        foreach (int rpm in rpms)
        {
            if (rpm > 0)
            {
                sum += rpm;
                active++;
            }
        }
        effectiveRpm = active > 0 ? (int)Math.Round((double)sum / active, MidpointRounding.AwayFromZero) : 0;
        return true;
    }

    public static bool TryParseControllerDuty(ReadOnlySpan<byte> report, out int dutyPercent)
    {
        dutyPercent = 0;
        if (report.Length < 5 || report[0] != ReportId || report[1] != ResponseControllerDuty)
        {
            return false;
        }
        dutyPercent = (int)Math.Round(report[4] * 100.0 / 255.0, MidpointRounding.AwayFromZero);
        return true;
    }

    public static bool TryParseDuty(ReadOnlySpan<byte> report, out int pumpPercent, out int fanPercent)
    {
        pumpPercent = 0;
        fanPercent = 0;
        if (report.Length < 6 || report[0] != ReportId || report[1] != ResponseDuty || report[4] > 100 || report[5] > 100)
        {
            return false;
        }
        pumpPercent = report[4];
        fanPercent = report[5];
        return true;
    }

    private static byte[] Request(byte header)
    {
        var report = new byte[ReportLength];
        report[0] = ReportId;
        report[1] = header;
        return report;
    }
}
