using Nexus.Service.PerfOverlay;

namespace Nexus.Service.Tests.PerfOverlay;

public class PerfOverlayRuntimeTests
{
    [Fact]
    public void Preview_lasts_one_lease_unless_renewed()
    {
        long now = 1000;
        var runtime = new PerfOverlayRuntime(() => now);
        runtime.SetPreview(true);
        Assert.True(runtime.PreviewActive);
        now += (long)PerfOverlayRuntime.PreviewLease.TotalMilliseconds - 1;
        Assert.True(runtime.PreviewActive);
        runtime.SetPreview(true);
        now += (long)PerfOverlayRuntime.PreviewLease.TotalMilliseconds - 1;
        Assert.True(runtime.PreviewActive);
        now += 2;
        Assert.False(runtime.PreviewActive);
    }

    [Fact]
    public void Release_ends_preview_at_once()
    {
        long now = 0;
        var runtime = new PerfOverlayRuntime(() => now);
        runtime.SetPreview(true);
        runtime.SetPreview(false);
        Assert.False(runtime.PreviewActive);
    }

    [Fact]
    public void PreviewChanged_fires_on_start_and_release_only()
    {
        long now = 0;
        var runtime = new PerfOverlayRuntime(() => now);
        var fired = 0;
        runtime.PreviewChanged += () => fired++;
        runtime.SetPreview(true);
        runtime.SetPreview(true);
        Assert.Equal(1, fired);
        runtime.SetPreview(false);
        runtime.SetPreview(false);
        Assert.Equal(2, fired);
    }

    [Fact]
    public void Renewing_an_expired_lease_is_a_new_start()
    {
        long now = 0;
        var runtime = new PerfOverlayRuntime(() => now);
        var fired = 0;
        runtime.PreviewChanged += () => fired++;
        runtime.SetPreview(true);
        now += (long)PerfOverlayRuntime.PreviewLease.TotalMilliseconds + 1;
        runtime.SetPreview(true);
        Assert.Equal(2, fired);
    }

    [Theory]
    [InlineData("ok", "ok")]
    [InlineData("in-use", "in-use")]
    [InlineData("failed", "failed")]
    [InlineData("bogus", "failed")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Hotkey_reports_map_to_known_states(string? reported, string expected)
    {
        var runtime = new PerfOverlayRuntime(() => 0);
        runtime.ReportHotkey(reported);
        Assert.Equal(expected, runtime.HotkeyStatus);
    }
}
