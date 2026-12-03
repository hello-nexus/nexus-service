using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Peripherals.Tryx.Panorama;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>Each split area draws the same overlay the full screen does, inside its own 1120 x 1080 box.</summary>
public sealed class TryxSplitOverlayTests
{
    private static readonly TryxOverlayLine Line = new("CPU", "47");

    private static TryxSplitAreaOverlay Area(
        IReadOnlyList<(double X, double Y)> positions, int color = 0xFFFFFF, string align = "left", int lines = 1)
        => TryxSplitAreaOverlay.Empty with
        {
            Lines = Enumerable.Repeat(Line, lines).ToList(),
            Positions = positions,
            ColorRgb = color,
            Align = align,
        };

    private readonly record struct Field(int Number, ulong Varint, byte[] Bytes);

    private static List<Field> Parse(byte[] data)
    {
        var list = new List<Field>();
        var pos = 0;
        ulong Read()
        {
            ulong v = 0;
            var shift = 0;
            while (true)
            {
                var b = data[pos++];
                v |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return v;
                shift += 7;
            }
        }
        while (pos < data.Length)
        {
            var tag = Read();
            var number = (int)(tag >> 3);
            if ((tag & 7) == 0)
            {
                list.Add(new Field(number, Read(), []));
            }
            else
            {
                var len = (int)Read();
                list.Add(new Field(number, 0, data[pos..(pos + len)]));
                pos += len;
            }
        }
        return list;
    }

    // Widgets of an f201 frame as (id, x, w, f6), read off the wire.
    private static List<(int Id, int X, int W, int F6)> Widgets(byte[] frame)
    {
        var payload = Parse(frame[8..]);
        var body = Parse(payload.Single(f => f.Number == 201).Bytes);
        var list = new List<(int, int, int, int)>();
        foreach (var widget in body.Where(f => f.Number == 1))
        {
            var fields = Parse(widget.Bytes);
            ulong V(int n) => fields.First(f => f.Number == n).Varint;
            list.Add(((int)V(1), (int)V(2), (int)V(4), (int)V(6)));
        }
        return list;
    }

    [Fact]
    public void A_right_area_item_lands_in_the_right_half_of_the_panel()
    {
        var frame = TryxRkProtocol.BuildSplitOverlay(TryxSplitAreaOverlay.Empty, Area([(0.0, 0.2)]));

        var widgets = Widgets(frame);
        Assert.NotEmpty(widgets);
        Assert.All(widgets, w => Assert.True(w.X >= 1120, $"x {w.X}"));
        Assert.All(widgets, w => Assert.True(w.X + w.W <= 2240));
    }

    [Fact]
    public void A_left_area_item_stays_in_the_left_half_even_at_the_far_edge()
    {
        var frame = TryxRkProtocol.BuildSplitOverlay(Area([(1.0, 0.2)], align: "right"), TryxSplitAreaOverlay.Empty);

        Assert.All(Widgets(frame), w => Assert.True(w.X + w.W <= 1120, $"x {w.X} w {w.W}"));
    }

    [Theory]
    [InlineData("left")]
    [InlineData("center")]
    [InlineData("right")]
    public void A_docked_stack_stays_inside_each_area_for_every_alignment(string align)
    {
        var x = align switch { "center" => 0.5, "right" => 0.94, _ => 0.06 };
        var stack = new[] { (x, 0.12), (x, 0.28), (x, 0.44), (x, 0.60) };

        var frame = TryxRkProtocol.BuildSplitOverlay(Area(stack, align: align, lines: 4), Area(stack, align: align, lines: 4));

        var widgets = Widgets(frame);
        Assert.Equal(16, widgets.Count);
        foreach (var w in widgets)
        {
            var area = w.Id / 100;
            var lo = (area - 1) * 1120;
            Assert.True(w.X >= lo && w.X + w.W <= lo + 1120, $"id {w.Id} x {w.X} w {w.W}");
        }
    }

    [Fact]
    public void Four_items_per_area_give_eight_widgets_each_with_their_own_ids()
    {
        var pos = new[] { (0.1, 0.1), (0.1, 0.3), (0.1, 0.5), (0.1, 0.7) };
        var frame = TryxRkProtocol.BuildSplitOverlay(Area(pos, lines: 4), Area(pos, lines: 4));

        var ids = Widgets(frame).Select(w => w.Id).ToList();
        Assert.Equal(16, ids.Count);
        Assert.Equal(16, ids.Distinct().Count());
        Assert.Equal(8, ids.Count(i => i is >= 100 and < 200));
        Assert.Equal(8, ids.Count(i => i is >= 200 and < 300));
    }

