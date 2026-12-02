using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Store;
using Nexus.Service.Tests.Store;
using Nexus.Service.Widgets;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppSourceRig;

namespace Nexus.Service.Tests.Widgets;

/// <summary>Review fixes: permanent pre-existing status, content-bound receipts, one app id in one list, bounded content hash, shared gates.</summary>
public class AppSourceHardeningTests : IDisposable
{
    private readonly AppSourceRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private bool Loaded(string id) => _rig.Registry.TryGet(id, out _);

    private async Task PassAsync(TimeSpan advance)
    {
        await _rig.Migration.ClassifyAsync(CancellationToken.None);
        _rig.Now += advance;
    }

    // ---- pre-existing status survives a missed pass ----

    [Fact]
    public void A_pass_that_cannot_read_a_manifest_keeps_the_app_pre_existing_and_loading_afterwards()
    {
        _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        var manifest = Path.Combine(_rig.UserRoot, HyteId, "manifest.json");
        var good = File.ReadAllText(manifest);

        File.WriteAllText(manifest, "{ truncated");
        _rig.Migration.Reconcile();
        File.WriteAllText(manifest, good);
        _rig.Migration.Reconcile();

        Assert.True(_rig.Store.Load().AppSources.Apps[HyteId].Preexisting);
        Assert.True(Loaded(HyteId));
    }

    [Fact]
    public void A_pass_that_runs_mid_swap_with_the_folder_missing_keeps_the_app_pre_existing()
    {
        var dir = _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        var aside = dir + ".replaced";
        Directory.Move(dir, aside);

        _rig.Migration.Reconcile();
        Directory.Move(aside, dir);
        _rig.Migration.Reconcile();

        Assert.True(_rig.Store.Load().AppSources.Apps[HyteId].Preexisting);
        Assert.True(Loaded(HyteId));
    }

    [Fact]
    public void A_pass_during_the_installers_delete_then_copy_window_keeps_the_app_pre_existing()
    {
        var dir = _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        Directory.Delete(dir, recursive: true);

        _rig.Migration.Reconcile();
        _rig.InstallReal(HyteId);
        _rig.Registry.Refresh();

        Assert.True(Loaded(HyteId));
        Assert.True(_rig.Store.Load().AppSources.Apps[HyteId].Preexisting);
    }

    // ---- receipts bound to content ----

    [Fact]
    public void An_edited_served_file_demotes_a_receipted_app_to_unverified_without_holding_it_back()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var dir = _rig.InstallCurrent(HyteId, _rig.UserRoot);
        var version = ReadVersion(Path.Combine(dir, "manifest.json"));
        WriteStoreReceipt(dir, HyteId, version);
        _rig.Registry.Refresh();
        Assert.Equal(AppOrigin.Marketplace, _rig.Registry.TryGet(HyteId, out var before) ? before.Origin : AppOrigin.Local);

        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default function Edited() {}");
        _rig.Registry.Refresh();

