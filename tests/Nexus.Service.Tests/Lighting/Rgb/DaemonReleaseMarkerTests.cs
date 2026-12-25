using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

public class DaemonReleaseMarkerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-release-marker-" + Guid.NewGuid().ToString("N")[..8]);

    private static bool Trusted(string path) => true;

    public DaemonReleaseMarkerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void No_marker_means_no_release()
    {
        Assert.False(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow, Trusted));
    }

    [Fact]
    public void A_fresh_marker_releases_once()
    {
        File.WriteAllText(DaemonReleaseMarker.PathFor(_root), "1");

        Assert.True(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow, Trusted));
        Assert.False(File.Exists(DaemonReleaseMarker.PathFor(_root)));
        Assert.False(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow, Trusted));
    }

    [Fact]
    public void A_stale_marker_is_removed_without_releasing()
    {
        File.WriteAllText(DaemonReleaseMarker.PathFor(_root), "1");

        Assert.False(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow + DaemonReleaseMarker.MaxAge + TimeSpan.FromMinutes(1), Trusted));
        Assert.False(File.Exists(DaemonReleaseMarker.PathFor(_root)));
    }

    [Fact]
    public void A_marker_with_a_future_timestamp_is_removed_without_releasing()
    {
        var path = DaemonReleaseMarker.PathFor(_root);
        File.WriteAllText(path, "1");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow + TimeSpan.FromHours(6));

        Assert.False(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow, Trusted));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A_marker_not_owned_by_a_privileged_principal_is_removed_without_releasing()
    {
        File.WriteAllText(DaemonReleaseMarker.PathFor(_root), "1");

        Assert.False(DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow, _ => false));
        Assert.False(File.Exists(DaemonReleaseMarker.PathFor(_root)));
    }

    [Fact]
    public void The_owner_check_is_not_consulted_for_a_marker_that_is_already_too_old()
    {
        File.WriteAllText(DaemonReleaseMarker.PathFor(_root), "1");
        var asked = false;

        DaemonReleaseMarker.TryConsume(_root, DateTime.UtcNow + DaemonReleaseMarker.MaxAge + TimeSpan.FromMinutes(1), _ => { asked = true; return true; });

        Assert.False(asked);
    }

    [Fact]
    public void Discard_removes_a_marker_left_behind_and_ignores_a_missing_one()
    {
        DaemonReleaseMarker.Discard(_root);
        File.WriteAllText(DaemonReleaseMarker.PathFor(_root), "1");

        DaemonReleaseMarker.Discard(_root);

        Assert.False(File.Exists(DaemonReleaseMarker.PathFor(_root)));
    }

    [Fact]
    public void A_platform_with_no_marker_writer_never_trusts_one()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }
        var path = DaemonReleaseMarker.PathFor(_root);
        File.WriteAllText(path, "1");

        Assert.False(DaemonReleaseMarker.IsOwnerTrusted(path));
    }
}
