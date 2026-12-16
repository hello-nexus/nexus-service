using System;

namespace Nexus.Service.Peripherals.LianLiEdgeHubAdv;

public readonly record struct LianLiEdgeHubAdvReading(float Temp1C, float Temp2C);

/// <summary>
/// Read-only HID protocol for the Lian Li EDGE Hub ADV (VID 0x39B0, PID 0x0101).
/// Poll payload is 0x01 followed by 63 zero bytes; reply header is 0x01 0x01 with
/// temperature 1 at offsets [13..14] and temperature 2 at offsets [15..16] (whole C, tenths).
/// </summary>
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

    // Sensor assignment (12V-2x6 connector vs ambient) is unconfirmed; keep provisional labels here.
    public const string Temp1Name = "Temperature 1";
    public const string Temp2Name = "Temperature 2";

    public const float MinPlausibleCelsius = -20f;
    public const float MaxPlausibleCelsius = 120f;

    private const byte PollCommand = 0x01;
    private const byte ReplyHeader0 = 0x01;
    private const byte ReplyHeader1 = 0x01;
    private const int Temp1WholeOffset = 13;
    private const int Temp1TenthsOffset = 14;
    private const int Temp2WholeOffset = 15;
    private const int Temp2TenthsOffset = 16;

    /// <summary>Exact VID:PID gate; never matches any other 0x39B0 product.</summary>
    public static bool IsSupported(int vendorId, int productId) =>
        vendorId == VendorId && productId == ProductId;

    /// <summary>64-byte HID poll payload: 0x01 followed by 63 zero bytes.</summary>
    public static byte[] BuildPollPayload()
    {
        var payload = new byte[ReportPayloadLength];
        payload[0] = PollCommand;
        return payload;
    }

    /// <summary>65-byte Windows HID output report: leading 0x00 report ID plus the 64-byte poll payload.</summary>
    public static byte[] BuildHidOutputReport()
    {
        var report = new byte[WindowsReportLength];
        report[0] = 0x00;
        report[1] = PollCommand;
        return report;
    }

    /// <summary>
    /// Validates and parses either a 64-byte payload or a 65-byte Windows HID input report
    /// (leading 0x00 report ID). Returns false for any malformed or out-of-range frame.
    /// </summary>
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
