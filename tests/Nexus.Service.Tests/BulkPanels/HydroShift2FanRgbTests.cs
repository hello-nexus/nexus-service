using System;
using System.Linq;
using System.Security.Cryptography;
using Nexus.Service.Lighting;
using Nexus.Service.Peripherals.BulkPanels;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.BulkPanels;

/// <summary>
/// The ring and radiator-fan upload, pinned to what L-Connect 3 sent a three-fan HydroShift II
/// LCD-S (1CBE:A034) over USB (a Nexus Echo capture): one 0xFC upload of 96 LEDs, the ring's 24
/// then 24 per fan slot, 30 frames at 100 ticks for a still colour, 24 frames at 140 ticks for
/// rainbow. The payload hex below is the captured bytes after the command's 512-byte header.
/// </summary>
public class HydroShift2FanRgbTests
{
    private const int Leds = 96;
    private const string RedHex = "20010000a900dfecdb080cdd5003755725a00c00001e6460";
    private const string BlueHex = "20010000e900ca14edfe6ea803baab12a00600001e6460";
    private const string SplitHex = "20010000a7223959be3903142237757b415a7fea96aabb2aa06100001e6460";
    private const string RingRedFansGreenHex = "20010000a7ec080c6e6e0300fe54774bd55d95a03000001e6460";
    private const string RainbowHex = "48090000a9005f01009f005fdf001fbf003f7f007f3f00bfbe11fe1f00df5f30170949120c1b922724ac2a0d185f9f0518083fbf301417bf3f442600ec159f5f4809120c921b27c4242a8f18faa547002b0401de02635341eaf330fc10f9b845852a5640180822dce108a382ac83b5c0b207beadfea0187e47742da082de4463509bc320fcf9708b85ac2a301847069a9afc04b581b20bbe642a451808a2050f47b12a42185722a04d89635036c341fcf9e01685592a91184a22bb478efc04b581b24b85642a8d180291aa3847792b18746dc08cde12506dc3a692e01685592a3118b685c2a399c3e1cbb844852ad6781891b0c347b17942185762a028ded15066c30a923e9d697f8d1829b604e1cec30ccbc72585b22ac61803913f479b791518ba12a043ded13aad03fc71688b85ac2a9818b642e1e0ccc314925c22852a6b181e913826384a096a7956e8184aa00cde2550dac31c81c72585b22a62180ab69a856300b5233e85912a35180f911cfce06da8095979a1182ba0a12bf01e5de5c8a12ba0a12bf01e5de5c8a12ba0a12bf01e5de5c8a12ba0a12bf01e5dedc8a12b01d4cff0a3ab3dc8748501fa79f074b5c887ae50013ff08faef6c8d01501eae7f0d1d51ec8eadf8143577bc8a87f810f5dedc8a12b01d4cff0a3ab3dc8748d01fa79f074b5c887fad00135f08ffaf7c8d01501bae6f051ff1ec8ba4201d73cf0eadfc84357e8019af047fd7bc8180000188c60";
    private const string RainbowSha256 = "8ba9df72277b47791ec170238bf6faf706fa7fee34eddae56f0e249aa8778e7d";
    private const string CapturedHeaderHex = "ef254c2b9f5842baa1977a9a06d11e1de5c8f09a128d58af00b3a8798397ed59c061186a8852368b7db8a59b6a36a512ca78d96fbfc889ed0d21835604ed9a50f8557fa8dc8ce88758769342bb91b06e1f2786c9748cce88fce69fe1e16b8f522345549abddc65acdf5f7d849cfdb35bf0cc89b188a0db0d970421e6c57b9b7617ba2bdd14ddf060f8859de404ea80eff7ee07493348ee8efbd311c28a958f3a326d31110dff0631e3ad32b60cc53882d493925ab715766cf6e5215e772e3843ffd5bda636174f3c9a6c30e4694a40df9dbcdf263e3c5e86c5a74916fe23ba65c9bf3e795ade7381ae60ca5f116b7fd16a9b5cba3a451fb6065de45d232e4b47a5ddfd37d18e3bab046aa77cd805e01025179edba1430529cd6841bdbdc404ebf78eef03092fe85269860be3094e960aa8517d1e6e724dc3cdf2343e85b170bc11104586bedc44254d3a44ecc2c3c240e10cef76b72814bf4bd883e8af10f036014d76fec5f94ccd40d4a2e21da25d393736f9038f1bdb990fb5e53cb0332e2979bdda3909a0c579e789a6b41fb2229f14679b02fc28ecfbe598a4b4c78c709371fa31e0e0a0676e0995651c13c795719d36fd40565eb3c121dbfeb1c1dd30cd760cadc8075afdd7d90d92f36eb8b7d88c285d6c2a69ffa48fdb86bc871fd479e2e8eb6cec404fcaf7b97c6f1d65621aacc3bb1d49060715000000000000a11a";

