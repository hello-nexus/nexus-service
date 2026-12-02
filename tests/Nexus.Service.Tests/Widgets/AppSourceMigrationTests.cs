using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Store;
using Nexus.Service.Widgets;
using Xunit;
using static Nexus.Service.Tests.Widgets.AppSourceRig;

namespace Nexus.Service.Tests.Widgets;

/// <summary>Existing installs keep loading; only a positive finding that the Marketplace does not know an app moves it.</summary>
public class AppSourceMigrationTests : IDisposable
{
    private readonly AppSourceRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static readonly string[] AllReal = { AquariumId, AvatarId, HyteId, IBuyPowerId };

    private void InstallAllReal()
    {
        foreach (var id in AllReal) _rig.InstallReal(id);
    }

    private bool Loaded(string id) => _rig.Registry.TryGet(id, out _);

    private async Task PassesAsync(int count, TimeSpan gap)
    {
        for (var i = 0; i < count; i++)
        {
            await _rig.Migration.ClassifyAsync(CancellationToken.None);
            _rig.Now += gap;
        }
    }

    [Fact]
    public void Real_mac_apps_load_before_the_first_pass_and_after_it_with_the_ledger_seeded()
    {
        InstallAllReal();

        Assert.All(AllReal, id => Assert.True(Loaded(id), id));

        _rig.Migration.Reconcile();

        Assert.All(AllReal, id => Assert.True(Loaded(id), id));
        var ledger = _rig.Store.Load().AppSources;
        Assert.True(ledger.Seeded);
        Assert.Equal(AllReal.OrderBy(x => x), ledger.Apps.Keys.OrderBy(x => x));
        Assert.All(ledger.Apps.Values, e => Assert.True(e.Preexisting));
        Assert.Empty(_rig.Registry.Off());
    }

    [Fact]
    public async Task Offline_store_never_moves_or_disables_anything_however_many_passes_run()
    {
        InstallAllReal();
        _rig.Migration.Reconcile();
        _rig.ProbeThrows = true;

        await PassesAsync(10, TimeSpan.FromDays(2));

        Assert.All(AllReal, id => Assert.True(Loaded(id), id));
        Assert.All(AllReal, id => Assert.True(Directory.Exists(Path.Combine(_rig.UserRoot, id))));
        Assert.False(Directory.Exists(_rig.LocalRoot));
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
        Assert.All(_rig.Store.Load().AppSources.Apps.Values, e => Assert.Equal(0, e.AbsentSightings));
    }

    [Fact]
    public async Task A_store_error_is_uncertain_not_absent()
    {
        InstallAllReal();
        _rig.Migration.Reconcile();
        foreach (var id in AllReal) _rig.Probes[id] = Unavailable;

        await PassesAsync(5, TimeSpan.FromDays(2));

        Assert.All(AllReal, id => Assert.True(Loaded(id), id));
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
    }

    [Fact]
    public async Task First_party_apps_the_store_knows_keep_loading_without_a_receipt_and_the_older_aquarium_is_not_touched()
    {
        InstallAllReal();
        _rig.Migration.Reconcile();
        _rig.Probes[AquariumId] = Known("2.5.1");
        _rig.Probes[HyteId] = Known("0.2.0");
        _rig.Probes[IBuyPowerId] = Known("1.5.0");
        _rig.Probes[AvatarId] = Absent;

        await PassesAsync(1, TimeSpan.FromHours(1));

        foreach (var id in new[] { AquariumId, HyteId, IBuyPowerId })
        {
            Assert.True(_rig.Registry.TryGet(id, out var entry), id);
            Assert.Equal(AppOrigin.Legacy, entry.Origin);
            Assert.True(entry.FirstParty);
            Assert.Equal(AppSourceStates.StoreKnown, _rig.Store.Load().AppSources.Apps[id].State);
        }
        Assert.Equal("1.0.0", _rig.Registry.TryGet(AquariumId, out var aquarium) ? aquarium.Manifest.Version : "");
    }

    [Fact]
    public async Task A_catalog_record_matching_the_installed_version_writes_a_receipt_that_loads_as_marketplace()
    {
        var dir = _rig.InstallCurrent(HyteId, _rig.UserRoot);
        _rig.Migration.Reconcile();
        var version = _rig.Registry.TryGet(HyteId, out var e) ? e.Manifest.Version : "";
        _rig.Probes[HyteId] = Known(version, HyteId);

        await PassesAsync(1, TimeSpan.Zero);

        Assert.True(File.Exists(Path.Combine(dir, AppReceipts.FileName)));
        Assert.True(_rig.Registry.TryGet(HyteId, out var after));
        Assert.Equal(AppOrigin.Marketplace, after.Origin);
    }

