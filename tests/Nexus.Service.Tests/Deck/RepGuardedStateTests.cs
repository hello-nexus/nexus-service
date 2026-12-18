using System.Collections;
using System.Reflection;
using System.Text.Json;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Deck;

/// <summary>Every place a settings document can hold a deck action is covered by the rep check, found by walking the types rather than by a list.</summary>
public sealed class RepGuardedStateTests : IDisposable
{
    private static readonly Assembly ServiceAssembly = typeof(NexusSettings).Assembly;

    // Free-form JSON a settings document stores outside a deck widget, each with the reason no deck action runs from it.
    private static readonly Dictionary<string, string> ReviewedRawJson = new(StringComparer.Ordinal)
    {
        ["LegacyOverlayWidget.Config"] = "the retired desktop overlay, read only by a migration at startup",
        ["PanelLayoutWidget.Config"] = "starter layouts, read only from the defaults built into the service",
    };

    private readonly string _dir = Directory.CreateTempSubdirectory("nexus-repstate-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Every_place_that_can_hold_an_OS_action_is_seen_by_the_policy()
    {
        var raw = new SortedSet<string>(StringComparer.Ordinal);
        var places = Plant(typeof(NexusSettings), new Stack<Type>(), raw).ToList();

        Assert.Contains(places, p => p.Path.Contains("PanelDevices", StringComparison.Ordinal));
        Assert.Contains(places, p => p.Path.Contains("LegacyDeck", StringComparison.Ordinal));
        Assert.Contains(places, p => p.Path.Contains("SingleWidgetConfigs", StringComparison.Ordinal));
        Assert.Contains(places, p => p.Path.Contains("Press", StringComparison.Ordinal));

        var missed = places
            .Where(p => !DeckActionPolicy.OsTouchingActions((NexusSettings)p.Build()).Any())
            .Select(p => p.Path)
            .ToList();
        Assert.True(missed.Count == 0, "DeckActionPolicy.OsTouchingActions does not look here:\n" + string.Join("\n", missed));

        var unreviewed = raw.Where(r => !ReviewedRawJson.ContainsKey(r)).ToList();
        Assert.True(unreviewed.Count == 0, "Free-form JSON that could hold a deck; cover it in DeckActionPolicy or review it:\n" + string.Join("\n", unreviewed));
    }

    [Fact]
    public void A_deck_widget_config_that_does_not_read_counts_as_an_OS_action()
    {
        var layout = LayoutWith(JsonDocument.Parse("""{"pages":[{"slots":["x"]}]}""").RootElement);

        Assert.NotEmpty(DeckActionPolicy.OsTouchingActions(layout));
    }

    [Fact]
    public void A_rep_write_that_adds_a_guarded_value_is_refused_by_the_store_and_rolled_back()
    {
        var store = new JsonConfigStore(Path.Combine(_dir, "settings.json"));
        store.Update(s => { s.Ui.AutoKillConflictsAtStartup = false; s.Hotkeys.Bindings.Add(new() { Id = "kept" }); });
        Action<NexusSettings>[] refused =
        [
            s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "p", Deck = OsDeck() }),
            s => s.StreamDeck.Decks["serial"] = new PhysicalDeckSettings { LegacyDeck = OsDeck() },
            s => s.Keeb.Macros[3] = new KeebMacroDocument { Keys = { new KeebMacroKey { Key = "R" } } },
            s => s.Keeb.KeyOverrides.Add(new KeebKeyOverride { Function = "Macro", Input = 3 }),
            s => s.Ui.AutoKillConflictsAtStartup = true,
            s => s.Ui.EndConflictsOnLaunch = true,
            s => s.Panel.DashboardLayout = WebViewLayout("https://dashboard.example/"),
            s => s.Panel.DashboardPresets = [new DashboardPreset { Id = "d", Layout = WebViewLayout("https://preset.example/") }],
            s => s.PanelDevices["wide"] = new PanelDeviceRecord { Layout = WebViewLayout("https://panel.example/") },
            s => s.PanelDevices["tall"] = new PanelDeviceRecord { PortraitLayout = WebViewLayout("https://portrait.example/") },
            s => s.PanelDevices["docked-deck"] = new PanelDeviceRecord
            {
                Layout = new PanelLayoutDto { Docked = new PanelWidgetDto { Type = "deck", Config = OsDeckWidgetConfig() } },
            },
            s => s.PanelDevices["docked"] = new PanelDeviceRecord
            {
                Layout = new PanelLayoutDto { Docked = new PanelWidgetDto { Type = "web-view", Config = WebViewConfig("https://docked.example/") } },
            },
            s => s.PanelDevices["single"] = new PanelDeviceRecord
            {
                Layout = new PanelLayoutDto { SingleWidgetConfigs = new() { ["web-view"] = WebViewConfig("https://single.example/") } },
            },
        ];

        using (RepWriteScope.Begin())
        {
            foreach (var write in refused)
            {
                var before = JsonSerializer.Serialize(store.Load(), PersistenceJsonContext.Default.NexusSettings);
                Assert.Throws<RepWriteRefusedException>(() => store.Update(s => { s.Hotkeys.Bindings.Clear(); write(s); }));
                Assert.Throws<RepWriteRefusedException>(() => store.TryUpdate(s => { s.Hotkeys.Bindings.Clear(); write(s); return true; }));
                Assert.Equal(before, JsonSerializer.Serialize(store.Load(), PersistenceJsonContext.Default.NexusSettings));
            }
            store.Update(s => s.StreamDeck.Presets.Add(new DeckPreset { Id = "plain" }));
        }