    private static (byte[] Frames, int FrameCount, int Interval, int LedCount) Decode(string payloadHex)
    {
        var payload = Convert.FromHexString(payloadHex);
        var frames = TinyUz.Decompress(payload.AsSpan(0, payload.Length - 4)).Data;
        return (frames, (payload[^4] << 8) | payload[^3], payload[^2], payload[^1]);
    }

    private static byte[] Still(Func<int, (byte R, byte G, byte B)> led, int frames = 30)
    {
        var bytes = new byte[frames * Leds * 3];
        for (int f = 0; f < frames; f++)
        {
            for (int i = 0; i < Leds; i++)
            {
                var (r, g, b) = led(i);
                var at = ((f * Leds) + i) * 3;
                bytes[at] = r;
                bytes[at + 1] = g;
                bytes[at + 2] = b;
            }
        }
        return bytes;
    }

    private static (byte, byte, byte) Fans(int i, (byte, byte, byte) ring, (byte, byte, byte) fans) => i < 24 ? ring : fans;

    [Theory]
    [InlineData(RedHex, 0xEC, 0x08, 0x0C)]
    [InlineData(BlueHex, 0x00, 0x14, 0xFE)]
    public void Static_fan_colour_is_a_dark_ring_and_the_colour_on_all_72_fan_leds(string hex, byte r, byte g, byte b)
    {
        var (frames, count, interval, leds) = Decode(hex);

        Assert.Equal((30, 100, Leds), (count, interval, leds));
        Assert.Equal(Still(i => Fans(i, (0, 0, 0), (r, g, b))), frames);
    }

    [Fact]
    public void Each_fan_slot_is_its_own_block_of_24_leds_after_the_ring()
    {
        var (frames, _, _, _) = Decode(SplitHex);

        // Captured with the ring and fan 1 on one colour, fan 2 and fan 3 each on their own.
        Assert.Equal(
            Still(i => i < 48 ? ((byte)0x22, (byte)0x39, (byte)0x59) : i < 72 ? ((byte)0x14, (byte)0x22, (byte)0x37) : ((byte)0x41, (byte)0x5A, (byte)0x7F)),
            frames);
    }

    [Fact]
    public void The_ring_and_the_fans_take_separate_colours_in_one_upload()
    {
        var (frames, count, _, _) = Decode(RingRedFansGreenHex);

        Assert.Equal(30, count);
        Assert.Equal(Still(i => Fans(i, (0xEC, 0x08, 0x0C), (0x00, 0xFE, 0x54))), frames);
    }

    [Fact]
    public void Rainbow_is_24_frames_at_140_ticks_with_the_ring_dark_and_every_fan_lit()
    {
        var (frames, count, interval, leds) = Decode(RainbowHex);

        Assert.Equal((24, 140, Leds), (count, interval, leds));
        Assert.Equal(RainbowSha256, Convert.ToHexString(SHA256.HashData(frames)).ToLowerInvariant());
        for (int f = 0; f < count; f++)
        {
            var frame = frames.AsSpan(f * Leds * 3, Leds * 3);
            Assert.All(frame[..(24 * 3)].ToArray(), v => Assert.Equal(0, v));
            Assert.Contains(frame[(24 * 3)..].ToArray(), v => v > 0);
        }
        // First frame, fan 1's first four LEDs.
        Assert.Equal("9f005fdf001fbf003f7f007f", Convert.ToHexString(frames.AsSpan(24 * 3, 12)).ToLowerInvariant());
    }

