using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace Nexus.Service.Peripherals.Ryujin;

internal enum RyujinWhiteWrite { Failed, Mismatch, Ok }

/// <summary>The reply to <c>EC D0</c>; for a stored GIF arg2 is the slot.</summary>
internal readonly record struct RyujinDisplayMode(byte Mode, byte Arg1, byte Arg2)
{
    public bool PlaysSlot(int slot) => Mode == RyujinWhiteProtocol.ModePlayStored && Arg1 == 0x01 && Arg2 == slot;

    /// <summary>A slideshow may include any slot and its list is not readable, so it counts as possibly playing it.</summary>
    public bool MayPlaySlot(int slot) => PlaysSlot(slot) || Mode == RyujinWhiteProtocol.ModeSlideshow;

    /// <summary>STRIX LC III custom animated GIF plays under mode 0x14 with arg1=0x01 (built-in default has arg1=0x00).</summary>
    public bool PlaysStrixCustomAnimation() => Mode == StrixLc3Protocol.ModeDefault && Arg1 == 0x01;

    public bool MayPlayImage() => Mode == StrixLc3Protocol.ModePlayImage || PlaysStrixCustomAnimation() || Mode == RyujinWhiteProtocol.ModeSlideshow;
}

/// <summary>
/// The White Edition's screen, one request at a time: every command waits for the reply the cooler gives, and
/// the stored-GIF upload waits for each event before the next step. Runs on the cooler worker's thread, the
/// only user of the HID handle, and sends nothing but the upload's own reports while a transfer is under way.
/// The last reports in each direction are kept, and written out when a step fails, so a failed run carries the
/// raw bytes and the OS error codes.
/// </summary>
internal sealed class RyujinWhiteDisplay
{
    private const int TraceLength = 16;
    private const int ReadSliceMs = 250;
    private const int ReportHexBytes = 16;

    private readonly IRyujinUploadLink _link;
    private readonly Action<string> _info;
    private readonly Action<string> _warn;
    private readonly RyujinDisplayProfile _profile;
    private readonly Queue<string> _trace = new();

    public RyujinWhiteDisplay(IRyujinUploadLink link, Action<string> info, Action<string> warn, RyujinDisplayProfile? profile = null)
    {
        _link = link;
        _info = info;
        _warn = warn;
        _profile = profile ?? RyujinDisplayProfile.White;
    }

    private bool IsStrixLc3 => _profile.IsStrixLc3;

    public Func<DateTime>? NowClock { get; init; }

    /// <summary>How long a command's reply may take.</summary>
    public int ReplyTimeoutMs { get; init; } = 3000;

    /// <summary>How long the erase event after the begin command may take; the cooler answers a busy slot with a not-ready event.</summary>
    public int FileEventTimeoutMs { get; init; } = 4000;

    /// <summary>How long an <c>EE 14</c> may take after a chunk; a chunk acknowledges quickly.</summary>
    public int ChunkAckTimeoutMs { get; init; } = 6000;

    /// <summary>How long the commit event may take.</summary>
    public int CommitEventTimeoutMs { get; init; } = 10000;

    /// <summary>How long the disk refresh event may take; it is not needed to read the figures, so its absence is only logged.</summary>
    public int DiskEventTimeoutMs { get; init; } = 1500;

    /// <summary>Time source for the slot-leave wait, in milliseconds; null uses a stopwatch.</summary>
    public Func<long>? ElapsedMs { get; init; }

    /// <summary>How long the cooler has, from the acknowledged switch to the built-in animation, to report a mode that no longer plays the slot; the firmware acknowledges the switch before it applies it.</summary>
    public const int SlotLeaveTimeoutMs = 2000;

    /// <summary>Spacing of the mode polls; caps the traffic the cooler sees while it applies the switch.</summary>
    public const int SlotLeavePollIntervalMs = 50;

    private readonly Stopwatch _wall = Stopwatch.StartNew();

    private long Now() => ElapsedMs?.Invoke() ?? _wall.ElapsedMilliseconds;

    /// <summary>Checked before each chunk; anything but None stops the upload with that reason. Cancelled also ends every wait within a read slice, so a service stop gets the device back.</summary>
    public Func<RyujinUploadAbort>? AbortCheck { get; init; }

    private bool Stopping => AbortCheck?.Invoke() == RyujinUploadAbort.Cancelled;

    // ---- display status and mode ----

