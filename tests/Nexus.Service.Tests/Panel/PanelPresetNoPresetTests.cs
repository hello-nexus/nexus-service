using System;
using System.IO;
using System.Linq;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.Panel;

/// <summary>Panel presets with no preset active save the live look first, and deleting the loaded one loads a neighbor.</summary>
public sealed class PanelPresetNoPresetTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "nexus-panel-nopreset-" + Guid.NewGuid().ToString("N") + ".json");
    private readonly JsonConfigStore _store;
    private readonly PanelDeviceRegistry _registry;

    public PanelPresetNoPresetTests()
    {
        _store = new JsonConfigStore(_path);
        _registry = new PanelDeviceRegistry(_store);
    }

    public void Dispose()
    {
        _store.Dispose();
        try { File.Delete(_path); } catch { }
    }

    private string NewPanel() => _registry.Allocate(null, new PanelDeviceCapabilities { Surface = PanelSurfaces.Q60 }).Id;

    private string Create(string panel, string name, string theme)
    {
        _registry.Patch(panel, new PanelDevicePatch { ThemeMode = theme });
        return _registry.CreatePreset(panel, name, out _)!.ActiveId!;
    }

    [Fact]
    public void Import_WithNoPresetActive_SavesTheLiveLookFirst()
    {
        var panel = NewPanel();
        _registry.Patch(panel, new PanelDevicePatch { ThemeMode = "light" });

        var result = _registry.ImportPreset(panel, new PanelPreset { Name = "Src", ThemeMode = "dark" }, "Src", out var capped, "Mine");

        Assert.False(capped);
        Assert.NotNull(result);
        var record = _store.Load().PanelDevices[panel];
        Assert.Equal("light", Assert.Single(record.Presets!, p => p.Name == "Mine").ThemeMode);
        Assert.Equal(Assert.Single(record.Presets!, p => p.Name == "Src").Id, record.ActivePresetId);
        Assert.Equal("dark", record.ThemeMode);
    }

    [Fact]
    public void Import_WithAPresetActive_SavesNothingExtra()
    {
        var panel = NewPanel();
        Create(panel, "Kept", "light");

        _registry.ImportPreset(panel, new PanelPreset { Name = "Src" }, "Src", out _, "Mine");

        Assert.Equal(new[] { "Kept", "Src" }, _store.Load().PanelDevices[panel].Presets!.Select(p => p.Name));
    }

    [Fact]
    public void Import_WithNoPresetActive_IsRefusedWhenTheLiveSaveWouldPassTheCap()
    {
        var panel = NewPanel();
        for (var i = 0; i < PanelPresets.Cap - 1; i++)
        {
            Create(panel, "P" + i, "dark");
        }
        _store.Update(s => s.PanelDevices[panel].ActivePresetId = null);
        _registry.Patch(panel, new PanelDevicePatch { ThemeMode = "light" });

        var result = _registry.ImportPreset(panel, new PanelPreset { Name = "Src" }, "Src", out var capped);

        Assert.True(capped);
        Assert.Null(result);
        var record = _store.Load().PanelDevices[panel];
        Assert.Equal(PanelPresets.Cap - 1, record.Presets!.Count);
        Assert.Equal("light", record.ThemeMode);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void Delete_TheLoadedPreset_LoadsTheNextThenThePrevious(int deleted, int expected)
    {
        var panel = NewPanel();
        var themes = new[] { "dark", "light", "system" };
        var ids = themes.Select((t, i) => Create(panel, "P" + i, t)).ToArray();
        // Each create captures the live look into the outgoing preset, so the distinct looks are set afterwards.
        _store.Update(s =>
        {
            var record = s.PanelDevices[panel];
            for (var i = 0; i < themes.Length; i++)
                record.Presets![i].ThemeMode = themes[i];
            record.ThemeMode = themes[deleted];
            record.ActivePresetId = ids[deleted];
        });

        var result = _registry.DeletePreset(panel, ids[deleted]);

        Assert.Equal(ids[expected], result!.ActiveId);
        var record = _store.Load().PanelDevices[panel];
        Assert.Equal(ids[expected], record.ActivePresetId);
        Assert.Equal(themes[expected], record.ThemeMode);
    }

    [Fact]
    public void Delete_TheOnlyPreset_LeavesNoPresetAndKeepsTheLiveLook()
    {
        var panel = NewPanel();
        var id = Create(panel, "Only", "light");

        var result = _registry.DeletePreset(panel, id);

        Assert.Null(result!.ActiveId);
        var record = _store.Load().PanelDevices[panel];
        Assert.Empty(record.Presets!);
        Assert.Equal("light", record.ThemeMode);
    }

    [Fact]
    public void CreateFresh_StartsWithoutASkin_AndTheOutgoingPresetKeepsIt()
    {
        var panel = NewPanel();
        var first = Create(panel, "Skinned", "dark");
        _store.Update(s => s.PanelDevices[panel].Skin = "retro");

        var fresh = _registry.CreatePreset(panel, "Fresh", out _, fresh: true)!.ActiveId!;

        var record = _store.Load().PanelDevices[panel];
        Assert.Null(record.Skin);
        Assert.Null(record.Presets!.Single(p => p.Id == fresh).Skin);
        Assert.Equal("retro", record.Presets!.Single(p => p.Id == first).Skin);
    }
}
