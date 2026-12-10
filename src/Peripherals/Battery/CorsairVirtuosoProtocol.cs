using System;
using System.Collections.Generic;

namespace Nexus.Service.Peripherals.Battery;

/// <summary>
/// The Corsair V2 property protocol as the Virtuoso SE dongle speaks it on its vendor interface (usage page
/// 0xFF42): OUT report 02 carries target, command and property; the reply is report 01 with the command echoed,
/// a status byte and a little-endian value; unsolicited state changes come as report 03. Read-only: only the get
/// command is built here. Replies do not echo the property id, so <see cref="Evaluate"/> filters hard.
/// </summary>
public static class CorsairVirtuosoProtocol
{
    public const int VendorId = 0x1B1C;
    /// <summary>Only 0A3E is verified on this dongle; no other product id is read.</summary>
    public const int ProductId = 0x0A3E;
    /// <summary>The same dongle re-enumerates as 0A46 while the headset is off or out of range; never opened.</summary>
    public const int IdleProductId = 0x0A46;
    public const int VendorUsagePage = 0xFF42;
    /// <summary>The interface (MI_04) that carries the vendor collection; matched on the path before any open.</summary>
    public const string InterfaceMarker = "&mi_04";

    public const byte OutReportId = 0x02;
    public const byte ReplyReportId = 0x01;
    public const byte EventReportId = 0x03;
    public const byte HeadsetTarget = 0x09;
    public const byte CmdGet = 0x02;
    public const byte PropBattery = 0x0F;
    public const byte PropCharging = 0x10;

    /// <summary>A reply counts only when it lands inside this window after the request.</summary>
    public const int ReplyWindowMs = 250;

    public const int MaxPerMille = 1000;
    /// <summary>
    /// Replies do not echo the property id, so a charging reply (1 to 3) and a battery reply could be mistaken for each other.
    /// A battery value is therefore accepted only above this, and a charging value only from 1 to 3: a value in both ranges can
    /// never be read as the wrong property. A real battery at or below this is not useful to show.
    /// </summary>
    public const int MaxChargingValue = 3;
    public const int ChargingIn = 1;
    public const int ChargingOut = 2;

    public const string ProductName = "Corsair Virtuoso SE";
    public const string DeviceKey = "corsair-1b1c-0a3e";

    /// <summary>The get request, zero padded to the interface's output report length.</summary>
    public static byte[] GetProperty(byte property, int outputReportLength)
    {
        var frame = new byte[Math.Max(outputReportLength, 4)];
        frame[0] = OutReportId;
        frame[1] = HeadsetTarget;
        frame[2] = CmdGet;
        frame[3] = property;
        return frame;
    }

    public static bool IsGetReply(ReadOnlySpan<byte> report) =>
        report.Length >= 6 && report[0] == ReplyReportId && report[2] == CmdGet;

    /// <summary>Charging state from an unsolicited report 03 (property 0x10, value in byte 5), or null for any other report.</summary>
    public static int? ChargingEventValue(ReadOnlySpan<byte> report) =>
        report.Length >= 6 && report[0] == EventReportId && report[3] == PropCharging ? report[5] : null;

    /// <summary>True for a charging value that means plugged in, false for discharging, null for any other value.</summary>
    public static bool? Charging(int value) => value switch
    {
        ChargingIn => true,
        ChargingOut => false,
        _ => null,
    };

    public static bool InRange(byte property, int value) =>
        property == PropBattery ? value is > MaxChargingValue and <= MaxPerMille : value is >= 1 and <= MaxChargingValue;

    public enum Verdict
    {
        Accepted,
        NoReply,
        /// <summary>A second get reply arrived in the window: the reply may be another app's.</summary>
        Ambiguous,
        BadStatus,
        OutOfRange,
        Late,
    }

    public readonly record struct Outcome(Verdict Verdict, int Value);

    /// <summary>
    /// Judges the reports that arrived after one request: exactly one get reply, status 0, inside the window, and a
    /// value that is plausible for the property asked. Anything else is dropped and logged by the caller.
    /// </summary>
    public static Outcome Evaluate(byte property, IReadOnlyList<(byte[] Report, long AtMs)> window)
    {
        var replies = 0;
        byte[]? reply = null;
        long at = 0;
        foreach (var (report, atMs) in window)
        {
            if (IsGetReply(report))
            {
                replies++;
                reply ??= report;
                if (ReferenceEquals(reply, report))
                {
                    at = atMs;
                }
            }
        }
        if (reply is null)
        {
            return new Outcome(Verdict.NoReply, 0);
        }
        var value = reply[4] | (reply[5] << 8);
        if (replies > 1)
        {
            return new Outcome(Verdict.Ambiguous, value);
        }
        if (at > ReplyWindowMs)
        {
            return new Outcome(Verdict.Late, value);
        }
        if (reply[3] != 0)
        {
            return new Outcome(Verdict.BadStatus, value);
        }
        return InRange(property, value) ? new Outcome(Verdict.Accepted, value) : new Outcome(Verdict.OutOfRange, value);
    }
}

/// <summary>
/// Holds a published value until two reads in a row agree on a new one, so one stray reply (another app's get that
/// slipped past the filter) never changes what the sensor shows.
/// </summary>
public sealed class AgreeingReadFilter
{
    private int? _published;
    private int? _pending;

    public int? Published => _published;

    /// <summary>
    /// Feeds one accepted read. Returns the value to publish when it is now confirmed (the first call for a value
    /// never publishes unless it equals what is already published); <paramref name="needsConfirm"/> says a second
    /// read is needed.
    /// </summary>
    public int? Offer(int value, out bool needsConfirm)
    {
        needsConfirm = false;
        if (_published == value)
        {
            _pending = null;
            return null;
        }
        if (_pending == value)
        {
            _published = value;
            _pending = null;
            return value;
        }
        _pending = value;
        needsConfirm = true;
        return null;
    }

    /// <summary>An authoritative source (a device event) sets the value directly.</summary>
    public void Force(int value)
    {
        _published = value;
        _pending = null;
    }

    public void Reset()
    {
        _published = null;
        _pending = null;
    }
}