    /// <summary>Reads <c>EC DC</c>; null when the cooler does not answer with a status.</summary>
    public byte[]? ReadStatus()
    {
        Drain();
        if (!Send(RyujinWhiteProtocol.EncodeDisplayStatusRead()))
        {
            return null;
        }
        var reply = WaitMatch(r => r.Length > 1 && r[0] == RyujinCoolingProtocol.ReportId && r[1] == 0x5C, ReplyTimeoutMs);
        byte[] status = Array.Empty<byte>();
        bool parsed = reply is not null && (IsStrixLc3
            ? StrixLc3Protocol.TryParseDisplayStatus(reply, out status)
            : RyujinWhiteProtocol.TryParseDisplayStatus(reply, out status));
        if (parsed)
        {
            return status;
        }
        Fail("display status read (EC DC) got no EC 5C reply");
        return null;
    }

    /// <summary>
    /// Changes the brightness and nothing else: reads the status, writes it back with only the brightness bytes
    /// changed, then reads it again and compares. A read-back that differs is logged with both reports.
    /// </summary>
    public RyujinWhiteWrite SetBrightness(int percent, out int? actual)
    {
        if (IsStrixLc3)
        {
            return SetStrixBrightness(percent, out actual);
        }
        actual = null;
        var before = ReadStatus();
        if (before is null)
        {
            return RyujinWhiteWrite.Failed;
        }
        actual = RyujinWhiteProtocol.Brightness(before);
        var write = RyujinWhiteProtocol.EncodeDisplayStatusWrite(before, percent);
        if (!WriteStatusReport(write))
        {
            return RyujinWhiteWrite.Failed;
        }
        var after = ReadStatus();
        if (after is null)
        {
            return RyujinWhiteWrite.Failed;
        }
        actual = RyujinWhiteProtocol.Brightness(after);
        if (!RyujinWhiteProtocol.StatusMatches(write, after))
        {
            _warn($"[asus-ryujin-cooling] display status read-back differs from the write: wrote {Hex(write)}, read {Hex(after)}");
            return RyujinWhiteWrite.Mismatch;
        }
        _info($"[asus-ryujin-cooling] display brightness {RyujinWhiteProtocol.Brightness(before)} -> {percent}, status {Hex(after)}");
        return RyujinWhiteWrite.Ok;
    }

    /// <summary>
    /// STRIX LC III brightness write in Armoury Crate's 3-step read-modify-write order:
    /// unchanged -> update byte 15 -> update bytes 5, 9, and 15, then read-back to confirm.
    /// </summary>
    private RyujinWhiteWrite SetStrixBrightness(int percent, out int? actual)
    {
        actual = null;
        var before = ReadStatus();
        if (before is null)
        {
            return RyujinWhiteWrite.Failed;
        }
        int initialBrightness = StrixLc3Protocol.Brightness(before);
        actual = initialBrightness;
        if (!WriteStatusReport(StrixLc3Protocol.EncodeDisplayStatusWrite(before)))
        {
            return RyujinWhiteWrite.Failed;
        }
        var mid1 = ReadStatus();
        if (mid1 is null)
        {
            return RyujinWhiteWrite.Failed;
        }
        actual = StrixLc3Protocol.Brightness(mid1);
        if (!WriteStatusReport(StrixLc3Protocol.EncodeBrightnessTailWrite(mid1, percent)))
        {
            return RyujinWhiteWrite.Failed;
        }
        var mid2 = ReadStatus();
        if (mid2 is null)
        {
            return RyujinWhiteWrite.Failed;
        }
        actual = StrixLc3Protocol.Brightness(mid2);
        var write3 = StrixLc3Protocol.EncodeBrightnessAllWrite(mid2, percent);
        if (!WriteStatusReport(write3))
        {
            return RyujinWhiteWrite.Failed;
        }
        var after = ReadStatus();
        if (after is null)
        {
            return RyujinWhiteWrite.Failed;
        }
        actual = StrixLc3Protocol.Brightness(after);
        if (!StrixLc3Protocol.StatusMatches(write3, after))
        {
            _warn($"[asus-ryujin-cooling] display status read-back differs from the write: wrote {Hex(write3)}, read {Hex(after)}");
            return RyujinWhiteWrite.Mismatch;
        }
        _info($"[asus-ryujin-cooling] display brightness {initialBrightness} -> {percent}, status {Hex(after)}");
        return RyujinWhiteWrite.Ok;
    }

