using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Nexus.Service.Peripherals.Hyte.Np50;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Ibp;
using Xunit;

namespace Nexus.Service.Tests.Ibp;

/// <summary>
/// Hub mechanics on a scripted HID layer: collection selection by feature
/// length, the software-mode handshake before the first frame, the firmware
/// handback on release / gate-off, and the drop-after-N-failures rule.
/// </summary>
public class IbpPeripheralHubTests
{
    internal sealed class ScriptedHidDevice : IHidDevice, IHidFeatureCaps
    {
        public ScriptedHidDevice(HidDeviceInfo info, IReadOnlyList<HidValueCap>? outputCaps, IReadOnlyList<HidValueCap>? featureCaps = null)
        {
            Info = info;
            OutputCaps = outputCaps;
            FeatureCaps = featureCaps;
        }
        public HidDeviceInfo Info { get; }
        public IReadOnlyList<HidValueCap>? OutputCaps { get; }
        public IReadOnlyList<HidValueCap>? FeatureCaps { get; }
        public List<byte[]> Features { get; } = new();
        public List<byte[]> Writes { get; } = new();
        public bool FailSetFeature { get; set; }
        public bool Disposed { get; private set; }

        public int VendorId => Info.VendorId;
        public int ProductId => Info.ProductId;
        public string Path => Info.Path;
        public string? Serial => Info.Serial;
        public int UsagePage => Info.UsagePage;
        public int Usage => Info.Usage;

        public bool SetFeature(ReadOnlySpan<byte> report)
        {
            if (FailSetFeature) return false;
            Features.Add(report.ToArray());
            return true;
        }
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool Write(ReadOnlySpan<byte> report)
        {
            Writes.Add(report.ToArray());
            return true;
        }
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public IReadOnlyList<HidValueCap>? ReadFeatureValueCaps() => FeatureCaps;
        public IReadOnlyList<HidValueCap>? ReadOutputValueCaps() => OutputCaps;
        public void Dispose() => Disposed = true;
    }

    internal sealed class ScriptedEnumerator : IHidEnumerator
    {
        public List<HidDeviceInfo> Infos { get; } = new();
        public Dictionary<string, ScriptedHidDevice> Opened { get; } = new();
        public HashSet<string> RefuseOpen { get; } = new();
        public Dictionary<string, IReadOnlyList<HidValueCap>> OutputCaps { get; } = new();
        public Dictionary<string, IReadOnlyList<HidValueCap>> FeatureCaps { get; } = new();
        public int FindAllCalls { get; private set; }

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) =>
            Infos.Where(i => i.VendorId == vendorId && i.ProductId == productId).ToList();

        public IReadOnlyList<HidDeviceInfo> FindAll()
        {
            FindAllCalls++;
            return Infos.ToList();
        }

        public IHidDevice? Open(string path, bool forInput = false)
        {
            if (RefuseOpen.Contains(path)) return null;
            var info = Infos.First(i => i.Path == path);
            var dev = new ScriptedHidDevice(info, OutputCaps.TryGetValue(path, out var caps) ? caps : null,
                FeatureCaps.TryGetValue(path, out var fcaps) ? fcaps : null);
            Opened[path] = dev;
            return dev;
        }

        /// <summary>A composite unit: boot collection (no feature report) + the vendor collection.</summary>
        public void AddUnit(IbpPeripheralModel model, string serial)
        {
            Infos.Add(new HidDeviceInfo
            {
                VendorId = IbpPeripheralProtocol.VendorId, ProductId = model.ProductId,
                Path = $"{model.Id}-{serial}-boot", Serial = serial, UsagePage = 0x01, Usage = 0x06,
                InputReportByteLength = 9, FeatureReportByteLength = 0,
            });
            Infos.Add(new HidDeviceInfo
            {
                VendorId = IbpPeripheralProtocol.VendorId, ProductId = model.ProductId,
                Path = $"{model.Id}-{serial}-vendor", Serial = serial, UsagePage = 0xFF00, Usage = 0x01,
                FeatureReportByteLength = model.ReportLength,
            });
        }

