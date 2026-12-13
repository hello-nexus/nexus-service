using Nexus.Service.Models.Sensors;

namespace Nexus.Service.Fps;

public interface IFpsProvider : IDisposable
{
    /// <summary>Registers or clears one named source's demand for capture. Capture
    /// runs while any source wants it; call with the same source id every tick
    /// (idempotent) so ownership never lapses between two independent callers.</summary>
    void SetDemand(string source, bool wanted);
    HardwareComponent GetComponent();

    /// <summary>The instantaneous fps from the same rolling-window calculator
    /// GetComponent()'s fps/current sensor reads - accurate because it only
    /// needs inter-present spacing, unlike counting presents into wall-clock
    /// seconds (DxgKrnl delivers presents in delayed/batched ETW flushes, so
    /// a wall-clock bucket can lose frames to a later batch permanently).
    /// False when capture is not running, no target pid is set, or the last
    /// present is older than the staleness window; fps is 0 in that case.</summary>
    bool TryReadCurrentFps(out double fps);

    /// <summary>Frame pacing over the last <paramref name="window"/> of presents; false under the same conditions as <see cref="TryReadCurrentFps"/>.</summary>
    bool TryReadFramePacing(TimeSpan window, out FramePacing? pacing)
    {
        pacing = null;
        return false;
    }

    /// <summary>Average and worst frame time over the last <paramref name="window"/>; false under the same conditions as <see cref="TryReadCurrentFps"/>, or when the window holds fewer than two frame intervals.</summary>
    bool TryReadFrameStats(TimeSpan window, out FrameStats? stats)
    {
        stats = null;
        return false;
    }

    /// <summary>
    /// The presents newer than <paramref name="cursor"/> (0 = the last <paramref name="maxAge"/>); false under the same conditions as
    /// <see cref="TryReadCurrentFps"/>. Each call keeps the capture delivering presents within milliseconds for a few seconds.
    /// </summary>
    bool TryReadFramesSince(long cursor, TimeSpan maxAge, out LiveFrames? frames)
    {
        frames = null;
        return false;
    }
}