    [Fact]
    public void A_custom_rgb_color_reaches_the_text_elements()
    {
        var frame = TryxRkProtocol.BuildSplitOverlay(Area([(0.1, 0.1)], color: 0x336699), TryxSplitAreaOverlay.Empty);

        // f10 varint 0x336699 = 3368601: bytes 0x50 then the varint.
        Assert.True(frame.AsSpan().IndexOf(new byte[] { 0x50, 0x99, 0xCD, 0xCD, 0x01 }) >= 0);
    }

    [Fact]
    public void Badges_keep_their_widgets_and_ids_beside_the_overlay_items()
    {
        var withBadges = Area([(0.1, 0.1)]) with { CpuBadge = "CPU", GpuBadge = "GPU" };
        var plain = Area([(0.1, 0.1)]);

        var a = Widgets(TryxRkProtocol.BuildSplitOverlay(withBadges, TryxSplitAreaOverlay.Empty));
        var b = Widgets(TryxRkProtocol.BuildSplitOverlay(plain, TryxSplitAreaOverlay.Empty));

        Assert.Equal(b.Count + 1, a.Count);
        Assert.Contains(a, w => w.Id == 300);
    }

    [Fact]
    public void Rotation_180_trades_the_areas_and_mirrors_each_layout()
    {
        var left = Area([(0.1, 0.2)]);
        var upright = Widgets(TryxRkProtocol.BuildSplitOverlay(left, TryxSplitAreaOverlay.Empty));
        var turned = Widgets(TryxRkProtocol.BuildSplitOverlay(left, TryxSplitAreaOverlay.Empty, rotation: 180));

        Assert.All(upright, w => Assert.True(w.X < 1120));
        Assert.All(turned, w => Assert.True(w.X >= 1120));
        // Left alignment turns into right alignment once mirrored.
        Assert.NotEqual(upright[0].F6, turned[0].F6);
    }

    private static int WidgetY(byte[] frame, int id)
    {
        var body = Parse(Parse(frame[8..]).Single(f => f.Number == 201).Bytes);
        foreach (var widget in body.Where(f => f.Number == 1))
        {
            var fields = Parse(widget.Bytes);
            if ((int)fields.First(f => f.Number == 1).Varint == id) return (int)fields.First(f => f.Number == 3).Varint;
        }
        throw new InvalidOperationException("no such widget");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mirrored_badge_stays_inside_the_panel_for_both_sizes(bool large)
    {
        var area = TryxSplitAreaOverlay.Empty with { CpuBadge = "CPU", GpuBadge = "GPU", LargeBadge = large };
        var size = large ? 45 : 30;

        var upright = WidgetY(TryxRkProtocol.BuildSplitOverlay(area, TryxSplitAreaOverlay.Empty), 300);
        var turned = WidgetY(TryxRkProtocol.BuildSplitOverlay(area, TryxSplitAreaOverlay.Empty, rotation: 180), 300);

        // Two badge rows, each about twice its text size, must fit between the mirrored top edge and the panel bottom.
        Assert.True(turned >= 0 && turned + 2 * 2 * size <= 1080, $"y {turned}");
        Assert.True(turned > upright);
    }

    [Theory]
    [InlineData("""{"tryx":{"split":{"left":null}}}""")]
    [InlineData("""{"tryx":{"split":{"right":null,"enabled":true}}}""")]
    [InlineData("""{"tryx":{"split":{"leftMedia":null,"rightMedia":null}}}""")]
    [InlineData("""{"tryx":{"split":{"mediaAreas":null,"enabled":true}}}""")]
    [InlineData("""{"tryx":{"split":{"left":{"overlay":null}}}}""")]
    [InlineData("""{"tryx":{"split":{"left":{"overlay":{"items":null,"color":null,"align":null,"font":null}}}}}""")]
    [InlineData("""{"tryx":{"split":{"left":{"badgeSize":null,"sensors":null}}}}""")]
    [InlineData("""{"tryx":{"split":null}}""")]
    public void A_damaged_split_block_loads_and_saves_again_without_throwing(string json)
    {
        var loaded = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)!;

        Assert.NotNull(loaded.Tryx.Split.Left);
        Assert.NotNull(loaded.Tryx.Split.Left.Overlay.Items);
        var saved = JsonSerializer.Serialize(loaded, PersistenceJsonContext.Default.NexusSettings);
        Assert.NotNull(JsonSerializer.Deserialize(saved, PersistenceJsonContext.Default.NexusSettings));
    }

    private static NexusSettings Roundtripped(NexusSettings s)
        => JsonSerializer.Deserialize(
            JsonSerializer.Serialize(s, PersistenceJsonContext.Default.NexusSettings), PersistenceJsonContext.Default.NexusSettings)!;