    [Theory]
    [InlineData(RedHex, "#ED090D")]
    [InlineData(BlueHex, "#0015FF")]
    public void The_writers_static_scene_with_three_fans_is_the_captured_upload(string capturedHex, string color)
    {
        // L-Connect's scene: ring off, all fans one static color at full level. The ring effects' own
        // full-level scaling trims a channel by one, so the input is the color that scales to the captured one.
        var settings = new NexusSettings();
        settings.Devices.DisabledLightingDevices = new List<string> { HydroShift2LightingDeviceProvider.RingZoneId };
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(_ => true, out var total);

        var (upload, count, interval) = HydroShift2LightingFrameWriter.BuildEffectUpload(settings, Static(color), blocks, total, NoHold);

        var (frames, capturedCount, capturedInterval, capturedLeds) = Decode(capturedHex);
        Assert.Equal((capturedCount, capturedInterval, capturedLeds), (count, (int)interval, total));
        Assert.Equal(frames, upload);
        var payload = HydroShift2Protocol.EncodeRing(upload, count, interval, 5, total).AsSpan(512).ToArray();
        Assert.Equal(Convert.FromHexString(capturedHex)[^4..], payload[^4..]);
        Assert.Equal(frames, TinyUz.Decompress(payload.AsSpan(0, payload.Length - 4)).Data);
    }

    [Fact]
    public void Our_rainbow_upload_round_trips_the_captured_frames()
    {
        var (frames, count, interval, leds) = Decode(RainbowHex);

        var payload = HydroShift2Protocol.EncodeRing(frames, count, (byte)interval, 5, leds).AsSpan(512).ToArray();

        Assert.Equal(Convert.FromHexString(RainbowHex)[^4..], payload[^4..]);
        Assert.Equal(frames, TinyUz.Decompress(payload.AsSpan(0, payload.Length - 4)).Data);
    }

    [Theory]
    [InlineData(-1, 24)]
    [InlineData(0, 96)]
    [InlineData(1, 96)]
    [InlineData(2, 96)]
    public void Any_fan_widens_the_upload_to_the_captured_width_and_no_fan_keeps_the_ring_alone(int highestSlot, int expected) =>
        Assert.Equal(expected, HydroShift2Protocol.UploadLedCount(highestSlot));

    [Fact]
    public void Block_offsets_follow_the_slots_and_a_gap_stays_out()
    {
        var all = HydroShift2LightingFrameWriter.BlocksFor(_ => true, out var allTotal);
        Assert.Equal(new[] { 0, 24, 48, 72 }, all.Select(b => b.Offset).ToArray());
        Assert.Equal(96, allTotal);

        var gap = HydroShift2LightingFrameWriter.BlocksFor(slot => slot is 0 or 2, out var gapTotal);
        Assert.Equal(new[] { 0, 24, 72 }, gap.Select(b => b.Offset).ToArray());
        Assert.Equal(96, gapTotal);

        var none = HydroShift2LightingFrameWriter.BlocksFor(_ => false, out var noneTotal);
        Assert.Equal(HydroShift2LightingDeviceProvider.RingZoneId, Assert.Single(none).Id);
        Assert.Equal(24, noneTotal);
    }

    private static HydroShift2LightingSettings Static(string hex) =>
        new() { Mode = HydroShift2RingEffects.Static, Colors = new List<string> { hex } };

    private static readonly IReadOnlySet<string> NoHold = new HashSet<string>();

