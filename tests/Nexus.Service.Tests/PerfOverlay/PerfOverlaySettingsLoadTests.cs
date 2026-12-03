using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.PerfOverlay;

public sealed class PerfOverlaySettingsLoadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-perf-overlay-load-" + Guid.NewGuid().ToString("N")[..8]);

    public PerfOverlaySettingsLoadTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Settings_written_with_the_removed_fields_still_load()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, $$"""
            {
              "schemaVersion": {{NexusSettings.CurrentSchemaVersion}},
              "perfOverlay": {
                "enabled": true,
                "show": "games",
                "intervalMs": 250,
                "hidden": true,
                "corner": "bottom-right",
                "showRam": false
              }
            }
            """);

        using var store = new JsonConfigStore(path);
        var s = store.Load().PerfOverlay;

        Assert.False(File.Exists(path + ".corrupt"));
        Assert.True(s.Enabled);
        Assert.Equal("bottom-right", s.Corner);
        Assert.False(s.ShowRam);
    }
}
