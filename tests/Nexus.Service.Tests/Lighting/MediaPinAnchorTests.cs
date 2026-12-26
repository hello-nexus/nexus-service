using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Media;
using Nexus.Service.Models.Media;
using Nexus.Service.Sockets;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using System.Text.Json;

namespace Nexus.Service.Tests.Lighting;

/// <summary>Every media pin, and a media global showing the same item, shares one start anchor owned by the provider.</summary>
public sealed class MediaPinAnchorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-media-anchor-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonConfigStore _config;
    private readonly LightingEngine _engine = new();
    private readonly GpuContext _gpu = new(160, 90);
    private readonly MediaLibrary _media;
    private readonly LightingProvider _provider;

    public MediaPinAnchorTests()
    {
        Directory.CreateDirectory(_dir);
        _config = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        _media = new MediaLibrary(Path.Combine(_dir, "media"));
        _provider = new LightingProvider(_config, _engine, new LightingOutputHub(), _gpu, _media,
            new Nexus.Service.Platform.DefaultMonitorEnumerator());
    }


    // Waits for the wall clock to tick over so a rebuilt anchor would differ from the old one.
    private static void AdvanceClock()
    {
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > start);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _gpu.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private void AddItem(string id)
    {
        var item = new MediaItem { Id = id, Name = id, Type = "animated", Frames = 6, Fps = 10, Width = 2, Height = 2 };
        Directory.CreateDirectory(_media.GetItemDir(id));
        File.WriteAllText(Path.Combine(_media.GetItemDir(id), "meta.json"), JsonSerializer.Serialize(item, AppJsonContext.Default.MediaItem));
        File.WriteAllBytes(_media.GetFramesBinPath(id), new byte[6 * 12]);
    }

    private void PinMedia(string id) => _config.Update(s =>
    {
        s.Lighting.LastMediaId = id;
        s.Lighting.DevicePins["dev"] = new DevicePin { Kind = DevicePinKinds.Media };
    });

    private MediaFramesEffect Build() => Assert.IsType<MediaFramesEffect>(_engine.PinEffectFactory!(LightingEngine.MediaPinKey, null));

    [Fact]
    public void Pin_builds_for_one_item_share_an_anchor_that_unrelated_rebuilds_keep()
    {
        AddItem("clip-a");
        PinMedia("clip-a");
        var first = Build();
        var tagBefore = _engine.PinLookTag!(LightingEngine.MediaPinKey);
        AdvanceClock();
        _config.Update(s => s.Lighting.MusicReactive = !s.Lighting.MusicReactive);
        var second = Build();

        Assert.Equal(first.AnchorMs, second.AnchorMs);
        Assert.Equal(tagBefore, _engine.PinLookTag!(LightingEngine.MediaPinKey));
    }

    [Fact]
    public void A_new_item_gets_a_new_anchor_and_a_new_pin_tag()
    {
        AddItem("clip-a");
        AddItem("clip-b");
        PinMedia("clip-a");
        var first = Build();
        var tagA = _engine.PinLookTag!(LightingEngine.MediaPinKey);
        AdvanceClock();

        _config.Update(s => s.Lighting.LastMediaId = "clip-b");

        Assert.True(Build().AnchorMs > first.AnchorMs);
        Assert.NotEqual(tagA, _engine.PinLookTag!(LightingEngine.MediaPinKey));
    }

    [Fact]
    public void A_media_global_and_the_pins_showing_the_same_item_share_the_anchor()
    {
        AddItem("clip-a");
        PinMedia("clip-a");

        Assert.True(_provider.StartMedia("clip-a"));

        var global = Assert.IsType<MediaFramesEffect>(_engine.CurrentEffect);
        Assert.Equal(global.AnchorMs, Build().AnchorMs);
    }
}