        Assert.True(_rig.Registry.TryGet(HyteId, out var after));
        Assert.Equal(AppOrigin.Legacy, after.Origin);
    }

    [Fact]
    public void A_deleted_served_file_demotes_a_receipted_app_without_holding_it_back()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var dir = _rig.InstallReal(AquariumId);
        WriteStoreReceipt(dir, AquariumId, "1.0.0");
        File.Delete(Path.Combine(dir, "assets", "icon.svg"));

        _rig.Registry.Refresh();

        Assert.True(_rig.Registry.TryGet(AquariumId, out var entry));
        Assert.Equal(AppOrigin.Legacy, entry.Origin);
    }

    [Fact]
    public void A_receipt_with_no_recorded_file_hashes_is_not_marketplace_provenance_but_does_not_hold_the_app_back()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var dir = _rig.InstallCurrent(HyteId, _rig.UserRoot);
        var sha = new string('c', 64);
        var version = ReadVersion(Path.Combine(dir, "manifest.json"));
        AppReceipts.Write(dir, new AppReceipt
        {
            Kind = AppReceiptKinds.Store, AppId = HyteId, Version = version, ManifestSha256 = AppReceipts.ManifestHash(dir),
            Sha256 = sha, Signature = StoreTestSigning.Sign(HyteId, version, sha),
        });

        _rig.Registry.Refresh();

        Assert.True(_rig.Registry.TryGet(HyteId, out var entry));
        Assert.Equal(AppOrigin.Legacy, entry.Origin);
    }

    [Fact]
    public void A_bundled_copy_receipt_needs_a_bundled_source_with_that_id()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var dir = _rig.InstallReal(IBuyPowerId);
        AppReceipts.Write(dir, new AppReceipt
        {
            Kind = AppReceiptKinds.BundledCopy, AppId = IBuyPowerId, Version = ReadVersion(Path.Combine(dir, "manifest.json")),
            ManifestSha256 = AppReceipts.ManifestHash(dir), Files = AppReceipts.HashFiles(dir),
        });

        _rig.Registry.Refresh();
        Assert.False(Loaded(IBuyPowerId));

        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.Registry.Refresh();
        Assert.True(_rig.Registry.TryGet(IBuyPowerId, out var entry));
        Assert.Equal(AppInstallPaths.Source.User, entry.Source);
        Assert.Equal(AppOrigin.BundledCopy, entry.Origin);
    }

    [Fact]
    public async Task A_folder_named_like_a_bundled_app_with_other_content_is_not_a_bundled_copy_and_never_moves()
    {
        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.InstallReal(IBuyPowerId);
        File.WriteAllText(Path.Combine(_rig.UserRoot, IBuyPowerId, "widget.mjs"), "export default function Other() {}");
        _rig.Migration.Reconcile();
        _rig.Probes[IBuyPowerId] = Absent;

        for (var i = 0; i < 4; i++) await PassAsync(TimeSpan.FromHours(25));

        Assert.Equal(AppSourceStates.Pending, _rig.Store.Load().AppSources.Apps[IBuyPowerId].State);
        Assert.True(Loaded(IBuyPowerId));
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
    }

    // ---- one id, one list ----

    [Fact]
    public void An_id_that_loads_is_never_also_off_even_when_a_side_loaded_copy_exists_with_developer_mode_off()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.InstallReal(IBuyPowerId, _rig.LocalRoot);
        _rig.Registry.Refresh();

        Assert.True(_rig.Registry.TryGet(IBuyPowerId, out var entry));
        Assert.Equal(AppOrigin.Bundled, entry.Origin);
        Assert.DoesNotContain(_rig.Registry.Off(), o => o.Id == IBuyPowerId);
        Assert.Contains(_rig.Registry.Refused(), r => r.Id == IBuyPowerId && r.Source == AppInstallPaths.Source.Local);
    }

    [Fact]
    public void A_refused_side_load_never_becomes_the_loaded_app()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        _rig.InstallReal(HyteId, _rig.BundledRoot);
        var local = _rig.InstallReal(HyteId, _rig.LocalRoot);
        File.WriteAllText(Path.Combine(local, "widget.mjs"), "export default function Impostor() {}");
        _rig.SetDeveloperMode(true);

        Assert.True(_rig.Registry.TryGet(HyteId, out var entry));
        Assert.Equal(AppInstallPaths.Source.Bundled, entry.Source);
        Assert.StartsWith(_rig.BundledRoot, entry.RootPath);
    }

    // ---- receipts cover only what the app serves ----

    [Theory]
    [InlineData(".DS_Store")]
    [InlineData("Thumbs.db")]
    [InlineData("desktop.ini")]
    [InlineData("._icon.svg")]
    public void OS_junk_and_extra_files_never_void_a_receipt(string junk)
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var dir = _rig.InstallReal(AquariumId);
        WriteStoreReceipt(dir, AquariumId, "1.0.0");

        File.WriteAllText(Path.Combine(dir, junk), "x");
        File.WriteAllText(Path.Combine(dir, "assets", junk), "x");
        File.WriteAllText(Path.Combine(dir, "sidecar.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "node_modules.txt"), "x");
        _rig.Registry.Refresh();

        Assert.True(_rig.Registry.TryGet(AquariumId, out var entry));
        Assert.Equal(AppOrigin.Marketplace, entry.Origin);
    }

    [Fact]
    public void The_receipt_lists_only_served_files()
    {
        var dir = _rig.InstallReal(AvatarId);
        File.WriteAllText(Path.Combine(dir, "assets", ".DS_Store"), "x");

        var listed = AppReceipts.HashFiles(dir).Select(f => f.Path).ToList();

        Assert.Equal(new[] { "assets/icon.svg", "assets/ina.nxpack.key", "manifest.json", "widget.mjs" }, listed);
    }

    [Fact]
    public async Task An_edited_widget_in_a_receipted_app_keeps_loading_and_the_store_path_re_classifies_it()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var dir = _rig.InstallCurrent(HyteId, _rig.UserRoot);
        var version = ReadVersion(Path.Combine(dir, "manifest.json"));
        WriteStoreReceipt(dir, HyteId, version);
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default function Edited() {}");
        _rig.Registry.Refresh();
        Assert.Equal(AppOrigin.Legacy, _rig.Registry.TryGet(HyteId, out var held) ? held.Origin : AppOrigin.Local);

        _rig.Migration.Reconcile();
        Assert.True(Loaded(HyteId));
        _rig.Probes[HyteId] = Known(version, HyteId);
        await _rig.Migration.ClassifyAsync(CancellationToken.None);

        Assert.True(_rig.Registry.TryGet(HyteId, out var after));
        Assert.Equal(AppOrigin.Marketplace, after.Origin);
    }

    [Fact]
    public async Task A_receipted_app_the_store_reports_absent_is_never_moved()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var dir = _rig.InstallCurrent(HyteId, _rig.UserRoot);
        WriteStoreReceipt(dir, HyteId, ReadVersion(Path.Combine(dir, "manifest.json")));
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default function Edited() {}");
        _rig.Migration.Reconcile();
        _rig.Probes[HyteId] = Absent;

        for (var i = 0; i < 4; i++) await PassAsync(TimeSpan.FromHours(25));

        Assert.True(Loaded(HyteId));
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
    }

    // ---- content hash scope ----

    [Fact]
    public void The_content_hash_ignores_node_modules_source_maps_and_source_files_but_sees_what_is_served()
    {
        var dir = _rig.InstallReal(AvatarId, _rig.LocalRoot);
        File.WriteAllText(Path.Combine(dir, "manifest.json"), File.ReadAllText(Path.Combine(dir, "manifest.json")).Replace("\"runtime\": \"sdk\"", "\"runtime\": \"sdk\", \"renderers\": [\"renderer.mjs\"]"));
        File.WriteAllText(Path.Combine(dir, "renderer.mjs"), "export default 1;");
        Directory.CreateDirectory(Path.Combine(dir, "node_modules", "dep"));
        File.WriteAllText(Path.Combine(dir, "node_modules", "dep", "index.js"), "1");
        var baseline = AppRegistry.ComputeContentHash(dir);

        File.WriteAllText(Path.Combine(dir, "node_modules", "dep", "index.js"), "2");
        File.WriteAllText(Path.Combine(dir, "widget.mjs.map"), "{}");
        File.WriteAllText(Path.Combine(dir, "index.tsx"), "changed");
        File.WriteAllText(Path.Combine(dir, "other.js"), "unserved");
        Assert.Equal(baseline, AppRegistry.ComputeContentHash(dir));

        File.WriteAllText(Path.Combine(dir, "renderer.mjs"), "export default 2;");
        var afterRenderer = AppRegistry.ComputeContentHash(dir);
        Assert.NotEqual(baseline, afterRenderer);

        File.WriteAllText(Path.Combine(dir, "assets", "new.png"), "png");
        var afterAsset = AppRegistry.ComputeContentHash(dir);
        Assert.NotEqual(afterRenderer, afterAsset);

        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default 3;");
        Assert.NotEqual(afterAsset, AppRegistry.ComputeContentHash(dir));
    }

    [Fact]
    public void A_renderer_path_that_escapes_the_app_is_not_hashed()
    {
        var dir = _rig.InstallReal(AvatarId, _rig.LocalRoot);
        var outside = Path.Combine(_rig.Base, "secret.mjs");
        File.WriteAllText(outside, "a");
        File.WriteAllText(Path.Combine(dir, "manifest.json"), File.ReadAllText(Path.Combine(dir, "manifest.json")).Replace("\"runtime\": \"sdk\"", "\"runtime\": \"sdk\", \"renderers\": [\"../../secret.mjs\"]"));
        var first = AppRegistry.ComputeContentHash(dir);

        File.WriteAllText(outside, "b");

        Assert.Equal(first, AppRegistry.ComputeContentHash(dir));
    }

    // ---- newcomers can move ----

    [Fact]
    public async Task A_held_back_newcomer_the_store_has_never_heard_of_moves_like_any_other_app()
    {
        _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();
        Assert.False(Loaded(AvatarId));
        _rig.Probes[AvatarId] = Absent;

        await PassAsync(TimeSpan.FromHours(25));
        await PassAsync(TimeSpan.FromHours(25));

        Assert.False(Directory.Exists(Path.Combine(_rig.UserRoot, AvatarId)));
        Assert.True(Directory.Exists(Path.Combine(_rig.LocalRoot, AvatarId)));
        Assert.Equal(AvatarId, _rig.Store.Load().AppSources.Moved.Single().Id);
        Assert.Equal("Avatar", _rig.Store.Load().AppSources.Moved.Single().Name);
    }

    // ---- shared gates and the rescan timer ----

    [Fact]
    public async Task Install_waits_for_the_same_gate_the_migration_move_takes()
    {
        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.Registry.Refresh();
        var installer = new AppInstaller(_rig.Registry, new Nexus.Service.Sensors.OemInfo(), userRootOverride: () => _rig.UserRoot);
        var gate = AppInstallGates.For(IBuyPowerId);

        await gate.WaitAsync();
        var blocked = Task.Run(() => installer.Install(IBuyPowerId));
        await Task.Delay(300);
        Assert.False(blocked.IsCompleted);
        Assert.False(Directory.Exists(Path.Combine(_rig.UserRoot, IBuyPowerId)));

        gate.Release();
        var result = await blocked.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.Installed);
        Assert.Null(installer.Uninstall(IBuyPowerId).Error);
        Assert.False(Directory.Exists(Path.Combine(_rig.UserRoot, IBuyPowerId)));
    }

    [Fact]
    public async Task A_rescan_that_throws_is_swallowed_and_the_next_one_still_runs()
    {
        var calls = 0;
        var second = new TaskCompletionSource();
        using var rescan = new LocalAppRescan(() =>
        {
            if (++calls == 1) throw new InvalidOperationException("boom");
            second.TrySetResult();
            return false;
        }, () => { }, TimeSpan.FromMilliseconds(20));

        rescan.Notify();
        await Task.Delay(300);
        rescan.Notify();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_watcher_recovers_when_the_side_load_root_is_deleted_and_recreated()
    {
        _rig.Store.Update(s => { s.AppSources.Seeded = true; s.DeveloperMode = true; });
        Directory.CreateDirectory(_rig.LocalRoot);
        var announced = 0;
        var seen = new SemaphoreSlim(0);
        var watcher = new LocalAppWatcher(_rig.Store, _rig.Registry.Refresh, () => { announced++; seen.Release(); }, () => _rig.LocalRoot, TimeSpan.FromMilliseconds(100));
        watcher.Apply();
        try
        {
            Directory.Delete(_rig.LocalRoot, recursive: true);
            await Task.Delay(400);
            Directory.CreateDirectory(_rig.LocalRoot);
            // A rescan after the delete re-arms the watch on the new folder, then the drop-in is seen.
            for (var i = 0; i < 50 && !Loaded(AvatarId); i++)
            {
                _rig.InstallReal(AvatarId, _rig.LocalRoot);
                if (await seen.WaitAsync(TimeSpan.FromSeconds(1))) break;
                Directory.Delete(Path.Combine(_rig.LocalRoot, AvatarId), recursive: true);
            }
            Assert.True(announced > 0);
        }
        finally
        {
            _rig.Store.Update(s => s.DeveloperMode = false);
            watcher.Apply();
        }
    }

    private static string ReadVersion(string manifestPath)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
        return doc.RootElement.GetProperty("version").GetString()!;
    }
}