    /// <summary>
    /// STRIX LC III rotation write: read-modify-write bytes 3-4 as u16 LE (0, 90, 180, or 270), then read-back.
    /// </summary>
    public RyujinWhiteWrite SetRotation(int rotationDegrees, out int? actual)
    {
        actual = null;
        var before = ReadStatus();
        if (before is null)
        {
            return RyujinWhiteWrite.Failed;
        }
        int? initialRotation = StrixLc3Protocol.Rotation(before);
        actual = initialRotation;
        var write = StrixLc3Protocol.EncodeRotationWrite(before, rotationDegrees);
        if (!WriteStatusReport(write))
        {
            return RyujinWhiteWrite.Failed;
        }
        var after = ReadStatus();
        if (after is null)
        {
            return RyujinWhiteWrite.Failed;
        }
        actual = StrixLc3Protocol.Rotation(after);
        if (!StrixLc3Protocol.StatusMatches(write, after))
        {
            _warn($"[asus-ryujin-cooling] display status read-back differs from the rotation write: wrote {Hex(write)}, read {Hex(after)}");
            return RyujinWhiteWrite.Mismatch;
        }
        _info($"[asus-ryujin-cooling] display rotation {(initialRotation is { } init ? init.ToString(CultureInfo.InvariantCulture) : "?")} -> {rotationDegrees}, status {Hex(after)}");
        return RyujinWhiteWrite.Ok;
    }

    /// <summary>
    /// STRIX LC III "Screen off during sleep": <paramref name="screenOff"/> true replays Armoury Crate's
    /// "Standby Mode off" from capture 4, false its "Standby Mode on", with the reads it made between the writes.
    /// Each <c>EC 5C</c> write edits the status read just before it, so rotation stays as the cooler reports it.
    /// <paramref name="brightness"/> is the brightness the last write left on screen.
    /// </summary>
    public bool SetStrixScreenOffDuringSleep(bool screenOff, out int? brightness)
    {
        brightness = null;
        byte[]? last;
        if (screenOff)
        {
            var before = ReadStatus();
            if (before is null || !SendStandbyCommand(StrixLc3Protocol.EncodeStandbyOffMode()))
            {
                return false;
            }
            last = WriteStandbyEdit(before, StrixLc3Protocol.StandbyOffWrites[0]);
            for (int i = 1; i < StrixLc3Protocol.StandbyOffWrites.Length && last is not null; i++)
            {
                last = WriteStandbyEdit(ReadStatus(), StrixLc3Protocol.StandbyOffWrites[i]);
            }
        }
        else
        {
            if (WriteStandbyEdit(ReadStatus(), StrixLc3Protocol.StandbyOnFirstWrite) is null
                || ReadStatus() is null
                || ReadStatus() is null)
            {
                return false;
            }
            foreach (var frame in StrixLc3Protocol.EncodeStandbyOnModes(NowClock?.Invoke() ?? DateTime.Now))
            {
                if (!SendStandbyCommand(frame))
                {
                    return false;
                }
            }
            last = null;
            foreach (var edit in StrixLc3Protocol.StandbyOnLastWrites)
            {
                last = WriteStandbyEdit(ReadStatus(), edit);
                if (last is null)
                {
                    return false;
                }
            }
        }
        if (last is null)
        {
            return false;
        }
        brightness = StrixLc3Protocol.Brightness(last);
        _info($"[asus-ryujin-cooling] screen off during sleep {(screenOff ? "on" : "off")}: sent the recorded Standby Mode {(screenOff ? "off" : "on")} sequence, status {Hex(last)}");
        return true;
    }

    private byte[]? WriteStandbyEdit(byte[]? status, StrixLc3Protocol.StandbyStatusEdit edit)
    {
        if (status is null)
        {
            return null;
        }
        var write = StrixLc3Protocol.EncodeStandbyStatusWrite(status, edit);
        return WriteStatusReport(write) ? write : null;
    }

    private bool SendStandbyCommand(byte[] frame)
    {
        Drain();
        if (!Send(frame))
        {
            return false;
        }
        byte cmd = frame[1];
        var reply = WaitMatch(r => r.Length > 1 && r[0] == RyujinCoolingProtocol.ReportId && r[1] == cmd, ReplyTimeoutMs);
        if (reply is null || reply.Length <= 2 || reply[2] != 0x00)
        {
            Fail($"EC {cmd:X2} for screen off during sleep {(reply is null ? "got no reply" : $"was rejected: {Hex(reply)}")}");
            return false;
        }
        return true;
    }

    private bool WriteStatusReport(byte[] write)
    {
        Drain();
        if (!Send(write))
        {
            return false;
        }
        if (WaitMatch(r => r.Length > 2 && r[0] == RyujinCoolingProtocol.ReportId && r[1] == 0x5C, ReplyTimeoutMs) is not { } ack || ack[2] != 0x00)
        {
            Fail("display status write (EC 5C 01) was not acknowledged with EC 5C 00");
            return false;
        }
        return true;
    }

    /// <summary>Reads <c>EC D0</c> and logs it; null when the cooler gives no mode report.</summary>
    public RyujinDisplayMode? ReadMode() => ReadMode(ReplyTimeoutMs, true);

    private bool _linkFailed;

    /// <summary>True when an HID write failed or an HID read returned an OS error since the last <see cref="ClearLinkFailed"/>.</summary>
    public bool LinkFailed => _linkFailed;

