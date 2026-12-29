using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Service.Deck;
using Nexus.Service.Lighting.KeyReactive;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Telemetry;

namespace Nexus.Service.Tests.Persistence;

/// <summary>
/// An older build that loads a file written by a newer one must write the newer build's fields back unchanged,
/// at every nesting level, or a downgrade followed by an upgrade silently resets them.
/// </summary>
public class UnknownFieldPersistenceTests : IDisposable
{
    private readonly string _dir;

    public UnknownFieldPersistenceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "nexus-test-unknown-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>Each entry is a path of property names or indexes, and the value a newer build wrote there.</summary>
    private static readonly (string Path, string Json)[] Unknowns =
    [
        ("futureRoot", """{"enabled":true,"ratio":1.50,"tags":["a","b"],"deep":{"n":[1,2,{"k":null}]}}"""),
        ("theme.futureTheme", "\"midnight\""),
        ("lighting.futureLighting", """{"mode":"x","values":[0.10,2]}"""),
        ("lighting.animate.futureAnimate", "42"),
        ("aiIntegration.futureAi", "true"),
        ("cooling.futureCooling", """[1,2,3]"""),
        ("devices.futureDevices", """{"a":{"b":"c"}}"""),
        ("diagnostics.notifications.futureNotify", "7"),
        ("keeb.firmwareLighting.futureKeebFw", "\"fw\""),
        ("panelDevices.p1.futureRecord", """{"x":1}"""),
        ("panelDevices.p1.capabilities.futureCaps", "false"),
        ("diagnostics.sensorAlerts.0.futureRule", "\"r\""),
        ("diagnostics.sensorAlerts.0.sensor.futureSensorRef", "9"),
    ];

    private static string NewerSettingsJson(int schemaVersion)
    {
        var root = new JsonObject
        {
            ["schemaVersion"] = schemaVersion,
            ["aiIntegration"] = new JsonObject { ["allowDevices"] = false },
            ["lighting"] = new JsonObject { ["animate"] = new JsonObject() },
            ["panelDevices"] = new JsonObject
            {
                ["p1"] = new JsonObject { ["id"] = "p1", ["capabilities"] = new JsonObject() },
            },
            ["diagnostics"] = new JsonObject
            {
                ["sensorAlerts"] = new JsonArray(new JsonObject
                {
                    ["id"] = "user-rule",
                    ["sensor"] = new JsonObject { ["category"] = "cpu", ["id"] = "cpu-temp" },
                }),
            },
        };
        foreach (var (path, json) in Unknowns)
        {
            Set(root, path, JsonNode.Parse(json));
        }
        return root.ToJsonString();
    }

