using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Xunit;

namespace Nexus.Service.Tests.Lighting;

public class MediaFramesEffectTests
{
    internal const double Anchor = 1_000_000;

    // Frame i is a flat 2x2 image whose red channel is 10 * (i + 1).
    internal static byte[] Frames(int count)
    {
        var data = new byte[count * 2 * 2 * 3];
        for (var i = 0; i < count; i++)
        {
            for (var p = 0; p < 4; p++)
            {
                data[(i * 4 + p) * 3] = (byte)(10 * (i + 1));
                data[(i * 4 + p) * 3 + 1] = (byte)i;
            }
        }
        return data;
    }

    private static MediaFramesEffect Make(int count, int fps, double anchor = Anchor, PostProcessState? pp = null) =>
        new(Frames(count), 2, 2, fps, pp, anchor);

    private static int RedAt(MediaFramesEffect fx, double tick, CanvasBuffer? canvas = null)
    {
        canvas ??= new CanvasBuffer(2, 2);
        fx.RenderFrame(canvas, tick);
        return canvas.GetPixel(0, 0).r;
    }

    [Fact]
    public void Frame_is_a_pure_function_of_the_tick_so_render_order_does_not_matter()
    {
        var ticks = new[] { 0.0, 50, 100, 450, 999, 1000, 1234, 99, 301, 2999 }.Select(t => Anchor + t).ToArray();
        var fresh = ticks.Select(t => RedAt(Make(5, 10), t)).ToArray();
        var one = Make(5, 10);
        var shuffled = ticks.Reverse().Select(t => RedAt(one, t)).Reverse().ToArray();
        Assert.Equal(fresh, shuffled);
    }

    [Fact]
    public void A_window_rendered_ahead_shows_the_same_frame_as_live_ticks()
    {
        var live = Make(7, 12);
        var ahead = Make(7, 12);
        var canvas = new CanvasBuffer(2, 2);
        for (var t = 0; t < 3000; t += 33)
        {
            var liveRed = RedAt(live, Anchor + t, canvas);
            Assert.Equal(liveRed, RedAt(ahead, Anchor + t + 0.0));
        }
    }

    [Fact]
    public void Loop_wraps_and_returns_to_the_first_frame()
    {
        var fx = Make(4, 10);
        Assert.Equal(10, RedAt(fx, Anchor));
        Assert.Equal(40, RedAt(fx, Anchor + 399));
        Assert.Equal(10, RedAt(fx, Anchor + 400));
        Assert.Equal(20, RedAt(fx, Anchor + 4100));
    }

    [Fact]
    public void Non_integer_frame_durations_keep_their_boundaries()
    {
        // 3 fps is 333.33 ms per frame.
        var fx = Make(3, 3);
        Assert.Equal(10, RedAt(fx, Anchor + 333));
        Assert.Equal(20, RedAt(fx, Anchor + 334));
        Assert.Equal(30, RedAt(fx, Anchor + 667));
        Assert.Equal(10, RedAt(fx, Anchor + 1001));
    }

    [Fact]
    public void A_new_effect_restarts_at_the_first_frame_from_its_own_anchor()
    {
        var first = Make(4, 10);
        Assert.Equal(30, RedAt(first, Anchor + 250));
        var next = Make(4, 10, anchor: Anchor + 250);
        Assert.Equal(10, RedAt(next, Anchor + 250));
        Assert.Equal(20, RedAt(next, Anchor + 350));
    }

    [Fact]
    public void A_tick_before_the_anchor_shows_the_first_frame_and_a_huge_clock_jump_stays_in_phase()
    {
        var fx = Make(4, 10);
        Assert.Equal(10, RedAt(fx, Anchor - 5000));
        Assert.Equal(10 * (((long)(86_400_000L / 100)) % 4 + 1), RedAt(fx, Anchor + 86_400_000));
    }

    [Fact]
    public void A_single_frame_item_is_not_animated()
    {
        Assert.False(Make(1, 10).IsAnimated);
        Assert.False(Make(4, 0).IsAnimated);
        Assert.True(Make(4, 10).IsAnimated);
    }

    [Fact]
    public void Post_process_changes_change_the_signature_the_engine_watches()
    {
        var pp = new PostProcessState();
        var fx = Make(4, 10, pp: pp);
        var before = fx.ParamsSignature;
        pp.Set(0.3f, 0f, 1f, 1f);
        Assert.NotEqual(before, fx.ParamsSignature);
        var hue = fx.ParamsSignature;
        pp.Set(0.3f, 0f, 1f, 1f, flipX: true);
        Assert.NotEqual(hue, fx.ParamsSignature);
    }
}
