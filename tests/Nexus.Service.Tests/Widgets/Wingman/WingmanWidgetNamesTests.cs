using System.Text.Json;
using Nexus.Service.Mcp;
using Nexus.Service.Mcp.Widgets;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.Wingman;
using Nexus.Service.Wingman;
using Xunit;

namespace Nexus.Service.Tests.Widgets.Wingman;

/// <summary>Wingman widget names: unique (trimmed, case-insensitive) across built-in widgets and other Wingman
/// widgets, user-renamable, and never carrying a description.</summary>
public sealed class WingmanWidgetNamesTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _root;
    private readonly AppRegistry _registry;
    private string? _language = "de";
    private readonly BuiltinWidgetNames _builtin;
    private readonly WingmanWidgetStore _store;
    private readonly WingmanWidgetErrors _errors = new();
    private readonly WingmanAuthoringGate _gate = new();
    private readonly TestableConfigStore _config;

    public WingmanWidgetNamesTests()
    {
        _root = _dir.Dir("apps-wingman");
        _config = new TestableConfigStore(Path.Combine(_dir.Root, "settings.json"));
        _registry = new AppRegistry(() => new List<AppInstallPaths.Root> { new(_root, AppInstallPaths.Source.Wingman) });
        _builtin = new BuiltinWidgetNames(
            new Dictionary<string, string[]> { ["en"] = new[] { "Clock", "Actions" }, ["de"] = new[] { "Uhr" }, ["fr"] = new[] { "Horloge", "Actions Rapides", "Had" } },
            () => _language);
        _store = new WingmanWidgetStore(_registry, new WingmanWidgetApprovals(_config), _errors, new MultiplexHub(), null, () => _root, _builtin);
        _gate.Open();
    }

    public void Dispose() => _dir.Dispose();

    private static readonly Dictionary<string, string[]> Caps = new() { ["sensors.read"] = new[] { "cpu.*" } };

    private static WingmanWidgetSpec Spec(string name) => new()
    {
        Name = name,
        Sizes = new List<string> { "2x2" },
        SensorsRead = new List<string> { "cpu.*" },
        Code = WingmanWidgetValidatorTests.GoodCode,
    };

    [Theory]
    [InlineData("Clock")]
    [InlineData("  clock ")]
    [InlineData("CLOCK")]
    [InlineData("Uhr")]
    public void A_built_in_widget_name_is_rejected_on_create_in_any_case_in_english_and_the_ui_language(string name)
    {
        var result = _store.Create(null, Spec(name));

        Assert.False(result.Ok);
        Assert.Contains("taken by a built-in widget", result.Errors[0]);
        Assert.Contains("Pick a different name", result.Errors[0]);
        Assert.Empty(_store.Entries());
    }

    [Fact]
    public void Another_wingman_widgets_name_is_rejected_on_create_and_on_rename()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        Assert.True(_store.Create(null, Spec("RAM Load")).Ok);

        var create = _store.Create("other-slug", Spec("  cpu load"));
        var rename = _store.Update("local.wingman.ram-load", new WingmanWidgetSpec { Name = "CPU LOAD" });

        Assert.False(create.Ok);
        Assert.Contains("taken by another widget", create.Errors[0]);
        Assert.False(rename.Ok);
        Assert.Contains("Pick a different name", rename.Errors[0]);
        Assert.True(_registry.TryGet("local.wingman.ram-load", out var entry));
        Assert.Equal("RAM Load", entry.Manifest.Name);
    }

    [Fact]
    public void Renaming_to_a_built_in_name_is_rejected()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);

        var rename = _store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "clock" });

        Assert.False(rename.Ok);
        Assert.Contains("built-in", rename.Errors[0]);
    }

    [Fact]
    public void Renaming_to_its_own_name_with_a_case_change_is_allowed()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);

        var rename = _store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "cpu LOAD " });

        Assert.True(rename.Ok, string.Join("; ", rename.Errors));
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var entry));
        Assert.Equal("cpu LOAD", entry.Manifest.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_name_is_rejected_on_rename(string name)
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);

        Assert.False(_store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = name }, renameOnly: true).Ok);
    }

    [Fact]
    public async Task The_create_and_update_tools_tell_the_model_the_name_is_taken()
    {
        var create = new CreateWidgetTool(_gate, _store, new WingmanWidgetPlacer(_config, new MultiplexHub()));
        var update = new UpdateWidgetTool(_gate, _store);

        var refused = await create.ExecuteAsync(JsonSerializer.SerializeToElement(
            new { name = "Clock", sizes = new[] { "2x2" }, capabilities = Caps, code = WingmanWidgetValidatorTests.GoodCode }), CancellationToken.None);
        Assert.True(refused.IsError);
        Assert.Contains("taken", refused.Text);
        Assert.Contains("Pick a different name", refused.Text);

        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        var renamed = await update.ExecuteAsync(JsonSerializer.SerializeToElement(new { id = "local.wingman.cpu-load", expected_revision = _store.Entries().Single().ContentHash, name = "clock" }), CancellationToken.None);
        Assert.True(renamed.IsError);
        Assert.Contains("taken", renamed.Text);
    }

    [Fact]
    public async Task The_tools_take_no_description_and_a_description_a_model_sends_is_dropped()
    {
        var create = new CreateWidgetTool(_gate, _store, new WingmanWidgetPlacer(_config, new MultiplexHub()));
        Assert.DoesNotContain("\"description\":{\"type\":\"string\",\"maxLength\"", create.InputSchemaJson);
        Assert.DoesNotContain("\"description\":{\"type\":\"string\",\"maxLength\"", new UpdateWidgetTool(_gate, _store).InputSchemaJson);

        var made = await create.ExecuteAsync(JsonSerializer.SerializeToElement(
            new { name = "CPU Load", description = "live animated chart for any sensor", sizes = new[] { "2x2" }, capabilities = Caps, code = WingmanWidgetValidatorTests.GoodCode }), CancellationToken.None);

        Assert.False(made.IsError, made.Text);
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var entry));
        Assert.Null(entry.Manifest.Description);
        Assert.DoesNotContain("description", File.ReadAllText(Path.Combine(entry.RootPath, "manifest.json")));
        Assert.DoesNotContain("live animated", JsonSerializer.Serialize(_store.ToDto(entry), AppJsonContext.Default.WingmanWidgetDto));
    }

    [Fact]
    public void A_stored_description_is_not_shown()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var entry));
        var path = Path.Combine(entry.RootPath, "manifest.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["description"] = "Ryzen and RTX text";
        File.WriteAllText(path, node.ToJsonString());

        _registry.Refresh();

        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var reloaded));
        Assert.Null(reloaded.Manifest.Description);
    }

    [Fact]
    public void A_rename_does_not_re_validate_the_stored_code()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var entry));
        // Code a stricter rule would refuse today (no mount call).
        File.WriteAllText(Path.Combine(entry.RootPath, "widget.mjs"), "// legacy\n");

        var rename = _store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "Processor" }, renameOnly: true);

        Assert.True(rename.Ok, string.Join("; ", rename.Errors));
        Assert.False(_store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "Again" }).Ok);
    }

    [Fact]
    public void Only_english_and_the_current_ui_language_are_reserved()
    {
        Assert.True(_builtin.Contains("  clock "));
        Assert.True(_builtin.Contains("UHR"));
        Assert.False(_builtin.Contains("Horloge"));

        _language = "fr";
        Assert.True(_builtin.Contains("horloge"));
        Assert.False(_builtin.Contains("Uhr"));
        Assert.True(_builtin.Contains("Clock"));

        _language = null;
        Assert.False(_builtin.Contains("Uhr"));
        Assert.True(_builtin.Contains("Clock"));

        _language = "xx";
        Assert.True(_builtin.Contains("Clock"));
        Assert.False(_builtin.Contains("Horloge"));
    }

    [Fact]
    public void A_rename_keeps_the_code_capabilities_and_error_record_and_bumps_the_version()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var before));
        var codeBefore = File.ReadAllText(Path.Combine(before.RootPath, "widget.mjs"));
        Assert.True(_errors.Add("local.wingman.cpu-load", new WingmanWidgetErrorReport { Kind = "worker-error", Message = "boom" }));

        var rename = _store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "Processor" }, renameOnly: true);

        Assert.True(rename.Ok, string.Join("; ", rename.Errors));
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var after));
        Assert.Equal("Processor", after.Manifest.Name);
        Assert.Equal("1.0.1", after.Manifest.Version);
        Assert.Equal(codeBefore, File.ReadAllText(Path.Combine(after.RootPath, "widget.mjs")));
        Assert.Equal(before.Manifest.Capabilities.SensorsRead, after.Manifest.Capabilities.SensorsRead);
        Assert.Equal(before.Manifest.Sizes, after.Manifest.Sizes);
        Assert.Equal(1, _errors.Count("local.wingman.cpu-load"));

        Assert.True(_store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Sizes = new List<string> { "2x2" } }).Ok);
        Assert.Equal(0, _errors.Count("local.wingman.cpu-load"));
    }

    [Fact]
    public void A_rename_of_a_manifest_with_no_sizes_does_not_throw()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var entry));
        var path = Path.Combine(entry.RootPath, "manifest.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["sizes"] = new System.Text.Json.Nodes.JsonArray();
        node.Remove("defaultSize");
        File.WriteAllText(path, node.ToJsonString());
        _registry.Refresh();

        var rename = _store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "Processor" }, renameOnly: true);

        Assert.True(rename.Ok, string.Join("; ", rename.Errors));
    }

    [Fact]
    public void A_rename_of_a_widget_that_is_gone_is_not_found()
    {
        var result = _store.Update("local.wingman.gone", new WingmanWidgetSpec { Name = "X" }, renameOnly: true);

        Assert.True(result.NotFound);
    }

    [Fact]
    public void The_rename_route_maps_ok_gone_taken_and_other_refusals_to_200_404_409_and_400()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        Assert.True(_store.Create(null, Spec("RAM Load")).Ok);

        var ok = WingmanWidgetRoutes.RenameOutcome(_store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "Processor" }, renameOnly: true));
        var gone = WingmanWidgetRoutes.RenameOutcome(_store.Update("local.wingman.gone", new WingmanWidgetSpec { Name = "X" }, renameOnly: true));
        var taken = WingmanWidgetRoutes.RenameOutcome(_store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "ram load" }, renameOnly: true));
        var empty = WingmanWidgetRoutes.RenameOutcome(_store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "" }, renameOnly: true));

        Assert.Equal(200, ok.Status);
        Assert.Equal(404, gone.Status);
        Assert.Equal("No such Wingman widget.", gone.Body.Msg);
        Assert.Equal(409, taken.Status);
        Assert.Equal(400, empty.Status);
    }

    [Fact]
    public void The_store_backed_list_reads_the_ui_language_setting()
    {
        var embedded = BuiltinWidgetNames.LoadEmbedded();
        var german = embedded["de"].First(n => !embedded["en"].Contains(n, StringComparer.OrdinalIgnoreCase));
        var english = embedded["en"][0];
        var names = new BuiltinWidgetNames(_config);

        _config.Update(s => s.Theme.Language = "de");
        Assert.True(names.Contains(german));
        Assert.True(names.Contains(english));

        _config.Update(s => s.Theme.Language = "en");
        Assert.False(names.Contains(german));
        Assert.True(names.Contains(english));
    }

    [Fact]
    public void The_embedded_list_needs_no_push_and_knows_english_and_other_locales()
    {
        var embedded = BuiltinWidgetNames.LoadEmbedded();

        Assert.NotEmpty(embedded["en"]);
        Assert.True(embedded.Count > 1);
        var names = new BuiltinWidgetNames(embedded, () => "en");
        Assert.True(names.Contains(embedded["en"][0]));
    }

    [Fact]
    public void A_new_name_that_slugs_to_a_renamed_widgets_old_id_gets_a_fresh_id()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        Assert.True(_store.Update("local.wingman.cpu-load", new WingmanWidgetSpec { Name = "Processor" }).Ok);

        var created = _store.Create(null, Spec("CPU Load"));

        Assert.True(created.Ok, string.Join("; ", created.Errors));
        Assert.Equal("local.wingman.cpu-load-2", created.Id);
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var old));
        Assert.Equal("Processor", old.Manifest.Name);
    }

    [Fact]
    public void An_explicit_id_that_is_taken_is_refused_without_pointing_at_the_other_widget()
    {
        Assert.True(_store.Create("mine", Spec("CPU Load")).Ok);

        var again = _store.Create("mine", Spec("Other Name"));

        Assert.False(again.Ok);
        Assert.DoesNotContain("update_widget", again.Errors[0]);
        Assert.Contains("different id", again.Errors[0]);
    }

    [Fact]
    public void A_name_clash_never_tells_the_model_to_edit_the_other_widget()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);

        var clash = _store.Create("other", Spec("cpu load"));

        Assert.True(clash.NameTaken);
        Assert.DoesNotContain("update_widget", clash.Errors[0]);
        Assert.DoesNotContain("local.wingman", clash.Errors[0]);
    }

#if DEV_TOOLS
    [Fact]
    public void A_wingman_widget_has_no_store_listing_even_with_a_description_in_its_manifest()
    {
        Assert.True(_store.Create(null, Spec("CPU Load")).Ok);
        Assert.True(_registry.TryGet("local.wingman.cpu-load", out var entry));
        var path = Path.Combine(entry.RootPath, "manifest.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        node["description"] = "Ryzen and RTX text";
        File.WriteAllText(path, node.ToJsonString());

        Assert.Null(global::Nexus.Service.Store.LocalStoreListing.Detail(entry, "en"));
        Assert.Null(global::Nexus.Service.Store.LocalStoreListing.Item(entry, "en"));
    }
#endif

    [Fact]
    public void The_authoring_guide_no_longer_asks_for_a_description()
    {
        Assert.DoesNotContain("description (max", WingmanWidgetLimits.Guide);
    }
}