    public void ClearLinkFailed() => _linkFailed = false;

    /// <summary>A poll (<paramref name="log"/> false) leaves a missing or rejected reply to its own log line; a link failure is always logged and flagged.</summary>
    private RyujinDisplayMode? ReadMode(int timeoutMs, bool log)
    {
        _linkFailed = false;
        Drain();
        if (!Send(RyujinWhiteProtocol.EncodeDisplayModeRead()))
        {
            return null;
        }
        var reply = WaitMatch(r => r.Length > 1 && r[0] == RyujinCoolingProtocol.ReportId && r[1] == 0x50, timeoutMs);
        byte mode = 0, a = 0, b = 0;
        bool parsed = reply is not null && (IsStrixLc3
            ? StrixLc3Protocol.TryParseDisplayMode(reply, out mode, out a, out b)
            : RyujinWhiteProtocol.TryParseDisplayMode(reply, out mode, out a, out b));
        if (parsed)
        {
            if (log)
            {
                _info($"[asus-ryujin-cooling] display mode: mode 0x{mode:X2} args 0x{a:X2} 0x{b:X2}, raw {Hex(reply!)}");
            }
            return new RyujinDisplayMode(mode, a, b);
        }
        if (log && !_linkFailed)
        {
            Fail(reply is null ? "display mode read (EC D0) got no EC 50 reply" : $"display mode read (EC D0) got an EC 50 reply the parser rejected: {Hex(reply)}");
        }
        return null;
    }

    /// <summary>Logs the display mode the cooler is in without changing it.</summary>
    public void LogMode() => ReadMode();

    /// <summary>Reads the firmware string (<c>EC 82</c>); null when the cooler gives none.</summary>
    public string? ReadFirmware()
    {
        Drain();
        if (!Send(RyujinWhiteProtocol.EncodeFirmwareRead()))
        {
            return null;
        }
        var reply = WaitMatch(r => r.Length > 1 && r[0] == RyujinCoolingProtocol.ReportId && r[1] == 0x02, ReplyTimeoutMs);
        return reply is null ? null : RyujinWhiteProtocol.TryParseFirmware(reply);
    }

    public bool PlayStored(int slot) => SendModeChange(
        IsStrixLc3 ? StrixLc3Protocol.EncodePlayMedia(NowClock?.Invoke() ?? DateTime.Now, slot) : RyujinWhiteProtocol.EncodePlayStored(slot),
        IsStrixLc3 ? $"stored custom media slot {slot}" : $"stored media slot {slot}");

    public bool PlayDefault() => SendModeChange(
        IsStrixLc3 ? StrixLc3Protocol.EncodePlayDefault(NowClock?.Invoke() ?? DateTime.Now) : RyujinWhiteProtocol.EncodePlayDefault(),
        "the built-in animation");

    private bool _listAcked;
    private bool _defaultAcked;

    private bool SendModeChange(byte[][] frames, string what)
    {
        Drain();
        _listAcked = false;
        bool hasListFrame = Array.Exists(frames, f => f.Length > 1 && f[1] == 0x5D);
        foreach (var frame in frames)
        {
            if (!Send(frame))
            {
                return false;
            }
            byte cmd = frame[1];
            var reply = WaitMatch(r => r.Length > 1 && r[0] == RyujinCoolingProtocol.ReportId && r[1] == cmd, ReplyTimeoutMs);
            if (reply is null)
            {
                Fail($"EC {cmd:X2} for {what} got no reply");
                return false;
            }
            if (IsStrixLc3 && (reply.Length <= 2 || reply[2] != 0x00))
            {
                string statusHex = reply.Length > 2 ? $"0x{reply[2]:X2}" : "missing";
                Fail($"EC {cmd:X2} for {what} rejected with status {statusHex}");
                return false;
            }
            if (!hasListFrame || cmd == 0x5D)
            {
                _listAcked = true;
            }
        }
        _info($"[asus-ryujin-cooling] display mode set to {what}");
        return true;
    }

    // ---- stored GIF upload ----

