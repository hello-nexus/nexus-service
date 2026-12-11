using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Ryujin;
using Nexus.Service.Routes;
using Nexus.Service.Tests.Integration;

namespace Nexus.Service.Tests.Ryujin;

public class RyujinWhiteDisplayTests
{
    private const string Healthy = "EC 5C 00 00 64 00 00 64 14 00 00 00 1E 14 00 00";

    private static byte[] Report(string hex)
    {
        var report = new byte[65];
        Convert.FromHexString(hex.Replace(" ", "")).CopyTo(report, 0);
        return report;
    }

    // ---- protocol bytes ----

    [Fact]
    public void A_brightness_write_carries_the_status_read_with_only_the_brightness_bytes_changed()
    {
        var write = RyujinWhiteProtocol.EncodeDisplayStatusWrite(Report(Healthy), 85);

        // Byte 2 is the write marker; bytes 4 and 7 are the brightness; orientation (5), the media references and byte 12 are the ones read.
        Assert.Equal(Report("EC 5C 01 00 55 00 00 55 14 00 00 00 1E 14 00 00"), write);
    }

    [Fact]
    public void A_write_keeps_the_bytes_a_status_read_gave_even_when_they_are_not_the_defaults()
    {
        var write = RyujinWhiteProtocol.EncodeDisplayStatusWrite(Report("EC 5C 00 00 64 00 00 64 10 01 00 00 64 10 01 00"), 40);

        Assert.Equal(Report("EC 5C 01 00 28 00 00 28 10 01 00 00 64 10 01 00"), write);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(-1)]
    public void A_brightness_outside_one_to_a_hundred_is_never_written(int percent) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RyujinWhiteProtocol.EncodeDisplayStatusWrite(Report(Healthy), percent));

    [Fact]
    public void A_status_write_without_a_brightness_is_the_status_read_with_the_write_marker()
    {
        Assert.Equal(Report("EC 5C 01 00 64 00 00 64 14 00 00 00 1E 14 00 00"), RyujinWhiteProtocol.EncodeDisplayStatusWrite(Report(Healthy), null));
    }

    [Fact]
    public void Display_status_and_firmware_replies_decode_from_the_tester_data()
    {
        Assert.True(RyujinWhiteProtocol.TryParseDisplayStatus(Report(Healthy), out var status));
        Assert.Equal(0x64, RyujinWhiteProtocol.Brightness(status));
        Assert.False(RyujinWhiteProtocol.TryParseDisplayStatus(Report("EC 50 00"), out _));

        var fw = Report("EC 02 00");
        System.Text.Encoding.ASCII.GetBytes("AURJ2-S750-0108").CopyTo(fw, 3);
        Assert.Equal("AURJ2-S750-0108", RyujinWhiteProtocol.TryParseFirmware(fw));
        Assert.Null(RyujinWhiteProtocol.TryParseFirmware(Report("EC 02 00")));

        Assert.True(RyujinWhiteProtocol.TryParseDisplayMode(Report("EC 50 00 01 30 10 01 00 01"), out byte mode, out byte a, out byte b));
        Assert.Equal((0x10, 0x01, 0x00), (mode, a, b));
    }

    [Fact]
    public void Play_and_size_commands_match_the_captured_ones()
    {
        var play = RyujinWhiteProtocol.EncodePlayStored(1);
        Assert.Equal(Report("EC 5D 00 01 10 01 01 05"), play[0]);
        Assert.Equal(Report("EC 51 10 01 01"), play[1]);
        var def = RyujinWhiteProtocol.EncodePlayDefault();
        Assert.Equal(Report("EC 5D 00 01 14 00 00 05"), def[0]);
        Assert.Equal(Report("EC 51 14 00"), def[1]);
        Assert.Equal(Report("EC 72 01 02 01"), RyujinWhiteProtocol.EncodeSelectFile(1));
        Assert.Equal(Report("EC 73 01"), RyujinWhiteProtocol.EncodeFileBegin());
        Assert.Equal(Report("EC 73 FF"), RyujinWhiteProtocol.EncodeFileEnd());
        Assert.Equal(Report("EC 7F 02 00 84 03"), RyujinWhiteProtocol.EncodeStoredSize(0x038400));
    }

    [Fact]
    public void Chunks_are_4096_bytes_with_a_short_unpadded_last_one()
    {
        var file = Enumerable.Range(0, 4096 * 2 + 100).Select(i => (byte)i).ToArray();

        var chunks = RyujinWhiteProtocol.Chunks(file).ToList();

        Assert.Equal(new[] { 4096, 4096, 100 }, chunks.Select(c => c.Length));
        Assert.Equal(file, chunks.SelectMany(c => c).ToArray());
    }

    [Theory]
    [InlineData("EE 14 00 00 10", 0x14, 0x00, 0x00)]
    [InlineData("EE 13 00 01", 0x13, 0x00, 0x01)]
    [InlineData("EE 13 10 01", 0x13, 0x10, 0x01)]
    [InlineData("EC EE 13 00 FF", 0x13, 0x00, 0xFF)]
    public void Events_decode_with_or_without_a_leading_report_id(string hex, int kind, int status, int arg)
    {
        var e = RyujinWhiteProtocol.TryParseEvent(Report(hex));
        Assert.Equal(((byte)kind, (byte)status, (byte)arg), e);
    }

    [Fact]
    public void The_profile_carries_the_white_edition_pipes_and_frame_size_apart_from_the_extremes()
    {
        var white = RyujinDisplayProfile.For(0x1ADA);
        var extreme = RyujinDisplayProfile.For(0x1BCB);

        Assert.Equal((320, 240, "gif", (byte)0x01, (byte)0x81, false), (white.Width, white.Height, white.Container, white.BulkWritePipe, white.BulkReadPipe, white.HasHardwareMonitor));
        Assert.Equal((640, 480, "avi", (byte)0x02, (byte)0x82, true), (extreme.Width, extreme.Height, extreme.Container, extreme.BulkWritePipe, extreme.BulkReadPipe, extreme.HasHardwareMonitor));
    }

    // ---- a scripted cooler behind the link ----

    private sealed class WhiteLink : IRyujinUploadLink
    {
        private readonly Queue<byte[]> _inbound = new();
        private int _diskReads;

        public List<string> Events { get; } = new();
        public List<byte[]> HidWrites { get; } = new();
        public List<int> ChunkSizes { get; } = new();
        public int Pauses { get; private set; }
        public uint FreeBefore { get; init; } = 32320;
        public bool ThrowOnChunk { get; init; }
        public uint FreeAfter { get; init; } = 32220;
        public bool SlotNotReady { get; init; }
        public bool SilentChunks { get; init; }
        public bool FailChunk { get; init; }
        public byte[] Status { get; set; } = Report(Healthy);
        public bool AnswerStatus { get; init; } = true;
        public int LastBulkError { get; init; }
        public byte[] Mode { get; set; } = { 0x14, 0x00, 0x00 };
        public bool AnswerMode { get; set; } = true;
        public bool RefuseSelect { get; init; }
        public bool IgnoreModeChange { get; init; }
        public int PollsUntilApplied { get; init; }
        public long ClockMs { get; private set; }
        public int ClockTickPerModeRead { get; init; } = 1000;
        public int ModeReads { get; private set; }
        public int UnreadableModeReads { get; init; }
        public bool FailModeWriteAfterSwitch { get; init; }
        public int StrayReports { get; init; }
        public bool FailOnlyFirstModeWrite { get; init; }
        private int _failedWrites;
        private int _strays;
        public bool IdleReadsAdvanceClock { get; init; }
        public List<int> IdleReadTimeouts { get; } = new();
        private bool _afterSwitch;
        private int _unreadableLeft = -1;
        private byte[]? _pendingMode;
        private int _pollsLeft;
        public bool SilentModeSet { get; init; }
        public string? ErasePolicyStatus { get; init; }
        public string? RawModeReply { get; init; }
        public int PlayListReplies { get; init; } = int.MaxValue;
        private int _playLists;
        public List<int> ErasedSlots { get; } = new();
        private int _selected;

        public bool WriteReport(byte[] report)
        {
            HidWrites.Add(report);
            if (report[1] == 0xD0 && FailModeWriteAfterSwitch && _afterSwitch && (!FailOnlyFirstModeWrite || _failedWrites++ == 0))
            {
                Events.Add("hid D0");
                return false;
            }
            Events.Add($"hid {report[1]:X2}{(report[1] is 0x73 or 0x72 or 0x71 or 0x7F or 0x5C ? report[2].ToString("X2") : "")}");
            switch (report[1])
            {
                case 0x71:
                    Queue("EC 71 00");
                    Queue("EE 12 00");
                    break;
                case 0xF1:
                    {
                        int n = _diskReads++;
                        Disk(n == 0 ? FreeBefore : FreeAfter);
                    }
                    break;
                case 0x72:
                    _selected = report[4];
                    if (!RefuseSelect)
                    {
                        Queue("EC 72 00");
                    }
                    break;
                case 0x73 when report[2] == 0x01:
                    Queue("EC 73 00");
                    bool playing = Mode[0] == 0x10 && Mode[2] == _selected;
                    Queue(ErasePolicyStatus ?? (SlotNotReady || playing ? "EE 13 10 01" : "EE 13 00 01"));
                    if (!SlotNotReady && !playing && ErasePolicyStatus is null)
                    {
                        ErasedSlots.Add(_selected);
                    }
                    break;
                case 0xD0:
                    ClockMs += ClockTickPerModeRead;
                    ModeReads++;
                    if (!AnswerMode)
                    {
                        break;
                    }
                    if (_pendingMode is not null && _pollsLeft-- <= 0)
                    {
                        Mode = _pendingMode;
                        _pendingMode = null;
                    }
                    if (_afterSwitch && _unreadableLeft-- > 0)
                    {
                        break;
                    }
                    Queue(RawModeReply ?? $"EC 50 00 01 30 {Mode[0]:X2} {Mode[1]:X2} {Mode[2]:X2} 01");
                    break;
                case 0x73 when report[2] == 0xFF:
                    Queue("EC 73 00");
                    Queue("EE 13 00 FF");
                    break;
                case 0x7F:
                    Queue("EC 7F 00 00 10");
                    break;
                case 0xDC when AnswerStatus:
                    _inbound.Enqueue((byte[])Status.Clone());
                    break;
                case 0x5C when report[2] == 0x01:
                    Status = (byte[])report.Clone();
                    Status[2] = 0;
                    Queue("EC 5C 00");
                    break;
                case 0x51:
                    _afterSwitch = true;
                    if (_unreadableLeft < 0)
                    {
                        _unreadableLeft = UnreadableModeReads;
                    }
                    if (!IgnoreModeChange)
                    {
                        var next = new[] { report[2], report[3], report[4] };
                        if (PollsUntilApplied > 0)
                        {
                            _pendingMode = next;
                            _pollsLeft = PollsUntilApplied;
                        }
                        else
                        {
                            Mode = next;
                        }
                    }
                    if (!SilentModeSet)
                    {
                        Queue("EC 51 00");
                    }
                    break;
                case 0x5D:
                    if (_playLists++ < PlayListReplies)
                    {
                        Queue("EC 5D 00");
                    }
                    break;
            }
            return true;
        }

        public bool WriteChunk(ReadOnlySpan<byte> chunk)
        {
            Events.Add("chunk");
            ChunkSizes.Add(chunk.Length);
            if (ThrowOnChunk)
            {
                throw new InvalidOperationException("pipe gone");
            }
            if (!SilentChunks && !FailChunk)
            {
                Queue("EE 14 00 00 10");
            }
            return !FailChunk;
        }

        public int ReadReport(Span<byte> buffer, int timeoutMs)
        {
            if (_inbound.Count == 0 && _afterSwitch && timeoutMs > 0 && _strays < StrayReports)
            {
                _strays++;
                ClockMs += 5;
                Queue("EC 99 00");
            }
            if (_inbound.Count == 0)
            {
                if (IdleReadsAdvanceClock && timeoutMs > 0)
                {
                    IdleReadTimeouts.Add(timeoutMs);
                    ClockMs += timeoutMs;
                }
                return 0;
            }
            var report = _inbound.Dequeue();
            report.CopyTo(buffer);
            return report.Length;
        }

        public void Pause(int ms) => Pauses++;

        private void Queue(string hex) => _inbound.Enqueue(Report(hex));

        private void Disk(uint free)
        {
            var r = Report("EC 71 00 01");
            BitConverter.GetBytes(32424u).CopyTo(r, 4);
            BitConverter.GetBytes(free).CopyTo(r, 8);
            _inbound.Enqueue(r);
        }
    }

    private static RyujinWhiteDisplay Build(IRyujinUploadLink link, List<string> log, Func<RyujinUploadAbort>? abort = null) =>
        new(link, log.Add, log.Add)
        {
            ReplyTimeoutMs = 50,
            FileEventTimeoutMs = 50,
            ChunkAckTimeoutMs = 30,
            CommitEventTimeoutMs = 50,
            DiskEventTimeoutMs = 20,
            AbortCheck = abort,
            ElapsedMs = (link as WhiteLink) is { } white ? () => white.ClockMs : null,
        };

    private static byte[] Gif(int length)
    {
        var gif = new byte[length];
        System.Text.Encoding.ASCII.GetBytes("GIF89a").CopyTo(gif, 0);
        return gif;
    }

    // ---- display status read-modify-write ----

    [Fact]
    public void A_brightness_change_reads_then_writes_only_the_changed_bytes_then_reads_back()
    {
        var link = new WhiteLink();
        var log = new List<string>();

        var result = Build(link, log).SetBrightness(70, out _);

        Assert.Equal(RyujinWhiteWrite.Ok, result);
        Assert.Equal(new[] { "hid DC", "hid 5C01", "hid DC" }, link.Events);
        Assert.Equal(Report("EC 5C 01 00 46 00 00 46 14 00 00 00 1E 14 00 00"), link.HidWrites[1]);
        Assert.DoesNotContain(log, l => l.Contains("differs"));
    }

    [Fact]
    public void A_read_back_that_differs_from_the_write_is_logged_with_both_reports()
    {
        var link = new MismatchLink();
        var log = new List<string>();

        var result = Build(link, log).SetBrightness(70, out _);

        Assert.Equal(RyujinWhiteWrite.Mismatch, result);
        Assert.Contains(log, l => l.Contains("read-back differs") && l.Contains("EC5C010046000046") && l.Contains("EC5C0000000000"));
    }

    /// <summary>A cooler that takes the write and then reads back zeroed brightness.</summary>
    private sealed class MismatchLink : IRyujinUploadLink
    {
        private readonly Queue<byte[]> _inbound = new();
        private int _statusReads;

        public bool WriteReport(byte[] report)
        {
            if (report[1] == 0xDC)
            {
                _inbound.Enqueue(_statusReads++ == 0 ? Report(Healthy) : Report("EC 5C 00 00 00 00 00 00 14"));
            }
            else if (report[1] == 0x5C)
            {
                _inbound.Enqueue(Report("EC 5C 00"));
            }
            return true;
        }

        public bool WriteChunk(ReadOnlySpan<byte> chunk) => false;

        public int ReadReport(Span<byte> buffer, int timeoutMs)
        {
            if (_inbound.Count == 0)
            {
                return 0;
            }
            var r = _inbound.Dequeue();
            r.CopyTo(buffer);
            return r.Length;
        }

        public void Pause(int ms)
        {
        }
    }

    [Fact]
    public void A_cooler_that_does_not_answer_the_status_read_gets_no_write()
    {
        var link = new WhiteLink { AnswerStatus = false };
        var log = new List<string>();

        var result = Build(link, log).SetBrightness(70, out _);

        Assert.Equal(RyujinWhiteWrite.Failed, result);
        Assert.DoesNotContain(link.HidWrites, w => w[1] == 0x5C);
        Assert.Contains(log, l => l.Contains("display status read") && l.Contains("last reports"));
        Assert.DoesNotContain(log, l => l.Contains("display status read") && System.Text.RegularExpressions.Regex.IsMatch(l, @"\+\d+ms"));
    }

    [Fact]
    public void Playing_stored_media_sends_the_list_and_the_mode_and_waits_for_each_reply()
    {
        var link = new WhiteLink();

        Assert.True(Build(link, new List<string>()).PlayStored(1));

        Assert.Equal(new[] { "hid 5D", "hid 51" }, link.Events);
        Assert.Equal(Report("EC 51 10 01 01"), link.HidWrites[1]);
    }

    // ---- the upload handshake ----

    [Fact]
    public void The_upload_runs_the_captured_handshake_with_one_event_wait_per_chunk_and_nothing_else_on_hid_in_between()
    {
        var link = new WhiteLink();
        var log = new List<string>();
        var gif = Gif(4096 * 2 + 100);
        var progress = new List<int>();

        var result = Build(link, log).Upload(gif, 1, 0, (sent, _) => progress.Add(sent), CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(
            new[] { "hid 7101", "hid F1", "hid D0", "hid 7201", "hid 7301", "hid 7F02", "chunk", "chunk", "chunk", "hid 73FF", "hid 7101", "hid F1" },
            link.Events);
        Assert.Equal(Report("EC 7F 02 " + BitConverter.ToString(BitConverter.GetBytes(gif.Length)[..3]).Replace("-", " ")), link.HidWrites[5]);
        Assert.Equal(new[] { 4096, 4096, 100 }, link.ChunkSizes);
        Assert.Equal(0, link.Pauses);
        Assert.Equal(new[] { 1, 2, 3 }, progress);
        Assert.Contains(log, l => l.Contains("free space 32320 KB -> 32220 KB"));
        Assert.Contains(log, l => l.Contains("file end (EC 73 FF) replied at +"));
        Assert.Contains(log, l => l.Contains("commit event (EE 13 00 FF) seen at +"));
    }

    [Fact]
    public void A_slot_that_is_not_ready_ends_the_file_operation_and_sends_no_size_and_no_data()
    {
        var link = new WhiteLink { SlotNotReady = true };
        var log = new List<string>();

        var result = Build(link, log).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("not ready", result.Message);
        Assert.False(result.Erased);
        Assert.Equal(new[] { "hid 7101", "hid F1", "hid D0", "hid 7201", "hid 7301", "hid 73FF" }, link.Events);
        Assert.Contains(log, l => l.Contains("EE 13 10 01") && l.Contains("last reports"));
        Assert.Contains(log, l => l.Contains("last reports") && System.Text.RegularExpressions.Regex.IsMatch(l, @"\+\d+ms <- EE131001"));
        Assert.Contains(log, l => l.Contains("file end (EC 73 FF) reply="));
    }

    [Fact]
    public void Re_uploading_while_the_target_slot_plays_moves_the_screen_to_the_built_in_animation_before_the_erase()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 } };

        var result = Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(new[] { "hid 7101", "hid F1", "hid D0", "hid 5D", "hid 51", "hid D0", "hid 7201", "hid 7301", "hid 7F02", "chunk", "chunk", "hid 73FF", "hid 7101", "hid F1" }, link.Events);
        Assert.Equal(Report("EC 51 14 00"), link.HidWrites[4]);
        Assert.Equal(new[] { 1 }, link.ErasedSlots);
    }

    [Fact]
    public void A_mode_that_cannot_be_read_is_not_assumed_safe_and_no_select_is_sent_when_the_switch_cannot_be_confirmed()
    {
        var link = new WhiteLink { AnswerMode = false, Mode = new byte[] { 0x10, 0x01, 0x01 } };

        var result = Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Erased);
        Assert.Contains("hid 51", link.Events);
        Assert.DoesNotContain("hid 72", link.Events.Select(e => e.Length > 6 ? e[..6] : e));
        Assert.Empty(link.ErasedSlots);
    }

    [Fact]
    public void A_failed_upload_after_an_unreadable_mode_says_the_mode_was_unknown()
    {
        var link = new WhiteLink { AnswerMode = false, FailChunk = true };
        var log = new List<string>();

        Assert.False(Build(link, log).Upload(Gif(5000), 1, 0, null, CancellationToken.None).Ok);

        Assert.Contains(log, l => l.Contains("mode before the upload was unknown"));
        Assert.DoesNotContain(log, l => l.Contains("0x00 cannot be restored"));
    }

    [Theory]
    [InlineData("EC 50 01 01 30 10 01 00 01")]
    [InlineData("EC 50 00 01 31 10 01 00 01")]
    public void A_mode_reply_with_a_nonzero_status_or_another_layout_is_not_parsed(string hex) =>
        Assert.False(RyujinWhiteProtocol.TryParseDisplayMode(Report(hex), out _, out _, out _));

    [Fact]
    public void A_failed_upload_that_erased_the_playing_slot_leaves_the_built_in_animation_and_says_so()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, FailChunk = true };
        var log = new List<string>();
        var display = Build(link, log);

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True(result.Erased);
        Assert.Equal(new byte[] { 0x14, 0x00, 0x00 }, link.Mode);
        Assert.True(display.LeftBuiltIn);
        Assert.Contains(log, l => l.Contains("was erased by the failed upload"));
    }

    [Fact]
    public void A_failed_upload_before_the_erase_puts_the_previous_media_back()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, RefuseSelect = true };
        var display = Build(link, new List<string>());

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Erased);
        Assert.Equal(new[] { "hid 7101", "hid F1", "hid D0", "hid 5D", "hid 51", "hid D0", "hid 7201", "hid 5D", "hid 51" }, link.Events);
        Assert.Equal(new byte[] { 0x10, 0x01, 0x01 }, link.Mode);
        Assert.False(display.LeftBuiltIn);
        Assert.Empty(link.ErasedSlots);
    }

    [Fact]
    public void A_service_stop_ends_a_reply_wait_at_once_and_replays_nothing()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, RefuseSelect = true };
        var log = new List<string>();
        var display = new RyujinWhiteDisplay(link, log.Add, log.Add)
        {
            ReplyTimeoutMs = 3_000,
            AbortCheck = () => link.Events.Contains("hid 7201") ? RyujinUploadAbort.Cancelled : RyujinUploadAbort.None,
            ElapsedMs = () => link.ClockMs,
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.True(clock.ElapsedMilliseconds < 1_000);
        Assert.False(result.Ok);
        Assert.Equal(RyujinUploadAbort.Cancelled, result.Abort);
        Assert.Equal(RyujinUploader.AbortedMessage, result.Message);
        Assert.Equal("hid 7201", link.Events[^1]);
        Assert.DoesNotContain(log, l => l.Contains("failed step"));
    }

    [Fact]
    public void A_service_stop_ends_the_slot_leave_polls_before_anything_is_erased()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, PollsUntilApplied = 10000, ClockTickPerModeRead = 5, IdleReadsAdvanceClock = true };
        var display = Build(link, new List<string>(), () => link.ModeReads >= 3 ? RyujinUploadAbort.Cancelled : RyujinUploadAbort.None);

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.Equal(RyujinUploadAbort.Cancelled, result.Abort);
        Assert.Equal(3, link.ModeReads);
        Assert.Empty(link.ErasedSlots);
        Assert.DoesNotContain("hid 7201", link.Events);
    }

    [Fact]
    public void A_failed_upload_after_a_slideshow_was_playing_says_it_cannot_be_restored()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x1F, 0x00, 0x00 }, FailChunk = true };
        var log = new List<string>();
        var display = Build(link, log);

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains(log, l => l.Contains("cannot be restored"));
        Assert.True(display.LeftBuiltIn);
    }

    [Fact]
    public void A_slot_that_is_not_on_screen_is_erased_without_touching_the_screen_and_no_other_slot_is_erased()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x00 } };

        Assert.True(Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None).Ok);

        Assert.DoesNotContain("hid 51", link.Events);
        Assert.Equal(new byte[] { 0x10, 0x01, 0x00 }, link.Mode);
        Assert.Equal(new[] { 1 }, link.ErasedSlots);
    }

    [Fact]
    public void A_switch_the_mode_read_does_not_confirm_sends_no_select_and_puts_the_previous_media_back()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, IgnoreModeChange = true };
        var display = Build(link, new List<string>());

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Erased);
        Assert.Equal(new[] { "hid 7101", "hid F1", "hid D0", "hid 5D", "hid 51", "hid D0", "hid D0", "hid 5D", "hid 51" }, link.Events);
        Assert.Empty(link.ErasedSlots);
    }

    [Fact]
    public void A_refused_erase_after_a_confirmed_switch_is_not_an_erase_and_the_previous_slot_plays_again()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, SlotNotReady = true };
        var display = Build(link, new List<string>());

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Erased);
        Assert.False(display.Erased);
        Assert.Equal(new[] { "hid 7101", "hid F1", "hid D0", "hid 5D", "hid 51", "hid D0", "hid 7201", "hid 7301", "hid 73FF", "hid 5D", "hid 51" }, link.Events);
        Assert.Equal(new byte[] { 0x10, 0x01, 0x01 }, link.Mode);
        Assert.False(display.LeftBuiltIn);
    }

    [Fact]
    public void A_restore_the_cooler_does_not_answer_leaves_the_built_in_animation_flagged()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, SlotNotReady = true, PlayListReplies = 1 };
        var display = Build(link, new List<string>());

        Assert.False(display.Upload(Gif(5000), 1, 0, null, CancellationToken.None).Ok);

        Assert.True(display.LeftBuiltIn);
    }

    [Fact]
    public void An_erase_status_other_than_the_known_refusal_still_counts_as_erased()
    {
        var link = new WhiteLink { ErasePolicyStatus = "EE 13 20 01" };

        var result = Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True(result.Erased);
    }

    [Fact]
    public void A_switch_whose_second_command_fails_still_restores_the_previous_media()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, PlayListReplies = 1, SilentModeSet = true };
        var display = Build(link, new List<string>());

        Assert.False(display.Upload(Gif(5000), 1, 0, null, CancellationToken.None).Ok);

        Assert.DoesNotContain("hid 72", link.Events.Select(e => e.Length > 6 ? e[..6] : e));
        Assert.True(link.Events.Count(e => e == "hid 5D") >= 2);
        Assert.False(display.Erased);
        Assert.True(display.LeftBuiltIn);
    }

    [Fact]
    public void A_switch_whose_list_was_never_acknowledged_does_not_claim_the_screen_moved()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, PlayListReplies = 0 };
        var log = new List<string>();
        var display = Build(link, log);

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Erased);
        Assert.False(display.LeftBuiltIn);
        Assert.DoesNotContain(log, l => l.Contains("stays on the built-in animation"));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    public void A_switch_the_cooler_applies_after_some_polls_lets_the_upload_proceed_and_logs_the_latency(int pollsUntilApplied, int expectedPolls)
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, PollsUntilApplied = pollsUntilApplied, ClockTickPerModeRead = 300 };
        var log = new List<string>();

        var result = Build(link, log).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(expectedPolls, link.Events.Count(e => e == "hid D0") - 1);
        Assert.Contains(log, l => l.Contains($"left slot 1 after") && l.Contains($"{expectedPolls} polls"));
        Assert.Equal(new[] { 1 }, link.ErasedSlots);
    }

    [Fact]
    public void A_switch_never_applied_fails_at_the_deadline_with_nothing_erased_and_the_previous_media_back()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, PollsUntilApplied = 1000, ClockTickPerModeRead = 400 };
        var log = new List<string>();
        var display = Build(link, log);

        var result = display.Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Erased);
        Assert.Empty(link.ErasedSlots);
        Assert.Equal(5, link.Events.Count(e => e == "hid D0") - 1);
        Assert.DoesNotContain("hid 72", link.Events.Select(e => e.Length > 6 ? e[..6] : e));
        Assert.Contains(log, l => l.Contains("2000 ms after the switch"));
        Assert.Equal(new[] { "hid 5D", "hid 51" }, link.Events.TakeLast(2));
        Assert.Equal(2, link.Events.Count(e => e == "hid 5D"));
    }

    [Fact]
    public void Unreadable_replies_while_polling_are_polled_through_and_do_not_pass_the_deadline()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, UnreadableModeReads = 2, ClockTickPerModeRead = 300 };

        var result = Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(3, link.Events.Count(e => e == "hid D0") - 1);
    }

    [Fact]
    public void A_link_failure_while_polling_stops_after_the_first_poll_and_restores()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, FailModeWriteAfterSwitch = true };
        var log = new List<string>();

        var result = Build(link, log).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Erased);
        Assert.Equal(2, link.Events.Count(e => e == "hid D0"));
        Assert.Single(log, l => l.Contains("HID write of EC D0 failed"));
        Assert.DoesNotContain("hid 72", link.Events.Select(e => e.Length > 6 ? e[..6] : e));
        Assert.Equal(new[] { "hid 5D", "hid 51" }, link.Events.TakeLast(2));
    }

    [Fact]
    public void Polls_are_spaced_by_the_interval_through_a_blocking_read_and_the_deadline_still_holds()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, PollsUntilApplied = 10000, ClockTickPerModeRead = 5, IdleReadsAdvanceClock = true };

        var result = Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(RyujinWhiteDisplay.SlotLeaveTimeoutMs / RyujinWhiteDisplay.SlotLeavePollIntervalMs, link.Events.Count(e => e == "hid D0") - 1);
        Assert.All(link.IdleReadTimeouts.Where(t => t > 0).Take(10), t => Assert.Equal(RyujinWhiteDisplay.SlotLeavePollIntervalMs - 5, t));
        Assert.InRange(link.ClockMs, RyujinWhiteDisplay.SlotLeaveTimeoutMs, RyujinWhiteDisplay.SlotLeaveTimeoutMs + 100);
    }

    [Fact]
    public void A_stray_report_during_the_wait_does_not_cut_the_poll_interval_short()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, PollsUntilApplied = 10000, ClockTickPerModeRead = 5, IdleReadsAdvanceClock = true, StrayReports = 20 };

        Assert.False(Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None).Ok);

        Assert.Equal(RyujinWhiteDisplay.SlotLeaveTimeoutMs / RyujinWhiteDisplay.SlotLeavePollIntervalMs, link.Events.Count(e => e == "hid D0") - 1);
    }

    [Fact]
    public void A_link_failure_does_not_silence_a_later_mode_read_on_the_same_instance()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 }, FailModeWriteAfterSwitch = true, FailOnlyFirstModeWrite = true };
        var log = new List<string>();
        var display = Build(link, log);
        Assert.False(display.Upload(Gif(5000), 1, 0, null, CancellationToken.None).Ok);

        link.AnswerMode = false;
        log.Clear();
        Assert.Null(display.ReadMode());

        Assert.Contains(log, l => l.Contains("got no EC 50 reply"));
    }

    [Fact]
    public void A_mode_reply_the_parser_rejects_is_logged_as_rejected_with_its_bytes()
    {
        var link = new WhiteLink { RawModeReply = "EC 50 01 01 30 10 01 00 01" };
        var log = new List<string>();

        Assert.Null(Build(link, log).ReadMode());

        Assert.Contains(log, l => l.Contains("rejected") && l.Contains("EC50010130"));
        Assert.DoesNotContain(log, l => l.Contains("got no EC 50 reply"));
    }

    [Fact]
    public void After_a_switching_upload_a_failed_play_leaves_the_built_in_mode_and_is_not_replayed()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x01 } };
        var display = Build(link, new List<string>());
        Assert.True(display.Upload(Gif(5000), 1, 0, null, CancellationToken.None).Ok);

        Assert.True(RyujinCoolingWorker.ScreenOnBuiltInAfterFailedPlay(true, display));
        Assert.False(RyujinCoolingWorker.ScreenOnBuiltInAfterFailedPlay(false, display));
        Assert.True(RyujinCoolingWorker.ShouldPlayStored(true, RyujinCoolingWorker.ModeDefault, "", "stored:1:x"));
        Assert.False(RyujinCoolingWorker.ShouldPlayStored(false, RyujinCoolingWorker.ModeDefault, "stored:1:x", "stored:1:x"));
        Assert.False(RyujinCoolingWorker.ShouldPlayStored(false, RyujinCoolingWorker.ModeImage, "", "stored:1:x"));
    }

    [Fact]
    public void An_upload_that_never_left_the_slot_on_screen_does_not_report_the_built_in_mode()
    {
        var link = new WhiteLink { Mode = new byte[] { 0x10, 0x01, 0x00 } };
        var display = Build(link, new List<string>());
        Assert.True(display.Upload(Gif(5000), 1, 0, null, CancellationToken.None).Ok);

        Assert.False(RyujinCoolingWorker.ScreenOnBuiltInAfterFailedPlay(true, display));
    }

    [Fact]
    public void A_missing_chunk_event_fails_the_upload_at_that_chunk_without_a_retry_and_closes_the_file_operation()
    {
        var link = new WhiteLink { SilentChunks = true };
        var log = new List<string>();

        var result = Build(link, log).Upload(Gif(4096 * 3), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("no EE 14", result.Message);
        Assert.Single(link.ChunkSizes);
        Assert.Equal("hid 73FF", link.Events[^1]);
    }

    [Fact]
    public void A_failed_bulk_write_names_the_chunk_and_the_os_error_and_closes_the_file_operation()
    {
        var link = new WhiteLink { FailChunk = true, LastBulkError = 995 };
        var log = new List<string>();

        var result = Build(link, log).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("bulk write failed at chunk 0 (Win32 error 995)", result.Message);
        Assert.Equal("hid 73FF", link.Events[^1]);
    }

    [Fact]
    public void An_upload_whose_free_space_did_not_drop_is_not_reported_as_stored()
    {
        var link = new WhiteLink { FreeAfter = 32320 };

        var result = Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("did not drop", result.Message);
    }

    [Fact]
    public void A_file_that_fits_only_by_replacing_the_one_nexus_stored_is_accepted()
    {
        // The file is larger than the free space, but the slot's own file, which the erase frees, makes room.
        var link = new WhiteLink { FreeBefore = 100, FreeAfter = 50 };

        var result = Build(link, new List<string>()).Upload(Gif(200 * 1024), 1, 150, null, CancellationToken.None);

        Assert.True(result.Ok, result.Message);
    }

    [Fact]
    public void A_file_that_does_not_fit_is_refused_before_anything_is_erased()
    {
        // The slot holds a file of unknown size (not Nexus's), so only the free space counts.
        var link = new WhiteLink { FreeBefore = 100 };

        var result = Build(link, new List<string>()).Upload(Gif(200 * 1024), 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Erased);
        Assert.Equal(new[] { "hid 7101", "hid F1" }, link.Events);
    }

    [Fact]
    public void An_upload_whose_free_space_did_not_drop_by_the_new_file_fails_even_when_the_slot_held_one_of_ours()
    {
        // The free space after the commit is not below what it was plus the file the erase freed.
        var link = new WhiteLink { FreeBefore = 100, FreeAfter = 250 };

        var result = Build(link, new List<string>()).Upload(Gif(200 * 1024), 1, 150, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("did not drop", result.Message);
        Assert.True(result.Erased);
    }

    [Fact]
    public void A_file_beyond_the_24_bit_size_command_is_refused_before_any_command_is_sent()
    {
        var link = new WhiteLink();

        var result = Build(link, new List<string>()).Upload(new byte[RyujinWhiteProtocol.MaxFileBytes + 1], 1, 0, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Empty(link.Events);
    }

    [Fact]
    public void An_exception_after_the_begin_command_still_ends_the_file_operation()
    {
        var link = new WhiteLink { ThrowOnChunk = true };

        Assert.Throws<InvalidOperationException>(() => Build(link, new List<string>()).Upload(Gif(5000), 1, 0, null, CancellationToken.None));

        Assert.Equal("hid 73FF", link.Events[^1]);
    }

    [Fact]
    public void Turning_control_off_mid_upload_stops_before_the_next_chunk_and_closes_the_file_operation()
    {
        var link = new WhiteLink();
        var off = false;
        var display = Build(link, new List<string>(), () => off ? RyujinUploadAbort.ControlOff : RyujinUploadAbort.None);

        var result = display.Upload(Gif(4096 * 3), 1, 0, (sent, _) => off = sent == 1, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(RyujinUploadAbort.ControlOff, result.Abort);
        Assert.Single(link.ChunkSizes);
        Assert.Equal("hid 73FF", link.Events[^1]);
    }

    [Fact]
    public void The_real_link_writes_chunks_to_the_profile_pipe_and_reports_the_bulk_error()
    {
        var pipe = new RecordingPipe();
        var link = new RyujinHidBulkLink(new RyujinDeviceFake(), pipe, null, RyujinDisplayProfile.White.BulkWritePipe);

        Assert.True(link.WriteChunk(new byte[10]));
        pipe.Fail = true;
        Assert.False(link.WriteChunk(new byte[10]));

        Assert.Equal(new byte[] { 0x01, 0x01 }, pipe.Pipes);
        Assert.Equal(995, link.LastBulkError);
        Assert.False(new RyujinHidBulkLink(new RyujinDeviceFake(), null).WriteChunk(new byte[10]));
    }

    private sealed class RecordingPipe : IBulkUsbPipe
    {
        public List<byte> Pipes { get; } = new();
        public bool Fail { get; set; }
        public int LastWriteError => Fail ? 995 : 0;

        public bool Write(ReadOnlySpan<byte> data) => false;
        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => WriteCounted(pipeId, data) == data.Length;

        public int WriteCounted(byte pipeId, ReadOnlySpan<byte> data)
        {
            Pipes.Add(pipeId);
            return Fail ? -1 : data.Length;
        }

        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Dispose()
        {
        }
    }

    // ---- the worker, against a scripted White Edition ----

    private static RyujinDeviceFake ScriptedWhite(string status = Healthy)
    {
        var fake = new RyujinDeviceFake();
        var current = Report(status);
        fake.OnWrite = w =>
        {
            switch (w[1])
            {
                case 0xDC:
                    fake.QueueReply((byte[])current.Clone());
                    break;
                case 0x5C when w[2] == 0x01:
                    current = (byte[])w.Clone();
                    current[2] = 0;
                    fake.QueueReply(Report("EC 5C 00"));
                    break;
                case 0xD0:
                    fake.QueueReply(Report("EC 50 00 01 30 10 01 00 01"));
                    break;
                case 0x82:
                    var fw = Report("EC 02 00");
                    System.Text.Encoding.ASCII.GetBytes("AURJ2-S750-0108").CopyTo(fw, 3);
                    fake.QueueReply(fw);
                    break;
            }
        };
        return fake;
    }

    private static (RyujinCoolingWorker Worker, RyujinCoolingHub Hub, DeviceControlGate Gate, InMemoryConfigStore Store, CountingEnumerator Hid) BuildWorker(RyujinDeviceFake fake)
    {
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var hid = new CountingEnumerator(fake, 0x1ADA);
        var worker = new RyujinCoolingWorker(hid, hub, new RyujinCoolingProvider(hub), gate, new HardwarePresence(new UsbOf(0x1ADA)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);
        return (worker, hub, gate, store, hid);
    }

    [Fact]
    public async Task Connecting_reads_the_status_mode_and_firmware_and_changes_nothing_on_the_screen()
    {
        var fake = ScriptedWhite();
        var (worker, hub, _, store, _) = BuildWorker(fake);
        var firmware = "";
        int? readBack = null;
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Firmware.Length > 0, 10000));
            firmware = hub.Firmware;
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.ToArray().Any(w => w[1] == 0x9A), 10000));
            // The firmware is published before the on-screen brightness; the first poll comes after both.
            readBack = hub.ReadBackBrightness;
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        var cmds = fake.Writes.ToArray();
        Assert.Contains(cmds, w => w[1] == 0xDC);
        Assert.Contains(cmds, w => w[1] == 0xD0);
        Assert.Contains(cmds, w => w[1] == 0x82);
        Assert.Equal("AURJ2-S750-0108", firmware);
        // No mode change (51, 5D), no layout or sensor text (5E, 5F, 11), no status write, and no reset.
        Assert.DoesNotContain(cmds, w => w[1] is 0x51 or 0x5D or 0x5E or 0x5F or 0x11);
        Assert.DoesNotContain(cmds, w => w[1] == 0x5C);
        Assert.Single(cmds, w => w[1] == 0xD0);
        // The state shows the screen's own brightness; the setting is left as the user had it.
        Assert.Equal(100, readBack);
        Assert.Equal(RyujinMonitorProtocol.DefaultBrightness, store.Load().Devices.RyujinDisplay.Brightness);
    }

    [Fact]
    public async Task A_brightness_change_on_a_white_edition_writes_the_read_status_back_with_only_the_brightness_changed()
    {
        var fake = ScriptedWhite();
        var (worker, hub, _, store, _) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Firmware.Length > 0, 10000));
            store.Update(s => s.Devices.RyujinDisplay.Brightness = 55);
            hub.NoteBrightnessRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.ToArray().Any(w => w[1] == 0x5C), 10000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        var write = Assert.Single(fake.Writes.ToArray(), w => w[1] == 0x5C);
        Assert.Equal(Report("EC 5C 01 00 37 00 00 37 14 00 00 00 1E 14 00 00"), write);
    }

    [Fact]
    public async Task A_picked_gif_uploads_through_the_white_handshake_then_plays_its_slot()
    {
        var fake = ScriptedWhite();
        var link = new BulkReplyingFake(fake);
        var gif = Gif(4096 + 10);
        var file = Path.Combine(Path.GetTempPath(), "ryujin-white-" + Guid.NewGuid().ToString("N") + ".gif");
        File.WriteAllBytes(file, gif);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(gif));
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Devices.RyujinDisplay.ScreenMode = "image";
            s.Devices.RyujinDisplay.MediaSha = sha;
            s.Devices.RyujinDisplay.MediaPid = 0x1ADA;
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new CountingEnumerator(fake, 0x1ADA), hub, new RyujinCoolingProvider(hub), gate, new HardwarePresence(new UsbOf(0x1ADA)), store, new StubSensorProvider(), link)
        {
            MediaFile = () => file,
        };
        gate.SetEnabled("asus-ryujin-extreme", true);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => store.Load().Devices.RyujinDisplay.UploadedSha == sha, 20000));
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.ToArray().Any(w => w[1] == 0x51), 10000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            File.Delete(file);
            hub.Detach();
        }

        Assert.Equal((byte)0x01, link.Opened!.RequestedWritePipe);
        Assert.Equal((byte)0x81, link.Opened.RequestedReadPipe);
        Assert.Equal(new[] { 4096, 10 }, link.Opened.Chunks);
        Assert.Equal(Report("EC 51 10 01 01"), fake.Writes.ToArray().Last(w => w[1] == 0x51));
        var kept = store.Load().Devices.RyujinDisplay;
        Assert.Equal(((long)gif.Length, 0x1ADA, 0x1ADA), (kept.StoredBytes, kept.StoredPid, kept.ImageModePid));
        Assert.DoesNotContain(fake.Writes.ToArray(), w => w[1] == 0x5E || w[1] == 0x5F);
    }

    /// <summary>Gives the upload its bulk pipe and answers the white handshake on the HID fake.</summary>
    private sealed class BulkReplyingFake : IBulkUsbPipeFactory
    {
        public ChunkPipe? Opened { get; private set; }

        private readonly bool _failChunks;

        public BulkReplyingFake(RyujinDeviceFake hid, uint freeBefore = 32320, bool failChunks = false)
        {
            _failChunks = failChunks;
            var previous = hid.OnWrite;
            int diskReads = 0;
            hid.OnWrite = w =>
            {
                previous?.Invoke(w);
                switch (w[1])
                {
                    case 0x71:
                        hid.QueueReply(Report("EC 71 00"));
                        break;
                    case 0xF1:
                        var r = Report("EC 71 00 01");
                        BitConverter.GetBytes(32424u).CopyTo(r, 4);
                        BitConverter.GetBytes(diskReads++ == 0 ? freeBefore : freeBefore - 20).CopyTo(r, 8);
                        hid.QueueReply(r);
                        break;
                    case 0x72:
                        hid.QueueReply(Report("EC 72 00"));
                        break;
                    case 0x73:
                        hid.QueueReply(Report("EC 73 00"));
                        hid.QueueReply(Report(w[2] == 0x01 ? "EE 13 00 01" : "EE 13 00 FF"));
                        break;
                    case 0x7F:
                        hid.QueueReply(Report("EC 7F 00 00 10"));
                        break;
                    case 0x5D:
                    case 0x51:
                        hid.QueueReply(Report($"EC {w[1]:X2} 00"));
                        break;
                }
            };
            _hid = hid;
        }

        private readonly RyujinDeviceFake _hid;

        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId)
        {
            Opened = new ChunkPipe(_hid) { RequestedWritePipe = writePipeId, RequestedReadPipe = readPipeId, Fail = _failChunks };
            return Opened;
        }
    }

    private sealed class ChunkPipe : IBulkUsbPipe
    {
        private readonly RyujinDeviceFake _hid;

        public ChunkPipe(RyujinDeviceFake hid)
        {
            _hid = hid;
        }

        public byte RequestedWritePipe { get; init; }
        public byte RequestedReadPipe { get; init; }
        public List<int> Chunks { get; } = new();
        public bool Fail { get; init; }

        public bool Write(ReadOnlySpan<byte> data) => false;
        public bool Write(byte pipeId, ReadOnlySpan<byte> data) => WriteCounted(pipeId, data) == data.Length;

        public int WriteCounted(byte pipeId, ReadOnlySpan<byte> data)
        {
            Chunks.Add(data.Length);
            if (Fail)
            {
                return -1;
            }
            _hid.QueueReply(Report("EE 14 00 00 10"));
            return data.Length;
        }

        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task A_failed_brightness_write_is_not_retried_every_cycle()
    {
        var fake = ScriptedWhite();
        var prior = fake.OnWrite;
        // The cooler never takes the write: the ack and the status that follows are withheld.
        fake.OnWrite = w =>
        {
            if (w[1] == 0x5C && w[2] == 0x01)
            {
                return;
            }
            prior!(w);
        };
        var (worker, hub, _, store, _) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Firmware.Length > 0, 10000));
            store.Update(s => s.Devices.RyujinDisplay.Brightness = 55);
            hub.NoteBrightnessRequest();
            for (int i = 0; i < 4; i++)
            {
                hub.Wake.Release();
                await Task.Delay(300);
            }
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        Assert.Single(fake.Writes.ToArray(), w => w[1] == 0x5C && w[2] == 0x01);
    }

    private static async Task<List<byte[]>> RunWhiteSession(Action<Nexus.Service.Persistence.RyujinDisplaySettings> seed, Func<InMemoryConfigStore, bool>? until = null, string status = Healthy, Func<byte[][], bool>? untilWrites = null)
    {
        var fake = ScriptedWhite(status);
        var prior = fake.OnWrite;
        fake.OnWrite = w =>
        {
            prior!(w);
            if (w[1] is 0x5D or 0x51)
            {
                fake.QueueReply(Report($"EC {w[1]:X2} 00"));
            }
        };
        var (worker, hub, _, store, _) = BuildWorker(fake);
        store.Update(s => seed(s.Devices.RyujinDisplay));
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Firmware.Length > 0, 10000));
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.ToArray().Any(w => w[1] == 0x9A), 10000));
            if (until is not null)
            {
                Assert.True(SpinWait.SpinUntil(() => until(store), 10000));
            }
            if (untilWrites is not null)
            {
                Assert.True(SpinWait.SpinUntil(() => untilWrites(fake.Writes.ToArray()), 10000));
            }
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
        return fake.Writes.ToArray().ToList();
    }

    private static void StoredForThisCooler(Nexus.Service.Persistence.RyujinDisplaySettings d)
    {
        d.ScreenMode = "image";
        d.MediaSha = "AA";
        d.UploadedSha = "AA";
        d.MediaPid = 0x1ADA;
    }

    [Fact]
    public async Task Playing_the_stored_slot_also_makes_it_the_image_shown_while_the_pc_is_off()
    {
        var writes = await RunWhiteSession(StoredForThisCooler, untilWrites: w => w.Any(x => x[1] == 0x5C && x[2] == 0x01));

        Assert.Equal(Report("EC 5C 01 00 64 00 00 64 10 01 01 00 1E 10 01 01"), Assert.Single(writes, w => w[1] == 0x5C && w[2] == 0x01));
    }

    [Fact]
    public async Task A_standby_image_already_on_the_slot_is_not_written_again()
    {
        var writes = await RunWhiteSession(StoredForThisCooler, status: "EC 5C 00 00 64 00 00 64 10 01 01 00 1E 10 01 01",
            untilWrites: w => w.Count(x => x[1] == 0xDC) >= 2);

        Assert.DoesNotContain(writes, w => w[1] == 0x5C && w[2] == 0x01);
    }

    [Fact]
    public async Task A_dark_backlight_gets_no_standby_image_like_the_vendor_app()
    {
        var writes = await RunWhiteSession(StoredForThisCooler, status: "EC 5C 00 00 00 00 00 64 14 00 00 00 1E 14 00 00",
            untilWrites: w => w.Count(x => x[1] == 0xDC) >= 2);

        Assert.DoesNotContain(writes, w => w[1] == 0x5C && w[2] == 0x01);
    }

    [Fact]
    public async Task Going_back_to_the_built_in_animation_sets_it_as_the_standby_image_too()
    {
        var writes = await RunWhiteSession(d =>
        {
            d.ScreenMode = "default";
            d.ImageModePid = 0x1ADA;
        }, status: "EC 5C 00 00 64 00 00 64 10 01 01 00 1E 10 01 01", untilWrites: w => w.Any(x => x[1] == 0x5C && x[2] == 0x01));

        Assert.Equal(Report("EC 5C 01 00 64 00 00 64 14 00 00 00 1E 14 00 00"), Assert.Single(writes, w => w[1] == 0x5C && w[2] == 0x01));
    }

    [Fact]
    public async Task A_failed_pick_plays_the_earlier_file_the_slot_still_holds()
    {
        var writes = await RunWhiteSession(d =>
        {
            d.ScreenMode = "image";
            d.MediaSha = "BB";
            d.UploadFailedSha = "BB";
            d.UploadedSha = "AA";
            d.MediaPid = 0x1ADA;
            d.StoredPid = 0x1ADA;
            d.StoredFileSlot = 1;
            d.StoredBytes = 4096;
        }, store => store.Load().Devices.RyujinDisplay.ImageModePid == 0x1ADA);

        Assert.Equal(Report("EC 51 10 01 01"), Assert.Single(writes, w => w[1] == 0x51));
        Assert.DoesNotContain(writes, w => w[1] is 0x71 or 0x72 or 0x73);
    }

    [Fact]
    public async Task A_failed_pick_after_the_slot_was_erased_plays_nothing()
    {
        var writes = await RunWhiteSession(d =>
        {
            d.ScreenMode = "image";
            d.MediaSha = "BB";
            d.UploadFailedSha = "BB";
            d.MediaPid = 0x1ADA;
        });

        Assert.DoesNotContain(writes, w => w[1] is 0x51 or 0x5D or 0x71 or 0x72 or 0x73);
    }

    [Fact]
    public async Task A_cooler_on_usb_that_does_not_answer_is_flagged_not_responding()
    {
        var fake = new RyujinDeviceFake();
        var (worker, hub, _, _, _) = BuildWorker(fake);
        var handler = new RyujinExtremeHandler(hub, new HardwarePresence(new UsbOf(0x1ADA)));
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.NotResponding, 15000));
            Assert.Equal("not-responding", handler.GetWarning(Array.Empty<UsbDeviceEntry>()));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task A_cooler_that_stops_answering_with_no_sleep_is_flagged_not_responding()
    {
        var fake = ScriptedWhite();
        var (worker, hub, _, _, _) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && hub.Firmware.Length > 0, 10000));
            fake.WriteResult = false;
            Assert.True(SpinWait.SpinUntil(() => hub.NotResponding, 30000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task A_failure_that_follows_a_system_suspend_ends_the_session_without_the_warning()
    {
        var fake = ScriptedWhite();
        var (worker, hub, _, _, _) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && hub.Firmware.Length > 0, 10000));
            // The machine sleeps and wakes: the handle goes stale and the next exchange fails. The resume leaves the reopen inside its grace window, so the check below does not depend on when the reopen lands.
            // Failing first, so no keepalive can complete and move the session's snapshot past the suspend.
            fake.WriteResult = false;
            hub.OnSystemSuspending();
            hub.OnSystemResumed();
            // The normal tolerance would hold the session open past SessionLossMs and flag it before it ends.
            Assert.True(SpinWait.SpinUntil(() => !hub.IsConnected, 20000));
            Assert.False(hub.NotResponding);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task A_session_that_came_through_a_sleep_with_a_valid_handle_keeps_the_normal_tolerance_for_a_later_failure()
    {
        var fake = ScriptedWhite();
        var inner = fake.OnWrite!;
        fake.OnWrite = w =>
        {
            inner(w);
            if (w[1] == 0x99)
            {
                fake.QueueReply(Report("EC 19 00 00 00 1F 03 6A 0E 64 34 08"));
            }
        };
        var (worker, hub, _, _, _) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && hub.StatusFresh, 10000));
            hub.OnSystemSuspending();
            // Two more status requests go out after the sleep, so at least one keepalive has completed with an answered poll.
            int polls = fake.Writes.Count(x => x[1] == 0x99);
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.Count(x => x[1] == 0x99) >= polls + 2, 15000));
            fake.WriteResult = false;
            int writesBefore = fake.Writes.Count;
            // The fake records a write even when it fails, so a new write is a failing exchange that really ran.
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.Count > writesBefore, 15000));
            // A sleep-ended session closes at once on that failure; the normal tolerance keeps it open until SessionLossMs, so this window sits below it.
            Assert.False(SpinWait.SpinUntil(() => !hub.IsConnected, (int)(2 * RyujinCoolingProtocol.KeepaliveMs)));
            Assert.False(hub.NotResponding);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task A_poll_whose_reads_time_out_after_a_suspend_does_not_move_the_sleep_snapshot()
    {
        var fake = ScriptedWhite();
        var inner = fake.OnWrite!;
        bool answer = true;
        fake.OnWrite = w =>
        {
            inner(w);
            if (w[1] == 0x99 && Volatile.Read(ref answer))
            {
                fake.QueueReply(Report("EC 19 00 00 00 1F 03 6A 0E 64 34 08"));
            }
        };
        var (worker, hub, _, _, _) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.IsConnected && hub.StatusFresh, 10000));
            // The cooler stops answering status reads, and the machine sleeps; the earlier reply is still fresh by age.
            Volatile.Write(ref answer, false);
            hub.OnSystemSuspending();
            int statusRequests = fake.Writes.Count(x => x[1] == 0x99);
            int dutyRequests = fake.Writes.Count(x => x[1] == 0x9A);
            // The poll is over once its duty request follows the unanswered status request.
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.Count(x => x[1] == 0x99) > statusRequests && fake.Writes.Count(x => x[1] == 0x9A) > dutyRequests, 15000));
            Assert.True(hub.StatusFresh);
            Assert.True(hub.IsConnected);
            fake.WriteResult = false;
            // The snapshot still predates the suspend, so the failure ends the session at once; the wait sits below SessionLossMs, which the normal tolerance would need.
            Assert.True(SpinWait.SpinUntil(() => !hub.IsConnected, (int)(2 * RyujinCoolingProtocol.KeepaliveMs)));
            Assert.False(hub.NotResponding);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task An_unanswered_first_read_right_after_a_resume_is_not_flagged_until_the_grace_window_passes()
    {
        var fake = new RyujinDeviceFake();
        long offsetMs = 0;
        var (worker, hub, _, _, _) = BuildWorker(fake);
        hub.NowMs = () => Environment.TickCount64 + Interlocked.Read(ref offsetMs);
        hub.OnSystemResumed();
        try
        {
            await worker.StartAsync(CancellationToken.None);
            // Two failed session starts inside the window, and neither flags the cooler.
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.ToArray().Count(x => x[1] == 0xDC) >= 2, 20000));
            Assert.False(hub.NotResponding);
            Interlocked.Add(ref offsetMs, RyujinCoolingHub.ResumeGraceMs + 1000);
            Assert.True(SpinWait.SpinUntil(() => hub.NotResponding, 15000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public void The_resume_grace_window_opens_on_a_resume_and_closes_after_its_length()
    {
        long now = 1_000_000;
        var hub = new RyujinCoolingHub { NowMs = () => now };
        Assert.False(hub.InResumeGrace);
        Assert.Equal(0, hub.SuspendCount);
        hub.OnSystemSuspending();
        Assert.Equal(1, hub.SuspendCount);
        Assert.False(hub.InResumeGrace);
        hub.OnSystemResumed();
        Assert.True(hub.InResumeGrace);
        now += RyujinCoolingHub.ResumeGraceMs - 1;
        Assert.True(hub.InResumeGrace);
        now += 1;
        Assert.False(hub.InResumeGrace);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(2, 2, false)]
    [InlineData(0, 1, true)]
    [InlineData(2, 5, true)]
    public void A_session_counts_a_sleep_only_when_a_suspend_began_after_it_started(int atStart, int now, bool slept)
    {
        Assert.Equal(slept, RyujinCoolingWorker.SleptSince(atStart, now));
    }

    [Fact]
    public async Task Connecting_with_the_default_mode_and_no_image_set_by_nexus_sends_no_mode_change()
    {
        var writes = await RunWhiteSession(d => d.ScreenMode = "default");

        Assert.DoesNotContain(writes, w => w[1] is 0x51 or 0x5D);
    }

    [Fact]
    public async Task Connecting_after_nexus_set_the_image_mode_and_the_user_chose_default_puts_the_built_in_animation_back_once()
    {
        var writes = await RunWhiteSession(d =>
        {
            d.ScreenMode = "default";
            d.ImageModePid = 0x1ADA;
        }, store => store.Load().Devices.RyujinDisplay.ImageModePid == 0);

        Assert.Equal(Report("EC 51 14 00"), Assert.Single(writes, w => w[1] == 0x51));
    }

    [Fact]
    public async Task Connecting_with_a_file_stored_for_this_cooler_plays_its_slot()
    {
        var writes = await RunWhiteSession(d =>
        {
            d.ScreenMode = "image";
            d.MediaSha = "AA";
            d.UploadedSha = "AA";
            d.MediaPid = 0x1ADA;
        }, store => store.Load().Devices.RyujinDisplay.ImageModePid == 0x1ADA);

        Assert.Equal(Report("EC 51 10 01 01"), Assert.Single(writes, w => w[1] == 0x51));
    }

    [Fact]
    public async Task A_file_prepared_for_another_cooler_model_is_neither_uploaded_nor_played()
    {
        var writes = await RunWhiteSession(d =>
        {
            d.ScreenMode = "image";
            d.MediaSha = "AA";
            d.MediaPid = 0x1BCB;
        });

        Assert.DoesNotContain(writes, w => w[1] is 0x51 or 0x5D or 0x71 or 0x72 or 0x73);
        var state = DevicesRoutes.BuildRyujinDisplayState(new Nexus.Service.Persistence.RyujinDisplaySettings { ScreenMode = "image", MediaSha = "AA", MediaPid = 0x1BCB }, true, null, RyujinDisplayProfile.White, null, 0x1ADA);
        Assert.Equal(("failed", "wrongCooler"), (state.UploadState, state.UploadReason));
    }

    [Fact]
    public void A_held_status_stays_live_through_a_silent_transfer_and_gets_a_fresh_window_after_it()
    {
        long now = 0;
        var hub = new RyujinCoolingHub { NowMs = () => Interlocked.Read(ref now) };
        var fake = new RyujinDeviceFake();
        fake.QueueReply(Report("EC 19 00 00 00 1F 04 FA 05 22 66 03"));
        fake.QueueReply(Report("EC 1A 00 00 28 1E"));
        hub.Attach(fake, 0x1ADA);
        Assert.True(hub.Poll());
        Assert.True(hub.StatusFresh);

        hub.HoldStatus(true);
        Interlocked.Add(ref now, 10 * 60_000);
        Assert.True(hub.StatusFresh);

        // The reading keeps its real age: once released it is stale until a poll replaces it.
        hub.HoldStatus(false);
        Assert.False(hub.StatusFresh);
        fake.QueueReply(Report("EC 19 00 00 00 1F 04 FA 05 22 66 03"));
        fake.QueueReply(Report("EC 1A 00 00 28 1E"));
        Assert.True(hub.Poll());
        Assert.True(hub.StatusFresh);

        // A reading already stale when a hold is asked for is not held.
        Interlocked.Add(ref now, 10 * 60_000);
        hub.HoldStatus(true);
        Assert.False(hub.StatusFresh);
        hub.Detach();
    }

    [Fact]
    public void The_state_reports_the_brightness_the_screen_reported_and_the_setting_only_before_any_report()
    {
        var settings = new Nexus.Service.Persistence.RyujinDisplaySettings { Brightness = 70 };

        Assert.Equal(0, DevicesRoutes.BuildRyujinDisplayState(settings, true, null, RyujinDisplayProfile.White, 0).Brightness);
        Assert.Equal(70, DevicesRoutes.BuildRyujinDisplayState(settings, true, null, RyujinDisplayProfile.White).Brightness);
    }

    [Fact]
    public async Task A_screen_reporting_a_brightness_outside_the_range_is_not_shown_as_its_setting()
    {
        var fake = ScriptedWhite("EC 5C 00 00 00 00 00 00 14 00 00 00 1E 14 00 00");
        var (worker, hub, _, store, _) = BuildWorker(fake);
        int? readBack = 5;
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Firmware.Length > 0, 10000));
            readBack = hub.ReadBackBrightness;
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        Assert.Null(readBack);
        Assert.Equal(RyujinMonitorProtocol.DefaultBrightness, store.Load().Devices.RyujinDisplay.Brightness);
    }

    private static (RyujinCoolingWorker Worker, RyujinCoolingHub Hub, InMemoryConfigStore Store, string File) UploadSetup(RyujinDeviceFake fake, IBulkUsbPipeFactory bulk, Action<Nexus.Service.Persistence.RyujinDisplaySettings> seed, int fileBytes)
    {
        var gif = Gif(fileBytes);
        var file = Path.Combine(Path.GetTempPath(), "ryujin-white-" + Guid.NewGuid().ToString("N") + ".gif");
        File.WriteAllBytes(file, gif);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(gif));
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = "image";
            d.MediaSha = sha;
            d.MediaPid = 0x1ADA;
            seed(d);
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new CountingEnumerator(fake, 0x1ADA), hub, new RyujinCoolingProvider(hub), gate, new HardwarePresence(new UsbOf(0x1ADA)), store, new StubSensorProvider(), bulk)
        {
            MediaFile = () => file,
        };
        gate.SetEnabled("asus-ryujin-extreme", true);
        return (worker, hub, store, file);
    }

    [Fact]
    public async Task An_upload_that_fails_after_the_erase_forgets_the_file_Nexus_had_stored()
    {
        var fake = ScriptedWhite();
        var bulk = new BulkReplyingFake(fake, failChunks: true);
        var (worker, hub, store, file) = UploadSetup(fake, bulk, d =>
        {
            d.StoredBytes = 5000;
            d.StoredPid = 0x1ADA;
            d.StoredFileSlot = 1;
            d.UploadedSha = "OLD";
        }, 4096 + 10);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => store.Load().Devices.RyujinDisplay.UploadFailedSha.Length > 0, 20000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            File.Delete(file);
            hub.Detach();
        }

        var d = store.Load().Devices.RyujinDisplay;
        Assert.Equal((0L, 0, 0, ""), (d.StoredBytes, d.StoredPid, d.StoredFileSlot, d.UploadedSha));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task The_stored_file_only_counts_toward_free_space_for_the_slot_it_was_stored_in(int storedSlot, bool uploads)
    {
        var fake = ScriptedWhite();
        var bulk = new BulkReplyingFake(fake, freeBefore: 100);
        // The file is larger than the free space; the file Nexus stored would make room only if it were in this slot.
        var (worker, hub, store, file) = UploadSetup(fake, bulk, d =>
        {
            d.StoredBytes = 150 * 1024;
            d.StoredPid = 0x1ADA;
            d.StoredFileSlot = storedSlot;
        }, 200 * 1024);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.ToArray().Any(w => w[1] == 0x9A), 10000));
            Assert.True(SpinWait.SpinUntil(() => store.Load().Devices.RyujinDisplay.UploadFailedSha.Length > 0 || store.Load().Devices.RyujinDisplay.UploadedSha.Length > 0, 20000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            File.Delete(file);
            hub.Detach();
        }

        Assert.Equal(uploads, fake.Writes.ToArray().Any(w => w[1] == 0x73));
    }

    [Fact]
    public async Task A_play_that_failed_is_tried_again_after_the_mode_was_changed_successfully_in_between()
    {
        var fake = ScriptedWhite();
        var prior = fake.OnWrite;
        bool answer = false;
        fake.OnWrite = w =>
        {
            prior!(w);
            if (w[1] is 0x5D or 0x51 && answer)
            {
                fake.QueueReply(Report($"EC {w[1]:X2} 00"));
            }
        };
        var (worker, hub, _, store, _) = BuildWorker(fake);
        store.Update(s =>
        {
            var d = s.Devices.RyujinDisplay;
            d.ScreenMode = "image";
            d.MediaSha = "AA";
            d.UploadedSha = "AA";
            d.MediaPid = 0x1ADA;
            d.ImageModePid = 0x1ADA;
        });
        int Plays() => fake.Writes.ToArray().Count(w => w[1] == 0x5D && w[4] == 0x10);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            // The first play gets no reply and fails; it is not tried again by itself.
            Assert.True(SpinWait.SpinUntil(() => Plays() == 1, 10000));
            int cycles = worker.Cycles;
            for (int i = 0; i < 3; i++)
            {
                hub.Wake.Release();
            }
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cycles + 3, 10000));
            Assert.Equal(1, Plays());

            answer = true;
            store.Update(s => s.Devices.RyujinDisplay.ScreenMode = "default");
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => store.Load().Devices.RyujinDisplay.ImageModePid == 0, 15000));

            store.Update(s => s.Devices.RyujinDisplay.ScreenMode = "image");
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => Plays() == 2, 15000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }
    }

    [Fact]
    public async Task A_pick_made_before_pids_were_recorded_is_for_the_extreme_and_is_selected_at_connect_without_a_new_upload()
    {
        var fake = new RyujinDeviceFake();
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Devices.RyujinDisplay.ScreenMode = "image";
            s.Devices.RyujinDisplay.MediaSha = "AA";
            s.Devices.RyujinDisplay.UploadedSha = "AA";
        });
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var worker = new RyujinCoolingWorker(
            new CountingEnumerator(fake, 0x1BCB), hub, new RyujinCoolingProvider(hub), gate, new HardwarePresence(new UsbOf(0x1BCB)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => fake.Writes.ToArray().Any(w => w[1] == 0x51 && w[2] == 0x14 && w[3] == 0x01), 10000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        Assert.DoesNotContain(fake.Writes.ToArray(), w => w[1] is 0x71 or 0x72 or 0x73 or 0x7F);
    }

    [Fact]
    public void A_pick_is_refused_with_a_code_when_no_cooler_is_attached()
    {
        var hub = new RyujinCoolingHub();

        var refused = DevicesRoutes.RefuseMediaPick(hub);

        Assert.Equal(409, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(refused).StatusCode);
        hub.Attach(new RyujinDeviceFake(), 0x1ADA);
        Assert.Null(DevicesRoutes.RefuseMediaPick(hub));
        hub.Detach();
    }

    [Fact]
    public void A_model_swap_clears_the_upload_result_of_the_other_model()
    {
        var hub = new RyujinCoolingHub();
        hub.Attach(new RyujinDeviceFake(), 0x1BCB);
        hub.Upload = new RyujinUploadState("failed", 0, 0, "x");

        hub.Attach(new RyujinDeviceFake(), 0x1BCB);
        Assert.Equal("failed", hub.Upload.State);
        hub.Attach(new RyujinDeviceFake(), 0x1ADA);

        Assert.Equal("idle", hub.Upload.State);
        hub.Detach();
    }

    [Fact]
    public async Task A_second_request_after_a_failed_one_writes_again()
    {
        var fake = ScriptedWhite();
        var prior = fake.OnWrite;
        int attempts = 0;
        fake.OnWrite = w =>
        {
            if (w[1] == 0x5C && w[2] == 0x01 && Interlocked.Increment(ref attempts) == 1)
            {
                return;
            }
            prior!(w);
        };
        var (worker, hub, _, store, _) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Firmware.Length > 0, 10000));
            store.Update(s => s.Devices.RyujinDisplay.Brightness = 55);
            hub.NoteBrightnessRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref attempts) == 1, 10000));

            hub.NoteBrightnessRequest();
            hub.Wake.Release();
            Assert.True(SpinWait.SpinUntil(() => hub.ReadBackBrightness == 55, 10000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        Assert.Equal(2, fake.Writes.ToArray().Count(w => w[1] == 0x5C && w[2] == 0x01));
    }

    [Fact]
    public async Task A_request_for_the_brightness_the_screen_already_reports_writes_nothing()
    {
        var fake = ScriptedWhite();
        var (worker, hub, _, store, _) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hub.Firmware.Length > 0, 10000));
            store.Update(s => s.Devices.RyujinDisplay.Brightness = 100);
            hub.NoteBrightnessRequest();
            int cycles = worker.Cycles;
            for (int i = 0; i < 3; i++)
            {
                hub.Wake.Release();
            }
            Assert.True(SpinWait.SpinUntil(() => worker.Cycles >= cycles + 3, 10000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        Assert.DoesNotContain(fake.Writes.ToArray(), w => w[1] == 0x5C && w[2] == 0x01);
    }

    [Fact]
    public void A_brightness_request_made_while_no_cooler_is_attached_is_dropped_at_the_next_attach()
    {
        var hub = new RyujinCoolingHub();
        hub.NoteBrightnessRequest();

        hub.Attach(new RyujinDeviceFake(), 0x1ADA);

        Assert.False(hub.TakeBrightnessRequest());
        hub.NoteBrightnessRequest();
        Assert.True(hub.TakeBrightnessRequest());
        Assert.False(hub.TakeBrightnessRequest());
        hub.Detach();
    }

    private sealed class ThrowingBulkFactory : IBulkUsbPipeFactory
    {
        public IBulkUsbPipe? Open(int vendorId, int productId, byte writePipeId, byte readPipeId) => throw new InvalidOperationException("no pipe");
    }

    [Fact]
    public async Task An_exception_before_the_erase_keeps_the_record_of_the_stored_file()
    {
        var fake = ScriptedWhite();
        var (worker, hub, store, file) = UploadSetup(fake, new ThrowingBulkFactory(), d =>
        {
            d.StoredBytes = 5000;
            d.StoredPid = 0x1ADA;
            d.StoredFileSlot = 1;
            d.UploadedSha = "OLD";
        }, 4096 + 10);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => store.Load().Devices.RyujinDisplay.UploadFailedSha.Length > 0, 20000));
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            File.Delete(file);
            hub.Detach();
        }

        var d = store.Load().Devices.RyujinDisplay;
        Assert.Equal((5000L, 0x1ADA, 1, "OLD"), (d.StoredBytes, d.StoredPid, d.StoredFileSlot, d.UploadedSha));
        Assert.DoesNotContain(fake.Writes.ToArray(), w => w[1] == 0x73);
    }

    // ---- the connect loop ----

    [Fact]
    public async Task A_session_that_ends_on_its_first_exchange_waits_before_the_handle_is_opened_again()
    {
        // The handle opens, the cooler does not take a write: the case from the Armoury Crate start.
        var fake = new RyujinDeviceFake { WriteResult = false };
        var (worker, hub, _, _, hid) = BuildWorker(fake);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hid.Opens >= 1, 10000));
            await Task.Delay(1500);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        Assert.Equal(1, hid.Opens);
        Assert.False(hub.IsConnected);
        Assert.Empty(hub.Firmware);
    }

    [Fact]
    public async Task An_extreme_whose_startup_write_fails_also_waits_before_the_next_open()
    {
        var fake = new RyujinDeviceFake { WriteResult = false };
        var store = new InMemoryConfigStore();
        var gate = new DeviceControlGate(store);
        var hub = new RyujinCoolingHub();
        var hid = new CountingEnumerator(fake, 0x1BCB);
        var worker = new RyujinCoolingWorker(hid, hub, new RyujinCoolingProvider(hub), gate, new HardwarePresence(new UsbOf(0x1BCB)), store, new StubSensorProvider());
        gate.SetEnabled("asus-ryujin-extreme", true);
        try
        {
            await worker.StartAsync(CancellationToken.None);
            Assert.True(SpinWait.SpinUntil(() => hid.Opens >= 1, 10000));
            await Task.Delay(1500);
            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            hub.Detach();
        }

        Assert.Equal(1, hid.Opens);
    }

    // ---- routes and encoder ----

    [Fact]
    public void The_white_edition_takes_default_and_image_modes_and_no_rotation_or_sensor_settings()
    {
        var white = RyujinDisplayProfile.White;
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 50, ScreenMode = "image" }, white));
        Assert.Null(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "default" }, white));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "monitor" }, white));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Rotation = 90 }, white));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { SensorCount = 2 }, white));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { Brightness = 0 }, white));
        Assert.NotNull(DevicesRoutes.ValidateRyujinDisplay(new RyujinDisplayRequest { ScreenMode = "default" }));
    }

    [Fact]
    public void The_display_state_names_the_screen_and_reports_default_for_a_white_edition_not_playing_media()
    {
        var settings = new Nexus.Service.Persistence.RyujinDisplaySettings();

        var white = DevicesRoutes.BuildRyujinDisplayState(settings, true, null, RyujinDisplayProfile.White);
        var extreme = DevicesRoutes.BuildRyujinDisplayState(settings, true);

        Assert.Equal(("white", "default"), (white.Model, white.ScreenMode));
        Assert.Equal(("extreme", "monitor"), (extreme.Model, extreme.ScreenMode));
    }

    [Fact]
    public async Task The_gif_encoder_crops_a_source_to_a_320x240_gif89a()
    {
        if (Nexus.Service.Platform.FfmpegResolver.Path is not { } ffmpeg)
        {
            return;
        }
        var dir = Path.Combine(Path.GetTempPath(), "ryujin-gif-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var src = Path.Combine(dir, "in.gif");
            var psi = new System.Diagnostics.ProcessStartInfo(ffmpeg) { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in new[] { "-y", "-f", "lavfi", "-i", "testsrc=d=1:r=10:s=200x100", src })
            {
                psi.ArgumentList.Add(a);
            }
            using (var p = System.Diagnostics.Process.Start(psi)!)
            {
                await p.WaitForExitAsync();
            }

            var result = await RyujinGifEncoder.EncodeAsync(File.ReadAllBytes(src), ".gif", CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.True(RyujinGifEncoder.HasGif89aHeader(result.Media!));
            Assert.Equal(320, BitConverter.ToUInt16(result.Media!, 6));
            Assert.Equal(240, BitConverter.ToUInt16(result.Media!, 8));
            Assert.True(result.Media!.Length <= RyujinWhiteProtocol.MaxFileBytes);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class UsbOf : IUsbEnumerator
    {
        private readonly int _pid;

        public UsbOf(int pid)
        {
            _pid = pid;
        }

        public List<UsbDeviceEntry> Enumerate() => new() { new UsbDeviceEntry { VendorId = 0x0B05, ProductId = _pid } };
    }

    private sealed class CountingEnumerator : IHidEnumerator
    {
        private readonly IHidDevice _device;
        private readonly int _pid;

        public CountingEnumerator(IHidDevice device, int pid)
        {
            _device = device;
            _pid = pid;
        }

        public int Opens { get; private set; }

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => productId != _pid
            ? new List<HidDeviceInfo>()
            : new[] { new HidDeviceInfo { VendorId = vendorId, ProductId = productId, Path = "fake", InputReportByteLength = 65, OutputReportByteLength = 65 } };

        public IReadOnlyList<HidDeviceInfo> FindAll() => Find(0x0B05, _pid);

        public IHidDevice? Open(string path, bool forInput = false)
        {
            Opens++;
            return _device;
        }
    }
}
