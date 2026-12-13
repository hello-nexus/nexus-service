using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Lighting;
using Nexus.Service.Mcp.Tools;
using SkiaSharp;
using Xunit;

namespace Nexus.Service.Tests.Lighting;

public sealed class AppPaletteTests
{
    private static byte[] Png(int size, Func<int, int, SKColor> pixel)
    {
        using var bitmap = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                bitmap.SetPixel(x, y, pixel(x, y));
            }
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void Dominant_colors_come_most_common_first_and_skip_background_and_greys()
    {
        // Left half orange, then blue, then a small green block; black border, white corner, transparent tail.
        var png = Png(128, (x, y) =>
        {
            if (x < 6 || y < 6)
            {
                return new SKColor(0, 0, 0);
            }
            if (x > 120 && y > 120)
            {
                return new SKColor(255, 255, 255);
            }
            if (y > 110)
            {
                return new SKColor(0, 0, 0, 0);
            }
            if (x < 60)
            {
                return new SKColor(255, 128, 0);
            }
            return x < 100 ? new SKColor(0, 64, 255) : new SKColor(0, 200, 60);
        });

        var colors = AppPalette.Extract(png)!;

        Assert.Equal(3, colors.Count);
        Assert.InRange(colors[0].H, 0.07f, 0.10f);
        Assert.InRange(colors[1].H, 0.60f, 0.68f);
        Assert.InRange(colors[2].H, 0.35f, 0.43f);
        Assert.All(colors, c => Assert.True(c.S >= 0.25f && c.V >= 0.2f));
        Assert.True(colors[0].Share > colors[2].Share);
    }

    [Fact]
    public void A_grey_only_icon_still_yields_a_color()
    {
        var png = Png(32, (x, _) => x < 16 ? new SKColor(40, 40, 40) : new SKColor(200, 200, 200));

        var colors = AppPalette.Extract(png)!;

        Assert.Equal(2, colors.Count);
        Assert.All(colors, c => Assert.True(c.S < 0.1f));
    }

    [Fact]
    public void Near_identical_hues_collapse_to_one_color()
    {
        var png = Png(32, (x, _) => x < 16 ? new SKColor(255, 0, 0) : new SKColor(255, 20, 0));

        Assert.Single(AppPalette.Extract(png)!);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 1, 2, 3, 4 })]
    public void Undecodable_bytes_give_null(byte[] bytes)
    {
        Assert.Null(AppPalette.Extract(bytes));
    }

    [Fact]
    public void A_fully_transparent_icon_gives_null()
    {
        Assert.Null(AppPalette.Extract(Png(16, (_, _) => new SKColor(255, 0, 0, 0))));
    }

    [Fact]
    public void Three_colors_offer_blend_three_way_and_solid_with_wheel_scale_params()
    {
        var colors = new List<PaletteColor>
        {
            new(255, 0, 0, 0f, 1f, 1f, 0.5f),
            new(0, 255, 0, 0.33f, 1f, 1f, 0.3f),
            new(0, 0, 255, 0.66f, 1f, 1f, 0.2f),
        };

        var looks = GetAppPaletteTool.BuildLooks(colors);

        Assert.Equal(new[] { "gradientlinear", "gradienttri", "gradientlinear" }, looks.Select(l => l.Effect));
        Assert.Equal(0.66f, looks[1].Params["cHue"]);
        Assert.Equal(0.33f, looks[0].Params["bHue"]);
        Assert.Equal(looks[2].Params["aHue"], looks[2].Params["bHue"]);
    }

    [Fact]
    public void One_color_dims_the_second_stop()
    {
        var looks = GetAppPaletteTool.BuildLooks(new List<PaletteColor> { new(255, 0, 0, 0f, 1f, 1f, 1f) });

        Assert.Equal(2, looks.Count);
        Assert.Equal(1f, looks[0].Params["aVal"]);
        Assert.Equal(0.55f, looks[0].Params["bVal"]);
    }
}