    /// <summary>
    /// The vendor app's sequence: disk info, select the slot, begin and wait for the erase event, declare the size
    /// and wait for its reply, then chunks with an <c>EE 14</c> after each, commit and wait for its event, and a
    /// last disk read. The file must fit in the free space plus the file Nexus itself stored in this slot
    /// (<paramref name="nexusStoredKb"/>, 0 when the slot is not known to hold one), checked before anything is
    /// erased; the upload succeeded only when the commit event arrived and the free space then reads lower than
    /// it did before. Nothing else goes out on HID during the transfer. Once the begin command is sent, every
    /// exit, an exception included, sends the end command.
    /// </summary>
    public RyujinUploadResult Upload(byte[] gif, int slot, uint nexusStoredKb, Action<int, int>? progress, CancellationToken ct)
    {
        _switched = false;
        _previous = null;
        _leftBuiltIn = false;
        bool ok = false;
        try
        {
            var result = UploadCore(gif, slot, nexusStoredKb, progress, ct);
            ok = result.Ok;
            return result;
        }
        finally
        {
            // On a service stop the end command goes out unanswered and nothing is replayed, so the lock frees at once.
            bool stopping = Stopping;
            if (_inFile)
            {
                _inFile = false;
                CloseFile();
            }
            if (!ok && _switched && !stopping)
            {
                RestorePrevious(slot);
            }
        }
    }

    private bool _switched;
    private RyujinDisplayMode? _previous;
    private bool _leftBuiltIn;

    /// <summary>True when the last upload moved the screen to the built-in animation and it is still there: a failed upload that could not put the previous media back, or a success the caller has not yet played.</summary>
    public bool LeftBuiltIn => _leftBuiltIn;

    /// <summary>The display mode read before the last upload began, or null if unreadable.</summary>
    internal RyujinDisplayMode? PreviousMode => _previous;

    /// <summary>
    /// The firmware refuses to erase the slot on screen. When it may be playing (or the mode is unreadable) the
    /// screen goes to the built-in animation, and polled mode reads must confirm the slot is off screen before
    /// anything is selected or erased.
    /// </summary>
    private bool ModePlaysTarget(RyujinDisplayMode mode, int slot) =>
        IsStrixLc3 ? mode.MayPlayImage() : mode.MayPlaySlot(slot);

    private bool EnsureSlotNotPlaying(int slot)
    {
        var mode = ReadMode();
        _previous = mode;
        if (mode is { } known && !ModePlaysTarget(known, slot))
        {
            return true;
        }
        _info($"[ryujin-upload] slot {slot} may be on screen (mode {(mode is { } x ? $"0x{x.Mode:X2}" : "unknown")}); switching to the built-in animation before erasing it");
        // Recorded before the command so a failure partway still restores; the screen counts as moved once the list is acknowledged.
        _switched = true;
        bool played = PlayDefault();
        _defaultAcked = played;
        _leftBuiltIn = _listAcked;
        if (!played)
        {
            return false;
        }
        return WaitUntilOffSlot(slot);
    }

    /// <summary>Polls <c>EC D0</c>, each poll waiting for the previous reply and for <see cref="SlotLeavePollIntervalMs"/>, until the mode no longer plays the slot, the link fails, or <see cref="SlotLeaveTimeoutMs"/> has passed since the switch was acknowledged.</summary>
    private bool WaitUntilOffSlot(int slot)
    {
        _linkFailed = false;
        long start = Now();
        int polls = 0;
        var idle = new byte[RyujinCoolingProtocol.ReportLength];
        while (!Stopping)
        {
            long pollStart = Now() - start;
            long remaining = SlotLeaveTimeoutMs - pollStart;
            if (remaining <= 0)
            {
                break;
            }
            polls++;
            var mode = ReadMode((int)Math.Min(ReplyTimeoutMs, remaining), false);
            long elapsed = Now() - start;
            _info($"[ryujin-upload] slot {slot} leave poll {polls} at {elapsed} ms: {(mode is { } m ? $"mode 0x{m.Mode:X2} args 0x{m.Arg1:X2} 0x{m.Arg2:X2}" : "no readable mode")}");
            if (_linkFailed)
            {
                return false;
            }
            if (mode is { } seen && !ModePlaysTarget(seen, slot))
            {
                _info($"[ryujin-upload] the cooler left slot {slot} after {elapsed} ms and {polls} polls");
                return true;
            }
            // The blocking read returns early when a report arrives, so it repeats until the interval has passed.
            long until = Math.Min(pollStart + SlotLeavePollIntervalMs, SlotLeaveTimeoutMs);
            while (Now() - start < until)
            {
                int n = _link.ReadReport(idle, (int)(until - (Now() - start)));
                if (n < 0)
                {
                    _linkFailed = true;
                    Fail("HID read failed, the cooler may have gone");
                    return false;
                }
                if (n > 0)
                {
                    Note("<-", idle.AsSpan(0, n).ToArray());
                }
            }
        }
        if (Stopping)
        {
            return false;
        }
        _warn($"[ryujin-upload] slot {slot} was still on screen, or the mode unreadable, {SlotLeaveTimeoutMs} ms after the switch to the built-in animation ({polls} polls); nothing was erased");
        return false;
    }

    private string StayNote => !_leftBuiltIn ? "" : _defaultAcked ? "; the screen stays on the built-in animation" : "; the screen may be on the built-in animation";

