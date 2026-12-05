using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Service.Deck;
using Nexus.Service.Lighting.KeyReactive;
using Nexus.Service.Persistence;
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
    /// A hand-written converter decides itself what survives, so a new one must be a conscious choice: either it keeps unknown
    /// fields, or it is added here with the gap acknowledged.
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
