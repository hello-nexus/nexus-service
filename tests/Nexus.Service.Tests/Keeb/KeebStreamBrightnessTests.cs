using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.KeyReactive;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Hyte.Keeb;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Keeb;

/// <summary>
/// The keeb stream is global joined to the keeb's one shared level (the device page slider and every
/// zone card write it, once). The slider moves the level only; the knob moves global only; neither feeds the other, including across
/// a stream stop and start. Real writer, applier and hub over a fake device that stores the
/// settings brightness byte like the firmware does.
/// </summary>
public class KeebStreamBrightnessTests
{
    private sealed class FakeKeeb : IHidDevice
    {
        private readonly object _sync = new();
        private byte[] _lastFeature = Array.Empty<byte>();
        private readonly Queue<byte[]> _input = new();
        private int _maxKeyByte;

        /// <summary>The brightness byte the "device" holds; the knob and settings writes both set it.</summary>
        public volatile int BrightByte = 255;

        /// <summary>When set, the next settings read parks inside Read until <see cref="ReleaseRead"/>.</summary>
        public volatile bool HoldNextSettingsRead;
        public readonly ManualResetEventSlim ReadEntered = new(false);
        public readonly ManualResetEventSlim ReleaseRead = new(false);

        public int VendorId => KeebProtocol.VendorId;
        public int ProductId => KeebProtocol.ProductId;
        public string Path => "fake-keeb";
        public string? Serial => "TESTKEEB";
        public int UsagePage => KeebProtocol.VendorUsagePage;
        public int Usage => KeebProtocol.VendorUsage;

        /// <summary>Strongest channel byte in the key pages written since the last <see cref="ResetStream"/>.</summary>
        public int MaxKeyByte { get { lock (_sync) { return _maxKeyByte; } } }

        public void ResetStream() { lock (_sync) { _maxKeyByte = 0; } }

        /// <summary>Settings-page writes the device has received.</summary>
        public int SettingsWrites;

        /// <summary>Set by every settings-page write, so a test waits on the write itself.</summary>
        public readonly ManualResetEventSlim SettingsWritten = new(false);

        public bool SetFeature(ReadOnlySpan<byte> report)
        {
            lock (_sync)
            {
                _lastFeature = report.ToArray();
                if (_lastFeature.AsSpan().SequenceEqual(KeebProtocol.SettingsReadFeature))
                {
                    var page = new byte[KeebLayout.PageSize];
                    page[(OperatingSystem.IsWindows() ? 3 : 2) + 1] = (byte)BrightByte;
                    _input.Enqueue(page);
                }
            }
            return true;
        }

        public bool Write(ReadOnlySpan<byte> report)
        {
            lock (_sync)
            {
                if (_lastFeature.AsSpan().SequenceEqual(KeebProtocol.SettingsWriteFeature))
                {
                    BrightByte = report[4];
                    Interlocked.Increment(ref SettingsWrites);
                    SettingsWritten.Set();
                }
                else if (_lastFeature.AsSpan().SequenceEqual(KeebProtocol.KeyboardStreamFeature))
                {
                    for (var i = 1; i < report.Length; i++) _maxKeyByte = Math.Max(_maxKeyByte, report[i]);
                }
            }
            return true;
        }

        public bool GetFeature(Span<byte> buffer) => true;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => true;

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            // Park only the real response read (a reply is queued), not the drain that precedes the request.
            bool replyQueued;
            lock (_sync) { replyQueued = _input.Count > 0; }
            if (HoldNextSettingsRead && replyQueued)
            {
                HoldNextSettingsRead = false;
                ReadEntered.Set();
                ReleaseRead.Wait(5000);
            }
            lock (_sync)
            {
                if (_input.Count == 0) return 0;
                var page = _input.Dequeue();
                page.CopyTo(buffer);
                return page.Length;
            }
        }