    [Fact]
    public void With_no_fans_the_effect_upload_is_byte_identical_to_the_ring_only_encoding()
    {
        var settings = new NexusSettings();
        var ls = Static("#102030");
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(_ => false, out var total);

        var (upload, count, interval) = HydroShift2LightingFrameWriter.BuildEffectUpload(settings, ls, blocks, total, NoHold);

        var (ringFrames, ringInterval) = HydroShift2RingEffects.Render(HydroShift2RingEffects.Static, new[] { ((byte)0x10, (byte)0x20, (byte)0x30) }, ls.Brightness, ls.Speed, false);
        var main = HydroShift2Protocol.EncodeRing(ringFrames.SelectMany(f => f).ToArray(), ringFrames.Count, ringInterval, 7);
        Assert.Equal(main, HydroShift2Protocol.EncodeRing(upload, count, interval, 7, total));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_fan_and_a_slot_gap_still_upload_every_slot_with_the_gaps_dark(bool gap)
    {
        var settings = new NexusSettings();
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(slot => gap ? slot is 0 or 2 : slot == 1, out var total);

        var (upload, count, _) = HydroShift2LightingFrameWriter.BuildEffectUpload(settings, Static("#FF0000"), blocks, total, NoHold);

        Assert.Equal(96, total);
        Assert.Equal(96 * 3, upload.Length / count);
        var frame = upload.AsSpan(0, 96 * 3).ToArray();
        Assert.Contains(frame[..(24 * 3)], v => v > 0);
        Assert.All(frame[((gap ? 48 : 24) * 3)..((gap ? 72 : 48) * 3)], v => Assert.Equal(0, v));
        Assert.Contains(frame[((gap ? 72 : 48) * 3)..], v => v > 0);
    }

    [Fact]
    public void A_disabled_fan_or_a_disabled_ring_with_fans_keeps_the_loop_and_only_a_ring_alone_goes_live()
    {
        var settings = new NexusSettings();
        var withFans = HydroShift2LightingFrameWriter.BlocksFor(_ => true, out _);
        var ringOnly = HydroShift2LightingFrameWriter.BlocksFor(_ => false, out _);
        settings.Devices.DisabledLightingDevices = new List<string> { HydroShift2LightingDeviceProvider.FanZoneId(1) };

        var fanOff = HydroShift2LightingFrameWriter.PlanCanvas(settings, withFans, NoHold, _ => true);
        Assert.False(fanOff.Live);
        Assert.DoesNotContain(HydroShift2LightingDeviceProvider.FanZoneId(1), fanOff.Ids);
        Assert.Equal(3, fanOff.Ids.Length);

        settings.Devices.DisabledLightingDevices = new List<string> { HydroShift2LightingDeviceProvider.RingZoneId };
        var ringOff = HydroShift2LightingFrameWriter.PlanCanvas(settings, withFans, NoHold, _ => true);
        Assert.False(ringOff.Live);
        Assert.DoesNotContain(HydroShift2LightingDeviceProvider.RingZoneId, ringOff.Ids);
        Assert.True(HydroShift2LightingFrameWriter.PlanCanvas(settings, ringOnly, NoHold, _ => true).Live);
    }

    [Fact]
    public void A_disabled_fan_is_dark_inside_the_loop_upload_through_the_real_zone_selection()
    {
        var settings = new NexusSettings();
        settings.Devices.DisabledLightingDevices = new List<string> { HydroShift2LightingDeviceProvider.FanZoneId(1) };
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(_ => true, out var total);
        var plan = HydroShift2LightingFrameWriter.PlanCanvas(settings, blocks, NoHold, _ => true);
        Assert.False(plan.Live);
        var raw = Enumerable.Range(0, 40).Select(_ => Enumerable.Repeat((byte)9, 24 * 3).ToArray()).ToList();
        var sources = HydroShift2LightingFrameWriter.LoopBlocks(blocks, plan.Ids)
            .Select(b => new HydroShift2LightingFrameWriter.LoopSource(b.Id, b.Offset, b.Leds, raw))
            .ToArray();

        var built = HydroShift2LightingFrameWriter.BuildLoop(settings, sources, total, MasterBrightness.Resolve(settings));

        var frame = built.Upload.AsSpan(0, total * 3).ToArray();
        Assert.Equal(9, frame[0]);
        Assert.Equal(9, frame[24 * 3]);
        Assert.All(frame[(48 * 3)..(72 * 3)], v => Assert.Equal(0, v));
        Assert.Equal(9, frame[72 * 3]);
    }

    [Fact]
    public void A_held_zone_repeats_its_last_frame_and_recording_leaves_it_alone()
    {
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(_ => true, out var total);
        var sent = new Dictionary<string, byte[]>();
        var first = new byte[2 * total * 3];
        for (int i = 0; i < first.Length; i += 3)
        {
            first[i] = (byte)(1 + (i / 3 % total / 24));
        }
        first[(total * 3) + (24 * 3)] = 77;
        HydroShift2LightingFrameWriter.Record(first, 2, total, blocks, NoHold, sent);

        var fan1 = HydroShift2LightingDeviceProvider.FanZoneId(0);
        var next = new byte[3 * total * 3];
        Array.Fill(next, (byte)200);
        var hold = new HashSet<string> { fan1 };
        Assert.False(HydroShift2LightingFrameWriter.NothingRemembered(blocks, hold, sent));
        HydroShift2LightingFrameWriter.FillHeld(next, 3, total, blocks, hold, sent);

        for (int f = 0; f < 3; f++)
        {
            Assert.Equal(77, next[(f * total * 3) + (24 * 3)]);
            Assert.Equal(200, next[f * total * 3]);
        }
        HydroShift2LightingFrameWriter.Record(next, 3, total, blocks, hold, sent);
        Assert.Equal(77, sent[fan1][0]);
        Assert.Equal(200, sent[HydroShift2LightingDeviceProvider.RingZoneId][0]);
    }

    [Fact]
    public void A_held_zone_with_nothing_remembered_blocks_the_upload()
    {
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(_ => true, out _);
        var hold = new HashSet<string> { HydroShift2LightingDeviceProvider.RingZoneId };

        Assert.True(HydroShift2LightingFrameWriter.NothingRemembered(blocks, hold, new Dictionary<string, byte[]>()));
        Assert.False(HydroShift2LightingFrameWriter.NothingRemembered(blocks, NoHold, new Dictionary<string, byte[]>()));
        // A fan with nothing remembered is only dark; it never stops the upload.
        var fanHold = new HashSet<string> { HydroShift2LightingDeviceProvider.FanZoneId(0) };
        Assert.False(HydroShift2LightingFrameWriter.NothingRemembered(blocks, fanHold, new Dictionary<string, byte[]>()));
    }

    [Fact]
    public void A_held_fill_that_outgrows_the_decompressor_shrinks_instead_of_throwing()
    {
        var settings = new NexusSettings();
        var random = new Random(3);
        var frames = Enumerable.Range(0, HydroShift2LightingFrameWriter.LoopMatchFrames + HydroShift2LightingFrameWriter.LoopMaxFrames)
            .Select(_ => { var f = new byte[24 * 3]; random.NextBytes(f); return f; }).ToList();
        var blocks = HydroShift2LightingFrameWriter.BlocksFor(_ => true, out var total);
        var held = HydroShift2LightingDeviceProvider.FanZoneId(2);
        var sent = new Dictionary<string, byte[]> { [held] = new byte[24 * 3] };
        random.NextBytes(sent[held]);
        var sources = new[]
        {
            new HydroShift2LightingFrameWriter.LoopSource(HydroShift2LightingDeviceProvider.RingZoneId, 0, 24, frames),
            new HydroShift2LightingFrameWriter.LoopSource(HydroShift2LightingDeviceProvider.FanZoneId(0), 24, 24, frames),
        };

        var built = HydroShift2LightingFrameWriter.BuildLoop(
            settings, sources, total, MasterBrightness.Resolve(settings), blocks, new HashSet<string> { held }, sent);

        Assert.True(built.Count < HydroShift2LightingFrameWriter.LoopMaxFrames);
        Assert.Equal(sent[held], built.Upload[(72 * 3)..(96 * 3)]);
        TinyUz.Compress(built.Upload);
    }

    [Fact]
    public void The_captured_command_header_has_the_layout_we_send()
    {
        var captured = Decrypt(Convert.FromHexString(CapturedHeaderHex));
        var (frames, count, interval, leds) = Decode(RedHex);
        var ours = Decrypt(HydroShift2Protocol.EncodeRing(frames, count, (byte)interval, 5, leds));

        Assert.Equal(HydroShift2Protocol.CommandPushRgb, captured[0]);
        Assert.Equal(captured[..4], ours[..4]);
        // Params[0..4] stay zero; the payload length is big-endian at params[4..8].
        Assert.Equal(new byte[4], captured[8..12]);
        Assert.Equal(new byte[4], ours[8..12]);
        Assert.Equal(Convert.FromHexString(RedHex).Length, (captured[12] << 24) | (captured[13] << 16) | (captured[14] << 8) | captured[15]);
    }

    [Fact]
    public void A_ring_alone_upload_is_unchanged_by_the_wider_format()
    {
        var ring = Enumerable.Range(0, HydroShift2Protocol.RingLedCount * 3).Select(i => (byte)(i * 7)).ToArray();

        var payload = HydroShift2Protocol.EncodeRing(ring, 1, 1, 9).AsSpan(512).ToArray();

        Assert.Equal(new byte[] { 0, 1, 1, HydroShift2Protocol.RingLedCount }, payload[^4..]);
    }

    [Fact]
    public void An_upload_wider_than_the_ring_and_three_fans_is_refused()
    {
        Assert.Throws<ArgumentException>(() => HydroShift2Protocol.EncodeRing(new byte[(Leds + 24) * 3], 1, 1, 1, Leds + 24));
    }

    [Fact]
    public void The_structure_lists_the_ring_and_only_the_fans_that_report()
    {
        var structure = HydroShift2LightingDeviceProvider.BuildStructure(false, new[] { 0, 2 });

        Assert.Equal(
            new[] { "HydroShift II Pump Ring", "HydroShift II Fan 1", "HydroShift II Fan 3" },
            structure.DefaultZones.Select(z => z.Name).ToArray());
        Assert.Equal(
            new[] { HydroShift2LightingDeviceProvider.RingZoneId, HydroShift2LightingDeviceProvider.FanZoneId(0), HydroShift2LightingDeviceProvider.FanZoneId(2) },
            structure.DefaultZones.Select(z => z.Id).ToArray());
        Assert.All(structure.Segments.Skip(1), s => Assert.Equal(HydroShift2Protocol.FanLedCount, s.FrameLedCount));
    }

    [Fact]
    public void Without_fans_the_structure_is_the_ring_alone()
    {
        var structure = HydroShift2LightingDeviceProvider.BuildStructure(true);

        Assert.Equal(HydroShift2LightingDeviceProvider.RingZoneId, Assert.Single(structure.DefaultZones).Id);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public void A_fan_zone_id_names_its_slot(int slot, int expected) =>
        Assert.Equal(expected, HydroShift2LightingDeviceProvider.FanSlotOf(HydroShift2LightingDeviceProvider.FanZoneId(slot)));

    [Fact]
    public void The_ring_zone_is_not_a_fan() =>
        Assert.Equal(-1, HydroShift2LightingDeviceProvider.FanSlotOf(HydroShift2LightingDeviceProvider.RingZoneId));

    [Fact]
    public void A_loop_over_the_ring_and_two_fans_lays_each_zone_at_its_offset()
    {
        const string ring = "ring";
        const string fan1 = "fan1";
        const string fan3 = "fan3";
        var settings = new NexusSettings();
        byte[] Zone(int leds, byte r) => Enumerable.Range(0, leds * 3).Select(i => i % 3 == 0 ? r : (byte)0).ToArray();
        var frames = Enumerable.Range(0, 40).ToArray();
        var sources = new[]
        {
            new HydroShift2LightingFrameWriter.LoopSource(ring, 0, 24, frames.Select(_ => Zone(24, 10)).ToList()),
            new HydroShift2LightingFrameWriter.LoopSource(fan1, 24, 24, frames.Select(_ => Zone(24, 20)).ToList()),
            new HydroShift2LightingFrameWriter.LoopSource(fan3, 72, 24, frames.Select(_ => Zone(24, 30)).ToList()),
        };

        var built = HydroShift2LightingFrameWriter.BuildLoop(settings, sources, Leds, MasterBrightness.Resolve(settings));

        var first = built.Upload.AsSpan(0, Leds * 3).ToArray();
        Assert.Equal(10, first[0]);
        Assert.Equal(20, first[24 * 3]);
        // Slot 2 reported no speed, so its LEDs stay dark between fan 1 and fan 3.
        Assert.Equal(0, first[48 * 3]);
        Assert.Equal(30, first[72 * 3]);
    }

    [Fact]
    public void The_dashboard_preview_of_a_loop_is_cut_to_the_zone_it_belongs_to()
    {
        var frame = new byte[Leds * 3];
        frame[24 * 3] = 77;
        var sink = new LiveLedSink { Enabled = true };

        HydroShift2LightingFrameWriter.ReportLoopFrame(sink, "fan1", frame, null, 1, 50, 0, 24, 24);

        var shown = sink.TryGetFresh("fan1")!;
        Assert.Equal(24 * 3, shown.Length);
        Assert.Equal(77, shown[0]);
    }

    private static byte[] Decrypt(byte[] packet)
    {
#pragma warning disable CA5351 // Device firmware's cipher.
        using var des = DES.Create();
#pragma warning restore CA5351
        des.Key = "slv3tuzx"u8.ToArray();
        des.IV = des.Key;
        des.Mode = CipherMode.CBC;
        des.Padding = PaddingMode.PKCS7;
        using var decryptor = des.CreateDecryptor();
        return decryptor.TransformFinalBlock(packet, 0, 504);
    }
}
