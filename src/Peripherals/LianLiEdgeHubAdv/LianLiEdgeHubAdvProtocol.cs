using System;

namespace Nexus.Service.Peripherals.LianLiEdgeHubAdv;

public readonly record struct LianLiEdgeHubAdvReading(float Temp1C, float Temp2C);

public static class LianLiEdgeHubAdvProtocol
{
    public const int VendorId = 0x39B0;
    public const int ProductId = 0x0101;
    public const int UsagePage = 0xFF00;
    public const int Usage = 0x0001;
    public const int ReportPayloadLength = 64;
    public const int WindowsReportLength = 1 + ReportPayloadLength;

    public const string ProductName = "Lian Li EDGE Hub ADV";
    public const string DeviceId = "lianli-edge-hub-adv";
    public const string Temp1SensorId = DeviceId + ":temp1";
    public const string Temp2SensorId = DeviceId + ":temp2";

    // temp1 = 12V-2x6 connector probe, temp2 = hub ambient probe.
    // A second connector-temp slot exists in L-Connect, but its reply bytes are unknown and left unexposed.
    public const string Temp1Name = "Connector Temperature";
    public const string Temp2Name = "Ambient Temperature";

    public const float MinPlausibleCelsius = -20f;
    public const float MaxPlausibleCelsius = 120f;

    private const byte PollCommand = 0x01;
    private const byte ReplyHeader0 = 0x01;
    private const byte ReplyHeader1 = 0x01;
    private const int Temp1WholeOffset = 13;
    private const int Temp1TenthsOffset = 14;
    private const int Temp2WholeOffset = 15;
    private const int Temp2TenthsOffset = 16;

    // Exact VID:PID gate; never probe other 0x39B0 products.
    public static bool IsSupported(int vendorId, int productId) =>
        vendorId == VendorId && productId == ProductId;

    public static byte[] BuildPollPayload()
    {
        var payload = new byte[ReportPayloadLength];
        payload[0] = PollCommand;
        return payload;
    }

    // Windows prefixes unnumbered HID reports with a leading 0x00 report ID byte.
    public static byte[] BuildHidOutputReport()
    {
        var report = new byte[WindowsReportLength];
        report[0] = 0x00;
        report[1] = PollCommand;
        return report;
    }

    // Reply layout: [0..1]=0x01 0x01, [13..14]=temp1 (whole C, tenths), [15..16]=temp2 (whole C, tenths).
    public static bool TryParseReport(ReadOnlySpan<byte> raw, out LianLiEdgeHubAdvReading reading)
    {
        reading = default;

        ReadOnlySpan<byte> payload;
        if (raw.Length == ReportPayloadLength)
        {
            payload = raw;
        }
        else if (raw.Length == WindowsReportLength && raw[0] == 0x00)
        {
            payload = raw.Slice(1, ReportPayloadLength);
        }
        else
        {
            return false;
        }

        if (payload[0] != ReplyHeader0 || payload[1] != ReplyHeader1)
        {
            return false;
        }

        if (!TryDecodeTemp(payload[Temp1WholeOffset], payload[Temp1TenthsOffset], out var temp1) ||
            !TryDecodeTemp(payload[Temp2WholeOffset], payload[Temp2TenthsOffset], out var temp2))
        {
            return false;
        }

        reading = new LianLiEdgeHubAdvReading(temp1, temp2);
        return true;
    }

    private static bool TryDecodeTemp(byte wholeByte, byte tenthsByte, out float celsius)
    {
        celsius = 0f;
        if (tenthsByte > 9)
        {
            return false;
        }

        var whole = unchecked((sbyte)wholeByte);
        var value = whole < 0
            ? whole - tenthsByte * 0.1f
            : whole + tenthsByte * 0.1f;

        if (!float.IsFinite(value) || value < MinPlausibleCelsius || value > MaxPlausibleCelsius)
        {
            return false;
        }

        celsius = MathF.Round(value, 1);
        return true;
    }
}