        /// <summary>A unit whose vendor collection carries the model-length report as an output report.</summary>
        public void AddOutputUnit(IbpPeripheralModel model, string serial, int outputReportId)
        {
            var path = $"{model.Id}-{serial}-out";
            Infos.Add(new HidDeviceInfo
            {
                VendorId = IbpPeripheralProtocol.VendorId, ProductId = model.ProductId,
                Path = path, Serial = serial, UsagePage = 0xFF00, Usage = 0x02,
                OutputReportByteLength = model.ReportLength,
            });
            OutputCaps[path] = new[] { new HidValueCap(outputReportId, 0xFF00, 0x02, 0xFF00, 0x02, 8, model.ReportLength - 1) };
        }
    }

    /// <summary>A frame whose first LED carries <paramref name="seq"/>, so consecutive frames differ.</summary>
    private static RgbColor[] Changing(int ledCount, int seq)
    {
        var leds = new RgbColor[ledCount];
        leds[0] = new RgbColor((byte)seq, (byte)(seq >> 8), 1);
        return leds;
    }

    internal static readonly IReadOnlySet<IbpPeripheralModel> AllowAll = new HashSet<IbpPeripheralModel>(IbpPeripheralProtocol.Models);
    private static readonly IReadOnlySet<IbpPeripheralModel> MiceOnly =
        new HashSet<IbpPeripheralModel>(IbpPeripheralProtocol.Models.Where(m => m.Kind == IbpPeripheralKind.Mouse));

    [Fact]
    public void Linux_attaches_nothing_by_default_until_the_length_match_is_validated_there()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        using var hub = new IbpPeripheralHub(hid);

        Assert.Equal(!OperatingSystem.IsLinux(), hub.Reconcile(AllowAll));
        Assert.Equal(OperatingSystem.IsLinux() ? 0 : 1, hub.Attached.Count);
    }

    [Fact]
    public void Reconcile_opens_only_the_collection_whose_feature_length_matches()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        hid.AddUnit(IbpPeripheralProtocol.Km7Mouse, "MS1");
        // Keeb TKL on the same VID: not ours.
        hid.Infos.Add(new HidDeviceInfo { VendorId = 0x3402, ProductId = 0x0300, Path = "keeb", FeatureReportByteLength = 9 });
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);

        Assert.True(hub.Reconcile(AllowAll));
        Assert.Equal(2, hub.Attached.Count);
        Assert.True(hub.IsConnected);
        Assert.Equal(new[] { "km7-keyboard-KB1-vendor", "km7-mouse-MS1-vendor" }, hid.Opened.Keys.OrderBy(k => k));
        var kb = hub.Attached.Single(a => a.Model == IbpPeripheralProtocol.Km7Keyboard);
        Assert.Equal("ibp:km7-keyboard:KB1", kb.DeviceId);
        Assert.Equal("KB1", kb.Serial);

        // Steady state: nothing new, no change reported, handles kept.
        Assert.False(hub.Reconcile(AllowAll));
        Assert.Equal(2, hub.Attached.Count);
        // Lookups are per allowed model; a whole-bus walk would touch unrelated devices.
        Assert.Equal(0, hid.FindAllCalls);
    }

    [Fact]
    public void Reconcile_opens_one_slot_per_unit_when_two_collections_match()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        // A second collection on the same unit that happens to carry a 33-byte feature report.
        hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = 0x3402, ProductId = 0x0301, Path = "km7-keyboard-KB1-other", Serial = "KB1",
            UsagePage = 0xFF01, Usage = 0x02, FeatureReportByteLength = 33,
        });
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        Assert.Single(hub.Attached);
        Assert.Single(hid.Opened);
        Assert.False(hub.Reconcile(AllowAll));
        Assert.Single(hid.Opened);
    }

    [Fact]
    public void Reconcile_without_a_serial_derives_a_stable_id_from_the_path()
    {
        var hid = new ScriptedEnumerator();
        hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = 0x3402, ProductId = 0x0303, Path = @"\\?\hid#vid_3402&pid_0303&mi_01#8&abc#{guid}",
            FeatureReportByteLength = 520,
        });
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var id1 = hub.Attached.Single().DeviceId;
        Assert.StartsWith("ibp:mk9-keyboard:p-", id1);
        hub.Disconnect();
        hub.Reconcile(AllowAll);
        Assert.Equal(id1, hub.Attached.Single().DeviceId);
    }

    [Fact]
    public void Mek4_frames_are_capped_to_its_rate_and_other_models_are_not()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mek4Keyboard, "MK1");
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        long now = 1000;
        using var hub = new IbpPeripheralHub(hid, () => now, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var mek = hid.Opened["mek4-keyboard-MK1-vendor"];
        var km7 = hid.Opened["km7-keyboard-KB1-vendor"];
        var mekId = hub.Attached.Single(a => a.Model == IbpPeripheralProtocol.Mek4Keyboard).DeviceId;
        var km7Id = hub.Attached.Single(a => a.Model == IbpPeripheralProtocol.Km7Keyboard).DeviceId;
        var mekLeds = new RgbColor[IbpPeripheralProtocol.Mek4Keyboard.LedCount];
        var km7Leds = new RgbColor[24];
        var step = Stopwatch.Frequency / 30;

        for (var i = 0; i < 30; i++)
        {
            Assert.True(hub.WriteFrame(mekId, Changing(mekLeds.Length, i)));
            Assert.True(hub.WriteFrame(km7Id, km7Leds));
            now += step;
        }
        // Mek4 takes no software-mode report: one report per sent frame, every tick at its ceiling.
        Assert.Equal(IbpPeripheralProtocol.Mek4Keyboard.MaxFrameRateHz, mek.Features.Count);
        Assert.Equal(1 + 30 * 3, km7.Features.Count);
    }

    [Fact]
    public void Mek4_sent_frames_keep_a_minimum_gap_across_a_stall_and_jittery_ticks()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mek4Keyboard, "MK1");
        long now = 1000;
        using var hub = new IbpPeripheralHub(hid, () => now, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var mek = hid.Opened["mek4-keyboard-MK1-vendor"];
        var id = hub.Attached.Single().DeviceId;
        var leds = new RgbColor[IbpPeripheralProtocol.Mek4Keyboard.LedCount];
        var tick = Stopwatch.Frequency / 30;
        var minGap = Stopwatch.Frequency / IbpPeripheralProtocol.Mek4Keyboard.MaxFrameRateHz - Stopwatch.Frequency / 1000;
        var sentAt = new List<long>();
        var seq = 0;

        void Tick(long advance)
        {
            var before = mek.Features.Count;
            Assert.True(hub.WriteFrame(id, Changing(leds.Length, seq++)));
            if (mek.Features.Count != before) sentAt.Add(now);
            now += advance;
        }

        for (var i = 0; i < 30; i++) Tick(tick);
        Assert.Equal(IbpPeripheralProtocol.Mek4Keyboard.MaxFrameRateHz, sentAt.Count);

        now += Stopwatch.Frequency * 2; // a stall
        for (var i = 0; i < 300; i++) Tick(i % 2 == 0 ? Stopwatch.Frequency * 31 / 1000 : Stopwatch.Frequency * 47 / 1000);
        Assert.True(sentAt.Count > 60);
        for (var i = 1; i < sentAt.Count; i++)
        {
            Assert.True(sentAt[i] - sentAt[i - 1] >= minGap, $"gap {i} too short");
        }
    }

    [Fact]
    public void A_passed_cap_replaces_the_model_cap_and_applies_on_the_next_frame()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mek4Keyboard, "MK1");
        long now = 1000;
        using var hub = new IbpPeripheralHub(hid, () => now, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var mek = hid.Opened["mek4-keyboard-MK1-vendor"];
        var id = hub.Attached.Single().DeviceId;
        var leds = new RgbColor[IbpPeripheralProtocol.Mek4Keyboard.LedCount];
        var tick = Stopwatch.Frequency / 30;
        var seq = 0;

        int Run(int? cap, int ticks)
        {
            var before = mek.Features.Count;
            for (var i = 0; i < ticks; i++)
            {
                Assert.True(hub.WriteFrame(id, Changing(leds.Length, seq++), cap));
                now += tick;
            }
            return mek.Features.Count - before;
        }

        Assert.Equal(2, Run(1, 60));
        Assert.Equal(10, Run(5, 60));
        Assert.Equal(60, Run(null, 60));
        Assert.Equal(60, Run(0, 60));
    }

    [Fact]
    public void Mek4_skips_unchanged_frames_and_resends_after_release_resume_and_reconnect()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mek4Keyboard, "MK1");
        long now = 1000;
        using var hub = new IbpPeripheralHub(hid, () => now, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var mek = hid.Opened["mek4-keyboard-MK1-vendor"];
        var id = hub.Attached.Single().DeviceId;
        var n = IbpPeripheralProtocol.Mek4Keyboard.LedCount;
        var second = Stopwatch.Frequency;

        int Write(RgbColor[] leds)
        {
            var before = mek.Features.Count;
            Assert.True(hub.WriteFrame(id, leds));
            now += second;
            return mek.Features.Count - before;
        }

        Assert.Equal(1, Write(Changing(n, 1)));
        for (var i = 0; i < 20; i++) Assert.Equal(0, Write(Changing(n, 1)));
        Assert.Equal(1, Write(Changing(n, 2)));
        Assert.Equal(0, Write(Changing(n, 2)));

        hub.ReleaseToFirmware(id);
        Assert.Equal(1, Write(Changing(n, 2)));
        Assert.Equal(0, Write(Changing(n, 2)));

        hub.OnSystemResumed();
        Assert.Equal(1, Write(Changing(n, 2)));
        Assert.Equal(0, Write(Changing(n, 2)));

        // A changed frame inside the cap gap waits, then goes out once the gap passes although nothing changed since.
        Assert.Equal(1, Write(Changing(n, 3)));
        now -= second;
        Assert.Equal(0, Write(Changing(n, 4)));
        Assert.Equal(1, Write(Changing(n, 4)));

        hid.Opened.Clear();
        hub.Reconcile(new HashSet<IbpPeripheralModel>());
        hub.Reconcile(AllowAll);
        var reopened = hid.Opened["mek4-keyboard-MK1-vendor"];
        id = hub.Attached.Single().DeviceId;
        Assert.True(hub.WriteFrame(id, Changing(n, 4)));
        Assert.Single(reopened.Features);
    }

    [Fact]
    public void Other_models_still_resend_unchanged_frames()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mk9Keyboard, "MK1");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var dev = hid.Opened["mk9-keyboard-MK1-vendor"];
        var id = hub.Attached.Single().DeviceId;
        var leds = new RgbColor[IbpPeripheralProtocol.Mk9Keyboard.LedCount];
        for (var i = 0; i < 5; i++) Assert.True(hub.WriteFrame(id, leds));
        Assert.Equal(5, dev.Features.Count);
    }

    [Fact]
    public void First_frame_takes_the_leds_then_streams_every_report()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var id = hub.Attached.Single().DeviceId;
        var dev = hid.Opened["km7-keyboard-KB1-vendor"];

        var leds = new RgbColor[24];
        leds[0] = new RgbColor(10, 20, 30);
        Assert.True(hub.WriteFrame(id, leds));
        // software-mode report + 3 frame reports
        Assert.Equal(4, dev.Features.Count);
        Assert.Equal(new byte[] { 0x08, 0x09, 0xF9, 0x00 }, dev.Features[0].AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 0x08, 0x08, 0xF8, 0x01, 0, 0, 10, 20, 30 }, dev.Features[1].AsSpan(0, 9).ToArray());
        Assert.Equal(0x02, dev.Features[2][3]);
        Assert.Equal(0x03, dev.Features[3][3]);
        Assert.All(dev.Features, f => Assert.Equal(33, f.Length));

        // Second frame: no handshake again.
        Assert.True(hub.WriteFrame(id, leds));
        Assert.Equal(7, dev.Features.Count);

        // Unknown id is a clean false.
        Assert.False(hub.WriteFrame("ibp:km7-keyboard:NOPE", leds));
    }

    [Fact]
    public void Release_hands_back_to_firmware_once_and_the_next_frame_retakes()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Mouse, "MS1");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var id = hub.Attached.Single().DeviceId;
        var dev = hid.Opened["km7-mouse-MS1-vendor"];

        // Nothing to release before the host ever took the LEDs.
        hub.ReleaseToFirmware(id);
        hub.ReleaseAllToFirmware();
        Assert.Empty(dev.Features);

        hub.WriteFrame(id, new RgbColor[6]);
        Assert.Equal(2, dev.Features.Count);
        hub.ReleaseToFirmware(id);
        hub.ReleaseToFirmware(id);
        Assert.Equal(3, dev.Features.Count);
        Assert.Equal(new byte[] { 0x08, 0x2D, 0x01 }, dev.Features[2].AsSpan(0, 3).ToArray());

        hub.WriteFrame(id, new RgbColor[6]);
        Assert.Equal(new byte[] { 0x08, 0x2D, 0x00 }, dev.Features[3].AsSpan(0, 3).ToArray());
        Assert.Equal(5, dev.Features.Count);
    }

    [Fact]
    public void Mk9_has_no_handshake_so_release_sends_nothing()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mk9Keyboard, "MK1");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var id = hub.Attached.Single().DeviceId;
        var dev = hid.Opened["mk9-keyboard-MK1-vendor"];
        hub.WriteFrame(id, new RgbColor[103]);
        Assert.Single(dev.Features);
        Assert.Equal(520, dev.Features[0].Length);
        hub.ReleaseAllToFirmware();
        Assert.Single(dev.Features);
    }

    [Fact]
    public void Disallowed_units_are_released_and_closed_by_reconcile()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        hid.AddUnit(IbpPeripheralProtocol.Km7Mouse, "MS1");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var kbId = hub.Attached.Single(a => a.Model.Kind == IbpPeripheralKind.Keyboard).DeviceId;
        hub.WriteFrame(kbId, new RgbColor[24]);
        var kb = hid.Opened["km7-keyboard-KB1-vendor"];
        var before = hub.Version;

        // Keyboard gate off: keyboard handed back + closed, mouse untouched.
        Assert.True(hub.Reconcile(MiceOnly));
        Assert.Single(hub.Attached);
        Assert.Equal(IbpPeripheralKind.Mouse, hub.Attached[0].Model.Kind);
        Assert.True(kb.Disposed);
        Assert.Equal(new byte[] { 0x08, 0x09, 0xF9, 0x01 }, kb.Features[^1].AsSpan(0, 4).ToArray());
        Assert.NotEqual(before, hub.Version);
        Assert.False(hid.Opened["km7-mouse-MS1-vendor"].Disposed);

        // Gate back on: reopened on a fresh handle.
        Assert.True(hub.Reconcile(AllowAll));
        Assert.Equal(2, hub.Attached.Count);
    }

    [Fact]
    public void Five_consecutive_write_failures_drop_the_unit()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km10Mouse, "MS1");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var id = hub.Attached.Single().DeviceId;
        var dev = hid.Opened["km10-mouse-MS1-vendor"];
        dev.FailSetFeature = true;
        for (var i = 0; i < 4; i++)
        {
            Assert.False(hub.WriteFrame(id, new RgbColor[3]));
            Assert.True(hub.IsConnected);
        }
        Assert.False(hub.WriteFrame(id, new RgbColor[3]));
        Assert.False(hub.IsConnected);
        Assert.True(dev.Disposed);
        // One success in between resets the count.
        hub.Reconcile(AllowAll);
        var dev2 = hid.Opened["km10-mouse-MS1-vendor"];
        dev2.FailSetFeature = true;
        for (var i = 0; i < 4; i++) hub.WriteFrame(id, new RgbColor[3]);
        dev2.FailSetFeature = false;
        Assert.True(hub.WriteFrame(id, new RgbColor[3]));
        dev2.FailSetFeature = true;
        for (var i = 0; i < 4; i++) hub.WriteFrame(id, new RgbColor[3]);
        Assert.True(hub.IsConnected);
    }

    [Fact]
    public void Refused_open_is_retried_on_the_next_reconcile()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        hid.RefuseOpen.Add("km7-keyboard-KB1-vendor");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.False(hub.Reconcile(AllowAll));
        Assert.False(hub.IsConnected);
        hid.RefuseOpen.Clear();
        Assert.True(hub.Reconcile(AllowAll));
        Assert.True(hub.IsConnected);
    }

    [Fact]
    public void Dispose_hands_every_unit_back_and_closes_it()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Km7Keyboard, "KB1");
        hid.AddUnit(IbpPeripheralProtocol.Mek4Keyboard, "MEK1");
        var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        foreach (var a in hub.Attached) hub.WriteFrame(a.DeviceId, new RgbColor[a.Model.LedCount]);
        hub.Dispose();
        Assert.Empty(hub.Attached);
        var kb = hid.Opened["km7-keyboard-KB1-vendor"];
        var mek = hid.Opened["mek4-keyboard-MEK1-vendor"];
        Assert.True(kb.Disposed);
        Assert.True(mek.Disposed);
        Assert.Equal(new byte[] { 0x08, 0x09, 0xF9, 0x01 }, kb.Features[^1].AsSpan(0, 4).ToArray());
        Assert.Equal(new byte[] { 0x08, 0xF9, 0x01 }, mek.Features[^1].AsSpan(0, 3).ToArray());
        Assert.Equal(382, mek.Features[^1].Length);
        Assert.False(hub.Reconcile(AllowAll));
    }

    [Fact]
    public void Mk11_feature_collection_streams_seven_feature_reports_at_most_30_hz_and_only_on_change_between_keepalives()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11");
        long now = 1;
        using var hub = new IbpPeripheralHub(hid, () => now, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        var id = hub.Attached.Single().DeviceId;
        var dev = hid.Opened["mk11-keyboard-M11-vendor"];
        var leds = new RgbColor[IbpPeripheralProtocol.Mk11Keyboard.LedCount];

        Assert.True(hub.WriteFrame(id, leds));
        Assert.Equal(7, dev.Features.Count);
        Assert.All(dev.Features, f => Assert.Equal(64, f.Length));
        Assert.Equal(Enumerable.Range(0, 7).Select(i => (byte)i), dev.Features.Select(f => f[4]));
        Assert.Empty(dev.Writes);

        // Ticks half the cap's interval apart: a changed frame waits out the gap, then goes out.
        var n = IbpPeripheralProtocol.Mk11Keyboard.LedCount;
        Assert.Equal(30, IbpPeripheralProtocol.Mk11Keyboard.MaxFrameRateHz);
        now += Stopwatch.Frequency / 60;
        Assert.True(hub.WriteFrame(id, Changing(n, 1)));
        Assert.Equal(7, dev.Features.Count);
        now += Stopwatch.Frequency / 60;
        Assert.True(hub.WriteFrame(id, Changing(n, 1)));
        Assert.Equal(14, dev.Features.Count);

        // The same frame is not resent inside the keepalive interval; a handback resends it once.
        for (var i = 0; i < 5; i++)
        {
            now += Stopwatch.Frequency / 30;
            Assert.True(hub.WriteFrame(id, Changing(n, 1)));
        }
        Assert.Equal(14, dev.Features.Count);
        hub.ReleaseToFirmware(id);
        var afterRelease = dev.Features.Count;
        now += Stopwatch.Frequency;
        Assert.True(hub.WriteFrame(id, Changing(n, 1)));
        Assert.Equal(afterRelease + 7, dev.Features.Count);
    }

    [Fact]
    public void Mk11_resends_a_held_static_frame_every_keepalive_interval_well_inside_its_firmware_timeout()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11");
        long now = 1;
        using var hub = new IbpPeripheralHub(hid, () => now, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var id = hub.Attached.Single().DeviceId;
        var dev = hid.Opened["mk11-keyboard-M11-vendor"];
        var n = IbpPeripheralProtocol.Mk11Keyboard.LedCount;
        var tick = Stopwatch.Frequency / 30;
        var keepalive = IbpPeripheralProtocol.Mk11Keyboard.KeepaliveMs * Stopwatch.Frequency / 1000;
        Assert.Equal(250, IbpPeripheralProtocol.Mk11Keyboard.KeepaliveMs);

        Assert.True(hub.WriteFrame(id, Changing(n, 7)));
        var frame = dev.Features.Select(f => f.ToArray()).ToList();
        var writes = new List<long> { now };
        for (var i = 0; i < 300; i++)
        {
            now += tick;
            var before = dev.Features.Count;
            Assert.True(hub.WriteFrame(id, Changing(n, 7)));
            if (dev.Features.Count == before) continue;
            Assert.Equal(before + 7, dev.Features.Count);
            Assert.Equal(frame, dev.Features.Skip(before).ToList());
            writes.Add(now);
        }

        // A held static look at tick rate: a keepalive on the first tick past each interval.
        Assert.Equal(1 + 300 / 8, writes.Count);
        Assert.All(writes.Zip(writes.Skip(1), (a, b) => b - a), gap => Assert.InRange(gap, keepalive, keepalive + tick));
    }

    [Fact]
    public void Mk11_keepalive_resends_the_shown_frame_between_frames_of_a_low_cap_without_breaking_the_cap()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11");
        long now = 1;
        using var hub = new IbpPeripheralHub(hid, () => now, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var id = hub.Attached.Single().DeviceId;
        var dev = hid.Opened["mk11-keyboard-M11-vendor"];
        var n = IbpPeripheralProtocol.Mk11Keyboard.LedCount;
        var tick = Stopwatch.Frequency / 30;

        byte[] Encoded(int seq)
        {
            var buf = new byte[IbpPeripheralProtocol.Mk11Keyboard.FrameBytes];
            IbpPeripheralProtocol.EncodeFrame(IbpPeripheralProtocol.Mk11Keyboard, Changing(n, seq), buf);
            return buf;
        }

        // An animation changing every tick under a cap far below the keepalive rate.
        var sent = new List<(long At, int Seq)>();
        for (var i = 0; i <= 90; i++)
        {
            var before = dev.Features.Count;
            Assert.True(hub.WriteFrame(id, Changing(n, i), capHz: 1));
            if (dev.Features.Count != before)
            {
                var bytes = dev.Features.Skip(before).SelectMany(f => f).ToArray();
                var seq = Enumerable.Range(0, i + 1).Last(s => Encoded(s).AsSpan().SequenceEqual(bytes));
                sent.Add((now, seq));
            }
            now += tick;
        }

        var fresh = sent.Where((w, k) => k == 0 || w.Seq != sent[k - 1].Seq).ToList();
        Assert.Equal(new[] { 0, 30, 60, 90 }, fresh.Select(w => w.Seq));
        Assert.All(fresh.Zip(fresh.Skip(1), (a, b) => b.At - a.At), gap => Assert.True(gap >= Stopwatch.Frequency - Stopwatch.Frequency / 1000));
        // Between cap frames the unit never goes longer than the keepalive (plus a tick) without a write.
        var keepalive = IbpPeripheralProtocol.Mk11Keyboard.KeepaliveMs * Stopwatch.Frequency / 1000;
        Assert.All(sent.Zip(sent.Skip(1), (a, b) => b.At - a.At), gap => Assert.True(gap <= keepalive + tick));
        Assert.True(sent.Count > fresh.Count);
    }

    [Fact]
    public void Only_the_Mk11_has_a_keepalive_and_the_Mek4_writes_a_held_frame_once()
    {
        Assert.All(IbpPeripheralProtocol.Models.Where(m => m != IbpPeripheralProtocol.Mk11Keyboard), m => Assert.Equal(0, m.KeepaliveMs));

        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mek4Keyboard, "MK1");
        long now = 1;
        using var hub = new IbpPeripheralHub(hid, () => now, matchOnLinux: true);
        hub.Reconcile(AllowAll);
        var id = hub.Attached.Single().DeviceId;
        var mek = hid.Opened["mek4-keyboard-MK1-vendor"];
        var n = IbpPeripheralProtocol.Mek4Keyboard.LedCount;
        for (var i = 0; i < 300; i++)
        {
            Assert.True(hub.WriteFrame(id, Changing(n, 3)));
            now += Stopwatch.Frequency / 30;
        }
        Assert.Single(mek.Features);
    }

    [Fact]
    public void Mk11_output_collection_on_report_id_4_streams_through_interrupt_out()
    {
        var hid = new ScriptedEnumerator();
        hid.AddOutputUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11", outputReportId: 0x04);
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        var id = hub.Attached.Single().DeviceId;
        var dev = hid.Opened["mk11-keyboard-M11-out"];

        Assert.True(hub.WriteFrame(id, new RgbColor[IbpPeripheralProtocol.Mk11Keyboard.LedCount]));
        Assert.Empty(dev.Features);
        Assert.Equal(7, dev.Writes.Count);
        Assert.All(dev.Writes, w => Assert.Equal(new byte[] { 0x04, 0xB1 }, w.AsSpan(0, 2).ToArray()));
        hub.Dispose();
        Assert.Empty(dev.Features);
        Assert.Equal(7, dev.Writes.Count);
    }

    [Fact]
    public void Mk11_output_collection_without_report_id_4_is_closed_and_skipped()
    {
        var hid = new ScriptedEnumerator();
        hid.AddOutputUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11", outputReportId: 0x05);
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.False(hub.Reconcile(AllowAll));
        Assert.Empty(hub.Attached);
        Assert.True(hid.Opened["mk11-keyboard-M11-out"].Disposed);
    }

    [Fact]
    public void Mk11_feature_collection_wins_over_an_output_collection_on_the_same_unit()
    {
        var hid = new ScriptedEnumerator();
        hid.AddOutputUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11", outputReportId: 0x04);
        hid.AddUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        Assert.Single(hub.Attached);
        Assert.Equal(new[] { "mk11-keyboard-M11-vendor" }, hid.Opened.Keys);
    }

    [Fact]
    public void Sibling_models_never_match_an_output_report_collection()
    {
        var hid = new ScriptedEnumerator();
        foreach (var m in IbpPeripheralProtocol.Models.Where(m => m != IbpPeripheralProtocol.Mk11Keyboard))
            hid.AddOutputUnit(m, "X", outputReportId: 0x04);
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.False(hub.Reconcile(AllowAll));
        Assert.Empty(hid.Opened);
    }

    [Fact]
    public void Mk11_rejected_output_collection_leaves_the_unit_for_its_valid_one()
    {
        var hid = new ScriptedEnumerator();
        hid.AddOutputUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11", outputReportId: 0x05);
        hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = IbpPeripheralProtocol.VendorId, ProductId = 0x0306,
            Path = "mk11-keyboard-M11-out2", Serial = "M11", UsagePage = 0xFF00, Usage = 0x03,
            OutputReportByteLength = 64,
        });
        hid.OutputCaps["mk11-keyboard-M11-out2"] = new[] { new HidValueCap(0x04, 0xFF00, 0x03, 0xFF00, 0x03, 8, 63) };
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        Assert.Equal("mk11-keyboard-M11-out2", hub.Attached.Single().Path);
        Assert.True(hid.Opened["mk11-keyboard-M11-out"].Disposed);
    }

    [Fact]
    public void Mk11_output_collection_with_unreadable_caps_is_skipped()
    {
        var hid = new ScriptedEnumerator();
        hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = IbpPeripheralProtocol.VendorId, ProductId = 0x0306,
            Path = "mk11-nocaps", Serial = "M11", UsagePage = 0xFF00, Usage = 0x02,
            OutputReportByteLength = 64,
        });
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.False(hub.Reconcile(AllowAll));
        Assert.True(hid.Opened["mk11-nocaps"].Disposed);
    }

    [Fact]
    public void Mk11_feature_collection_without_report_id_4_yields_to_the_output_collection()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11");
        hid.FeatureCaps["mk11-keyboard-M11-vendor"] = new[] { new HidValueCap(0x06, 0xFF00, 0x01, 0xFF00, 0x01, 8, 63) };
        hid.AddOutputUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11", outputReportId: 0x04);
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        Assert.Equal("mk11-keyboard-M11-out", hub.Attached.Single().Path);
        Assert.True(hid.Opened["mk11-keyboard-M11-vendor"].Disposed);
    }

    [Fact]
    public void Mk11_feature_collection_with_report_id_4_in_its_caps_attaches()
    {
        var hid = new ScriptedEnumerator();
        hid.AddUnit(IbpPeripheralProtocol.Mk11Keyboard, "M11");
        hid.FeatureCaps["mk11-keyboard-M11-vendor"] = new[] { new HidValueCap(0x04, 0xFF00, 0x01, 0xFF00, 0x01, 8, 63) };
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        Assert.Equal("mk11-keyboard-M11-vendor", hub.Attached.Single().Path);
    }

    [Fact]
    public void Serial_less_mk11_with_feature_and_output_collections_attaches_once()
    {
        var hid = new ScriptedEnumerator();
        hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = IbpPeripheralProtocol.VendorId, ProductId = 0x0306,
            Path = "mk11-out", UsagePage = 0xFF00, Usage = 0x02, OutputReportByteLength = 64,
        });
        hid.OutputCaps["mk11-out"] = new[] { new HidValueCap(0x04, 0xFF00, 0x02, 0xFF00, 0x02, 8, 63) };
        hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = IbpPeripheralProtocol.VendorId, ProductId = 0x0306,
            Path = "mk11-feature", UsagePage = 0xFF00, Usage = 0x01, FeatureReportByteLength = 64,
        });
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        Assert.Equal("mk11-feature", hub.Attached.Single().Path);
        Assert.False(hid.Opened.ContainsKey("mk11-out"));
        Assert.False(hub.Reconcile(AllowAll));
        Assert.Single(hub.Attached);
    }

    [Fact]
    public void Serial_less_mk11_attached_on_its_output_collection_never_adds_its_feature_one_later()
    {
        var hid = new ScriptedEnumerator();
        hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = IbpPeripheralProtocol.VendorId, ProductId = 0x0306,
            Path = "mk11-out", UsagePage = 0xFF00, Usage = 0x02, OutputReportByteLength = 64,
        });
        hid.OutputCaps["mk11-out"] = new[] { new HidValueCap(0x04, 0xFF00, 0x02, 0xFF00, 0x02, 8, 63) };
        hid.Infos.Add(new HidDeviceInfo
        {
            VendorId = IbpPeripheralProtocol.VendorId, ProductId = 0x0306,
            Path = "mk11-feature", UsagePage = 0xFF00, Usage = 0x01, FeatureReportByteLength = 64,
        });
        hid.RefuseOpen.Add("mk11-feature");
        using var hub = new IbpPeripheralHub(hid, matchOnLinux: true);
        Assert.True(hub.Reconcile(AllowAll));
        Assert.Equal("mk11-out", hub.Attached.Single().Path);

        hid.RefuseOpen.Clear();
        Assert.False(hub.Reconcile(AllowAll));
        Assert.Equal("mk11-out", hub.Attached.Single().Path);
        Assert.False(hid.Opened.ContainsKey("mk11-feature"));
    }
}