    [Fact]
    public void An_area_overlay_round_trips_through_the_settings_file()
    {
        var settings = new NexusSettings();
        settings.Tryx.Split.Right.Overlay = new TryxSplitOverlaySettings
        {
            Items = [new TryxOverlaySensorItemSettings { Device = "gpu", SensorId = "gpu-temp", Label = "GPU", X = 0.25, Y = 0.5 }],
            Color = "#336699",
            Align = "right",
            Font = "roboto-bold",
            Size = 120,
            Docked = true,
        };

        var back = Roundtripped(settings).Tryx.Split.Right.Overlay;

        var item = Assert.Single(back.Items);
        Assert.Equal(("gpu", "gpu-temp", "GPU", 0.25, 0.5), (item.Device, item.SensorId, item.Label, item.X, item.Y));
        Assert.Equal(("#336699", "right", "roboto-bold", 120, true), (back.Color, back.Align, back.Font, back.Size, back.Docked));
    }

    [Fact]
    public void An_old_alpha_area_with_the_fixed_menu_loads_as_an_equivalent_overlay_and_is_not_written_back()
    {
        const string json = """
            {"tryx":{"split":{"enabled":true,"left":{"sensors":["cpu-temp","cpu-power","gpu-usage"],"color":"black","align":"center","font":"Orbitron-Regular","cpuBadge":true},"right":{"sensors":[],"color":"white","align":"left","font":"roboto-regular"}}}}
            """;

        var loaded = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)!;
        var left = TryxPanoramaHub.NormalizeSplitArea(loaded.Tryx.Split.Left);

        // cpu-power has no summary equivalent and drops out; black text becomes #000000; align carries over.
        Assert.Equal(["summary/cpu-temp", "summary/gpu-usage"], left.Overlay.Items.Select(i => i.SensorId));
        Assert.All(left.Overlay.Items, i => Assert.Equal("quick", i.Device));
        Assert.Equal("#000000", left.Overlay.Color);
        Assert.Equal("center", left.Overlay.Align);
        Assert.Equal("roboto-regular", left.Overlay.Font);
        Assert.True(left.CpuBadge);
        Assert.Null(left.Sensors);

        var reSaved = JsonSerializer.Serialize(Roundtripped(
            new NexusSettings { Tryx = new TryxSettings { Split = TryxPanoramaHub.NormalizeSplit(loaded.Tryx.Split) } }),
            PersistenceJsonContext.Default.NexusSettings);
        Assert.DoesNotContain("\"sensors\": [", reSaved.Replace("\"items\"", ""));
        Assert.DoesNotContain("Orbitron", reSaved);
    }

    [Fact]
    public void A_garbled_old_area_never_throws()
    {
        const string json = """{"tryx":{"split":{"left":{"sensors":["nope",null],"color":"pink","align":"up"},"right":null}}}""";

        var loaded = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)!;
        var clean = TryxPanoramaHub.NormalizeSplit(loaded.Tryx.Split);

        Assert.Empty(clean.Left.Overlay.Items);
        Assert.Equal("left", clean.Left.Overlay.Align);
    }

    [Fact]
    public void The_status_and_post_shapes_are_the_full_screen_overlay_plus_the_badge_options()
    {
        var request = JsonSerializer.Deserialize("""
            {"area":"right","overlay":{"items":[{"sensorId":"summary/cpu-temp","device":"quick","label":"CPU","x":0.4,"y":0.3}],"font":"roboto-bold","size":110,"color":"#336699","align":"center","docked":true},"cpuBadge":true,"gpuBadge":false,"badgeSize":"large"}
            """, AppJsonContext.Default.TryxSplitOverlayRequest)!;

        var area = TryxSplitRoutes.FromRequest(request);
        var snapshot = TryxSplitRoutes.BuildSnapshot(new TryxSplitSettings { Right = area });
        var json = JsonSerializer.Serialize(snapshot, AppJsonContext.Default.TryxSplitSnapshot);
        using var doc = JsonDocument.Parse(json);
        var right = doc.RootElement.GetProperty("right");
        var overlay = right.GetProperty("overlay");

        Assert.Equal("summary/cpu-temp", overlay.GetProperty("items")[0].GetProperty("sensorId").GetString());
        Assert.Equal(0.4, overlay.GetProperty("items")[0].GetProperty("x").GetDouble());
        Assert.Equal("#336699", overlay.GetProperty("color").GetString());
        Assert.Equal("center", overlay.GetProperty("align").GetString());
        Assert.Equal(110, overlay.GetProperty("size").GetInt32());
        Assert.True(overlay.GetProperty("docked").GetBoolean());
        Assert.True(right.GetProperty("cpuBadge").GetBoolean());
        Assert.Equal("large", right.GetProperty("badgeSize").GetString());
    }
}