    [Fact]
    public async Task A_catalog_record_with_a_bad_signature_writes_no_receipt_but_the_app_still_loads()
    {
        var dir = _rig.InstallCurrent(HyteId, _rig.UserRoot);
        _rig.Migration.Reconcile();
        var version = _rig.Registry.TryGet(HyteId, out var e) ? e.Manifest.Version : "";
        _rig.Probes[HyteId] = new(StoreProbeOutcome.Known, new Nexus.Service.Models.Widgets.StoreCatalogVersion { Version = version, Sha256 = new string('b', 64), Signature = "AAAA" });

        await PassesAsync(1, TimeSpan.Zero);

        Assert.False(File.Exists(Path.Combine(dir, AppReceipts.FileName)));
        Assert.True(Loaded(HyteId));
    }

    [Fact]
    public async Task A_copy_of_a_bundled_app_is_trusted_without_asking_the_store()
    {
        _rig.InstallReal(IBuyPowerId, _rig.BundledRoot);
        _rig.InstallReal(IBuyPowerId);
        _rig.Migration.Reconcile();

        await PassesAsync(3, TimeSpan.FromDays(2));

        Assert.Empty(_rig.Probed);
        Assert.Equal(AppSourceStates.BundledCopy, _rig.Store.Load().AppSources.Apps[IBuyPowerId].State);
        Assert.True(Loaded(IBuyPowerId));
    }

    [Fact]
    public async Task The_developer_copy_the_store_has_never_heard_of_moves_only_after_two_sightings_a_day_apart()
    {
        InstallAllReal();
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;
        _rig.Probes[AquariumId] = Known("2.5.1");
        _rig.Probes[HyteId] = Known("0.2.0");
        _rig.Probes[IBuyPowerId] = Known("1.5.0");

        await PassesAsync(1, TimeSpan.FromHours(1));
        Assert.True(Loaded(AvatarId));
        Assert.Equal(1, _rig.Store.Load().AppSources.Apps[AvatarId].AbsentSightings);

        // A second pass inside the gap adds no sighting.
        await PassesAsync(1, TimeSpan.FromHours(1));
        Assert.True(Loaded(AvatarId));
        Assert.Equal(1, _rig.Store.Load().AppSources.Apps[AvatarId].AbsentSightings);

        _rig.Now += TimeSpan.FromHours(21);
        var moved = await _rig.Migration.ClassifyAsync(CancellationToken.None);

        Assert.Equal(new[] { AvatarId }, moved);
        Assert.False(Directory.Exists(Path.Combine(_rig.UserRoot, AvatarId)));
        Assert.True(File.Exists(Path.Combine(_rig.LocalRoot, AvatarId, "manifest.json")));
        Assert.False(Loaded(AvatarId));
        Assert.Contains(_rig.Registry.Off(), o => o.Id == AvatarId && o.Reason == AppOffReasons.DeveloperModeOff);
        Assert.All(new[] { AquariumId, HyteId, IBuyPowerId }, id => Assert.True(Loaded(id), id));
        Assert.True(_rig.Announced > 0);

        var status = _rig.Migration.Status();
        Assert.Equal(1, status.MovedCount);
        Assert.True(status.ShowMovedNotice);
        Assert.Equal(AvatarId, status.Moved.Single().Id);
        Assert.False(_rig.Store.Load().AppSources.Apps.ContainsKey(AvatarId));
    }

    [Fact]
    public async Task Turning_developer_mode_on_loads_the_moved_app_with_every_file_kept()
    {
        _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;
        await PassesAsync(1, TimeSpan.FromHours(25));
        await PassesAsync(1, TimeSpan.Zero);
        Assert.False(Loaded(AvatarId));

        _rig.SetDeveloperMode(true);

        Assert.True(_rig.Registry.TryGet(AvatarId, out var entry));
        Assert.Equal(AppOrigin.Local, entry.Origin);
        Assert.False(entry.FirstParty);
        Assert.NotNull(entry.ContentHash);
        Assert.True(File.Exists(Path.Combine(entry.RootPath, "index.tsx")));
        Assert.True(File.Exists(Path.Combine(entry.RootPath, "assets", "ina.nxpack.key")));
        Assert.False(_rig.Migration.Status().ShowMovedNotice);
    }

