using Nexus.Service.Media;
using Nexus.Service.Peripherals.CorsairLink;
using Nexus.Service.Peripherals.Nzxt;
using Nexus.Service.Peripherals.Ryujin;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests;

/// <summary>The optional upload "crop" field on the Ryujin, Corsair and Kraken screen routes.</summary>
public class MediaCropperUploadTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParseOptional_AbsentField_IsValidAndUncropped(string? raw)
    {
        Assert.True(CropRect.TryParseOptional(raw, out var crop));
        Assert.Null(crop);
    }

    [Fact]
    public void TryParseOptional_ValidField_ParsesWithOrientation()
    {
        Assert.True(CropRect.TryParseOptional("0.1,0.2,0.5,0.4,90,1", out var crop));
        Assert.Equal(new CropRect(0.1, 0.2, 0.5, 0.4, 90, true), crop);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("0,0,0,1")]
    [InlineData("0.5,0,0.8,1")]
    [InlineData("0,0,1,1,45,0")]
    [InlineData("NaN,0,1,1")]
    public void TryParseOptional_MalformedField_IsRefused(string raw)
    {
        Assert.False(CropRect.TryParseOptional(raw, out var crop));
        Assert.Null(crop);
    }

    [Fact]
    public void Ryujin_GifFilter_CropsBeforeTheScreenFit()
    {
        var args = RyujinGifEncoder.Arguments("in.mp4", "out.gif", new CropRect(0.25, 0, 0.5, 1, 90, false));
        var filter = args[System.Array.IndexOf(args, "-vf") + 1];
        Assert.StartsWith("transpose=1,crop=iw*0.5:ih*1:iw*0.25:ih*0,fps=", filter);
        Assert.Contains($"scale={RyujinWhiteProtocol.Width}:{RyujinWhiteProtocol.Height}", filter);
    }

    [Fact]
    public void Ryujin_GifFilter_IsUnchangedWithoutACrop()
    {
        var args = RyujinGifEncoder.Arguments("in.mp4", "out.gif");
        var filter = args[System.Array.IndexOf(args, "-vf") + 1];
        Assert.StartsWith("fps=", filter);
        Assert.Equal(filter, RyujinGifEncoder.Arguments("in.mp4", "out.gif", new CropRect(0, 0, 1, 1))[System.Array.IndexOf(args, "-vf") + 1]);
    }

    [Fact]
    public void Ryujin_AviCropPrefix_IsEmptyForNoneAndIdentity()
    {
        Assert.Equal("", RyujinMediaEncoder.CropPrefix(null));
        Assert.Equal("", RyujinMediaEncoder.CropPrefix(new CropRect(0, 0, 1, 1)));
        Assert.Equal("hflip,crop=iw*0.5:ih*0.5:iw*0:ih*0.5,", RyujinMediaEncoder.CropPrefix(new CropRect(0, 0.5, 0.5, 0.5, 0, true)));
    }

    [Theory]
    [InlineData(false, 640, 480)]
    [InlineData(true, 320, 240)]
    public void Ryujin_State_ReportsTheDriversScreenSize(bool white, int width, int height)
    {
        var profile = white ? RyujinDisplayProfile.White : RyujinDisplayProfile.Extreme;
        var state = DevicesRoutes.BuildRyujinDisplayState(new Nexus.Service.Persistence.RyujinDisplaySettings(), true, null, profile);
        Assert.Equal(width, state.ScreenWidth);
        Assert.Equal(height, state.ScreenHeight);
    }

    [Fact]
    public void Corsair_Filter_CropsThenScalesToThePanel()
    {
        var scale = $"scale={CorsairLinkLcd.PanelWidth}:{CorsairLinkLcd.PanelHeight}";
        Assert.Equal(scale, CorsairLinkLcdMediaLibrary.VideoFilter(null));
        Assert.Equal(scale, CorsairLinkLcdMediaLibrary.VideoFilter(new CropRect(0, 0, 1, 1)));
        Assert.Equal($"crop=iw*0.5:ih*1:iw*0.25:ih*0,{scale}", CorsairLinkLcdMediaLibrary.VideoFilter(new CropRect(0.25, 0, 0.5, 1)));
    }

    [Fact]
    public void Kraken_Fit_CropsThenCoverFitsToThePanel()
    {
        const string fit = "scale=640:640:force_original_aspect_ratio=increase:flags=lanczos,crop=640:640";
        Assert.Equal($"[0:v]{fit}", KrakenGif.FitFilter(640, 640, null));
        Assert.Equal($"[0:v]{fit}", KrakenGif.FitFilter(640, 640, new CropRect(0, 0, 1, 1)));
        Assert.Equal($"[0:v]hflip,transpose=1,crop=iw*0.5:ih*0.5:iw*0.25:ih*0.25,{fit}", KrakenGif.FitFilter(640, 640, new CropRect(0.25, 0.25, 0.5, 0.5, 90, true)));
    }
}