    private static void Set(JsonNode root, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        var node = root;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var next = Step(node, parts[i]);
            if (next is null)
            {
                next = new JsonObject();
                node.AsObject()[parts[i]] = next;
            }
            node = next;
        }
        node.AsObject()[parts[^1]] = value;
    }

    private static JsonNode? Step(JsonNode? node, string part) =>
        node is JsonArray array && int.TryParse(part, out var index) ? array[index] : node?[part];

    private static string? Read(JsonNode root, string path)
    {
        var node = (JsonNode?)root;
        foreach (var part in path.Split('.'))
        {
            node = Step(node, part);
        }
        return node?.ToJsonString();
    }

    private static void AssertUnknownsKept(JsonNode written, string file)
    {
        foreach (var (path, json) in Unknowns)
        {
            Assert.True(Read(written, path) == JsonNode.Parse(json)!.ToJsonString(), $"{file}: {path} was not kept as written");
        }
    }

    [Fact]
    public void Settings_keep_unknown_fields_at_every_level_through_load_and_save()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, NewerSettingsJson(NexusSettings.CurrentSchemaVersion));

        var store = new JsonConfigStore(path);
        try
        {
            Assert.False(store.Load().AiIntegration.AllowDevices);
            // An edit marks the document dirty, so the debounced writer saves it.
            store.Update(s => s.Theme.AccentColor = "#112233");
            store.FlushNow();
        }
        finally
        {
            store.Dispose();
        }

        var written = JsonNode.Parse(File.ReadAllText(path))!;
        AssertUnknownsKept(written, "settings.json");
        Assert.Equal("#112233", Read(written, "theme.accentColor")?.Trim('"'));
        Assert.Equal("false", Read(written, "aiIntegration.allowDevices"));
    }

    [Fact]
    public void Settings_keep_unknown_fields_when_a_version_change_saves_at_startup()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, NewerSettingsJson(NexusSettings.CurrentSchemaVersion - 1));

        var store = new JsonConfigStore(path);
        try
        {
            store.Load();
        }
        finally
        {
            store.Dispose();
        }

        AssertUnknownsKept(JsonNode.Parse(File.ReadAllText(path))!, "settings.json");
    }

    [Fact]
    public void A_profile_file_and_the_manifest_keep_unknown_fields_through_a_switch_and_save()
    {
        var settingsPath = Path.Combine(_dir, "settings.json");
        File.WriteAllText(settingsPath, "{}");
        var store = new JsonConfigStore(settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();
            var first = pm.GetManifest().ActiveProfileId;
            var other = pm.CreateProfile("Other").Id;
            pm.SwitchProfile(first);

            var profilePath = Path.Combine(_dir, $"profile-{other}.json");
            var profile = JsonNode.Parse(NewerSettingsJson(NexusSettings.CurrentSchemaVersion))!.AsObject();
            File.WriteAllText(profilePath, profile.ToJsonString());

            // Disposing saves the manifest, so the newer fields are added after it.
            pm.Dispose();
            var manifestPath = Path.Combine(_dir, "profiles.json");
            var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
            // As a newer build writes it: its own checksum, or none.
            manifest.Remove("nexusChecksum");
            manifest["futureManifest"] = JsonNode.Parse("""{"sync":[1,2]}""");
            manifest["profiles"]![1]!["futureEntry"] = JsonNode.Parse("\"e\"");
            File.WriteAllText(manifestPath, manifest.ToJsonString());
            pm = new ProfileManager(store);
            pm.Initialize();

            // Loading the profile applies its sections to the live settings; switching away saves them back to its file.
            pm.SwitchProfile(other);
            store.Update(s => s.Theme.AccentColor = "#445566");
            pm.SwitchProfile(first);

            var written = JsonNode.Parse(File.ReadAllText(profilePath))!;
            Assert.Equal(JsonNode.Parse(Unknowns[0].Json)!.ToJsonString(), Read(written, Unknowns[0].Path));
            foreach (var (path, json) in Unknowns.Where(u => u.Path is "theme.futureTheme" or "lighting.futureLighting" or "cooling.futureCooling"))
            {
                Assert.True(Read(written, path) == JsonNode.Parse(json)!.ToJsonString(), $"profile: {path} was not kept as written");
            }

            var savedManifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            Assert.Equal("""{"sync":[1,2]}""", Read(savedManifest, "futureManifest"));
            Assert.Equal("\"e\"", Read(savedManifest, "profiles.1.futureEntry"));
        }
        finally
        {
            pm.Dispose();
            store.Dispose();
        }
    }

    private static Dictionary<string, JsonElement> Extras(string key = "future") =>
        new() { [key] = JsonDocument.Parse("1").RootElement.Clone() };

    [Fact]
    public void A_copy_does_not_share_the_dictionary_with_its_source()
    {
        var theme = new ThemeSettings { ExtensionData = Extras() };

        var copy = theme.Copy();
        copy.ExtensionData!["added"] = JsonDocument.Parse("2").RootElement.Clone();

        Assert.True(copy.ExtensionData.ContainsKey("future"));
        Assert.False(theme.ExtensionData.ContainsKey("added"));
    }

    [Fact]
    public void Merge_keeps_the_targets_own_fields_and_takes_the_incoming_value_on_a_clash()
    {
        var kept = new Dictionary<string, JsonElement>
        {
            ["onlyKept"] = JsonDocument.Parse("1").RootElement.Clone(),
            ["both"] = JsonDocument.Parse("\"old\"").RootElement.Clone(),
        };
        var incoming = new Dictionary<string, JsonElement>
        {
            ["both"] = JsonDocument.Parse("\"new\"").RootElement.Clone(),
            ["onlyIncoming"] = JsonDocument.Parse("2").RootElement.Clone(),
        };

        var merged = UnknownFields.Merge(kept, incoming)!;

        Assert.Equal(3, merged.Count);
        Assert.Equal("new", merged["both"].GetString());
        Assert.False(kept["both"].GetString() == "new");
        Assert.Null(UnknownFields.Merge(null, null));
    }

    [Fact]
    public void A_key_the_build_retired_is_not_kept_but_a_newer_key_is()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, $$"""
        {
          "schemaVersion": {{NexusSettings.CurrentSchemaVersion}},
          "lcdUploadHashes": { "a": "b" },
          "deck": { "slots": [] },
          "futureRoot": 1,
          "devices": { "ledMapOverrides": {}, "futureDevices": 2 },
          "update": { "autoUpdateDisabled": true, "futureUpdate": 3 }
        }
        """);

        var store = new JsonConfigStore(path);
        try
        {
            store.Load();
            store.Update(s => s.Theme.AccentColor = "#010203");
            store.FlushNow();
        }
        finally
        {
            store.Dispose();
        }

        var written = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Null(written["lcdUploadHashes"]);
        Assert.Null(written["deck"]);
        Assert.Null(Read(written, "devices.ledMapOverrides"));
        Assert.Null(Read(written, "update.autoUpdateDisabled"));
        Assert.Equal("1", Read(written, "futureRoot"));
        Assert.Equal("2", Read(written, "devices.futureDevices"));
        Assert.Equal("3", Read(written, "update.futureUpdate"));
    }

    [Fact]
    public void The_fleet_wire_types_send_no_kept_fields_to_the_cloud()
    {
        var card = new FleetEventGpuCard { Chip = "x", ExtensionData = Extras() };
        var module = new FleetEventRamModule { ExtensionData = Extras() };
        var drive = new FleetEventDrive { ExtensionData = Extras() };

        Assert.Null(card.ForUpload().ExtensionData);
        Assert.Null(module.ForUpload().ExtensionData);
        Assert.Null(drive.ForUpload().ExtensionData);
        Assert.Equal("x", card.ForUpload().Chip);
        Assert.NotNull(card.ExtensionData);
    }

    [Fact]
    public void Saving_a_key_reaction_keeps_the_stored_ones_fields_and_not_the_clients()
    {
        var path = Path.Combine(_dir, "settings.json");
        var store = new JsonConfigStore(path);
        try
        {
            store.Update(s => s.Lighting.KeyReactions["kb"] = new KeyReaction { Enabled = true, ExtensionData = Extras("stored") });
            var overlay = new KeyReactiveOverlay(store);

            // The route clears what the client sent; the overlay carries the stored value over.
            var saved = overlay.Set("kb", new KeyReaction { Enabled = false, ExtensionData = null });

            Assert.True(saved.ExtensionData!.ContainsKey("stored"));
            Assert.True(store.Load().Lighting.KeyReactions["kb"].ExtensionData!.ContainsKey("stored"));
        }
        finally
        {
            store.Dispose();
        }
    }

    /// <summary>Unknown members at every level of a deck config, including the shared "action" key of an action type this build does not know.</summary>
    private static readonly (string Path, string Json)[] DeckUnknowns =
    [
        ("futureConfig", """{"a":[1,2]}"""),
        ("pages.0.futurePage", "\"p\""),
        ("defaultTitleStyle.futureTitle", "3"),
        ("pages.0.slots.0.futureSlot", "true"),
        ("pages.0.slots.0.icon.futureIcon", "\"i\""),
        ("pages.0.slots.0.title.futureTitleStyle", "4"),
        ("pages.0.slots.0.action.futureAction", """{"k":1.50}"""),
        ("pages.0.slots.0.action.state.futureState", "5"),
        ("pages.0.slots.1.action.futureSystem", "6"),
        ("pages.0.slots.1.action.action.futureSystemBody", "7"),
        ("pages.0.slots.2.action.action", """{"shape":"newer"}"""),
        ("pages.0.slots.3.folder.futureFolder", "8"),
        ("pages.0.slots.4.action.steps.0.futureStep", "9"),
        ("pages.0.slots.4.action.steps.0.action.futureStepAction", "10"),
        ("pages.0.dials.0.futureDial", "11"),
        ("pages.0.dials.0.action.futureDialAction", "12"),
        ("pages.0.dials.0.action.hotkeyTags.futureTags", "13"),
    ];

    private static JsonObject DeckBase() => JsonNode.Parse("""
        {
          "pages": [{
            "slots": [
              { "icon": { "kind": "lucide", "value": "Sun" }, "title": { "show": true },
                "action": { "type": "toggle", "state": { "kind": "x" }, "on": { "type": "openUrl", "url": "https://a" } } },
              { "action": { "type": "system", "action": { "op": "mute" } } },
              { "action": { "type": "newerKind" } },
              { "folder": { "slots": [] } },
              { "action": { "type": "sequence", "steps": [ { "action": { "type": "text", "text": "hi" } } ] } }
            ],
            "dials": [ { "action": { "type": "custom", "hotkeyTags": { "push": "a" } } } ]
          }],
          "defaultTitleStyle": { "show": true }
        }
        """)!.AsObject();

    [Fact]
    public void A_deck_config_keeps_unknown_fields_through_both_json_contexts()
    {
        var input = DeckBase();
        foreach (var (path, json) in DeckUnknowns)
        {
            Set(input, path, JsonNode.Parse(json));
        }
        var text = input.ToJsonString();

        var viaPersistence = JsonSerializer.Serialize(
            JsonSerializer.Deserialize(text, PersistenceJsonContext.Default.DeckConfig)!, PersistenceJsonContext.Default.DeckConfig);
        var viaApp = JsonSerializer.Serialize(
            JsonSerializer.Deserialize(text, AppJsonContext.Default.DeckConfig)!, AppJsonContext.Default.DeckConfig);

        foreach (var written in new[] { viaPersistence, viaApp })
        {
            var node = JsonNode.Parse(written)!;
            foreach (var (path, json) in DeckUnknowns)
            {
                Assert.True(Read(node, path) == JsonNode.Parse(json)!.ToJsonString(), $"deck: {path} was not kept as written");
            }
            // The known members still round trip.
            Assert.Equal("\"https://a\"", Read(node, "pages.0.slots.0.action.on.url"));
            Assert.Equal("\"mute\"", Read(node, "pages.0.slots.1.action.action.op"));
        }
    }

    [Fact]
    public void A_retired_deck_action_key_is_dropped_and_a_known_one_is_not_written_twice()
    {
        var read = JsonSerializer.Deserialize(
            """{"pages":[{"slots":[{"action":{"type":"text","text":"x","paste":true,"futureKey":1}}]}]}""",
            PersistenceJsonContext.Default.DeckConfig)!;
        read.Pages[0].Slots[0].Action!.ExtensionData!["text"] = JsonDocument.Parse("\"dup\"").RootElement.Clone();

        var written = JsonNode.Parse(JsonSerializer.Serialize(read, PersistenceJsonContext.Default.DeckConfig))!;

        var action = written["pages"]![0]!["slots"]![0]!["action"]!.AsObject();
        Assert.False(action.ContainsKey("paste"));
        Assert.Equal("\"x\"", action["text"]!.ToJsonString());
        Assert.Equal("1", action["futureKey"]!.ToJsonString());
    }

    [Fact]
    public void Deck_fields_survive_a_settings_load_and_save()
    {
        var path = Path.Combine(_dir, "settings.json");
        var deck = DeckBase();
        Set(deck, "futureConfig", JsonNode.Parse("""{"a":[1,2]}"""));
        Set(deck, "pages.0.slots.0.action.futureAction", JsonNode.Parse("5"));
        var root = new JsonObject
        {
            ["schemaVersion"] = NexusSettings.CurrentSchemaVersion,
            ["streamDeck"] = new JsonObject { ["presets"] = new JsonArray(new JsonObject { ["id"] = "pr", ["name"] = "P", ["cols"] = 5, ["rows"] = 3, ["deck"] = deck }) },
        };
        File.WriteAllText(path, root.ToJsonString());

        var store = new JsonConfigStore(path);
        try
        {
            store.Load();
            store.Update(s => s.Theme.AccentColor = "#0a0b0c");
            store.FlushNow();
        }
        finally
        {
            store.Dispose();
        }

        var written = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("""{"a":[1,2]}""", Read(written, "streamDeck.presets.0.deck.futureConfig"));
        Assert.Equal("5", Read(written, "streamDeck.presets.0.deck.pages.0.slots.0.action.futureAction"));
    }

    [Fact]
    public void A_panel_records_unknown_fields_stay_off_its_looks_while_a_presets_travel_with_it()
    {
        var settingsPath = Path.Combine(_dir, "settings.json");
        File.WriteAllText(settingsPath, new JsonObject
        {
            ["schemaVersion"] = NexusSettings.CurrentSchemaVersion,
            ["panelDevices"] = new JsonObject
            {
                ["p1"] = new JsonObject
                {
                    ["id"] = "p1",
                    ["futureRecord"] = JsonNode.Parse("""{"x":1}"""),
                    ["gaugeGradient"] = new JsonArray(new JsonObject { ["at"] = 0, ["color"] = "#fff", ["futureStop"] = 2 }),
                    ["presets"] = new JsonArray(new JsonObject { ["id"] = "pre1", ["name"] = "One", ["themeMode"] = "light", ["futurePreset"] = 4 }),
                },
            },
        }.ToJsonString());
        var store = new JsonConfigStore(settingsPath);
        var pm = new ProfileManager(store);
        try
        {
            pm.Initialize();
            var first = pm.GetManifest().ActiveProfileId;
            var other = pm.CreateProfile("Other").Id;
            pm.SwitchProfile(first);

            // The profile file holds looks: a preset's and a gauge stop's fields are part of one, the record's own are not.
            var firstFile = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, $"profile-{first}.json")))!;
            Assert.Null(Read(firstFile, "panelDevices.p1.futureRecord"));
            Assert.Equal("2", Read(firstFile, "panelDevices.p1.gaugeGradient.0.futureStop"));
            Assert.Equal("4", Read(firstFile, "panelDevices.p1.presets.0.futurePreset"));

            // A profile entry for the same panel never brings fields onto the live record, whatever it carries.
            var otherPath = Path.Combine(_dir, $"profile-{other}.json");
            var otherFile = JsonNode.Parse(File.ReadAllText(otherPath))!.AsObject();
            Set(otherFile, "panelDevices.p1.futureFromProfile", JsonNode.Parse("5"));
            File.WriteAllText(otherPath, otherFile.ToJsonString());
            pm.SwitchProfile(other);

            var live = store.Load().PanelDevices["p1"].ExtensionData!;
            Assert.True(live.ContainsKey("futureRecord"));
            Assert.False(live.ContainsKey("futureFromProfile"));
        }
        finally
        {
            pm.Dispose();
            store.Dispose();
        }
    }

    [Fact]
    public void Unknown_fields_do_not_make_a_default_look_customized_or_a_look_different()
    {
        var withFields = new Nexus.Service.Models.Panel.PanelDeviceRecord { Id = "p1", ExtensionData = Extras("hardwareBound") };
        Assert.Equal(PanelProfileData.IsDefaultLook(new Nexus.Service.Models.Panel.PanelDeviceRecord { Id = "p1" }), PanelProfileData.IsDefaultLook(withFields));

        // An imported preset that equals a stored one apart from kept fields is the same look, not a new preset.
        var live = new NexusSettings();
        live.PanelDevices["p1"] = new Nexus.Service.Models.Panel.PanelDeviceRecord
        {
            Id = "p1",
            ThemeMode = "dark",
            Presets = [new Nexus.Service.Models.Panel.PanelPreset { Id = "a", Name = "A", ThemeMode = "light", GaugeGradient = [new Nexus.Service.Models.Panel.PanelGaugeGradientStop { At = 0, Color = "#fff" }] }],
        };
        var imported = new NexusSettings { HasPanelsData = true };
        imported.PanelDevices["p1"] = new Nexus.Service.Models.Panel.PanelDeviceRecord
        {
            Id = "p1",
            ThemeMode = "dark",
            Presets = [new Nexus.Service.Models.Panel.PanelPreset { Id = "b", Name = "B", ThemeMode = "light", ExtensionData = Extras("future"), GaugeGradient = [new Nexus.Service.Models.Panel.PanelGaugeGradientStop { At = 0, Color = "#fff", ExtensionData = Extras("futureStop") }] }],
        };

        Assert.False(PanelProfileData.MergeImportedLooks(live, imported, "Imported", out _));
        Assert.Single(live.PanelDevices["p1"].Presets!);
    }

    [Fact]
    public void A_known_deck_action_key_of_an_unexpected_kind_is_kept_until_the_property_holds_a_value()
    {
        var read = JsonSerializer.Deserialize(
            """{"pages":[{"slots":[{"action":{"type":"openUrl","url":5,"step":"fast","action":"x"}}]}]}""",
            PersistenceJsonContext.Default.DeckConfig)!;
        var action = read.Pages[0].Slots[0].Action!;

        Assert.Null(action.Url);
        Assert.Equal(["url", "step", "action"], action.ExtensionData!.Keys.OrderBy(k => k == "url" ? 0 : k == "step" ? 1 : 2));
        var kept = JsonNode.Parse(JsonSerializer.Serialize(read, PersistenceJsonContext.Default.DeckConfig))!["pages"]![0]!["slots"]![0]!["action"]!;
        Assert.Equal("5", kept["url"]!.ToJsonString());
        Assert.Equal("\"fast\"", kept["step"]!.ToJsonString());
        Assert.Equal("\"x\"", kept["action"]!.ToJsonString());

        // Once the property holds a value, that value is written and the kept one is not written a second time.
        action.Url = "https://a";
        var rewritten = JsonSerializer.Serialize(read, PersistenceJsonContext.Default.DeckConfig);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(rewritten, "\"url\""));
        Assert.Equal("\"https://a\"", JsonNode.Parse(rewritten)!["pages"]![0]!["slots"]![0]!["action"]!["url"]!.ToJsonString());
    }

    [Fact]
    public void Fitting_a_deck_to_a_grid_keeps_each_pages_unknown_fields()
    {
        var deck = JsonSerializer.Deserialize(
            """{"pages":[{"slots":[{"action":{"type":"text","text":"a"}}],"futurePage":1}]}""",
            PersistenceJsonContext.Default.DeckConfig)!;

        var fitted = DeckConfigNavigation.FitToGrid(2, 2, deck, 3, 2, DeckTargetKind.Physical);

        Assert.All(fitted.Pages, page => Assert.True(page.ExtensionData!.ContainsKey("futurePage")));
    }

    [Fact]
    public void EveryPersistedObjectTypeKeepsUnknownFields()
    {
        var missing = PersistedTypeGraph.Walk(PersistedTypeGraph.Roots)
            .Where(t => !PersistedTypeGraph.HasExtensionData(t))
            .Select(t => t.FullName)
            .Order()
            .ToList();

        Assert.True(
            missing.Count == 0,
            "Persisted types without a [JsonExtensionData] member (a build that does not know a field would drop it on save):\n" + string.Join("\n", missing));
    }

    /// <summary>
    /// A hand-written converter decides itself what survives, so a new one must be a conscious choice: it keeps unknown
    /// fields (see the deck round trip below) and is added here.
    /// </summary>
    [Fact]
    public void HandWrittenConvertersUnderSettingsAreTheKnownSet()
    {
        var converterTypes = PersistedTypeGraph.WalkConverterTypes(PersistedTypeGraph.Roots)
            .Select(t => t.FullName)
            .Order()
            .ToList();

        Assert.Equal([typeof(DeckAction).FullName, typeof(DeckConfig).FullName], converterTypes);
    }
}