    [Fact]
    public async Task Layouts_and_widget_config_survive_the_move_untouched()
    {
        _rig.InstallReal(AvatarId);
        var layout = new PanelLayoutDto();
        var page = new PanelPageDto();
        page.Widgets.Add(new PanelWidgetDto { Id = "w1", Type = "app:" + AvatarId });
        layout.Pages.Add(page);
        _rig.Store.Update(s => s.Panel.DashboardLayout = layout);
        var before = JsonSerializer.Serialize(_rig.Store.Load().Panel.DashboardLayout, AppJsonContext.Default.PanelLayoutDto);
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;

        await PassesAsync(1, TimeSpan.FromHours(25));
        await PassesAsync(1, TimeSpan.Zero);

        Assert.False(Loaded(AvatarId));
        Assert.Equal(before, JsonSerializer.Serialize(_rig.Store.Load().Panel.DashboardLayout, AppJsonContext.Default.PanelLayoutDto));
        var off = Assert.Single(_rig.Registry.Off(), o => o.Id == AvatarId);
        Assert.Equal("Avatar", off.Name);
        Assert.Equal("0.1.0", off.Version);
    }

    [Fact]
    public async Task A_known_answer_between_absent_ones_resets_the_count()
    {
        _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;
        await PassesAsync(1, TimeSpan.FromHours(25));
        Assert.Equal(1, _rig.Store.Load().AppSources.Apps[AvatarId].AbsentSightings);

        _rig.Probes[AvatarId] = Known("0.1.0");
        await PassesAsync(1, TimeSpan.FromHours(25));

        Assert.True(Loaded(AvatarId));
        Assert.Equal(AppSourceStates.StoreKnown, _rig.Store.Load().AppSources.Apps[AvatarId].State);
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
    }

    [Fact]
    public async Task Provenance_guards_keep_an_absent_app_loading()
    {
        _rig.InstallReal(AquariumId);
        _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        _rig.Probes[AquariumId] = Absent;
        _rig.Probes[HyteId] = Absent;

        // The account library lists one app; the other was auto-installed for hardware.
        _rig.Owned = new System.Collections.Generic.HashSet<string> { AquariumId };
        _rig.Store.Update(s => s.AutoInstalledApps.Add(HyteId));
        await PassesAsync(3, TimeSpan.FromHours(25));

        Assert.True(Loaded(AquariumId));
        Assert.True(Loaded(HyteId));
    }

    [Fact]
    public async Task An_unreadable_account_library_keeps_every_absent_app_loading()
    {
        _rig.InstallReal(AvatarId);
        _rig.InstallReal(IBuyPowerId);
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;
        _rig.Probes[IBuyPowerId] = Absent;
        _rig.Owned = null;

        await PassesAsync(3, TimeSpan.FromHours(25));

        Assert.True(Loaded(AvatarId));
        Assert.True(Loaded(IBuyPowerId));
        Assert.Empty(_rig.Store.Load().AppSources.Moved);
    }

    [Fact]
    public async Task A_move_that_cannot_complete_leaves_the_app_loading()
    {
        _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;
        // The side-load root's parent is a file, so creating it fails.
        var blocker = Path.Combine(_rig.Base, "blocker");
        File.WriteAllText(blocker, "x");
        var migration = _rig.NewMigration(() => Path.Combine(blocker, "apps-local"));

        await migration.ClassifyAsync(CancellationToken.None);
        _rig.Now += TimeSpan.FromHours(25);
        var moved = await migration.ClassifyAsync(CancellationToken.None);

        Assert.Empty(moved);
        Assert.True(Directory.Exists(Path.Combine(_rig.UserRoot, AvatarId)));
        Assert.True(Loaded(AvatarId));
    }

    [Fact]
    public async Task A_name_clash_in_the_side_load_root_blocks_the_move_and_keeps_the_app_loading()
    {
        _rig.InstallReal(AvatarId);
        _rig.InstallReal(AvatarId, _rig.LocalRoot);
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;

        await PassesAsync(1, TimeSpan.FromHours(25));
        var moved = await _rig.Migration.ClassifyAsync(CancellationToken.None);

        Assert.Empty(moved);
        Assert.True(Directory.Exists(Path.Combine(_rig.UserRoot, AvatarId)));
        Assert.True(Loaded(AvatarId));
    }

