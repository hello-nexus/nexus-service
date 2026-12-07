using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class DaemonReleaseMarkerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-release-marker-" + Guid.NewGuid().ToString("N")[..8]);

    public DaemonReleaseMarkerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void No_marker_means_no_release()
    {
        Assert.False(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow));
    }

    [Fact]
    public void A_fresh_marker_releases_once()
    {
        File.WriteAllText(DaemonReleaseMarker.PathFor(_root), "1");

        Assert.True(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow));
        Assert.False(File.Exists(DaemonReleaseMarker.PathFor(_root)));
        Assert.False(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow));
    }

    [Fact]
    public void A_stale_marker_is_removed_without_releasing()
    {
        File.WriteAllText(DaemonReleaseMarker.PathFor(_root), "1");

        Assert.False(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow + DaemonReleaseMarker.MaxAge + TimeSpan.FromMinutes(1)));
        Assert.False(File.Exists(DaemonReleaseMarker.PathFor(_root)));
    }
}
