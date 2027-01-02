using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.Corsair.Galleon;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Hyte.Np50;
using Xunit;

namespace Nexus.Service.Tests.Corsair;

/// <summary>Writer ticks, connection worker policy and the dial card on scripted HID layers; no hardware.</summary>
[Collection("ExperimentalUnlock")]
public class GalleonSdWriterAndWorkerTests
{
    private sealed class PaintEffect : IEffect
    {
        public string Name => "paint";
        public void RenderFrame(CanvasBuffer canvas, double tickMs) { }
        public void Dispose() { }
    }

    // The render loop may repaint the dial frame before a tick reads it; either result is lit, never black.
    private sealed class FillEffect : IEffect
    {
        public string Name => "fill";
        public void RenderFrame(CanvasBuffer canvas, double tickMs) => canvas.Fill(200, 0, 0);
        public void Dispose() { }
    }

    private sealed class ScriptedUsb : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Bus { get; } = new();
        public List<UsbDeviceEntry> Enumerate() => Bus;
    }

    private sealed class KeyboardDevice : IHidDevice
    {
        public List<byte[]> Writes { get; } = new();
        public int VendorId => GalleonSdProtocol.VendorId;
        public int ProductId => GalleonSdProtocol.ProductId;
        public string Path => "kb";
        public string? Serial => "KB1";
        public int UsagePage => GalleonSdProtocol.VendorUsagePage;
        public int Usage => 1;
        public bool Write(ReadOnlySpan<byte> report) { Writes.Add(report[1..].ToArray()); return true; }
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public bool SetFeature(ReadOnlySpan<byte> report) => true;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;
        public void Dispose() { }
    }

    private sealed class KeyboardHid : IHidEnumerator
    {
        public KeyboardDevice Device { get; } = new();
        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => FindAll();
        public IReadOnlyList<HidDeviceInfo> FindAll() => new[]
        {
            new HidDeviceInfo { VendorId = 0x1B1C, ProductId = 0x2B0C, Path = "kb", Serial = "KB1", UsagePage = GalleonSdProtocol.VendorUsagePage, OutputReportByteLength = 129, InputReportByteLength = 129 },
        };
        public IHidDevice? Open(string path, bool forInput = false) => Device;
    }

    private static IEnumerable<byte[]> Commands(KeyboardDevice d, byte cmd) => d.Writes.Where(w => w[3] == cmd);

    private static void Light(LightingEngine engine, GalleonSdLightingDeviceProvider provider)
    {
        var frames = provider.BuildFrames(0).ToArray();
        foreach (var f in frames)
        {
            for (var i = 0; i < f.LedCount; i++) f.SetLed(i, (byte)(i + 1), 0, 0);
            f.Publish();
        }
        engine.UpdateDevices(frames);
    }

    private sealed class KeyboardRig
    {
        public KeyboardHid Hid { get; } = new();
        public InMemoryConfigStore Store { get; } = new();
        public LightingEngine Engine { get; } = new();
        public GalleonSdHub Hub { get; }
        public GalleonSdLightingFrameWriter Writer { get; }

        /// <summary>Added to the real clock, so the debounce can be skipped while silent reads still time out.</summary>
        public long Offset { get; set; }

        public void Advance(double seconds) => Offset += (long)(seconds * System.Diagnostics.Stopwatch.Frequency);

        public KeyboardRig(FeatureGates? gates = null)
        {
            Hub = new GalleonSdHub(Hid, () => System.Diagnostics.Stopwatch.GetTimestamp() + Offset, matchOnLinux: true);
            Hub.Reconcile(true);
            var provider = new GalleonSdLightingDeviceProvider(Hub, Store, new Np50IdentifyTracker());
            Light(Engine, provider);
            Writer = new GalleonSdLightingFrameWriter(Engine, Hub, Store, new Np50IdentifyTracker(), gates);
        }
    }

    [Fact]
    public void Keyboard_writer_streams_while_an_effect_runs_then_hands_back_once_when_it_stops()
    {
        var rig = new KeyboardRig();
        rig.Engine.SetEffect(new PaintEffect());

        rig.Writer.Tick();
        Assert.Single(Commands(rig.Hid.Device, GalleonSdProtocol.CmdBlockFirst));
        Assert.Contains(Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet), w => w[6] == GalleonSdProtocol.ModeSoftware);

        rig.Engine.Stop();
        rig.Writer.Tick();
        rig.Writer.Tick();
        Assert.Equal(1, Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet).Count(w => w[6] == GalleonSdProtocol.ModeHardware));
        rig.Hub.Dispose();
    }

    [Fact]
    public void Keyboard_writer_saved_toggle_stops_frames_holds_hardware_mode_and_off_resumes_streaming()
    {
        var rig = new KeyboardRig();
        rig.Engine.SetEffect(new PaintEffect());
        var id = rig.Hub.Attached!.DeviceId;

        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string> { id });
        rig.Writer.Tick();
        rig.Writer.Tick();

        Assert.DoesNotContain(rig.Hid.Device.Writes, w => w[3] is GalleonSdProtocol.CmdBlockFirst or GalleonSdProtocol.CmdBlockNext);
        Assert.DoesNotContain(Commands(rig.Hid.Device, GalleonSdProtocol.CmdStartTx), w => (w[5] | (w[6] << 8)) == GalleonSdProtocol.DirectResource);
        Assert.Equal(GalleonSdProtocol.ModeHardware, Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);

        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string>());
        rig.Writer.Tick();

        Assert.Single(Commands(rig.Hid.Device, GalleonSdProtocol.CmdBlockFirst));
        Assert.Equal(GalleonSdProtocol.ModeSoftware, Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
        rig.Hub.Dispose();
    }

    [Fact]
    public void Keyboard_writer_saved_with_no_effect_still_holds_hardware_mode()
    {
        var rig = new KeyboardRig();
        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string> { rig.Hub.Attached!.DeviceId });

        rig.Writer.Tick();

        Assert.Contains(Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet), w => w[6] == GalleonSdProtocol.ModeHardware);
        Assert.Empty(Commands(rig.Hid.Device, GalleonSdProtocol.CmdBlockFirst));
        rig.Hub.Dispose();
    }

    [Fact]
    public void Keyboard_cards_report_the_saved_to_keyboard_flag_from_settings_and_the_dials_do_not()
    {
        var rig = new KeyboardRig();
        var unit = rig.Hub.Attached!;
        var off = GalleonSdLightingDeviceProvider.BuildCards(unit, rig.Store.Load());
        Assert.All(off, c => Assert.True(c.SaveToDeviceSupported));
        Assert.All(off, c => Assert.False(c.SavedToDevice));

        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string> { unit.DeviceId });
        var on = GalleonSdLightingDeviceProvider.BuildCards(unit, rig.Store.Load());
        Assert.All(on, c => Assert.True(c.SavedToDevice));

        Assert.True(GalleonSdLightingDeviceProvider.IsKeyboardId(unit.DeviceId));
        Assert.False(GalleonSdLightingDeviceProvider.IsKeyboardId(GalleonSdProtocol.DialsDeviceIdPrefix + "X"));
        Assert.False(GalleonSdLightingDeviceProvider.IsKeyboardId("openrgb-s-1"));
        rig.Hub.Dispose();
    }

    [Fact]
    public void A_blocked_keyboard_still_reports_the_toggle_on_and_carries_the_reason_separately()
    {
        var rig = new KeyboardRig();
        var unit = rig.Hub.Attached!;
        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string> { unit.DeviceId });

        var blocked = GalleonSdLightingDeviceProvider.BuildCards(unit, rig.Store.Load(), GalleonSdHub.SavedBlockedForeignHost);
        Assert.All(blocked, c => Assert.True(c.SavedToDevice));
        Assert.All(blocked, c => Assert.Equal(GalleonSdHub.SavedBlockedForeignHost, c.SavedToDeviceReason));

        var clear = GalleonSdLightingDeviceProvider.BuildCards(unit, rig.Store.Load());
        Assert.All(clear, c => Assert.True(c.SavedToDevice));
        Assert.All(clear, c => Assert.Null(c.SavedToDeviceReason));

        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string>());
        var off = GalleonSdLightingDeviceProvider.BuildCards(unit, rig.Store.Load(), GalleonSdHub.SavedBlockedForeignHost);
        Assert.All(off, c => Assert.False(c.SavedToDevice));
        Assert.All(off, c => Assert.Null(c.SavedToDeviceReason));
        rig.Hub.Dispose();
    }

    [Fact]
    public void Keyboard_writer_with_no_effect_never_touches_the_board()
    {
        var rig = new KeyboardRig();
        rig.Writer.Tick();
        Assert.Empty(Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet));
        Assert.Empty(Commands(rig.Hid.Device, GalleonSdProtocol.CmdBlockFirst));
        rig.Hub.Dispose();
    }

    [Fact]
    public void Keyboard_writer_hands_back_when_every_zone_is_uncontrolled()
    {
        var rig = new KeyboardRig();
        rig.Engine.SetEffect(new PaintEffect());
        rig.Writer.Tick();

        rig.Store.Update(s => s.Devices.UncontrolledLightingDevices = new List<string> { rig.Hub.Attached!.DeviceId + GalleonSdLightingDeviceProvider.LedsSuffix });
        rig.Writer.Tick();

        Assert.Equal(GalleonSdProtocol.ModeHardware, Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
        rig.Hub.Dispose();
    }

    [Fact]
    public void The_animated_reason_streams_live_with_saving_still_on()
    {
        var rig = new KeyboardRig();
        rig.Engine.SetEffect(new PaintEffect());
        rig.Store.Update(s => s.Devices.SaveToDeviceLightingDevices = new List<string> { rig.Hub.Attached!.DeviceId });
        rig.Writer.Tick();
        for (var i = 0; i < 18; i++)
        {
            rig.Hub.SetSavedToDevice(true, Enumerable.Repeat(new RgbColor((byte)(i % 2 * 255), 0, 0), GalleonSdProtocol.LedCount).ToArray());
            rig.Advance(1);
        }
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);

        Assert.Empty(Commands(rig.Hid.Device, GalleonSdProtocol.CmdBlockFirst));

        rig.Writer.Tick();

        Assert.NotEmpty(Commands(rig.Hid.Device, GalleonSdProtocol.CmdBlockFirst));
        Assert.Equal(GalleonSdProtocol.ModeSoftware, Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
        Assert.Equal(GalleonSdHub.SavedBlockedAnimated, rig.Hub.SavedBlockedReason);
        Assert.Contains(rig.Hub.Attached!.DeviceId, rig.Store.Load().Devices.SaveToDeviceLightingDevices);
        rig.Hub.Dispose();
    }

    [Fact]
    public async Task Keyboard_writer_stop_hands_the_board_back()
    {
        var rig = new KeyboardRig();
        rig.Engine.SetEffect(new PaintEffect());
        rig.Writer.Tick();

        await rig.Writer.StopAsync(default);

        Assert.Equal(GalleonSdProtocol.ModeHardware, Commands(rig.Hid.Device, GalleonSdProtocol.CmdSet).Last()[6]);
        rig.Hub.Dispose();
    }

    private sealed class DialsRig
    {
        public FakeLampArrayHid Hid { get; } = new();
        public InMemoryConfigStore Store { get; } = new();
        public LightingEngine Engine { get; } = new();
        public GalleonSdDialsHub Hub { get; }
        public GalleonSdLightingDeviceProvider Provider { get; }
        public GalleonSdDialsFrameWriter Writer { get; }

        /// <summary>Hub clock in Stopwatch ticks; null follows the real Stopwatch.</summary>
        public long? Stamp { get; set; }

        public DialsRig()
        {
            Hub = new GalleonSdDialsHub(Hid, () => Stamp ?? System.Diagnostics.Stopwatch.GetTimestamp());
            Hub.Reconcile(true);
            Provider = new GalleonSdLightingDeviceProvider(new GalleonSdHub(new KeyboardHid()), Store, new Np50IdentifyTracker(), Hub);
            Light(Engine, Provider);
            Writer = new GalleonSdDialsFrameWriter(Engine, Hub, Store, new Np50IdentifyTracker(), ring: Ring);
        }

        public GalleonRingLighting Ring { get; } = new();
    }

    [Fact]
    public void Dials_writer_streams_while_an_effect_runs_and_restores_autonomous_mode_when_it_stops()
    {
        var rig = new DialsRig();
        rig.Hid.Device.Sets.Clear();
        rig.Engine.SetEffect(new PaintEffect());

        rig.Writer.Tick();
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, rig.Hid.Device.Sets[0]);
        Assert.Contains(rig.Hid.Device.Sets, s => s[0] == FakeLampArrayDevice.Multi || s[0] == FakeLampArrayDevice.Range);

        rig.Engine.Stop();
        rig.Writer.Tick();
        rig.Writer.Tick();
        Assert.Equal(1, rig.Hid.Device.Sets.Count(s => s[0] == FakeLampArrayDevice.Ctrl && s[1] == 1));
    }

    [Fact]
    public async Task Dials_writer_hands_back_when_uncontrolled_and_on_stop()
    {
        var rig = new DialsRig();
        rig.Engine.SetEffect(new PaintEffect());
        rig.Writer.Tick();

        rig.Store.Update(s => s.Devices.UncontrolledLightingDevices = new List<string> { rig.Hub.Attached!.DeviceId + GalleonSdLightingDeviceProvider.LedsSuffix });
        rig.Writer.Tick();
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 1 }, rig.Hid.Device.Sets[^1]);

        rig.Store.Update(s => s.Devices.UncontrolledLightingDevices = new List<string>());
        rig.Writer.Tick();
        await rig.Writer.StopAsync(default);
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 1 }, rig.Hid.Device.Sets[^1]);
    }

    [Fact]
    public void Dial_card_is_its_own_zone_with_the_lamp_count_and_positions_from_the_device()
    {
        var rig = new DialsRig();

        var cards = rig.Provider.GetAll().Devices;

        var card = Assert.Single(cards);
        Assert.StartsWith(GalleonSdProtocol.DialsDeviceIdPrefix, card.Id);
        Assert.Equal(4, card.LedCount);
        Assert.Equal(GalleonSdProtocol.HandlerId, card.ControlHandlerId);
        var structure = Assert.Single(rig.Provider.GetStructures());
        Assert.Equal(new[] { 0f, 1f / 3, 2f / 3, 1f }, structure.Segments[0].DefaultU!, new FloatComparer());
    }

    private sealed class FloatComparer : IEqualityComparer<float>
    {
        public bool Equals(float a, float b) => Math.Abs(a - b) < 1e-4f;
        public int GetHashCode(float v) => 0;
    }

    private sealed class WorkerRig
    {
        public ScriptedUsb Usb { get; } = new();
        public FakeLampArrayHid Hid { get; } = new();
        public InMemoryConfigStore Store { get; } = new();
        public GalleonSdDialsHub Hub { get; }
        public GalleonSdLightingDeviceProvider Provider { get; }
        public int Changes { get; private set; }
        public long Now { get; set; } = 1_000_000;
        public GalleonSdConnectionWorker Worker { get; }

        public WorkerRig()
        {
            DeviceControlPolicy.ExperimentalUnlocked = true;
            Store.Update(s => s.Devices.NexusControlEnabled = new List<string> { GalleonSdProtocol.HandlerId });
            Hub = new GalleonSdDialsHub(Hid);
            Provider = new GalleonSdLightingDeviceProvider(new GalleonSdHub(new KeyboardHid()), Store, new Np50IdentifyTracker(), Hub);
            Provider.DevicesChanged += () => Changes++;
            Worker = new GalleonSdConnectionWorker(Hub, new HardwarePresence(Usb), new DeviceControlGate(Store), Provider, () => Now, GalleonSdProtocol.StreamDeckProductId, "streamdeck", Ring);
        }

        public GalleonRingLighting Ring { get; } = new();

        public void Plug() => Usb.Bus.Add(new UsbDeviceEntry { VendorId = 0x1B1C, ProductId = GalleonSdProtocol.StreamDeckProductId });
    }

    [Fact]
    public void Worker_ignores_the_keyboard_product_and_opens_the_dials_when_the_stream_deck_half_is_present()
    {
        var rig = new WorkerRig();
        rig.Usb.Bus.Add(new UsbDeviceEntry { VendorId = 0x1B1C, ProductId = GalleonSdProtocol.ProductId });
        rig.Worker.Tick();
        Assert.False(rig.Hub.IsConnected);

        rig.Plug();
        rig.Worker.Tick();
        rig.Worker.Tick();
        Assert.True(rig.Hub.IsConnected);
        Assert.Equal(1, rig.Changes);
    }

    [Fact]
    public void Worker_closes_the_dials_when_the_gate_turns_off_and_reopens_when_it_returns()
    {
        var rig = new WorkerRig();
        rig.Plug();
        rig.Worker.Tick();
        Assert.True(rig.Hub.IsConnected);

        rig.Store.Update(s => s.Devices.NexusControlDisabled = new List<string> { GalleonSdProtocol.HandlerId });
        rig.Worker.Tick();
        Assert.False(rig.Hub.IsConnected);
        Assert.Equal(2, rig.Changes);

        rig.Store.Update(s => s.Devices.NexusControlDisabled = new List<string>());
        rig.Worker.Tick();
        Assert.True(rig.Hub.IsConnected);
    }

    [Fact]
    public void Worker_retries_a_failed_open_on_a_backoff_not_every_tick()
    {
        var rig = new WorkerRig();
        rig.Hid.RefuseOpen = true;
        rig.Plug();
        rig.Worker.Tick();
        rig.Worker.Tick();
        Assert.Equal(0, rig.Hid.Opens);

        rig.Hid.RefuseOpen = false;
        rig.Worker.Tick();
        Assert.False(rig.Hub.IsConnected);

        rig.Now += GalleonSdConnectionWorker.OpenRetryMs + 1;
        rig.Worker.Tick();
        Assert.True(rig.Hub.IsConnected);
    }

    [Fact]
    public void Dials_stand_down_while_the_nexus_stream_deck_driver_is_on_and_resume_when_it_is_off()
    {
        var rig = new WorkerRig();
        rig.Plug();
        rig.Worker.Tick();
        Assert.True(rig.Hub.IsConnected);
        rig.Hub.WriteFrame(Enumerable.Repeat(new RgbColor(5, 5, 5), 4).ToArray());
        rig.Hid.Device.Sets.Clear();

        rig.Store.Update(s => s.Devices.NexusControlEnabled = new List<string> { GalleonSdProtocol.HandlerId, "streamdeck" });
        rig.Worker.Tick();

        Assert.False(rig.Hub.IsConnected);
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 1 }, Assert.Single(rig.Hid.Device.Sets));
        Assert.True(rig.Hid.Device.Disposed);
        rig.Worker.Tick();
        Assert.False(rig.Hub.IsConnected);

        rig.Store.Update(s => s.Devices.NexusControlEnabled = new List<string> { GalleonSdProtocol.HandlerId });
        rig.Worker.Tick();
        Assert.True(rig.Hub.IsConnected);
    }

    [Fact]
    public void The_elgato_app_running_does_not_stand_the_dials_down_while_nexus_stream_deck_is_off()
    {
        var rig = new WorkerRig();
        rig.Store.Update(s => s.Devices.NexusControlDisabled = new List<string> { "streamdeck" });
        rig.Plug();
        rig.Worker.Tick();
        Assert.True(rig.Hub.IsConnected);
    }

    private static int ColorSends(FakeLampArrayDevice device) =>
        device.Sets.Count(s => s[0] == FakeLampArrayDevice.Multi || s[0] == FakeLampArrayDevice.Range);

    [Theory]
    [InlineData(GalleonRingLighting.Lighting, true)]
    [InlineData(GalleonRingLighting.Off, true)]
    [InlineData(GalleonRingLighting.Adjusting, true)]
    [InlineData(null, false)]
    public void Dials_open_under_the_nexus_stream_deck_driver_only_when_the_galleon_ring_mode_wants_them(string? mode, bool open)
    {
        var rig = new WorkerRig();
        rig.Store.Update(s => s.Devices.NexusControlEnabled = new List<string> { GalleonSdProtocol.HandlerId, "streamdeck" });
        rig.Plug();
        rig.Ring.DeckMode = mode;

        rig.Worker.Tick();

        Assert.Equal(open, rig.Hub.IsConnected);
    }

    [Fact]
    public void Dials_stand_down_again_once_no_galleon_deck_is_open_under_the_driver()
    {
        var rig = new WorkerRig();
        rig.Store.Update(s => s.Devices.NexusControlEnabled = new List<string> { GalleonSdProtocol.HandlerId, "streamdeck" });
        rig.Plug();
        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Worker.Tick();
        Assert.True(rig.Hub.IsConnected);

        rig.Ring.DeckMode = null;
        rig.Worker.Tick();

        Assert.False(rig.Hub.IsConnected);
    }

    [Theory]
    [InlineData(GalleonRingLighting.Off)]
    [InlineData(GalleonRingLighting.Adjusting)]
    public void Dials_writer_in_off_and_adjusting_modes_holds_the_lamps_black_even_with_no_effect(string mode)
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = mode;
        rig.Hid.Device.Sets.Clear();

        rig.Writer.Tick();

        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, rig.Hid.Device.Sets[0]);
        Assert.Equal(1, ColorSends(rig.Hid.Device));
        Assert.False(rig.Ring.TryGetRingColor(0, 2, out _));
    }

    [Fact]
    public void Dials_writer_in_adjusting_mode_hands_the_lamps_to_the_firmware_while_a_meter_shows_and_retakes_them_black_after()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Adjusting;
        TickAfter(rig);
        var black = LastColorSend(rig.Hid.Device);
        rig.Hid.Device.Sets.Clear();

        rig.Ring.MeterShowing = true;
        rig.Ring.RequestResend();
        for (var i = 0; i < 5; i++) TickAfter(rig);
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 1 }, Assert.Single(rig.Hid.Device.Sets));
        rig.Hid.Device.Sets.Clear();

        rig.Ring.MeterShowing = false;
        TickAfter(rig);
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, rig.Hid.Device.Sets[0]);
        Assert.Equal(black, LastColorSend(rig.Hid.Device));
        Assert.Equal(1, ColorSends(rig.Hid.Device));
        Assert.False(rig.Ring.TakeResendRequest());
    }

    [Fact]
    public void Dials_writer_in_lighting_mode_hands_the_lamps_to_the_firmware_while_a_meter_shows_and_retakes_them_with_the_engine_frame_after()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Engine.SetEffect(new FillEffect());
        TickAfter(rig);
        rig.Hid.Device.Sets.Clear();

        rig.Ring.MeterShowing = true;
        rig.Ring.ClearColors();
        for (var i = 0; i < 5; i++) TickAfter(rig);
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 1 }, Assert.Single(rig.Hid.Device.Sets));
        Assert.True(rig.Ring.TryGetRingColor(0, 2, out _));
        rig.Hid.Device.Sets.Clear();

        rig.Ring.MeterShowing = false;
        TickAfter(rig);
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, rig.Hid.Device.Sets[0]);
        Assert.Equal(1, ColorSends(rig.Hid.Device));
        rig.Engine.Stop();
    }

    [Fact]
    public void Dials_writer_retakes_the_lamps_with_the_last_frame_after_a_meter_while_the_engine_has_none_for_the_dials()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Engine.SetEffect(new PaintEffect());
        TickAfter(rig);
        var sent = LastColorSend(rig.Hid.Device);

        rig.Ring.MeterShowing = true;
        TickAfter(rig);
        rig.Engine.UpdateDevices(Array.Empty<DeviceFrame>());
        rig.Hid.Device.Sets.Clear();
        rig.Ring.MeterShowing = false;
        TickAfter(rig);

        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, rig.Hid.Device.Sets[0]);
        Assert.Equal(sent, LastColorSend(rig.Hid.Device));
        Assert.Equal(1, ColorSends(rig.Hid.Device));
        rig.Engine.Stop();
    }

    [Theory]
    [InlineData(GalleonRingLighting.Off, false)]
    [InlineData(GalleonRingLighting.Adjusting, true)]
    [InlineData(GalleonRingLighting.Lighting, true)]
    public void Dials_writer_keeps_the_lamps_held_black_over_a_meter_in_off_mode_and_while_the_deck_sleeps(string mode, bool asleep)
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = mode;
        rig.Engine.SetEffect(new FillEffect());
        TickAfter(rig);
        rig.Hid.Device.Sets.Clear();

        rig.Ring.MeterShowing = true;
        rig.Ring.DeckAsleep = asleep;
        rig.Ring.RequestResend();
        TickAfter(rig);

        Assert.DoesNotContain(rig.Hid.Device.Sets, s => s[0] == FakeLampArrayDevice.Ctrl);
        Assert.Equal(1, ColorSends(rig.Hid.Device));
        Assert.False(rig.Ring.TryGetRingColor(0, 2, out _));
        rig.Engine.Stop();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dials_writer_keeps_the_last_frame_while_the_engine_has_none_for_the_dials_and_resends_it_on_request(bool otherDeviceOnly)
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Engine.SetEffect(new PaintEffect());
        rig.Stamp = 1_000_000_000;
        rig.Writer.Tick();
        var sent = rig.Hid.Device.Sets.Last(s => s[0] == FakeLampArrayDevice.Multi || s[0] == FakeLampArrayDevice.Range);

        if (otherDeviceOnly)
        {
            var other = new DeviceFrame(0, "some-other-device", 4);
            other.Publish();
            rig.Engine.UpdateDevices(new[] { other });
        }
        else
        {
            rig.Engine.UpdateDevices(Array.Empty<DeviceFrame>());
        }
        rig.Hid.Device.Sets.Clear();
        rig.Stamp += System.Diagnostics.Stopwatch.Frequency;
        rig.Writer.Tick();

        Assert.Empty(rig.Hid.Device.Sets);
        Assert.True(rig.Ring.TryGetRingColor(0, 2, out _));

        rig.Ring.RequestResend();
        rig.Stamp += System.Diagnostics.Stopwatch.Frequency;
        rig.Writer.Tick();
        Assert.Equal(sent, Assert.Single(rig.Hid.Device.Sets));
        rig.Engine.Stop();
    }

    private static byte[] LastColorSend(FakeLampArrayDevice device) =>
        device.Sets.Last(s => s[0] == FakeLampArrayDevice.Multi || s[0] == FakeLampArrayDevice.Range);

    private static void TickAfter(DialsRig rig, double seconds = 1)
    {
        rig.Stamp = (rig.Stamp ?? 1_000_000_000) + (long)(System.Diagnostics.Stopwatch.Frequency * seconds);
        rig.Writer.Tick();
    }

    [Fact]
    public void Dials_writer_leaving_a_black_hold_with_no_engine_frame_sends_no_black_and_hands_back()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Adjusting;
        TickAfter(rig);
        Assert.Equal(1, ColorSends(rig.Hid.Device));

        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Engine.SetEffect(new PaintEffect());
        rig.Engine.UpdateDevices(Array.Empty<DeviceFrame>());
        rig.Hid.Device.Sets.Clear();
        TickAfter(rig);
        TickAfter(rig, 11);

        Assert.Equal(0, ColorSends(rig.Hid.Device));
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 1 }, Assert.Single(rig.Hid.Device.Sets));
        rig.Engine.Stop();
    }

    [Fact]
    public void Dials_writer_leaving_a_black_hold_restores_the_last_engine_frame_not_black()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Engine.SetEffect(new FillEffect());
        TickAfter(rig);
        var engineFrame = LastColorSend(rig.Hid.Device);

        rig.Ring.DeckMode = GalleonRingLighting.Adjusting;
        TickAfter(rig);
        Assert.NotEqual(engineFrame, LastColorSend(rig.Hid.Device));

        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Engine.UpdateDevices(Array.Empty<DeviceFrame>());
        rig.Hid.Device.Sets.Clear();
        TickAfter(rig);
        TickAfter(rig, 11);

        Assert.All(rig.Hid.Device.Sets.Where(s => s[0] == FakeLampArrayDevice.Multi || s[0] == FakeLampArrayDevice.Range), s => Assert.Equal(engineFrame, s));
        Assert.Equal(2, ColorSends(rig.Hid.Device));
        rig.Engine.Stop();
    }

    [Theory]
    [InlineData("release")]
    [InlineData("unit-loss")]
    [InlineData("reopen")]
    public void Dials_writer_forgets_the_last_frame_on_release_unit_loss_and_reopen(string how)
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Engine.SetEffect(new PaintEffect());
        TickAfter(rig);
        Assert.Equal(1, ColorSends(rig.Hid.Device));

        switch (how)
        {
            case "release":
                rig.Engine.Stop();
                TickAfter(rig);
                rig.Engine.SetEffect(new PaintEffect());
                break;
            case "unit-loss":
                rig.Hub.Disconnect();
                TickAfter(rig);
                rig.Hub.Reconcile(true);
                break;
            default:
                rig.Hub.Disconnect();
                rig.Hub.Reconcile(true);
                break;
        }
        rig.Engine.UpdateDevices(Array.Empty<DeviceFrame>());
        rig.Hid.Device.Sets.Clear();
        rig.Ring.RequestResend();
        TickAfter(rig);
        TickAfter(rig, 11);

        Assert.Equal(0, ColorSends(rig.Hid.Device));
        Assert.DoesNotContain(rig.Hid.Device.Sets, s => s[0] == FakeLampArrayDevice.Ctrl && s[1] == 0);
        rig.Engine.Stop();
    }

    [Fact]
    public void Dials_writer_does_not_count_a_tick_whose_meter_flag_was_set_mid_tick()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Adjusting;
        rig.Hid.Device.OnSet = s =>
        {
            if (s[0] == FakeLampArrayDevice.Multi || s[0] == FakeLampArrayDevice.Range) rig.Ring.MeterShowing = true;
        };

        TickAfter(rig);
        Assert.True(rig.Ring.MeterShowing);
        Assert.Equal(0, rig.Ring.WriterTicksSawMeter);

        rig.Hid.Device.OnSet = null;
        TickAfter(rig);
        Assert.Equal(1, rig.Ring.WriterTicksSawMeter);
    }

    [Theory]
    [InlineData(GalleonRingLighting.Adjusting, false)]
    [InlineData(GalleonRingLighting.Off, false)]
    [InlineData(GalleonRingLighting.Lighting, true)]
    public void Dials_writer_never_takes_uncontrolled_dials_in_any_mode(string mode, bool asleep)
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = mode;
        rig.Ring.DeckAsleep = asleep;
        rig.Store.Update(s => s.Devices.UncontrolledLightingDevices = new List<string> { rig.Hub.Attached!.DeviceId + GalleonSdLightingDeviceProvider.LedsSuffix });
        rig.Hid.Device.Sets.Clear();

        rig.Writer.Tick();

        Assert.Equal(0, ColorSends(rig.Hid.Device));
        Assert.DoesNotContain(rig.Hid.Device.Sets, s => s[0] == FakeLampArrayDevice.Ctrl && s[1] == 0);
    }

    [Fact]
    public void Dials_writer_counts_only_ticks_that_began_with_a_meter_showing()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Adjusting;
        rig.Writer.Tick();
        Assert.Equal(0, rig.Ring.WriterTicksSawMeter);

        rig.Ring.MeterShowing = true;
        rig.Writer.Tick();
        Assert.Equal(1, rig.Ring.WriterTicksSawMeter);

        rig.Ring.MeterShowing = false;
        rig.Writer.Tick();
        Assert.Equal(1, rig.Ring.WriterTicksSawMeter);
    }

    [Fact]
    public void Dials_writer_holds_the_lamps_black_while_the_deck_sleeps_in_lighting_mode_and_hands_back_on_wake()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Ring.DeckAsleep = true;
        rig.Hid.Device.Sets.Clear();

        rig.Writer.Tick();
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 0 }, rig.Hid.Device.Sets[0]);
        Assert.Equal(1, ColorSends(rig.Hid.Device));

        rig.Ring.DeckAsleep = false;
        rig.Writer.Tick();
        Assert.Equal(new byte[] { FakeLampArrayDevice.Ctrl, 1 }, rig.Hid.Device.Sets[^1]);
    }

    [Fact]
    public void Dials_writer_clears_the_published_colors_when_lighting_is_off()
    {
        var rig = new DialsRig();
        rig.Ring.DeckMode = GalleonRingLighting.Lighting;
        rig.Ring.PublishColors(new[] { new RgbColor(9, 9, 9) });
        rig.Store.Update(s => s.Features.Lighting = false);
        var gated = new GalleonSdDialsFrameWriter(rig.Engine, rig.Hub, rig.Store, new Np50IdentifyTracker(), new FeatureGates(rig.Store), rig.Ring);
        gated.Tick();
        Assert.False(rig.Ring.TryGetRingColor(0, 2, out _));
    }

    [Fact]
    public void Dials_hub_resend_sends_an_unchanged_frame_again()
    {
        var rig = new DialsRig();
        var frame = Enumerable.Repeat(new RgbColor(5, 5, 5), rig.Hub.Attached!.LampCount).ToArray();
        rig.Stamp = 1_000_000_000;
        rig.Hub.WriteFrame(frame);
        rig.Hid.Device.Sets.Clear();
        rig.Stamp += System.Diagnostics.Stopwatch.Frequency;

        rig.Hub.WriteFrame(frame);
        Assert.Equal(0, ColorSends(rig.Hid.Device));

        rig.Hub.Resend();
        rig.Hub.WriteFrame(frame);
        Assert.Equal(1, ColorSends(rig.Hid.Device));
    }

    [Fact]
    public void Dials_writer_bumps_the_ring_epoch_on_open_close_and_release_and_clears_the_colors()
    {
        var rig = new DialsRig();
        var start = rig.Ring.Epoch;
        rig.Writer.Tick();
        Assert.Equal(start + 1, rig.Ring.Epoch);

        rig.Engine.SetEffect(new PaintEffect());
        rig.Writer.Tick();
        Assert.True(rig.Ring.TryGetRingColor(1, 2, out _));

        rig.Engine.Stop();
        rig.Writer.Tick();
        Assert.Equal(start + 2, rig.Ring.Epoch);
        Assert.False(rig.Ring.TryGetRingColor(1, 2, out _));

        rig.Hub.Disconnect();
        rig.Writer.Tick();
        Assert.Equal(start + 3, rig.Ring.Epoch);
    }
}