    /// <summary>After a failed upload: plays the media that was on screen when it still exists, and says so in the log when it does not.</summary>
    private void RestorePrevious(int slot)
    {
        try
        {
            if (_previous is not { } before)
            {
                _warn($"[ryujin-upload] the display mode before the upload was unknown{StayNote}");
                return;
            }
            if (IsStrixLc3 && before.Mode == StrixLc3Protocol.ModePlayImage)
            {
                if (slot == StrixLc3Protocol.SlotImage && _erased)
                {
                    _warn($"[ryujin-upload] the custom media on screen (slot {slot}) was erased by the failed upload{StayNote}");
                    return;
                }
                if (PlayStored(StrixLc3Protocol.SlotImage))
                {
                    _leftBuiltIn = false;
                }
                return;
            }
            if (IsStrixLc3 && before.PlaysStrixCustomAnimation())
            {
                if (slot == StrixLc3Protocol.SlotAnimation && _erased)
                {
                    _warn($"[ryujin-upload] the custom animation on screen (slot {slot}) was erased by the failed upload{StayNote}");
                    return;
                }
                if (PlayStored(StrixLc3Protocol.SlotAnimation))
                {
                    _leftBuiltIn = false;
                }
                return;
            }
            if (before.Mode == RyujinWhiteProtocol.ModePlayStored && before.Arg1 == 0x01)
            {
                if (before.Arg2 == slot && _erased)
                {
                    _warn($"[ryujin-upload] the media that was playing (slot {slot}) was erased by the failed upload{StayNote}");
                    return;
                }
                if (PlayStored(before.Arg2))
                {
                    _leftBuiltIn = false;
                }
                return;
            }
            _warn($"[ryujin-upload] the previous display mode 0x{before.Mode:X2} cannot be restored{StayNote}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _warn($"[ryujin-upload] restoring the previous media failed: {ex.Message}");
        }
    }

    private bool _inFile;
    private bool _erased;

    /// <summary>True once the begin command of the last upload was sent, so the slot may be erased; stays set when the upload threw, and is cleared when the cooler refused the erase.</summary>
    public bool Erased => _erased;

    /// <summary>Best effort: leaves the file operation, whatever state the transfer was in.</summary>
    private void CloseFile()
    {
        try
        {
            if (_link.WriteReport(RyujinWhiteProtocol.EncodeFileEnd()))
            {
                WaitReply(0x73);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _warn($"[ryujin-upload] closing the file operation failed: {ex.Message}");
        }
    }

    private RyujinUploadResult UploadCore(byte[] gif, int slot, uint nexusStoredKb, Action<int, int>? progress, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        _erased = false;
        int total = (gif.Length + RyujinWhiteProtocol.ChunkBytes - 1) / RyujinWhiteProtocol.ChunkBytes;
        string modelName = IsStrixLc3 ? RyujinCoolingProtocol.ModelStrixLc3 : RyujinCoolingProtocol.ModelWhite;
        _info($"[ryujin-upload] start model=\"{modelName}\" slot={slot} bytes={gif.Length} chunks={total} frame={_profile.Width}x{_profile.Height}");
        if (gif.Length is <= 0 or > RyujinWhiteProtocol.MaxFileBytes)
        {
            return Fail("size", 0, clock, "the file is empty or larger than the cooler's size command can declare");
        }
        Drain();
        if (!ReadDisk(out uint totalKb, out uint freeBefore))
        {
            return Fail("disk info", 0, clock, "no disk info, stopping before any write");
        }
        _info($"[ryujin-upload] disk info total_kb={totalKb} free_kb={freeBefore} nexus_file_kb={nexusStoredKb}");
        long fileKb = (gif.Length + 1023) / 1024;
        if (fileKb > (long)freeBefore + nexusStoredKb)
        {
            return Fail("space", 0, clock, $"not enough free space on the cooler ({freeBefore} KB free, file is {fileKb} KB); nothing was erased");
        }

        if (!EnsureSlotNotPlaying(slot))
        {
            return Fail("mode", 0, clock, "the screen could not be moved off the slot before erasing it");
        }
        if (!Send(IsStrixLc3 ? StrixLc3Protocol.EncodeSelectFile(slot) : RyujinWhiteProtocol.EncodeSelectFile(slot)) || !WaitReply(0x72))
        {
            return Fail("select", 0, clock, "the cooler did not accept the file slot");
        }
        _inFile = true;
        // From the begin command on, the slot's old file may be gone.
        _erased = true;
        if (!Send(RyujinWhiteProtocol.EncodeFileBegin()) || !WaitReply(0x73))
        {
            return Fail("begin", 0, clock, "the cooler did not answer the begin command");
        }
        var begun = WaitEvent(RyujinWhiteProtocol.EventFile, FileEventTimeoutMs);
        if (begun is not { Status: 0x00, Arg: 0x01 })
        {
            if (begun is { Status: RyujinWhiteProtocol.StatusSlotNotReady })
            {
                // The firmware refused the erase, so the slot still holds its file.
                _erased = false;
            }
            else if (begun is { Status: not 0x00 } other)
            {
                _warn($"[ryujin-upload] erase event carried status 0x{other.Status:X2}, not a known refusal; the slot is treated as erased");
            }
            string why = begun is null ? "no erase event (EE 13)"
                : begun.Value.Status == RyujinWhiteProtocol.StatusSlotNotReady ? $"the slot is not ready (EE 13 {begun.Value.Status:X2} {begun.Value.Arg:X2})"
                : $"the erase event carried status 0x{begun.Value.Status:X2} (EE 13 {begun.Value.Status:X2} {begun.Value.Arg:X2})";
            return Fail("erase", 0, clock, why);
        }
        if (!Send(RyujinWhiteProtocol.EncodeStoredSize(gif.Length)))
        {
            return Fail("size", 0, clock, "the size command could not be written");
        }
        var sized = WaitMatch(r => r.Length > 1 && r[0] == RyujinCoolingProtocol.ReportId && r[1] == 0x7F, ReplyTimeoutMs);
        if (sized is null || !RyujinWhiteProtocol.TryParseStoredSizeReply(sized, out int chunkBytes))
        {
            return Fail("size", 0, clock, "the cooler did not accept the file size, so no data was sent");
        }
        if (chunkBytes != RyujinWhiteProtocol.ChunkBytes)
        {
            return Fail("size", 0, clock, $"the cooler asked for {chunkBytes} byte chunks, not {RyujinWhiteProtocol.ChunkBytes}");
        }

        double ackSum = 0, ackMax = 0;
        int sent = 0;
        var chunks = IsStrixLc3 ? StrixLc3Protocol.Chunks(gif) : RyujinWhiteProtocol.Chunks(gif);
        foreach (var chunk in chunks)
        {
            var abort = ct.IsCancellationRequested ? RyujinUploadAbort.Cancelled : AbortCheck?.Invoke() ?? RyujinUploadAbort.None;
            if (abort != RyujinUploadAbort.None)
            {
                return Fail("abort", sent, clock, RyujinUploader.AbortedMessage, abort);
            }
            long wrote = Stopwatch.GetTimestamp();
            if (!_link.WriteChunk(chunk))
            {
                return Fail("bulk", sent, clock, $"bulk write failed at chunk {sent} (Win32 error {_link.LastBulkError})");
            }
            sent++;
            if (WaitEvent(RyujinWhiteProtocol.EventChunk, ChunkAckTimeoutMs) is null)
            {
                return Fail("ack", sent, clock, $"no EE 14 within {ChunkAckTimeoutMs} ms after chunk {sent - 1}");
            }
            double ms = Stopwatch.GetElapsedTime(wrote).TotalMilliseconds;
            ackSum += ms;
            ackMax = Math.Max(ackMax, ms);
            progress?.Invoke(sent, total);
        }

        _inFile = false;
        if (!Send(RyujinWhiteProtocol.EncodeFileEnd()) || !WaitReply(0x73))
        {
            return Fail("commit", sent, clock, "the cooler did not answer the commit command");
        }
        if (WaitEvent(RyujinWhiteProtocol.EventFile, CommitEventTimeoutMs) is not { Status: 0x00, Arg: 0xFF })
        {
            return Fail("commit", sent, clock, "no commit event (EE 13 00 FF)");
        }
        if (!IsStrixLc3)
        {
            if (!ReadDisk(out _, out uint freeAfter))
            {
                return Fail("verify", sent, clock, "the free space could not be read after the upload");
            }
            _info($"[ryujin-upload] free space {freeBefore} KB -> {freeAfter} KB");
            if (freeAfter >= (long)freeBefore + nexusStoredKb)
            {
                return Fail("verify", sent, clock, "the free space did not drop, so the file was not stored");
            }
        }
        double totalMs = clock.Elapsed.TotalMilliseconds;
        _info(string.Create(CultureInfo.InvariantCulture,
            $"[ryujin-upload] done bytes={gif.Length} chunks={sent} total_ms={totalMs:0} ack_ms_avg_max={ackSum / Math.Max(1, sent):0.0}/{ackMax:0.0}"));
        return new RyujinUploadResult(true, "ok", sent, totalMs, Erased: true);
    }

    private bool ReadDisk(out uint totalKb, out uint freeKb)
    {
        totalKb = freeKb = 0;
        if (!Send(RyujinWhiteProtocol.EncodeDiskRefresh()) || !WaitReply(0x71))
        {
            return false;
        }
        if (WaitEvent(RyujinWhiteProtocol.EventDisk, DiskEventTimeoutMs) is null)
        {
            _info("[ryujin-upload] no disk refresh event (EE 12); reading the figures anyway");
        }
        if (!Send(RyujinWhiteProtocol.EncodeDiskRead()))
        {
            return false;
        }
        uint t = 0, f = 0;
        var reply = WaitMatch(r => RyujinUploadProtocol.TryParseDiskInfo(r, out t, out f), ReplyTimeoutMs);
        totalKb = t;
        freeKb = f;
        return reply is not null;
    }

    // ---- wire helpers ----

    private bool Send(byte[] report)
    {
        Note("->", report);
        if (_link.WriteReport(report))
        {
            return true;
        }
        _linkFailed = true;
        Fail($"HID write of EC {report[1]:X2} failed (Win32 error {_link.LastWriteError})");
        return false;
    }

    private bool WaitReply(byte command) =>
        WaitMatch(r => r.Length > 1 && r[0] == RyujinCoolingProtocol.ReportId && r[1] == command, ReplyTimeoutMs) is not null;

    private (byte Kind, byte Status, byte Arg)? WaitEvent(byte kind, int timeoutMs)
    {
        (byte Kind, byte Status, byte Arg)? found = null;
        var match = WaitMatch(r =>
        {
            var e = RyujinWhiteProtocol.TryParseEvent(r);
            if (e is { } ev && ev.Kind == kind)
            {
                found = ev;
                return true;
            }
            return false;
        }, timeoutMs);
        return match is null ? null : found;
    }

    /// <summary>Reads reports until one satisfies <paramref name="match"/> or the time is up; every report read is traced.</summary>
    private byte[]? WaitMatch(Func<byte[], bool> match, int timeoutMs)
    {
        var buffer = new byte[RyujinCoolingProtocol.ReportLength];
        long deadline = Stopwatch.GetTimestamp() + (long)(timeoutMs * (Stopwatch.Frequency / 1000.0));
        while (true)
        {
            int left = (int)((deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency);
            if (left <= 0 || Stopping)
            {
                return null;
            }
            int n = _link.ReadReport(buffer, Math.Min(left, ReadSliceMs));
            if (n < 0)
            {
                _linkFailed = true;
                Fail("HID read failed, the cooler may have gone");
                return null;
            }
            if (n == 0)
            {
                continue;
            }
            var report = buffer.AsSpan(0, n).ToArray();
            Note("<-", report);
            if (match(report))
            {
                return report;
            }
        }
    }

    private void Drain()
    {
        var buffer = new byte[RyujinCoolingProtocol.ReportLength];
        for (int i = 0; i < 16 && _link.ReadReport(buffer, 0) > 0; i++)
        {
        }
    }

    private void Note(string direction, byte[] report)
    {
        if (_trace.Count >= TraceLength)
        {
            _trace.Dequeue();
        }
        _trace.Enqueue($"{direction} {Hex(report)}");
    }

    private static string Hex(ReadOnlySpan<byte> report) => Convert.ToHexString(report[..Math.Min(report.Length, ReportHexBytes)]);

    /// <summary>Logs a failed step with the raw reports around it.</summary>
    private void Fail(string message)
    {
        if (Stopping)
        {
            _info($"[asus-ryujin-cooling] {message} as the service stops");
            _trace.Clear();
            return;
        }
        _warn($"[asus-ryujin-cooling] {message}; last reports: {string.Join(" | ", _trace)}");
        _trace.Clear();
    }

    private RyujinUploadResult Fail(string step, int sent, Stopwatch clock, string message, RyujinUploadAbort abort = RyujinUploadAbort.DeviceFailure)
    {
        if (abort == RyujinUploadAbort.Cancelled || Stopping)
        {
            // A wait the stop cut short is not a device failure.
            _info($"[ryujin-upload] stopped step={step} chunks_sent={sent} total_ms={clock.Elapsed.TotalMilliseconds:0}: the service is stopping");
            _trace.Clear();
            return new RyujinUploadResult(false, RyujinUploader.AbortedMessage, sent, clock.Elapsed.TotalMilliseconds, RyujinUploadAbort.Cancelled, _erased);
        }
        _warn($"[ryujin-upload] failed step={step} chunks_sent={sent} total_ms={clock.Elapsed.TotalMilliseconds:0} reason={message}; last reports: {string.Join(" | ", _trace)}");
        _trace.Clear();
        return new RyujinUploadResult(false, message, sent, clock.Elapsed.TotalMilliseconds, abort, _erased);
    }
}
