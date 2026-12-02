using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Tests.Store;
using Nexus.Service.Widgets;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppSourceRig;

namespace Nexus.Service.Tests.Widgets;

/// <summary>The load gate, the side-load root, the registry swap and the hot-reload rescan.</summary>
public class AppLoadGateTests : IDisposable
{
    private readonly AppSourceRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private bool Loaded(string id) => _rig.Registry.TryGet(id, out _);

    private string WriteSigned(string id, string root, string version = "1.0.0")
    {
        var dir = _rig.InstallCurrent(id, root);
        var manifest = Path.Combine(dir, "manifest.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(ReadVersion(manifest), version));
        var sha = new string('c', 64);
        AppReceipts.Write(dir, new AppReceipt
        {
            Kind = AppReceiptKinds.Store,
            AppId = id,
            Version = version,
            ManifestSha256 = AppReceipts.ManifestHash(dir),
            Sha256 = sha,
            Signature = StoreTestSigning.Sign(id, version, sha),
        });
        return dir;
    }

    private static string ReadVersion(string manifestPath)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
        return doc.RootElement.GetProperty("version").GetString()!;
    }

    private void Seed() => _rig.Store.Update(s => s.AppSources.Seeded = true);

    [Fact]
    public void A_store_receipt_that_verifies_loads_as_marketplace_with_no_ledger_entry()
    {
        Seed();
        WriteSigned(HyteId, _rig.UserRoot);

        Assert.True(_rig.Registry.TryGet(HyteId, out var entry));
        Assert.Equal(AppOrigin.Marketplace, entry.Origin);
        Assert.True(entry.FirstParty);
    }

    [Fact]
    public void A_receipt_signed_by_another_key_is_not_provenance()
    {
        Seed();
        var dir = WriteSigned(HyteId, _rig.UserRoot);
        var receipt = AppReceipts.Read(dir)!;
        receipt.Signature = receipt.Signature!.Substring(0, 8) + "AAAA" + receipt.Signature.Substring(12);
        AppReceipts.Write(dir, receipt);

        Assert.False(Loaded(HyteId));
        Assert.Contains(_rig.Registry.Off(), o => o.Id == HyteId && o.Reason == AppOffReasons.Unverified);
    }

    [Fact]
    public void An_edited_manifest_voids_the_receipt()
    {
        Seed();
        var dir = WriteSigned(HyteId, _rig.UserRoot);
        File.AppendAllText(Path.Combine(dir, "manifest.json"), "\n");

        Assert.False(Loaded(HyteId));
    }

    [Fact]
    public void A_receipt_that_stops_verifying_never_unloads_an_app_the_ledger_already_trusts()
    {
        _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        var dir = Path.Combine(_rig.UserRoot, HyteId);
        AppReceipts.Write(dir, new AppReceipt { Kind = AppReceiptKinds.Store, AppId = HyteId, Version = "0.2.0", ManifestSha256 = "00", Sha256 = new string('d', 64), Signature = "AAAA" });

        _rig.Registry.Refresh();

        Assert.True(Loaded(HyteId));
        Assert.Equal(AppOrigin.Legacy, _rig.Registry.TryGet(HyteId, out var e) ? e.Origin : AppOrigin.Local);
    }

    [Fact]
    public void Side_loaded_apps_are_off_without_developer_mode_and_load_with_it()
    {
        Seed();
        _rig.InstallReal(AvatarId, _rig.LocalRoot);

        Assert.False(Loaded(AvatarId));
        Assert.Equal(AppOffReasons.DeveloperModeOff, _rig.Registry.Off().Single().Reason);

        _rig.SetDeveloperMode(true);
        Assert.True(Loaded(AvatarId));
        Assert.Empty(_rig.Registry.Off());

        _rig.SetDeveloperMode(false);
        Assert.False(Loaded(AvatarId));
    }

