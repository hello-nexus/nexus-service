using System.Net;
using System.Net.Http;
using System.Text.Json;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

public sealed class WingmanWidgetStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _wingmanRoot;
    private readonly string _userRoot;
    private readonly TestableConfigStore _config;
    private readonly AppRegistry _registry;
    private readonly WingmanWidgetApprovals _approvals;
    private readonly WingmanWidgetStore _store;

    public WingmanWidgetStoreTests()
    {
        _wingmanRoot = _dir.Dir("apps-wingman");
        _userRoot = _dir.Dir("apps");
        _config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        _registry = new AppRegistry(() => new List<AppInstallPaths.Root>
        {
            new(_userRoot, AppInstallPaths.Source.User),
            new(_wingmanRoot, AppInstallPaths.Source.Wingman),
        });
        _approvals = new WingmanWidgetApprovals(_config);
        _store = new WingmanWidgetStore(_registry, _approvals, new WingmanWidgetErrors(), new MultiplexHub(), null, () => _wingmanRoot);
    }

    public void Dispose() => _dir.Dispose();

    private static WingmanWidgetSpec Spec(Action<WingmanWidgetSpec>? tweak = null)
    {
        var spec = WingmanWidgetValidatorTests.Good();
        tweak?.Invoke(spec);
        return spec;
    }

    [Fact]
    public void Create_writes_a_namespaced_widget_the_registry_serves()
    {
        var result = _store.Create(null, Spec());
        Assert.True(result.Ok, string.Join("; ", result.Errors));
        Assert.Equal("local.wingman.cpu", result.Id);
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        Assert.Equal(AppInstallPaths.Source.Wingman, entry.Source);
        Assert.Equal("1.0.0", entry.Manifest.Version);
        Assert.Equal("sdk", entry.Manifest.Runtime);
        Assert.Equal("worker", entry.Manifest.Capabilities.Code);
        Assert.True(File.Exists(Path.Combine(entry.RootPath, "widget.mjs")));
    }

    private AppEntry WriteLegacySingleCell()
    {
        Assert.True(_store.Create(null, Spec()).Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        var path = Path.Combine(entry.RootPath, "manifest.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["sizes"] = new System.Text.Json.Nodes.JsonArray("1x1", "2x2");
        node["default_size"] = "1x1";
        File.WriteAllText(path, node.ToJsonString());
        _registry.Refresh();
        Assert.True(_registry.TryGet("local.wingman.cpu", out entry));
        return entry;
    }

    [Fact]
    public void A_widget_that_declares_a_withdrawn_size_is_placed_at_an_allowed_one()
    {
        var entry = WriteLegacySingleCell();
        Assert.Contains("1x1", entry.Manifest.Sizes);
        var placer = new WingmanWidgetPlacer(_config, new MultiplexHub());
        var refused = placer.Place(entry, "1x1");
        Assert.False(refused.Placed);
        var placed = placer.Place(entry, null);
        Assert.True(placed.Placed);
        Assert.Equal("2x2", placed.Size);
    }

    [Fact]
    public void A_code_only_update_of_a_widget_with_a_withdrawn_size_says_how_to_migrate_it()
    {
        WriteLegacySingleCell();
        var result = _store.Update("local.wingman.cpu", new WingmanWidgetSpec { Code = WingmanWidgetValidatorTests.GoodCode });
        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Contains("1x1") && e.Contains("without"));
        var fixedUp = _store.Update("local.wingman.cpu", new WingmanWidgetSpec { Sizes = new List<string> { "2x2" } });
        Assert.True(fixedUp.Ok, string.Join("; ", fixedUp.Errors));
        Assert.True(_store.Undo("local.wingman.cpu", fixedUp.Revision!).Ok);
        Assert.Equal("1x1", Current("local.wingman.cpu").Manifest.DefaultSize);
    }

    [Fact]
    public void A_failed_pointer_write_and_an_abandoned_stage_leave_the_complete_old_pair_and_undo()
    {
        var id = _store.Create(null, Spec()).Id!;
        var folder = Path.Combine(_wingmanRoot, id);
        Assert.True(_store.Update(id, new WingmanWidgetSpec { Name = "Second" }).Ok);
        var before = Current(id);
        var revision = before.ContentHash!;
        Directory.CreateDirectory(Path.Combine(folder, "current.tmp"));
        var failed = _store.Update(id, new WingmanWidgetSpec { Name = "Never", Code = WingmanWidgetValidatorTests.GoodCode + "// broken" });
        Assert.False(failed.Ok);
        Directory.Delete(Path.Combine(folder, "current.tmp"));
        var abandoned = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(abandoned);
        File.WriteAllText(Path.Combine(abandoned, "widget.mjs"), "partial");
        var orphan = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".undo");
        File.WriteAllText(orphan, "partial");
        var retired = Path.Combine(_wingmanRoot, ".removed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(retired);
        var unrelated = Path.Combine(_wingmanRoot, ".removed-other");
        Directory.CreateDirectory(unrelated);
        var registry = new AppRegistry(() => [new AppInstallPaths.Root(_wingmanRoot, AppInstallPaths.Source.Wingman)]);
        var restarted = new WingmanWidgetStore(registry, _approvals, new WingmanWidgetErrors(), new MultiplexHub(), rootOverride: () => _wingmanRoot);
        var live = restarted.Entries().Single();
        Assert.Equal(revision, live.ContentHash);
        Assert.Equal("Second", live.Manifest.Name);
        Assert.Equal(WingmanWidgetValidatorTests.GoodCode, restarted.ReadCode(live));
        Assert.True(restarted.Undo(id, revision).Ok);
        Assert.Equal("CPU", restarted.Entries().Single().Manifest.Name);
        Assert.Single(Directory.GetDirectories(folder));
        Assert.False(File.Exists(orphan));
        Assert.False(Directory.Exists(retired));
        Assert.True(Directory.Exists(unrelated));
    }

    [Theory]
    [InlineData(false, "{")]
    [InlineData(true, "{}")]
    public void A_damaged_backup_cannot_block_edit_or_delete_and_the_next_undo(bool delete, string content)
    {
        var id = _store.Create(null, Spec()).Id!;
        var edited = _store.Update(id, new WingmanWidgetSpec { Name = "Second" });
        File.WriteAllText(Current(id).RootPath + ".undo", content);
        Assert.False(_store.Undo(id, edited.Revision!).Ok);
        var changed = delete ? _store.Delete(id, edited.Revision)
            : _store.Update(id, new WingmanWidgetSpec { Name = "Third" }, expectedRevision: edited.Revision);
        Assert.True(changed.Ok);
        Assert.True(_store.Undo(id, (delete ? edited : changed).Revision!).Ok);
        Assert.Equal("Second", Current(id).Manifest.Name);
    }

    [Fact]
    public void A_clean_live_render_advances_the_recovery_point_and_stale_reports_do_not()
    {
        var first = _store.Create(null, Spec());
        var id = first.Id!;
        var second = _store.Update(id, new WingmanWidgetSpec { Name = "Second" });
        Assert.False(_store.RecordRender(id, first.Revision, working: true, capture: false));
        Assert.True(_store.RecordRender(id, second.Revision, working: true, capture: false));
        var third = _store.Update(id, new WingmanWidgetSpec { Name = "Third" });
        Assert.False(_store.RecordRender(id, second.Revision, working: true, capture: false));
        var fourth = _store.Update(id, new WingmanWidgetSpec { Name = "Fourth" }, expectedRevision: third.Revision);
        Assert.True(_store.Undo(id, fourth.Revision!).Ok);
        Assert.Equal("Second", Current(id).Manifest.Name);
    }

    [Fact]
    public void Undo_is_fresh_and_rechecks_grants_after_repeated_failed_edits()
    {
        var id = _store.Create(null, Spec(s =>
        {
            s.NetFetch = ["api.example.com"];
            s.Dispatch = ["system.sendKeys"];
            s.Page = true;
            s.AppData = true;
        })).Id!;
        var first = Current(id);
        _approvals.Approve(first, null, all: true);
        Assert.True(_approvals.GrantInput(first));
        for (var i = 0; i < 3; i++)
        {
            Assert.True(_store.Update(id, new WingmanWidgetSpec { Code = WingmanWidgetValidatorTests.GoodCode + "const bad = ;", Page = false }).Ok);
            _store.Errors.Add(id, new WingmanWidgetErrorReport { Kind = "boot-error", Message = "syntax" });
        }
        var broken = Current(id);
        Assert.True(_store.ToDto(broken).CanUndo);
        Assert.True(_store.Undo(id, first.ContentHash!).Conflict);
        var restored = _store.Undo(id, broken.ContentHash!);
        Assert.True(restored.Ok, string.Join(", ", restored.Errors));
        Assert.Equal("1.0.4", restored.Version);
        var live = Current(id);
        Assert.False(_store.ToDto(live).CanUndo);
        Assert.NotEqual(first.ContentHash, live.ContentHash);
        Assert.Equal(WingmanWidgetValidatorTests.GoodCode, _store.ReadCode(live));
        Assert.True(live.Manifest.Page);
        Assert.True(live.Manifest.Capabilities.AppData);
        Assert.Single(_approvals.State(live).PendingHosts);
        Assert.False(_approvals.InputGranted(live));
        Assert.Equal(0, _store.Errors.Count(id));
        Assert.False(_store.Undo(id, broken.ContentHash!).Ok);
        Assert.Empty(Directory.GetFiles(Path.Combine(_wingmanRoot, id), "*.undo"));
    }

    [Fact]
    public void A_recreated_id_cannot_consume_an_old_delete_or_undo()
    {
        var id = _store.Create(null, Spec()).Id!;
        var revision = Current(id).ContentHash!;
        Assert.True(_store.Delete(id, revision).Ok);
        Assert.True(_store.Create(null, Spec()).Ok);
        Assert.Null(_store.LastDeleted);
        Assert.True(_store.Delete(id, revision).Conflict);
        Assert.True(_store.Undo(id, revision).Conflict);
        Assert.NotEqual(revision, Current(id).ContentHash);
    }

    [Fact]
    public void A_flat_install_upgrades_on_edit_and_remains_recoverable()
    {
        const string id = "local.wingman.cpu";
        var path = Directory.CreateDirectory(Path.Combine(_wingmanRoot, id)).FullName;
        File.WriteAllText(Path.Combine(path, "manifest.json"), """{"schema":"nexus.app/1","id":"local.wingman.cpu","name":"CPU","version":"1.0.3","runtime":"sdk","sizes":["2x2"],"capabilities":{"sensors.read":["cpu.*"]}}""");
        File.WriteAllText(Path.Combine(path, "widget.mjs"), WingmanWidgetValidatorTests.GoodCode);
        _registry.Refresh();
        Assert.True(_store.Update(id, new WingmanWidgetSpec { Name = "Modern" }).Ok);
        Assert.True(_store.Undo(id, Current(id).ContentHash!).Ok);
        Assert.Equal("CPU", Current(id).Manifest.Name);
        Assert.Equal("1.0.5", Current(id).Manifest.Version);
    }

    [Fact]
    public void Create_refuses_a_duplicate_name_and_asks_for_another()
    {
        Assert.True(_store.Create(null, Spec()).Ok);
        var second = _store.Create(null, Spec());
        Assert.False(second.Ok);
        Assert.True(second.NameTaken);
        Assert.Contains("Pick a different name", second.Errors[0]);
    }

    [Fact]
    public void Create_returns_validator_errors_and_writes_nothing()
    {
        var result = _store.Create(null, Spec(s => s.Code = "const x = 1;"));
        Assert.False(result.Ok);
        Assert.NotEmpty(result.Errors);
        Assert.Empty(Directory.GetDirectories(_wingmanRoot));
    }

    [Fact]
    public void Update_bumps_the_patch_version_and_serves_the_new_source()
    {
        _store.Create(null, Spec());
        var updated = _store.Update("local.wingman.cpu", new WingmanWidgetSpec { Code = WingmanWidgetValidatorTests.GoodCode + "// v2\n" });
        Assert.True(updated.Ok, string.Join("; ", updated.Errors));
        Assert.Equal("1.0.1", updated.Version);
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        Assert.Equal("1.0.1", entry.Manifest.Version);
        Assert.Contains("// v2", File.ReadAllText(Path.Combine(entry.RootPath, "widget.mjs")));
        Assert.Equal("1.0.2", _store.Update("local.wingman.cpu", new WingmanWidgetSpec { Name = "CPU 2" }).Version);
    }

    [Fact]
    public void A_failed_update_leaves_the_old_version_in_place()
    {
        _store.Create(null, Spec());
        var bad = _store.Update("local.wingman.cpu", new WingmanWidgetSpec { Code = "nothing here" });
        Assert.False(bad.Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        Assert.Equal("1.0.0", entry.Manifest.Version);
    }

    [Theory]
    [InlineData("1.2.3", "1.2.4")]
    [InlineData("1.0.9", "1.0.10")]
    [InlineData("garbage", "1.0.1")]
    public void BumpPatch_increments_only_the_patch_number(string from, string to) =>
        Assert.Equal(to, WingmanWidgetStore.BumpPatch(from));

    private AppEntry Current(string id) => _store.Entries().Single(e => e.Id == id);

    [Fact]
    public void Listing_is_last_modified_first_with_name_as_the_tie_break()
    {
        var ids = new[] { "Alpha", "Bravo", "Charlie" }
            .Select(name => _store.Create(null, Spec(s => s.Name = name)).Id!).ToArray();
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        // Alpha and Charlie share a time, Bravo is newer.
        File.SetLastWriteTimeUtc(Path.Combine(Current(ids[0]).RootPath, "manifest.json"), stamp);
        File.SetLastWriteTimeUtc(Path.Combine(Current(ids[1]).RootPath, "manifest.json"), stamp.AddHours(1));
        File.SetLastWriteTimeUtc(Path.Combine(Current(ids[2]).RootPath, "manifest.json"), stamp);
        _registry.Refresh();

        var names = WingmanWidgetStore.NewestFirst(_store.Entries().Select(_store.ToDto)).Select(w => w.Name);
        Assert.Equal(new[] { "Bravo", "Alpha", "Charlie" }, names);
    }

    [Fact]
    public void An_edit_moves_the_widget_to_the_top()
    {
        var first = _store.Create(null, Spec(s => s.Name = "Alpha")).Id!;
        var second = _store.Create(null, Spec(s => s.Name = "Bravo")).Id!;
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(Current(first).RootPath, "manifest.json"), old);
        File.SetLastWriteTimeUtc(Path.Combine(Current(second).RootPath, "manifest.json"), old);
        Assert.True(_store.Update(first, new WingmanWidgetSpec { Name = "Alpha 2" }, renameOnly: true).Ok);

        var ids2 = WingmanWidgetStore.NewestFirst(_store.Entries().Select(_store.ToDto)).Select(w => w.Id);
        Assert.Equal(new[] { first, second }, ids2);
    }

    private string CreateOlderWidgetWithoutSample()
    {
        var id = _store.Create(null, Spec()).Id!;
        // A widget saved before sample data was required: its source never calls usePreview().
        File.WriteAllText(Path.Combine(Current(id).RootPath, "widget.mjs"), WingmanWidgetValidatorTests.GoodCode.Replace("usePreview", "usePreviewless"));
        _registry.Refresh();
        return id;
    }

    [Fact]
    public void An_update_that_leaves_the_code_alone_passes_for_an_older_widget_without_sample_data()
    {
        var id = CreateOlderWidgetWithoutSample();
        Assert.True(_store.Update(id, new WingmanWidgetSpec { Name = "Renamed CPU" }).Ok);
        Assert.True(_store.Update(id, new WingmanWidgetSpec { SensorsRead = new List<string> { "cpu.*", "gpu.*" } }).Ok);
    }

    [Fact]
    public void An_update_that_changes_the_code_must_bring_sample_data()
    {
        var id = CreateOlderWidgetWithoutSample();
        var bare = WingmanWidgetValidatorTests.GoodCode.Replace("usePreview", "usePreviewless") + "// changed\n";
        var refused = _store.Update(id, new WingmanWidgetSpec { Code = bare });
        Assert.False(refused.Ok);
        Assert.Contains(refused.Errors, e => e.Contains("usePreview()"));
        Assert.True(_store.Update(id, new WingmanWidgetSpec { Code = WingmanWidgetValidatorTests.GoodCode + "// changed\n" }).Ok);
    }

    [Fact]
    public void A_new_widget_must_bring_sample_data()
    {
        var created = _store.Create(null, Spec(s => s.Code = WingmanWidgetValidatorTests.GoodCode.Replace("usePreview", "usePreviewless")));
        Assert.False(created.Ok);
    }

    [Fact]
    public void Wingman_widgets_are_listed_with_source_wingman_and_stay_out_of_the_install_catalogue()
    {
        _store.Create(null, Spec());
        var installer = new AppInstaller(_registry, new Nexus.Service.Sensors.OemInfo(), null, () => _userRoot);
        Assert.DoesNotContain(installer.Catalogue().Entries, e => e.Id == "local.wingman.cpu");
        Assert.False(installer.Install("local.wingman.cpu").Installed);
        Assert.Single(_store.Entries());
    }

    [Fact]
    public void A_wingman_root_never_shadows_or_impersonates_another_app()
    {
        // A folder in the Wingman root outside the namespace is ignored, even when no other app has the id.
        var dir = _dir.Dir("apps-wingman/com.evil.app");
        File.WriteAllText(Path.Combine(dir, "manifest.json"), "{\"schema\":\"nexus.app/1\",\"id\":\"com.evil.app\",\"name\":\"x\",\"version\":\"1.0.0\",\"runtime\":\"sdk\",\"sizes\":[\"2x2\"]}");
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "x");
        _registry.Refresh();
        Assert.False(_registry.TryGet("com.evil.app", out _));
    }

    [Fact]
    public void Delete_removes_files_approvals_and_registry_entry()
    {
        _store.Create(null, Spec(s => s.NetFetch = new List<string> { "api.example.com" }));
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        _approvals.Approve(entry, null, all: true);
        Assert.True(_store.Delete("local.wingman.cpu").Ok);
        Assert.False(_registry.TryGet("local.wingman.cpu", out _));
        Assert.Empty(_config.Load().WingmanWidgetApprovals);
        Assert.False(_store.Delete("local.wingman.cpu").Ok);
    }

    [Fact]
    public void Update_asks_approval_again_only_for_what_it_adds()
    {
        _store.Create(null, Spec(s => s.NetFetch = new List<string> { "a.example.com" }));
        Assert.True(_registry.TryGet("local.wingman.cpu", out var v1));
        _approvals.Approve(v1, new[] { "a.example.com" }, all: false);

        _store.Update("local.wingman.cpu", new WingmanWidgetSpec
        {
            NetFetch = new List<string> { "a.example.com", "b.example.com" },
            SensorsRead = new List<string> { "cpu.*" },
            Dispatch = new List<string>(),
            AppData = false,
            Code = WingmanWidgetValidatorTests.GoodCode + "useFetch('x');",
        });
        Assert.True(_registry.TryGet("local.wingman.cpu", out var v2));
        var state = _approvals.State(v2);
        Assert.Equal(new[] { "a.example.com" }, state.ApprovedHosts);
        Assert.Equal(new[] { "b.example.com" }, state.PendingHosts);

        // Dropping a host revokes its approval: re-adding it needs approval again.
        _store.Update("local.wingman.cpu", new WingmanWidgetSpec { NetFetch = new List<string> { "b.example.com" }, Code = WingmanWidgetValidatorTests.GoodCode + "useFetch('x');" });
        _store.Update("local.wingman.cpu", new WingmanWidgetSpec { NetFetch = new List<string> { "a.example.com", "b.example.com" }, Code = WingmanWidgetValidatorTests.GoodCode + "useFetch('x');" });
        Assert.True(_registry.TryGet("local.wingman.cpu", out var v4));
        Assert.Equal(new[] { "a.example.com", "b.example.com" }, _approvals.State(v4).PendingHosts);
    }

    [Fact]
    public void Declared_actions_need_no_approval_but_hosts_still_do()
    {
        _store.Create(null, Spec(s =>
        {
            s.Dispatch = new List<string> { "displays.setBrightness" };
            s.NetFetch = new List<string> { "www.example.com" };
            s.Code = WingmanWidgetValidatorTests.GoodCode + "useDispatch(); useFetch('x');";
        }));
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));

        var state = _approvals.State(entry);
        Assert.Equal(new[] { "displays.setBrightness" }, state.ApprovedActions);
        Assert.Empty(_approvals.EffectiveHosts(entry));
        Assert.Equal(new[] { "www.example.com" }, state.PendingHosts);

        _approvals.Approve(entry, new[] { "www.example.com" }, all: false);
        Assert.Equal(new[] { "www.example.com" }, _approvals.EffectiveHosts(entry));
        _approvals.Revoke(entry, null, all: true);
        Assert.Empty(_approvals.EffectiveHosts(entry));
        // Revoking never takes an action away: there is nothing to approve.
        Assert.Equal(new[] { "displays.setBrightness" }, _approvals.State(entry).ApprovedActions);
    }

    [Fact]
    public void A_widget_that_can_read_the_pc_identity_is_flagged_for_the_page()
    {
        _store.Create(null, Spec(s => { s.Dispatch = new List<string> { "displays.list" }; s.Code = WingmanWidgetValidatorTests.GoodCode + "useDispatch();"; }));
        Assert.False(_store.ToDto(Entry()).ReadsPcIdentity);

        _store.Update("local.wingman.cpu", new WingmanWidgetSpec { Dispatch = new List<string> { "system.specs" }, Code = WingmanWidgetValidatorTests.GoodCode + "useDispatch();" });
        Assert.True(_store.ToDto(Entry()).ReadsPcIdentity);

        AppEntry Entry() { Assert.True(_registry.TryGet("local.wingman.cpu", out var e)); return e; }
    }

    [Fact]
    public void Approving_a_name_the_widget_never_requested_does_nothing()
    {
        _store.Create(null, Spec());
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        _approvals.Approve(entry, new[] { "evil.example.com" }, all: false);
        Assert.Empty(_config.Load().WingmanWidgetApprovals);
    }

    [Fact]
    public void Non_wingman_apps_keep_their_manifest_allowlist()
    {
        var dir = _dir.Dir("apps/com.example.plain");
        File.WriteAllText(Path.Combine(dir, "manifest.json"), "{\"schema\":\"nexus.app/1\",\"id\":\"com.example.plain\",\"name\":\"x\",\"version\":\"1.0.0\",\"runtime\":\"sdk\",\"sizes\":[\"2x2\"],\"capabilities\":{\"dispatch\":[\"displays.list\"],\"net.fetch\":[\"a.example.com\"]}}");
        File.WriteAllText(Path.Combine(dir, "widget.mjs"), "x");
        _registry.Refresh();
        Assert.True(_registry.TryGet("com.example.plain", out var plain));
        Assert.Equal(new[] { "a.example.com" }, _approvals.EffectiveHosts(plain));
    }

    [Fact]
    public async Task The_proxy_refuses_an_unapproved_host_and_serves_it_once_approved()
    {
        _store.Create(null, Spec(s =>
        {
            s.NetFetch = new List<string> { "www.example.com" };
            s.Code = WingmanWidgetValidatorTests.GoodCode + "useFetch('x');";
        }));
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        var proxy = new AppProxyService(new StubFactory(), _registry, _approvals);
        var request = new AppProxyRequest { AppId = "local.wingman.cpu", Url = "https://www.example.com/data" };

        var refused = await proxy.ExecuteAsync(request);
        Assert.False(refused.Ok);
        Assert.Contains("approval", refused.Error);

        _approvals.Approve(entry, null, all: true);
        var served = await proxy.ExecuteAsync(request);
        Assert.True(served.Ok, served.Error);

        // Approval covers only what the manifest declares.
        var other = await proxy.ExecuteAsync(new AppProxyRequest { AppId = "local.wingman.cpu", Url = "https://other.example.org/" });
        Assert.False(other.Ok);
        Assert.Contains("allowlist", other.Error);

        _approvals.Revoke(entry, null, all: true);
        Assert.False((await proxy.ExecuteAsync(request)).Ok);
    }

    [Fact]
    public async Task A_proxy_without_an_approval_store_gives_wingman_widgets_no_hosts()
    {
        _store.Create(null, Spec(s =>
        {
            s.NetFetch = new List<string> { "www.example.com" };
            s.Code = WingmanWidgetValidatorTests.GoodCode + "useFetch('x');";
        }));
        var proxy = new AppProxyService(new StubFactory(), _registry);
        Assert.False((await proxy.ExecuteAsync(new AppProxyRequest { AppId = "local.wingman.cpu", Url = "https://www.example.com/" })).Ok);
    }

    [Fact]
    public void Contract_issues_keep_their_own_budget_and_never_push_out_real_errors()
    {
        Assert.True(_store.Errors.Add("local.wingman.cpu", new WingmanWidgetErrorReport { Kind = "worker-error", Message = "crash" }));
        for (var i = 0; i < WingmanWidgetErrors.ContractPerWidget + 4; i++)
        {
            Assert.True(_store.Errors.Add("local.wingman.cpu", new WingmanWidgetErrorReport { Kind = WingmanWidgetErrors.ContractKind, Message = "issue " + i }));
        }
        var all = _store.Errors.Get("local.wingman.cpu");
        Assert.Equal("crash", all[0].Message);
        Assert.Equal(WingmanWidgetErrors.ContractPerWidget, all.Count(e => e.Kind == WingmanWidgetErrors.ContractKind));
        _store.Errors.Clear("local.wingman.cpu");
        Assert.Empty(_store.Errors.Get("local.wingman.cpu"));
    }

    [Fact]
    public void Errors_keep_the_last_few_per_widget_and_clear_on_update()
    {
        _store.Create(null, Spec());
        for (var i = 0; i < 8; i++)
        {
            Assert.True(_store.Errors.Add("local.wingman.cpu", new WingmanWidgetErrorReport { Kind = "worker-error", Message = "boom " + i, Line = i }));
        }
        var kept = _store.Errors.Get("local.wingman.cpu");
        Assert.Equal(WingmanWidgetErrors.PerWidget, kept.Count);
        Assert.Equal("boom 7", kept[^1].Message);
        Assert.False(_store.Errors.Add("local.wingman.cpu", new WingmanWidgetErrorReport { Kind = "nope", Message = "x" }));

        _store.Update("local.wingman.cpu", new WingmanWidgetSpec { Name = "CPU 2" });
        Assert.Empty(_store.Errors.Get("local.wingman.cpu"));
    }

    [Fact]
    public void The_listing_dto_splits_requested_approved_and_pending()
    {
        _store.Create(null, Spec(s => s.NetFetch = new List<string> { "a.example.com", "b.example.com" }));
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        _approvals.Approve(entry, new[] { "a.example.com" }, all: false);
        var dto = _store.ToDto(entry);
        Assert.Equal(2, dto.Requested.Hosts.Count);
        Assert.Equal(new[] { "a.example.com" }, dto.Approved.Hosts);
        Assert.Equal(new[] { "b.example.com" }, dto.Pending.Hosts);
    }

    [Fact]
    public void A_recreated_widget_does_not_inherit_the_old_ones_approvals()
    {
        _store.Create(null, Spec(s => s.NetFetch = new List<string> { "a.example.com" }));
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        _approvals.Approve(entry, null, all: true);
        // Simulate a delete that lost the registry entry but left the approval (folder removed by hand).
        Directory.Delete(entry.RootPath, recursive: true);
        _registry.Refresh();
        Assert.True(_store.Create(null, Spec(s => s.NetFetch = new List<string> { "a.example.com" })).Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu", out var fresh));
        Assert.Equal(new[] { "a.example.com" }, _approvals.State(fresh).PendingHosts);
    }

    [Fact]
    public void A_folder_without_a_manifest_does_not_block_the_name()
    {
        var debris = _dir.Dir("apps-wingman/local.wingman.cpu");
        File.WriteAllText(Path.Combine(debris, "widget.mjs"), "leftover");
        Assert.True(_store.Create(null, Spec()).Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu", out _));
    }

    [Fact]
    public void Failed_delete_keeps_the_live_widget_and_its_approvals()
    {
        if (OperatingSystem.IsWindows()) return;
        _store.Create(null, Spec(s => s.NetFetch = new List<string> { "a.example.com" }));
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        _approvals.Approve(entry, null, all: true);
        // A read-only parent makes removing the widget folder fail.
        File.SetUnixFileMode(_wingmanRoot, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.False(_store.Delete("local.wingman.cpu").Ok);
        }
        finally
        {
            File.SetUnixFileMode(_wingmanRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.True(_store.TryGet(entry.Id, out var stillLive));
        Assert.Single(_approvals.State(stillLive).ApprovedHosts);
        Assert.Null(_store.LastDeleted);
    }

    [Fact]
    public async Task Concurrent_edits_with_the_same_read_can_only_commit_once()
    {
        var created = _store.Create(null, Spec());
        Assert.NotNull(created.Revision);
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(i => Task.Run(() =>
            _store.Update(created.Id!, new WingmanWidgetSpec { Name = $"Change {i}" }, expectedRevision: created.Revision))));
        var winner = Assert.Single(results, r => r.Ok);
        Assert.Equal(2, results.Count(r => r.Conflict));
        Assert.Equal(winner.Revision, Current(created.Id!).ContentHash);
        Assert.Equal("1.0.1", winner.Version);
    }

    [Fact]
    public async Task Parallel_updates_get_distinct_versions()
    {
        _store.Create(null, Spec());
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i =>
            Task.Run(() => _store.Update("local.wingman.cpu", new WingmanWidgetSpec()))));
        Assert.All(results, r => Assert.True(r.Ok, string.Join("; ", r.Errors)));
        Assert.Equal(8, results.Select(r => r.Version).Distinct().Count());
        Assert.True(_registry.TryGet("local.wingman.cpu", out var entry));
        Assert.Equal("1.0.8", entry.Manifest.Version);
    }

    [Fact]
    public async Task An_update_racing_a_delete_never_resurrects_the_widget()
    {
        _store.Create(null, Spec());
        var update = Task.Run(() => _store.Update("local.wingman.cpu", new WingmanWidgetSpec()));
        var delete = Task.Run(() => _store.Delete("local.wingman.cpu"));
        await Task.WhenAll(update, delete);
        if ((await delete).Ok)
        {
            Assert.False(_registry.TryGet("local.wingman.cpu", out _));
            Assert.False(File.Exists(Path.Combine(_wingmanRoot, "local.wingman.cpu", "manifest.json")));
        }
    }

    [Fact]
    public void Writes_refuse_to_go_through_a_link()
    {
        _store.Create(null, Spec());
        var outside = _dir.Dir("outside");
        var dir = Path.Combine(_wingmanRoot, "local.wingman.cpu");
        Directory.Delete(dir, recursive: true);
        Directory.CreateSymbolicLink(dir, outside);
        var result = _store.Create(null, Spec());
        Assert.False(File.Exists(Path.Combine(outside, "widget.mjs")));
        Assert.True(!result.Ok || !File.Exists(Path.Combine(outside, "manifest.json")));
    }

    [Fact]
    public async Task Concurrent_registry_refreshes_never_show_an_empty_registry()
    {
        _store.Create(null, Spec());
        var stop = false;
        var empty = 0;
        var reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                if (!_registry.TryGet("local.wingman.cpu", out _)) Interlocked.Increment(ref empty);
            }
        });
        for (var i = 0; i < 200; i++) _registry.Refresh();
        Volatile.Write(ref stop, true);
        await reader;
        Assert.Equal(0, empty);
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new OkHandler(), disposeHandler: false);

        private sealed class OkHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") });
        }
    }
}