    [Fact]
    public async Task The_move_is_idempotent_and_settles_a_crash_between_rename_and_ledger_write()
    {
        _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();
        _rig.Probes[AvatarId] = Absent;
        await PassesAsync(1, TimeSpan.FromHours(25));
        await PassesAsync(1, TimeSpan.Zero);
        var recorded = _rig.Store.Load().AppSources.Moved.Count;

        var again = await _rig.Migration.ClassifyAsync(CancellationToken.None);
        Assert.Empty(again);
        Assert.Equal(recorded, _rig.Store.Load().AppSources.Moved.Count);

        // Rename happened, ledger write did not: the folder is already in the side-load root.
        _rig.Store.Update(s => { s.AppSources.Moved.Clear(); s.AppSources.Apps[AvatarId] = new AppSourceEntry { Version = "0.1.0", Preexisting = true }; });
        Assert.True(await _rig.Migration.MoveAsync(AvatarId, "0.1.0", CancellationToken.None));
        Assert.Single(_rig.Store.Load().AppSources.Moved);
        Assert.False(_rig.Store.Load().AppSources.Apps.ContainsKey(AvatarId));
    }

    [Fact]
    public async Task An_app_replaced_by_another_version_between_classification_and_move_is_not_moved()
    {
        _rig.InstallReal(AvatarId);
        _rig.Migration.Reconcile();

        Assert.False(await _rig.Migration.MoveAsync(AvatarId, "0.0.1", CancellationToken.None));
        Assert.True(Loaded(AvatarId));
    }

    [Fact]
    public void An_app_that_appears_after_seeding_waits_hidden_until_the_store_classifies_it()
    {
        _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        _rig.InstallReal(AvatarId);

        _rig.Migration.Reconcile();

        Assert.True(Loaded(HyteId));
        Assert.False(Loaded(AvatarId));
        Assert.Contains(_rig.Registry.Off(), o => o.Id == AvatarId && o.Reason == AppOffReasons.Unverified);
        Assert.False(_rig.Store.Load().AppSources.Apps[AvatarId].Preexisting);

        _rig.SetDeveloperMode(true);
        Assert.True(_rig.Registry.TryGet(AvatarId, out var entry));
        Assert.Equal(AppOrigin.Unverified, entry.Origin);
        Assert.False(entry.FirstParty);
    }

    [Fact]
    public async Task A_late_arrival_the_store_knows_loads_once_classified()
    {
        _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        _rig.InstallReal(IBuyPowerId);
        _rig.Migration.Reconcile();
        Assert.False(Loaded(IBuyPowerId));
        _rig.Probes[IBuyPowerId] = Known("1.5.0");

        await PassesAsync(1, TimeSpan.Zero);

        Assert.True(Loaded(IBuyPowerId));
    }

    [Fact]
    public void A_hand_updated_pre_existing_app_keeps_loading()
    {
        _rig.InstallReal(HyteId);
        _rig.Migration.Reconcile();
        var manifest = Path.Combine(_rig.UserRoot, HyteId, "manifest.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("\"version\": \"0.2.0\"", "\"version\": \"0.3.0\""));

        _rig.Registry.Refresh();
        Assert.True(Loaded(HyteId));
        _rig.Migration.Reconcile();

        Assert.True(_rig.Store.Load().AppSources.Apps[HyteId].Preexisting);
        Assert.True(Loaded(HyteId));
    }

    [Fact]
    public void Settings_with_the_new_fields_round_trip_through_the_persistence_context()
    {
        var s = new NexusSettings { DeveloperMode = true };
        s.AppSources.Seeded = true;
        s.AppSources.Apps[HyteId] = new AppSourceEntry { Version = "0.2.0", AbsentSightings = 1, LastAbsentAt = DateTimeOffset.UnixEpoch };
        s.AppSources.Moved.Add(new AppMovedRecord { Id = AvatarId, Name = "Avatar", Version = "0.1.0", MovedAt = DateTimeOffset.UnixEpoch });
        s.DevAppGrants[AvatarId] = new() { "appData" };

        var json = JsonSerializer.Serialize(s, PersistenceJsonContext.Default.NexusSettings);
        var back = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.NexusSettings)!;

        Assert.True(back.DeveloperMode);
        Assert.True(back.AppSources.Seeded);
        Assert.Equal(1, back.AppSources.Apps[HyteId].AbsentSightings);
        Assert.Equal(AvatarId, back.AppSources.Moved.Single().Id);
        Assert.Equal(new[] { "appData" }, back.DevAppGrants[AvatarId]);
        Assert.False(JsonSerializer.Deserialize("{}", PersistenceJsonContext.Default.NexusSettings)!.DeveloperMode);
    }
}