        public void Dispose() { }
    }

    private sealed class FakeHid : IHidEnumerator
    {
        public FakeKeeb Device { get; } = new();

        public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) => new[]
        {
            new HidDeviceInfo
            {
                Path = "fake-keeb", VendorId = vendorId, ProductId = productId, Serial = "TESTKEEB",
                UsagePage = KeebProtocol.VendorUsagePage, Usage = KeebProtocol.VendorUsage,
                FeatureReportByteLength = KeebProtocol.FeatureReportSize, OutputReportByteLength = KeebLayout.PageSize,
            },
        };

        public IReadOnlyList<HidDeviceInfo> FindAll() => Find(KeebProtocol.VendorId, KeebProtocol.ProductId);
        public IHidDevice? Open(string path, bool forInput = false) => Device;
    }

    private sealed class White : IEffect
    {
        public string Name => "white";
        public void RenderFrame(CanvasBuffer canvas, double tickMs) => canvas.Fill(255, 255, 255);
        public void Dispose() { }
    }

    private sealed class Rig : IDisposable
    {
        public readonly FakeHid Hid = new();
        public readonly InMemoryConfigStore Store = new();
        public readonly KeebHub Hub;
        public readonly KeebSettingsApplier Applier;
        public readonly LightingEngine Engine = new() { FrameIntervalMs = 10 };
        public readonly KeebLightingFrameWriter Writer;
        public readonly KeyReactiveOverlay Overlay = new();
        public readonly Nexus.Service.Lifecycle.FeatureGates Gates;
        public readonly string KeysId;
        private readonly object _frameSync = new();
        private int _frames;

        public Rig(int level, float global)
        {
            Store.Update(s =>
            {
                s.Keeb.RotaryRight = "BrightnessAdjustment";
                s.Keeb.FirmwareLighting.Brightness = level;
                s.Lighting.GlobalBrightness = global;
            });
            Hid.Device.BrightByte = (int)Math.Round(level / 100.0 * 255);
            Hub = new KeebHub(Hid);
            Assert.True(Hub.EnsureConnected());
            Store.Update(s =>
            {
                s.FeaturesOnboardingCompleted = true;
                s.Features.Lighting = true;
            });
            Gates = new Nexus.Service.Lifecycle.FeatureGates(Store);
            Applier = new KeebSettingsApplier(Hub, Store, new Nexus.Service.Sockets.MultiplexHub(), Hid, Gates);
            var leds = Hub.KeyMap.LedCount;
            KeysId = Hub.DeviceId + KeebLightingDeviceProvider.KeysSuffix;
            var frame = new DeviceFrame(0, KeysId, leds)
            {
                Archetype = "keyboard",
                DeviceId = Hub.DeviceId,
                LedU = Enumerable.Range(0, leds).Select(i => i / (float)(leds - 1)).ToArray(),
                LedV = Enumerable.Repeat(0.5f, leds).ToArray(),
            };
            Engine.UpdateDevices(new[] { frame });
            Engine.OnFrame += _ =>
            {
                lock (_frameSync)
                {
                    _frames++;
                    Monitor.PulseAll(_frameSync);
                }
            };
            Writer = new KeebLightingFrameWriter(Engine, Hub, Store, new Np50IdentifyTracker(), Applier, Overlay, Gates) { KnobReadEveryTicks = 2 };
        }

        public float Global => Store.Load().Lighting.GlobalBrightness;
        public int Level => Store.Load().Keeb.FirmwareLighting.Brightness;

        public void StartStream() => Engine.SetEffect(new White());

        /// <summary>Streams with key reactions only: no engine effect, just an enabled reaction on the keeb's card.</summary>
        public void StartReactionsOnlyStream()
        {
            Overlay.Set(Hub.DeviceId, KeyReactionCatalog.Sanitize(new KeyReaction
            {
                Enabled = true, Effect = KeyReactionCatalog.Fade, Color = "#ffffff", Background = KeyReactionCatalog.BackgroundDark,
            }));
        }

        /// <summary>Waits for the next engine frame, or a short timeout when the engine is stopped.</summary>
        private void WaitForFrame()
        {
            lock (_frameSync)
            {
                var seen = _frames;
                var end = Environment.TickCount64 + 100;
                while (_frames == seen && Environment.TickCount64 < end) Monitor.Wait(_frameSync, 20);
            }
        }

        /// <summary>Runs writer ticks, each paced by an engine frame (or a short wait when the engine is idle).</summary>
        public void Pump(int ticks, bool press = false)
        {
            // MaxKeyByte then covers every tick of this call: a reaction fades between presses.
            Hid.Device.ResetStream();
            for (var i = 0; i < ticks; i++)
            {
                WaitForFrame();
                if (press) Overlay.PressOn(KeysId, key: null, led: 10);
                Writer.Tick();
            }
        }

        public void Dispose()
        {
            Applier.Dispose();
            Engine.Dispose();
            Hub.Dispose();
        }
    }

    private static int Expected(float global, int level) => (int)Math.Round(255 * global * level / 100.0);

    [Theory]
    [InlineData(100, 1.0f)]
    [InlineData(30, 1.0f)]
    [InlineData(30, 0.8f)]
    [InlineData(0, 1.0f)]
    public void The_stream_is_global_times_the_keeb_level(int level, float global)
    {
        using var rig = new Rig(level, global);
        rig.StartStream();
        rig.Pump(20);
        Assert.InRange(rig.Hid.Device.MaxKeyByte, Expected(global, level) - 2, Expected(global, level) + 2);
        Assert.Equal(global, rig.Global);
        Assert.Equal(level, rig.Level);
    }

    [Fact]
    public void A_stored_zone_level_is_not_applied_on_top_of_the_shared_level()
    {
        // The old model multiplied this zone level in as well, so the stream would come out dimmer than the shared level.
        using var rig = new Rig(level: 50, global: 1.0f);
        rig.Store.Update(s => s.Devices.LightingDevicePrefs[rig.KeysId] = new LightingDevicePreference { Brightness = 20 });
        rig.StartStream();
        rig.Pump(20);
        Assert.InRange(rig.Hid.Device.MaxKeyByte, Expected(1.0f, 50) - 2, Expected(1.0f, 50) + 2);
    }

    [Fact]
    public void A_zone_card_write_moves_the_shared_level_and_the_firmware_byte_and_the_stream()
    {
        using var rig = new Rig(level: 100, global: 1.0f);
        var provider = new KeebLightingDeviceProvider(rig.Hub, rig.Store, new Np50IdentifyTracker(), rig.Applier);

        provider.SetBrightness(rig.KeysId, 40);

        Assert.Equal(40, rig.Level);
        Assert.Equal((int)Math.Round(0.40 * 255), rig.Hid.Device.BrightByte);
        foreach (var card in provider.GetAll().Devices)
        {
            Assert.Equal(40, card.Brightness);
        }
        rig.StartStream();
        rig.Pump(20);
        Assert.InRange(rig.Hid.Device.MaxKeyByte, Expected(1.0f, 40) - 2, Expected(1.0f, 40) + 2);
    }

    [Fact]
    public void The_device_page_write_moves_every_zone_card()
    {
        using var rig = new Rig(level: 100, global: 1.0f);
        var provider = new KeebLightingDeviceProvider(rig.Hub, rig.Store, new Np50IdentifyTracker(), rig.Applier);
        var keeb = new Nexus.Service.Peripherals.Keeb.RealKeebProvider(rig.Store, rig.Hub, rig.Applier);

        keeb.SetFirmwareLighting(new Nexus.Service.Models.Peripherals.Keeb.SetFirmwareLightingBody
        {
            AnimationMode = "Static", Speed = "Standard", Direction = "LeftToRight", Brightness = 4,
        });

        Assert.Equal(2, provider.GetAll().Devices.Count);
        foreach (var card in provider.GetAll().Devices)
        {
            Assert.Equal(4, card.Brightness);
        }
    }

    [Fact]
    public void A_zone_card_write_while_streaming_is_stored_and_reaches_the_byte_when_the_stream_ends()
    {
        using var rig = new Rig(level: 100, global: 1.0f);
        var provider = new KeebLightingDeviceProvider(rig.Hub, rig.Store, new Np50IdentifyTracker(), rig.Applier);
        rig.StartStream();
        rig.Pump(6);

        provider.SetBrightness(rig.KeysId, 25);
        rig.Pump(10);
        Assert.Equal(25, rig.Level);
        Assert.InRange(rig.Hid.Device.MaxKeyByte, Expected(1.0f, 25) - 2, Expected(1.0f, 25) + 2);

        rig.Engine.Stop();
        rig.Pump(4);
        Assert.Equal((int)Math.Round(0.25 * 255), rig.Hid.Device.BrightByte);
    }

    [Fact]
    public void A_drag_writes_the_page_once_at_first_and_the_final_value_when_flushed()
    {
        using var rig = new Rig(level: 100, global: 1.0f);
        rig.Applier.BrightnessWriteIntervalMs = 3_600_000;
        rig.Applier.Clock = () => 0;
        var before = rig.Hid.Device.SettingsWrites;

        for (var level = 90; level >= 20; level -= 10)
        {
            rig.Applier.SetSharedBrightness(level);
        }

        Assert.Equal(before + 1, rig.Hid.Device.SettingsWrites);
        Assert.Equal(20, rig.Level);
        Assert.Equal((int)Math.Round(0.90 * 255), rig.Hid.Device.BrightByte);

        rig.Applier.FlushBrightnessWrite();

        Assert.Equal(before + 2, rig.Hid.Device.SettingsWrites);
        Assert.Equal((int)Math.Round(0.20 * 255), rig.Hid.Device.BrightByte);

        rig.Applier.FlushBrightnessWrite();
        Assert.Equal(before + 2, rig.Hid.Device.SettingsWrites);
    }

    [Fact]
    public void The_real_timer_writes_the_final_value_of_a_drag()
    {
        using var rig = new Rig(level: 100, global: 1.0f);
        rig.Applier.BrightnessWriteIntervalMs = 40;

        rig.Applier.SetSharedBrightness(90);
        rig.Hid.Device.SettingsWritten.Reset();
        rig.Applier.SetSharedBrightness(30);

        Assert.True(rig.Hid.Device.SettingsWritten.Wait(5000));
        Assert.Equal((int)Math.Round(0.30 * 255), rig.Hid.Device.BrightByte);
    }

    [Fact]
    public void A_write_or_a_flush_after_dispose_stores_and_writes_nothing()
    {
        using var rig = new Rig(level: 100, global: 1.0f);
        rig.Applier.BrightnessWriteIntervalMs = 3_600_000;
        rig.Applier.Clock = () => 0;
        rig.Applier.SetSharedBrightness(90);
        rig.Applier.SetSharedBrightness(60);
        var before = rig.Hid.Device.SettingsWrites;

        rig.Applier.Dispose();
        rig.Applier.FlushBrightnessWrite();
        Assert.False(rig.Applier.SetSharedBrightness(20));

        Assert.Equal(before, rig.Hid.Device.SettingsWrites);
        Assert.Equal(60, rig.Level);
    }

    [Fact]
    public void A_write_of_the_same_value_stores_and_writes_nothing()
    {
        using var rig = new Rig(level: 60, global: 1.0f);
        var before = rig.Hid.Device.SettingsWrites;
        var changes = 0;
        rig.Store.OnChanged += () => changes++;

        Assert.False(rig.Applier.SetSharedBrightness(60));

        Assert.Equal(before, rig.Hid.Device.SettingsWrites);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void A_scope_naming_both_keeb_zones_costs_one_page_write()
    {
        using var rig = new Rig(level: 100, global: 1.0f);
        var provider = new KeebLightingDeviceProvider(rig.Hub, rig.Store, new Np50IdentifyTracker(), rig.Applier);
        var before = rig.Hid.Device.SettingsWrites;

        provider.SetBrightness(rig.KeysId, 40);
        provider.SetBrightness(rig.Hub.DeviceId + KeebLightingDeviceProvider.UnderglowSuffix, 40);

        Assert.Equal(before + 1, rig.Hid.Device.SettingsWrites);
        Assert.Equal(40, rig.Level);
    }

    [Fact]
    public void A_coalesced_page_write_is_dropped_while_streaming_and_the_stream_end_writes_the_final_value()
    {
        using var rig = new Rig(level: 100, global: 1.0f);
        rig.Applier.BrightnessWriteIntervalMs = 3_600_000;
        rig.Applier.Clock = () => 0;
        rig.Applier.SetSharedBrightness(90);
        rig.StartStream();
        rig.Pump(6);
        var before = rig.Hid.Device.SettingsWrites;

        rig.Applier.SetSharedBrightness(30);
        rig.Applier.FlushBrightnessWrite();

        Assert.Equal(before, rig.Hid.Device.SettingsWrites);
        Assert.Equal(30, rig.Level);

        rig.Engine.Stop();
        rig.Pump(4);
        Assert.Equal((int)Math.Round(0.30 * 255), rig.Hid.Device.BrightByte);
    }

    [Fact]
    public void A_knob_detent_while_streaming_moves_global_and_leaves_the_level_alone()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(10);

        Assert.True(rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: false));
        rig.Hid.Device.BrightByte -= (int)Math.Round(0.05 * 255);   // the firmware steps its byte with the same detent
        rig.Pump(10);

        Assert.Equal(0.75f, rig.Global, 3);
        Assert.Equal(50, rig.Level);
        // Global x level, not level squared.
        Assert.InRange(rig.Hid.Device.MaxKeyByte, Expected(0.75f, 50) - 2, Expected(0.75f, 50) + 2);
    }

    [Fact]
    public void A_knob_turn_the_device_reports_while_streaming_moves_global_by_the_same_amount_once()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(8);                       // first read after the start records the baseline
        Assert.Equal(0.8f, rig.Global, 3);

        rig.Hid.Device.BrightByte += (int)Math.Round(0.10 * 255);   // firmware moved the byte up about 10 points
        rig.Pump(8);

        Assert.Equal(0.9f, rig.Global, 2);
        Assert.Equal(50, rig.Level);
    }

    [Fact]
    public void A_detent_the_input_event_already_applied_is_not_counted_again_by_the_byte_poll()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(8);

        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        rig.Hid.Device.BrightByte += (int)Math.Round(0.05 * 255);
        rig.Pump(8);

        Assert.Equal(0.85f, rig.Global, 2);
    }

    [Fact]
    public void Stopping_and_restarting_the_stream_never_turns_the_level_into_global()
    {
        using var rig = new Rig(level: 30, global: 0.8f);
        rig.StartStream();
        rig.Pump(10);

        rig.Engine.Stop();
        rig.Pump(4);                       // the writer hands the firmware animation back (Apply writes the level byte)
        rig.StartStream();
        rig.Pump(14);                      // past the first knob read of the new stream

        Assert.Equal(0.8f, rig.Global, 3);
        Assert.Equal(30, rig.Level);
        Assert.InRange(rig.Hid.Device.MaxKeyByte, Expected(0.8f, 30) - 2, Expected(0.8f, 30) + 2);
    }

    [Fact]
    public void A_knob_turn_made_while_not_streaming_changes_nothing_at_the_next_stream_start()
    {
        using var rig = new Rig(level: 30, global: 0.8f);
        // Firmware mode: no software effect, so a detent is the device's business.
        Assert.True(rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true));
        Assert.Equal(0.8f, rig.Global, 3);
        Assert.Equal(30, rig.Level);

        rig.Hid.Device.BrightByte = (int)Math.Round(0.60 * 255);   // the device moved its own byte meanwhile
        rig.StartStream();
        rig.Pump(14);

        Assert.Equal(0.8f, rig.Global, 3);
    }

    [Fact]
    public void A_detent_on_an_encoder_assigned_to_something_else_is_ignored()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.Store.Update(s => s.Keeb.RotaryRight = "VolumeAdjustment");
        rig.StartStream();
        Assert.False(rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true));
        Assert.Equal(0.8f, rig.Global, 3);
    }

    private static void MoveDeviceByte(Rig rig, double points) =>
        rig.Hid.Device.BrightByte = Math.Clamp(rig.Hid.Device.BrightByte + (int)Math.Round(points / 100.0 * 255), 0, 255);

    [Fact]
    public void A_knob_turned_in_one_stream_is_not_counted_again_after_stop_and_restart()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);                                  // baseline recorded
        MoveDeviceByte(rig, +10);                     // a turn during stream 1, seen by the poll
        rig.Pump(6);
        var afterTurn = rig.Global;
        Assert.Equal(0.9f, afterTurn, 2);

        rig.Engine.Stop();
        rig.Pump(4);                                  // stop: Apply writes the level back into the device byte
        rig.StartStream();
        rig.Pump(10);

        Assert.Equal(afterTurn, rig.Global, 3);
        Assert.Equal(50, rig.Level);
    }

    [Fact]
    public void A_settings_rewrite_during_a_stream_is_not_read_as_a_knob_turn()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);                                  // baseline recorded at the level
        MoveDeviceByte(rig, +10);                     // the user turns the knob; the poll counts it
        rig.Pump(6);
        Assert.Equal(0.9f, rig.Global, 2);

        rig.Applier.Apply();                          // SetRotary, SetGameMode, a reconnect: puts the level back in the byte
        rig.Pump(8);

        Assert.Equal(0.9f, rig.Global, 2);
        Assert.Equal(50, rig.Level);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_detent_steps_global_once_whether_or_not_the_firmware_moves_its_byte(bool firmwareMovesByte)
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);

        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        if (firmwareMovesByte) MoveDeviceByte(rig, +5);
        rig.Pump(10);

        Assert.Equal(0.85f, rig.Global, 2);
        Assert.Equal(50, rig.Level);
    }

    [Fact]
    public void Repeated_detents_at_the_limit_do_not_ratchet_global()
    {
        using var rig = new Rig(level: 50, global: 1.0f);
        rig.StartStream();
        rig.Pump(6);

        for (var i = 0; i < 4; i++)
        {
            rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);   // the byte does not move
            rig.Pump(4);
        }
        Assert.Equal(1.0f, rig.Global, 3);
        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: false);
        rig.Pump(6);
        Assert.Equal(0.95f, rig.Global, 2);
    }

    [Fact]
    public async Task A_poll_whose_read_straddles_a_settings_rewrite_discards_its_stale_byte()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.Applier.SuppressFirmwareAnimation();
        rig.Applier.ResetKnobBaseline();
        rig.Applier.PollKnobToGlobal(true);           // baseline recorded at the level, 50
        MoveDeviceByte(rig, +10);
        rig.Applier.PollKnobToGlobal(true);           // the turn is counted: baseline 60, global 0.9
        Assert.Equal(0.9f, rig.Global, 2);

        rig.Hid.Device.HoldNextSettingsRead = true;
        var poll = Task.Run(() => rig.Applier.PollKnobToGlobal(true));
        Assert.True(rig.Hid.Device.ReadEntered.Wait(5000));
        rig.Applier.Apply();                          // rewrites the byte to the level (50) and re-baselines
        rig.Hid.Device.ReleaseRead.Set();             // the parked read returns the pre-rewrite byte, 60
        await poll.WaitAsync(TimeSpan.FromSeconds(5));

        rig.Applier.PollKnobToGlobal(true);           // records 50 as the baseline
        rig.Applier.PollKnobToGlobal(true);

        Assert.Equal(0.9f, rig.Global, 2);
    }

    [Fact]
    public void A_poll_that_reads_the_moved_byte_before_the_detent_event_counts_the_turn_once()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);

        MoveDeviceByte(rig, +5);                      // the firmware moves its byte
        rig.Pump(6);                                  // the poll reads it first: +5
        Assert.Equal(0.85f, rig.Global, 2);

        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);   // then the event arrives
        rig.Pump(6);
        Assert.Equal(0.85f, rig.Global, 2);

        // From now on events alone drive global; the byte poll stands down.
        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        MoveDeviceByte(rig, +5);
        rig.Pump(10);
        Assert.Equal(0.9f, rig.Global, 2);
        Assert.Equal(50, rig.Level);
    }

    [Fact]
    public void Without_detent_events_the_byte_poll_still_follows_the_knob()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);

        MoveDeviceByte(rig, +5);
        rig.Pump(6);
        MoveDeviceByte(rig, +5);
        rig.Pump(6);
        MoveDeviceByte(rig, -10);
        rig.Pump(6);

        Assert.Equal(0.8f, rig.Global, 2);
        MoveDeviceByte(rig, +10);
        rig.Pump(6);
        Assert.Equal(0.9f, rig.Global, 2);
    }

    [Fact]
    public void A_reconnect_makes_the_service_learn_again_whether_the_firmware_reports_detents()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);
        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);   // events seen: the poll stands down
        rig.Pump(4);
        Assert.Equal(0.85f, rig.Global, 2);
        MoveDeviceByte(rig, +10);
        rig.Pump(6);
        Assert.Equal(0.85f, rig.Global, 2);

        rig.Applier.SeedBaselines();                  // what the connection worker does on a reconnect
        rig.Applier.ResetKnobBaseline();
        rig.Pump(6);                                  // baseline recorded
        MoveDeviceByte(rig, +5);
        rig.Pump(6);

        Assert.Equal(0.9f, rig.Global, 2);
    }

    [Fact]
    public async Task Ending_a_stream_never_lets_the_knob_moved_byte_become_the_level()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(4);
        using var stop = new CancellationTokenSource();
        var syncing = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) rig.Applier.SyncFromDevice();
        });
        try
        {
            for (var i = 0; i < 40; i++)
            {
                MoveDeviceByte(rig, i % 2 == 0 ? +10 : -10);   // a knob turn made while streaming
                rig.Applier.EndStream();
                Assert.Equal(50, rig.Level);
                rig.Applier.SuppressFirmwareAnimation();
            }
        }
        finally
        {
            stop.Cancel();
            await syncing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(50, rig.Level);
    }

    [Fact]
    public void In_firmware_mode_the_device_byte_is_adopted_as_the_level_and_global_is_untouched()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        Assert.False(rig.Applier.IsStreaming);

        rig.Hid.Device.BrightByte = (int)Math.Round(0.70 * 255);
        Assert.True(rig.Applier.SyncFromDevice());

        Assert.Equal(70, rig.Level);
        Assert.Equal(0.8f, rig.Global, 3);
    }

    [Fact]
    public void While_streaming_the_device_byte_is_not_adopted_as_the_level()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(4);
        Assert.True(rig.Applier.IsStreaming);

        rig.Hid.Device.BrightByte = (int)Math.Round(0.90 * 255);
        Assert.False(rig.Applier.SyncFromDevice());

        Assert.Equal(50, rig.Level);
    }

    [Fact]
    public void A_key_reactions_only_stream_scales_by_the_level_and_the_slider_never_moves_global()
    {
        using var rig = new Rig(level: 100, global: 0.8f);
        rig.StartReactionsOnlyStream();
        Assert.Equal("none", rig.Engine.CurrentEffectName);
        rig.Pump(6, press: true);
        Assert.True(rig.Applier.IsStreaming);

        var provider = new Nexus.Service.Peripherals.Keeb.RealKeebProvider(rig.Store, rig.Hub, rig.Applier);
        var deviceByteBefore = rig.Hid.Device.BrightByte;
        provider.SetFirmwareLighting(new Nexus.Service.Models.Peripherals.Keeb.SetFirmwareLightingBody
        {
            AnimationMode = "Static", Speed = "Standard", Direction = "LeftToRight", Brightness = 30,
        });
        rig.Pump(12, press: true);

        Assert.Equal(30, rig.Level);
        Assert.Equal(0.8f, rig.Global, 3);
        // Streaming: the slider does not write the device byte, so the poll has nothing to import.
        Assert.Equal(deviceByteBefore, rig.Hid.Device.BrightByte);
        Assert.InRange(rig.Hid.Device.MaxKeyByte, Expected(0.8f, 30) - 3, Expected(0.8f, 30) + 3);
    }

    [Fact]
    public void A_key_reactions_only_stream_follows_the_knob_through_global_without_squaring()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartReactionsOnlyStream();
        rig.Pump(6, press: true);

        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        MoveDeviceByte(rig, +5);
        // The connection worker and the input worker both call this on their own cadence.
        Assert.False(rig.Applier.SyncFromDevice());
        rig.Pump(12, press: true);

        Assert.Equal(0.85f, rig.Global, 2);
        Assert.Equal(50, rig.Level);
        Assert.InRange(rig.Hid.Device.MaxKeyByte, Expected(0.85f, 50) - 3, Expected(0.85f, 50) + 3);
    }

    [Fact]
    public void A_poll_that_saw_two_detents_credits_two_events_and_no_more()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);

        MoveDeviceByte(rig, +10);                     // two detents between polls
        rig.Pump(6);
        Assert.Equal(0.9f, rig.Global, 2);

        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        Assert.Equal(0.9f, rig.Global, 2);

        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);   // a third, new detent
        Assert.Equal(0.95f, rig.Global, 2);
    }

    [Fact]
    public void Turning_lighting_off_mid_stream_hands_the_firmware_back()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);
        Assert.True(rig.Applier.IsStreaming);

        rig.Store.Update(s => s.Features.Lighting = false);
        rig.Pump(2);

        Assert.False(rig.Applier.IsStreaming);
        // The sync adopts a firmware-side change again, and the knob no longer steps global.
        rig.Hid.Device.BrightByte = (int)Math.Round(0.70 * 255);
        Assert.True(rig.Applier.SyncFromDevice());
        Assert.Equal(70, rig.Level);
        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        Assert.Equal(0.8f, rig.Global, 3);
    }

    [Fact]
    public async Task The_slider_and_the_end_of_a_stream_racing_always_leave_the_new_level_on_the_device()
    {
        using var rig = new Rig(level: 100, global: 0.8f);
        var provider = new Nexus.Service.Peripherals.Keeb.RealKeebProvider(rig.Store, rig.Hub, rig.Applier);
        for (var i = 0; i < 25; i++)
        {
            var level = 20 + i;
            rig.Applier.SuppressFirmwareAnimation();
            var slider = Task.Run(() => provider.SetFirmwareLighting(new Nexus.Service.Models.Peripherals.Keeb.SetFirmwareLightingBody
            {
                AnimationMode = "Static", Speed = "Standard", Direction = "LeftToRight", Brightness = level,
            }));
            var end = Task.Run(() => rig.Applier.EndStream());
            await Task.WhenAll(slider, end).WaitAsync(TimeSpan.FromSeconds(10));

            // Either order must end with the stored level in the device byte: before the end the
            // slider only stores it and the end writes it; after the end the slider writes it.
            Assert.Equal(level, rig.Level);
            Assert.Equal((int)Math.Round(level / 100.0 * 255), rig.Hid.Device.BrightByte);
            Assert.Equal(0.8f, rig.Global, 3);
        }
    }

    [Theory]
    [InlineData(6, 1, 0.86f, 0.91f)]    // a non-multiple poll delta leaves too little credit for a second event
    [InlineData(8, 2, 0.88f, 0.93f)]    // credit for two events, the third steps
    public void A_poll_delta_that_is_not_a_multiple_of_a_detent_credits_the_nearest_whole_events(int pollPoints, int credited, float afterPoll, float afterExtra)
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);
        MoveDeviceByte(rig, pollPoints);
        rig.Pump(6);
        Assert.Equal(afterPoll, rig.Global, 2);

        for (var i = 0; i < credited; i++) rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        Assert.Equal(afterPoll, rig.Global, 2);

        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        Assert.Equal(afterExtra, rig.Global, 2);
    }

    [Fact]
    public void An_event_in_the_opposite_direction_does_not_claim_the_credit()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        rig.StartStream();
        rig.Pump(6);
        MoveDeviceByte(rig, +5);
        rig.Pump(6);
        Assert.Equal(0.85f, rig.Global, 2);

        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: false);
        Assert.Equal(0.80f, rig.Global, 2);
    }

    [Fact]
    public void Credit_expires_so_a_late_event_is_a_new_detent()
    {
        using var rig = new Rig(level: 50, global: 0.8f);
        long now = 1_000_000;
        rig.Applier.Clock = () => now;
        rig.StartStream();
        rig.Pump(6);
        MoveDeviceByte(rig, +5);
        rig.Pump(6);
        Assert.Equal(0.85f, rig.Global, 2);

        now += 1500;
        rig.Applier.HandleEncoderScroll(KeebProtocol.KeebEncoder.Right, up: true);
        Assert.Equal(0.90f, rig.Global, 2);
    }
}
