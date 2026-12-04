using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nexus.Service.Tests.Store;
using Nexus.Service.Widgets;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppSourceRig;

namespace Nexus.Service.Tests.Widgets;

/// <summary>The Wingman root next to the Marketplace and side-load roots: not gated by Developer mode, last in shadow order, never a first-party app, never touched by the source migration.</summary>
public class AppWingmanRootTests : IDisposable
{
    private const string WingmanId = "local.wingman.clock";

    private readonly AppSourceRig _rig = new();
    private readonly string _wingmanRoot;
    private readonly AppRegistry _registry;

    public AppWingmanRootTests()
    {
        _wingmanRoot = Path.Combine(_rig.Base, "apps-wingman");
        _registry = new AppRegistry(
            () => new List<AppInstallPaths.Root>
            {
                new(_rig.UserRoot, AppInstallPaths.Source.User),
                new(_rig.BundledRoot, AppInstallPaths.Source.Bundled),
                new(_rig.LocalRoot, AppInstallPaths.Source.Local),
                new(_wingmanRoot, AppInstallPaths.Source.Wingman),
            },
            new AppLoadPolicy(_rig.Store, StoreTestSigning.PublicKeySpki, () => _rig.BundledRoot));
    }

    public void Dispose() => _rig.Dispose();

    private static string Write(string root, string id, string version = "1.0.0")
    {
        var dir = Path.Combine(root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["schema"] = "nexus.app/1",
            ["id"] = id,
            ["name"] = id,
            ["version"] = version,
            ["runtime"] = "sdk",
            ["sizes"] = new[] { "2x2" },
        }));
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default 1;");
        return dir;
    }

    [Fact]
    public void A_wingman_widget_loads_with_developer_mode_off_and_is_not_a_side_load()
    {
        Write(_wingmanRoot, WingmanId);
        _rig.Store.Update(s => s.AppSources.Seeded = true);

        Assert.True(_registry.TryGet(WingmanId, out var entry));
        Assert.Equal(AppOrigin.Wingman, entry.Origin);
        Assert.False(entry.SideLoaded);
        Assert.Empty(_registry.Off());
        Assert.Empty(new AppSideLoadConsent(_rig.Store).Missing(entry));
    }

    [Fact]
    public void A_wingman_widget_never_counts_as_first_party_so_cloud_hosts_stay_blocked()
    {
        Write(_wingmanRoot, WingmanId);

        Assert.True(_registry.TryGet(WingmanId, out var entry));
        Assert.False(entry.FirstParty);
        Assert.True(NexusCloudHosts.Blocks(entry, "api.hellonexus.com"));
        Assert.False(NexusCloudHosts.Blocks(entry, "example.com"));
    }

    [Theory]
    [InlineData("bundled")]
    [InlineData("user")]
    [InlineData("local")]
    public void A_wingman_copy_of_an_id_another_root_owns_is_refused_and_never_replaces_it(string owner)
    {
        _rig.Store.Update(s => { s.AppSources.Seeded = true; s.DeveloperMode = true; });
        var root = owner switch { "bundled" => _rig.BundledRoot, "user" => _rig.UserRoot, _ => _rig.LocalRoot };
        Write(root, WingmanId, "1.0.0");
        Write(_wingmanRoot, WingmanId, "9.0.0");

        _registry.Refresh();

        Assert.True(_registry.TryGet(WingmanId, out var entry));
        Assert.NotEqual(AppInstallPaths.Source.Wingman, entry.Source);
        Assert.Contains(_registry.Refused(), r => r.Id == WingmanId && r.Source == AppInstallPaths.Source.Wingman);
    }

    [Fact]
    public void A_wingman_folder_without_the_wingman_prefix_never_loads()
    {
        Write(_wingmanRoot, "com.example.other");

        Assert.False(_registry.TryGet("com.example.other", out _));
    }

    [Fact]
    public void The_source_migration_never_moves_or_records_a_wingman_widget()
    {
        var dir = Write(_wingmanRoot, WingmanId);
        Write(_rig.UserRoot, "com.example.legacy");
        var before = File.ReadAllText(Path.Combine(dir, "manifest.json"));

        _rig.Migration.Reconcile();

        Assert.True(Directory.Exists(dir));
        Assert.Equal(before, File.ReadAllText(Path.Combine(dir, "manifest.json")));
        Assert.DoesNotContain(WingmanId, _rig.Store.Load().AppSources.Apps.Keys);
        Assert.False(Directory.Exists(Path.Combine(_rig.LocalRoot, WingmanId)));
    }
}
