using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
    public void A_bundled_copy_receipt_is_the_bundled_copy_origin_only_while_a_bundled_source_exists()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var dir = _rig.InstallReal(IBuyPowerId);
        AppReceipts.Write(dir, new AppReceipt
        {
            Kind = AppReceiptKinds.BundledCopy, AppId = IBuyPowerId, Version = ReadVersion(Path.Combine(dir, "manifest.json")),
            ManifestSha256 = AppReceipts.ManifestHash(dir), Files = AppReceipts.HashFiles(dir),
        });

        _rig.Registry.Refresh();
        Assert.Equal(AppOrigin.Legacy, _rig.Registry.TryGet(IBuyPowerId, out var noSource) ? noSource.Origin : AppOrigin.Local);

        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.Registry.Refresh();
        Assert.True(_rig.Registry.TryGet(IBuyPowerId, out var entry));
        Assert.Equal(AppInstallPaths.Source.User, entry.Source);
        Assert.Equal(AppOrigin.BundledCopy, entry.Origin);
    }

    [Fact]
    public async Task A_bundled_copy_installed_after_seeding_survives_a_later_image_that_drops_the_bundled_app()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var bundled = _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.Registry.Refresh();
        var installer = new AppInstaller(_rig.Registry, new Nexus.Service.Sensors.OemInfo(), userRootOverride: () => _rig.UserRoot, store: _rig.Store);
        Assert.True(installer.Install(IBuyPowerId).Installed);
        Directory.Delete(bundled, recursive: true);
        _rig.Registry.Refresh();

        Assert.True(Loaded(IBuyPowerId));
        _rig.Migration.Reconcile();
        _rig.Probes[IBuyPowerId] = Absent;
        for (var i = 0; i < 4; i++) await PassAsync(TimeSpan.FromHours(25));

        Assert.True(Loaded(IBuyPowerId));
        Assert.True(Directory.Exists(Path.Combine(_rig.UserRoot, IBuyPowerId)));
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
    }

    // ---- a malformed receipt or folder never takes the scan down ----

    [Theory]
    [InlineData("{\"v\":1,\"kind\":\"store\",\"appId\":\"com.hyte.account\",\"version\":\"0.2.0\",\"manifestSha256\":\"x\",\"files\":null}")]
    [InlineData("{\"v\":1,\"kind\":\"store\",\"appId\":\"com.hyte.account\",\"version\":\"0.2.0\",\"manifestSha256\":\"x\",\"files\":[null]}")]
    [InlineData("{\"v\":1,\"kind\":\"store\",\"appId\":\"com.hyte.account\",\"version\":\"0.2.0\",\"manifestSha256\":\"x\",\"files\":[{\"path\":null,\"sha256\":\"a\"}]}")]
    [InlineData("{\"v\":1,\"kind\":\"store\",\"appId\":\"com.hyte.account\",\"version\":\"0.2.0\",\"manifestSha256\":\"x\",\"files\":[{\"path\":\"widget.mjs\",\"sha256\":null}]}")]
    [InlineData("{\"v\":1,\"kind\":null,\"appId\":\"com.hyte.account\",\"version\":\"0.2.0\",\"manifestSha256\":\"x\"}")]
    [InlineData("{\"v\":1,\"kind\":\"store\",\"appId\":null,\"version\":null,\"manifestSha256\":null}")]
    [InlineData("[1,2,3]")]
    [InlineData("null")]
    [InlineData("\u0000\u0000")]
    public void A_malformed_receipt_is_no_receipt_for_that_app_only(string json)
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        var dir = _rig.InstallReal(HyteId);
        File.WriteAllText(Path.Combine(dir, AppReceipts.FileName), json);

        var refreshed = Record.Exception(() => _rig.Registry.Refresh());

        Assert.Null(refreshed);
        Assert.True(Loaded(IBuyPowerId));
        Assert.False(_rig.Registry.TryGet(HyteId, out var hyte) && hyte.Origin == AppOrigin.Marketplace);
        Assert.Null(AppReceipts.Read(dir));
        Assert.False(AppReceipts.IssuedHere(dir, HyteId, StoreTestSigning.PublicKeySpki));
    }

    private sealed class ThrowingPolicy : IAppLoadPolicy
    {
        private readonly string _id;
        public ThrowingPolicy(string id) => _id = id;
        public IAppLoadSession Begin() => new Session(_id);

        private sealed class Session : IAppLoadSession
        {
            private readonly string _id;
            public Session(string id) => _id = id;
            public AppLoadDecision Decide(AppInstallPaths.Root root, string dir, AppManifest manifest) =>
                manifest.Id == _id ? throw new NullReferenceException("bad folder") : AppLoadDecision.Load(AppOrigin.Legacy);
        }
    }

    [Fact]
    public void One_folder_that_throws_during_the_scan_never_breaks_the_others()
    {
        _rig.InstallReal(HyteId);
        _rig.InstallReal(IBuyPowerId);
        var registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(_rig.UserRoot, AppInstallPaths.Source.User) }, new ThrowingPolicy(HyteId));

        Assert.False(registry.TryGet(HyteId, out _));
        Assert.True(registry.TryGet(IBuyPowerId, out _));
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
    public void The_content_hash_covers_everything_the_routes_serve_and_ignores_node_modules_source_maps_and_junk()
    {
        var dir = _rig.InstallReal(AvatarId, _rig.LocalRoot);
        Directory.CreateDirectory(Path.Combine(dir, "node_modules", "dep"));
        File.WriteAllText(Path.Combine(dir, "node_modules", "dep", "index.js"), "1");
        var baseline = AppRegistry.ComputeContentHash(dir);

        File.WriteAllText(Path.Combine(dir, "node_modules", "dep", "index.js"), "2");
        File.WriteAllText(Path.Combine(dir, "widget.mjs.map"), "{}");
        File.WriteAllText(Path.Combine(dir, "index.tsx"), "changed");
        File.WriteAllText(Path.Combine(dir, ".DS_Store"), "x");
        File.WriteAllText(Path.Combine(dir, "assets", "Thumbs.db"), "x");
        File.WriteAllText(Path.Combine(dir, AppReceipts.FileName), "{}");
        Assert.Equal(baseline, AppRegistry.ComputeContentHash(dir));

        string? previous = baseline;
        foreach (var rel in new[] { "lib/chunk.js", "data/table.json", "extra.mjs", "assets/new.png", "deep/pic.webp", "anywhere.svg" })
        {
            var path = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
            var next = AppRegistry.ComputeContentHash(dir);
            Assert.NotEqual(previous, next);
            previous = next;
        }

        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default 3;");
        Assert.NotEqual(previous, AppRegistry.ComputeContentHash(dir));
    }

    [Fact]
    public void A_large_file_is_hashed_by_size_and_write_time_not_content()
    {
        var dir = _rig.InstallReal(AvatarId, _rig.LocalRoot);
        var big = Path.Combine(dir, "assets", "big.nxpack");
        File.WriteAllBytes(big, new byte[(int)AppServedFiles.ContentHashMaxBytes + 10]);
        File.SetLastWriteTimeUtc(big, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var first = AppRegistry.ComputeContentHash(dir);

        var changed = new byte[(int)AppServedFiles.ContentHashMaxBytes + 10];
        changed[5] = 9;
        File.WriteAllBytes(big, changed);
        File.SetLastWriteTimeUtc(big, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(first, AppRegistry.ComputeContentHash(dir));

        File.SetLastWriteTimeUtc(big, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        Assert.NotEqual(first, AppRegistry.ComputeContentHash(dir));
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
    public async Task Install_waits_for_the_gate_the_migration_move_takes_and_runs_when_it_frees()
    {
        // A unique id keeps parallel test classes from queuing behind this gate.
        var id = "com.test.gate" + Guid.NewGuid().ToString("N")[..8];
        var bundled = Path.Combine(_rig.BundledRoot, id);
        Directory.CreateDirectory(bundled);
        File.WriteAllText(Path.Combine(bundled, "manifest.json"), $"{{\"schema\":\"nexus.app/1\",\"id\":\"{id}\",\"name\":\"G\",\"version\":\"1.0.0\",\"runtime\":\"sdk\"}}");
        File.WriteAllText(Path.Combine(bundled, "widget.mjs"), "export default 1;");
        _rig.Registry.Refresh();
        var installer = new AppInstaller(_rig.Registry, new Nexus.Service.Sensors.OemInfo(), userRootOverride: () => _rig.UserRoot, store: _rig.Store);

        Task<AppInstallResponse> blocked;
        using (await AppInstallGates.HoldAsync(id))
        {
            blocked = Task.Run(() => installer.Install(id));
            var until = DateTime.UtcNow.AddSeconds(30);
            while (AppInstallGates.Waiting(id) == 0 && DateTime.UtcNow < until) await Task.Yield();

            Assert.Equal(1, AppInstallGates.Waiting(id));
            Assert.False(blocked.IsCompleted);
            Assert.False(Directory.Exists(Path.Combine(_rig.UserRoot, id)));
        }

        var result = await blocked.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(result.Installed);
        Assert.Null(installer.Uninstall(id).Error);
        Assert.False(Directory.Exists(Path.Combine(_rig.UserRoot, id)));
    }

    [Fact]
    public async Task A_rescan_that_throws_is_swallowed_and_the_next_one_still_runs()
    {
        var calls = 0;
        var firstRan = new TaskCompletionSource();
        var secondRan = new TaskCompletionSource();
        using var rescan = new LocalAppRescan(() =>
        {
            if (++calls == 1)
            {
                firstRan.SetResult();
                throw new InvalidOperationException("boom");
            }
            secondRan.TrySetResult();
            return false;
        }, () => { }, TimeSpan.FromMilliseconds(20));

        rescan.Notify();
        await firstRan.Task.WaitAsync(TimeSpan.FromSeconds(10));
        rescan.Notify();
        await secondRan.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_watch_fires_for_a_new_app_after_the_side_load_root_is_deleted_and_recreated()
    {
        _rig.Store.Update(s => { s.AppSources.Seeded = true; s.DeveloperMode = true; });
        Directory.CreateDirectory(_rig.LocalRoot);
        var announced = new TaskCompletionSource();
        var watcher = new LocalAppWatcher(_rig.Store, _rig.Registry.Refresh, () => announced.TrySetResult(), () => _rig.LocalRoot, TimeSpan.FromMilliseconds(50));
        watcher.Apply();
        try
        {
            // The folder is replaced by a new instance at the same path, which the old watch cannot see.
            Directory.Delete(_rig.LocalRoot, recursive: true);
            Directory.CreateDirectory(_rig.LocalRoot);
            watcher.CheckHealth();
            Assert.True(File.Exists(Path.Combine(_rig.LocalRoot, LocalAppWatcher.MarkerName)));

            _rig.InstallReal(AvatarId, _rig.LocalRoot);
            await announced.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(Loaded(AvatarId));
        }
        finally
        {
            _rig.Store.Update(s => s.DeveloperMode = false);
            watcher.Apply();
        }
    }

    [Fact]
    public void A_healthy_watch_is_left_alone_by_the_health_check()
    {
        _rig.Store.Update(s => s.DeveloperMode = true);
        var watcher = new LocalAppWatcher(_rig.Store, _rig.Registry.Refresh, () => { }, () => _rig.LocalRoot, TimeSpan.FromMilliseconds(50));
        watcher.Apply();
        try
        {
            var marker = Path.Combine(_rig.LocalRoot, LocalAppWatcher.MarkerName);
            var written = File.GetLastWriteTimeUtc(marker);

            watcher.CheckHealth();

            Assert.Equal(written, File.GetLastWriteTimeUtc(marker));
        }
        finally
        {
            _rig.Store.Update(s => s.DeveloperMode = false);
            watcher.Apply();
        }
    }

    // ---- the swap gate is not held across downloads or copies, and uninstall wins ----

    private sealed class GatedBytes : HttpMessageHandler
    {
        private readonly byte[] _body;
        public readonly TaskCompletionSource Started = new();
        public readonly TaskCompletionSource Release = new();
        public GatedBytes(byte[] body) => _body = body;
        protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.ByteArrayContent(_body) };
        }
    }

    private static byte[] Artifact(string id, string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
                w.Write($"{{\"schema\":\"nexus.app/1\",\"id\":\"{id}\",\"version\":\"{version}\",\"name\":\"T\",\"runtime\":\"sdk\",\"sizes\":[\"2x2\"]}}");
            using (var w = new StreamWriter(zip.CreateEntry("widget.mjs").Open())) w.Write("export default 1;");
        }
        return ms.ToArray();
    }

    [Fact]
    public async Task An_uninstall_during_an_update_download_is_not_blocked_and_the_update_then_refuses()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        var id = "com.test.dl" + Guid.NewGuid().ToString("N")[..8];
        var bytes = Artifact(id, "1.1.0");
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var dest = Path.Combine(_rig.UserRoot, id);
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "manifest.json"), $"{{\"schema\":\"nexus.app/1\",\"id\":\"{id}\",\"version\":\"1.0.0\",\"name\":\"T\",\"runtime\":\"sdk\",\"sizes\":[\"2x2\"]}}");
        File.WriteAllText(Path.Combine(dest, "widget.mjs"), "export default 0;");
        var handler = new GatedBytes(bytes);
        var installer = new StoreInstaller(new System.Net.Http.HttpClient(handler), _rig.Registry, () => _rig.UserRoot, StoreTestSigning.PublicKeySpki);
        var update = installer.UpdateAsync(new StoreInstallRequest
        {
            AppId = id, Version = "1.1.0", Sha256 = sha, Signature = StoreTestSigning.Sign(id, "1.1.0", sha),
        }, default);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var uninstall = new AppInstaller(_rig.Registry, new Nexus.Service.Sensors.OemInfo(), userRootOverride: () => _rig.UserRoot, store: _rig.Store);
        var result = await Task.Run(() => uninstall.Uninstall(id)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(result.Error);
        Assert.False(Directory.Exists(dest));

        handler.Release.SetResult();
        var response = await update.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(response.Ok);
        Assert.Equal("not_installed", response.Reason);
        Assert.False(Directory.Exists(dest));
    }

    // ---- uninstall, ledger and the move re-check ----

    [Fact]
    public async Task An_uninstall_drops_the_ledger_entry_and_a_later_move_records_nothing()
    {
        _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();
        Assert.True(_rig.Store.Load().AppSources.Apps.ContainsKey(AvatarId));
        var installer = new AppInstaller(_rig.Registry, new Nexus.Service.Sensors.OemInfo(), userRootOverride: () => _rig.UserRoot, store: _rig.Store);

        Assert.Null(installer.Uninstall(AvatarId).Error);

        Assert.False(_rig.Store.Load().AppSources.Apps.ContainsKey(AvatarId));
        // An unrelated side-loaded copy under the same id must not be reported as a move.
        _rig.InstallReal(AvatarId, _rig.LocalRoot);
        Assert.False(await _rig.Migration.MoveAsync(AvatarId, "0.1.0", CancellationToken.None));
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
    }

    [Fact]
    public async Task A_marketplace_install_queued_ahead_of_the_move_is_never_moved()
    {
        var dir = _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();

        WriteStoreReceipt(dir, AvatarId, "0.1.0");

        Assert.False(await _rig.Migration.MoveAsync(AvatarId, "0.1.0", CancellationToken.None));
        Assert.True(Directory.Exists(dir));
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
    }

    [Fact]
    public void A_held_back_user_copy_shadowed_by_a_bundled_app_is_still_listed_for_revocation()
    {
        _rig.Store.Update(s => s.AppSources.Seeded = true);
        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.InstallReal(IBuyPowerId);
        _rig.Registry.Refresh();

        Assert.Equal(AppInstallPaths.Source.Bundled, _rig.Registry.TryGet(IBuyPowerId, out var loaded) ? loaded.Source : AppInstallPaths.Source.User);
        Assert.DoesNotContain(_rig.Registry.Off(), o => o.Id == IBuyPowerId);
        Assert.Contains(StoreRevocationWatcher.InstalledIncludingHeldBack(_rig.Registry), e => e.Id == IBuyPowerId && e.Source == AppInstallPaths.Source.User);
    }

    [Fact]
    public async Task The_moved_notice_lists_each_moved_app_by_name()
    {
        _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;
        await PassAsync(TimeSpan.FromHours(25));
        await PassAsync(TimeSpan.Zero);

        var moved = _rig.Migration.Status().Moved.Single();

        Assert.Equal(("com.hellonexus.avatar", "Avatar", "0.1.0"), (moved.Id, moved.Name, moved.Version));
    }

    private static string ReadVersion(string manifestPath)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
        return doc.RootElement.GetProperty("version").GetString()!;
    }
}