    [Fact]
    public void A_side_loaded_id_that_collides_with_a_bundled_or_marketplace_app_is_refused()
    {
        Seed();
        WriteSigned(HyteId, _rig.UserRoot);
        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.InstallReal(HyteId, _rig.LocalRoot);
        _rig.InstallReal(IBuyPowerId, _rig.LocalRoot);
        _rig.SetDeveloperMode(true);

        Assert.Equal(AppOrigin.Marketplace, _rig.Registry.TryGet(HyteId, out var hyte) ? hyte.Origin : AppOrigin.Local);
        Assert.Equal(AppOrigin.Bundled, _rig.Registry.TryGet(IBuyPowerId, out var ibp) ? ibp.Origin : AppOrigin.Local);
        Assert.All(new[] { HyteId, IBuyPowerId }, id => Assert.Contains(_rig.Registry.Off(), o => o.Id == id && o.Reason == AppOffReasons.IdCollision && o.Source == AppInstallPaths.Source.Local));
    }

    [Fact]
    public void A_collision_with_an_app_the_gate_holds_back_is_refused_too()
    {
        Seed();
        _rig.InstallReal(AvatarId);
        _rig.InstallReal(AvatarId, _rig.LocalRoot);
        _rig.SetDeveloperMode(true);

        Assert.True(_rig.Registry.TryGet(AvatarId, out var entry));
        Assert.Equal(AppInstallPaths.Source.User, entry.Source);
    }

    [Fact]
    public void Content_hash_changes_when_a_rebuild_lands_without_a_version_bump()
    {
        Seed();
        var dir = _rig.InstallReal(AvatarId, _rig.LocalRoot);
        _rig.SetDeveloperMode(true);
        var first = _rig.Registry.TryGet(AvatarId, out var a) ? a.ContentHash : null;
        Assert.False(_rig.Registry.Refresh());

        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "export default function Widget() { return 2; }");
        Assert.True(_rig.Registry.Refresh());

        var second = _rig.Registry.TryGet(AvatarId, out var b) ? b.ContentHash : null;
        Assert.NotNull(first);
        Assert.NotEqual(first, second);
        Assert.Equal(a.Manifest.Version, b.Manifest.Version);
    }

    [Fact]
    public async Task Readers_never_see_an_empty_registry_while_it_rescans()
    {
        Seed();
        foreach (var id in new[] { AquariumId, HyteId, IBuyPowerId }) WriteSigned(id, _rig.UserRoot);
        Assert.Equal(3, _rig.Registry.All().Count);

        using var stop = new CancellationTokenSource();
        var smallest = int.MaxValue;
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var n = _rig.Registry.All().Count;
                int seen;
                while (n < (seen = Volatile.Read(ref smallest))) { if (Interlocked.CompareExchange(ref smallest, n, seen) == seen) break; }
            }
        })).ToArray();

        for (var i = 0; i < 60; i++) _rig.Registry.Refresh();
        stop.Cancel();
        await Task.WhenAll(readers);

        Assert.Equal(3, smallest);
    }

    [Fact]
    public async Task A_burst_of_file_events_becomes_one_rescan_and_one_announcement()
    {
        var rescans = 0;
        var announced = new TaskCompletionSource();
        using var rescan = new LocalAppRescan(() => { rescans++; return true; }, () => announced.TrySetResult(), TimeSpan.FromMilliseconds(80));

        for (var i = 0; i < 20; i++) rescan.Notify();
        await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, rescans);
    }

    [Fact]
    public async Task A_rescan_that_changes_nothing_announces_nothing()
    {
        var ran = new TaskCompletionSource();
        var announced = 0;
        using var rescan = new LocalAppRescan(() => { ran.TrySetResult(); return false; }, () => announced++, TimeSpan.FromMilliseconds(30));

        rescan.Notify();
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, announced);
    }

    [Fact]
    public async Task The_watcher_rescans_and_announces_when_a_side_loaded_app_is_dropped_in()
    {
        Seed();
        var announced = new TaskCompletionSource();
        _rig.Store.Update(s => s.DeveloperMode = true);
        Directory.CreateDirectory(_rig.LocalRoot);
        var watcher = new LocalAppWatcher(_rig.Store, _rig.Registry.Refresh, () => announced.TrySetResult(), () => _rig.LocalRoot, TimeSpan.FromMilliseconds(100));

        watcher.Apply();
        try
        {
            _rig.InstallReal(AvatarId, _rig.LocalRoot);
            await announced.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(Loaded(AvatarId));
        }
        finally
        {
            _rig.Store.Update(s => s.DeveloperMode = false);
            watcher.Apply();
        }
    }
}