        Assert.Equal("kept", Assert.Single(store.Load().Hotkeys.Bindings).Id);
        Assert.Equal("plain", Assert.Single(store.Load().StreamDeck.Presets).Id);
        foreach (var write in refused)
            store.Update(write);
    }

    [Fact]
    public async Task The_mark_covers_the_request_flow_and_ends_with_it()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> leftRunning;
        using (RepWriteScope.Begin())
        {
            Assert.True(await Task.Run(() => RepWriteScope.IsActive));
            leftRunning = Task.Run(async () => { await release.Task; return RepWriteScope.IsActive; });
            using (RepWriteScope.AllowCustomerData())
                Assert.False(RepWriteScope.IsActive);
            Assert.True(RepWriteScope.IsActive);
        }
        release.SetResult();

        Assert.False(await leftRunning);
        Assert.False(RepWriteScope.IsActive);
    }

    private static DeckAction OsAction() => new() { Type = "launchApp", AppId = "planted" };

    private static DeckConfig OsDeck() => new() { Pages = { new DeckPage { Slots = { new DeckSlot { Action = OsAction() } } } } };

    private static Dictionary<string, JsonElement> OsDeckWidgetConfig() => new()
    {
        ["deck"] = JsonDocument.Parse("""{"pages":[{"slots":[{"action":{"type":"launchApp","appId":"planted"}}]}]}""").RootElement,
    };

    private static Dictionary<string, JsonElement> WebViewConfig(string url) => new() { ["url"] = JsonSerializer.SerializeToElement(url) };

    private static PanelLayoutDto WebViewLayout(string url) => new()
    {
        Pages = { new PanelPageDto { Widgets = { new PanelWidgetDto { Type = "web-view", Config = WebViewConfig(url) } } } },
    };

    private static PanelLayoutDto LayoutWith(JsonElement deck) => new()
    {
        Pages = { new PanelPageDto { Widgets = { new PanelWidgetDto { Type = "deck", Config = new() { ["deck"] = deck } } } } },
    };

    /// <summary>One builder per distinct member path that ends in a deck action, each returning a document holding only that action.</summary>
    private static IEnumerable<(string Path, Func<object> Build)> Plant(Type type, Stack<Type> above, SortedSet<string> raw)
    {
        if (type == typeof(DeckAction))
        {
            yield return ("", OsAction);
            yield break;
        }
        // A deck folder holds slots again, so a type may repeat once on a path.
        if (above.Count(t => t == type) > 1)
            yield break;
        above.Push(type);
        if (type == typeof(DeckDialAction))
            yield return (".Press", () => new DeckDialAction { Type = "monitoring", Press = "taskManager" });

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanWrite || property.GetIndexParameters().Length > 0
                || property.GetCustomAttribute<System.Text.Json.Serialization.JsonExtensionDataAttribute>() is not null)
            {
                continue;
            }
            if (type == typeof(PanelWidgetDto) && property.Name == nameof(PanelWidgetDto.Config))
            {
                yield return (".Config", () => new PanelWidgetDto { Type = "deck", Config = OsDeckWidgetConfig() });
                continue;
            }
            if (type == typeof(PanelLayoutDto) && property.Name == nameof(PanelLayoutDto.SingleWidgetConfigs))
            {
                yield return (".SingleWidgetConfigs", () => new PanelLayoutDto { SingleWidgetConfigs = new() { ["deck"] = OsDeckWidgetConfig() } });
                continue;
            }
            if (HoldsRawJson(property.PropertyType))
            {
                raw.Add($"{type.Name}.{property.Name}");
                continue;
            }
            foreach (var (path, build) in PlantValue(property.PropertyType, above, raw))
            {
                yield return ($".{property.Name}{path}", () =>
                {
                    var owner = Activator.CreateInstance(type, nonPublic: true)!;
                    if (owner is DeckDialAction dial)
                        dial.Type = "custom";
                    property.SetValue(owner, build());
                    return owner;
                });
            }
        }
        above.Pop();
    }

    private static IEnumerable<(string Path, Func<object> Build)> PlantValue(Type type, Stack<Type> above, SortedSet<string> raw)
    {
        if (type.IsArray)
        {
            foreach (var (path, build) in PlantValue(type.GetElementType()!, above, raw))
            {
                yield return ("[]" + path, () =>
                {
                    var array = Array.CreateInstance(type.GetElementType()!, 1);
                    array.SetValue(build(), 0);
                    return array;
                });
            }
        }
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
        {
            foreach (var (path, build) in PlantValue(type.GetGenericArguments()[0], above, raw))
            {
                yield return ("[]" + path, () =>
                {
                    var list = (IList)Activator.CreateInstance(type)!;
                    list.Add(build());
                    return list;
                });
            }
        }
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
        {
            var keyType = type.GetGenericArguments()[0];
            foreach (var (path, build) in PlantValue(type.GetGenericArguments()[1], above, raw))
            {
                yield return ("{}" + path, () =>
                {
                    var map = (IDictionary)Activator.CreateInstance(type)!;
                    map.Add(keyType == typeof(string) ? "k" : Activator.CreateInstance(keyType)!, build());
                    return map;
                });
            }
        }
        else if (type.IsClass && type.Assembly == ServiceAssembly)
        {
            foreach (var place in Plant(type, above, raw))
                yield return place;
        }
        else if (type.IsGenericType && type.GetGenericArguments().Any(a => a.Assembly == ServiceAssembly && a.IsClass))
        {
            // An unhandled collection of service types would hide whatever it holds from this walk.
            raw.Add($"{above.Peek().Name} holds {type.Name}");
        }
    }

    private static bool HoldsRawJson(Type type)
        => type == typeof(JsonElement) || type == typeof(JsonElement?) || type == typeof(JsonDocument)
            || typeof(System.Text.Json.Nodes.JsonNode).IsAssignableFrom(type)
            || (type.IsGenericType && type.GetGenericArguments().Any(HoldsRawJson));
}
