using System.Text.RegularExpressions;

namespace Nexus.Service.Tests.Persistence;

/// <summary>
/// A copy of a persisted object made field by field loses the fields a newer build wrote, unless it carries
/// <c>ExtensionData</c> across (<c>UnknownFields.Clone</c>). This scans the sources for object initializers that copy
/// properties of the same name from another object and flags the ones that do not.
/// </summary>
public partial class PersistedCopySiteTests
{
    /// <summary>
    /// Sites that build a value from another type or from computed input, so there are no unknown fields to carry: wire and
    /// view objects, conversions from legacy or detected data, defaults, and normalizations that are never stored back
    /// over the original. Entries are file:type, so a new copy of the same type in another file is still flagged.
    /// </summary>
    private static readonly string[] Deliberate =
    [
        "src/Audio/AudioMixerService.cs:AudioMixerPresetEntryDto",
        "src/Cooling/CoolingConfigLint.cs:GraphCurveData",
        "src/Cooling/CoolingConfigLint.cs:CurveDocument",
        "src/Cooling/CurveWireMapper.cs:LinearCurveData",
        "src/Cooling/CurveWireMapper.cs:GraphCurveData",
        "src/Cooling/CurveWireMapper.cs:MixedCurveData",
        "src/Cooling/CurveWireMapper.cs:TriggerCurveData",
        "src/Cooling/CurveWireMapper.cs:SyncCurveData",
        "src/Cooling/CurveWireMapper.cs:AutoCurveData",
        "src/Cooling/FanProfiles.cs:LinearCurveData",
        "src/Cooling/FanProfiles.cs:CurveDocument",
        "src/Deck/DeckModesMigration.cs:DeckPreset",
        "src/Profiles/PresetDeckBundle.cs:DeckInstance",
        "src/Deck/DeckWidgetLayoutMigration.cs:DeckPreset",
        "src/Deck/RecentAppsService.cs:RecentApp",
        "src/Lifecycle/FeatureReconciler.cs:FeaturesSettings",
        "src/Lighting/LightingPresetLooks.cs:LightingPresetLook",
        "src/Lighting/Mappings/HyteChainArtifacts.cs:MappingArtifact",
        "src/Lighting/MsiMysticLightLightingModes.cs:MsiMysticLightLightingSettings",
        "src/Lighting/PinMigration.cs:DevicePin",
        "src/Lighting/Rgb/OpenRgbDetectorExclusions.cs:OpenRgbDetectorExclusion",
        "src/Lighting/Rgb/SplitMotherboardDeviceMigration.cs:SegmentLedOverride",
        "src/Lighting/Smart/Drivers/Hue/HueDriver.cs:SmartLightConfig",
        "src/Migration/FanControl/FanControlImportMapper.cs:GraphCurveData",
        "src/Migration/FanControl/FanControlImportMapper.cs:AutoCurveData",
        "src/Panel/PanelDeviceRegistry.cs:XeneonEdgeSettingsDto",
        "src/Panel/PanelDeviceRegistry.cs:PanelDeviceRecord",
        "src/Persistence/DeviceWiringBackup.cs:DeviceWiring",
        "src/Persistence/PanelProfileData.cs:PanelDeviceRecord",
        "src/Panel/PanelLayoutDefaults.cs:PanelLayoutDto",
        "src/Panel/PanelLayoutDefaults.cs:PanelWidgetDto",
        "src/Peripherals/AsiahorseUmbra/UmbraConnectionWorker.cs:AsiahorseUmbraSettings",
        "src/Peripherals/Keeb/RealKeebProvider.cs:KeebMacroKey",
        "src/Peripherals/StreamDeck/StreamDeckConnectionWorker.cs:RecentApp",
        "src/Peripherals/Tryx/Panorama/TryxPanoramaHub.cs:TryxOverlaySensorItemSettings",
        "src/Persistence/ProfileSharing.cs:CoolingSettings",
        "src/Platform/Displays/DisplayTopologyService.cs:PanelDeviceCapabilities",
        "src/Routes/DeckRoutes.cs:DeckPreset",
        "src/Routes/DisplayRoutes.cs:XeneonEdgeSettingsDto",
        "src/Routes/InstallDefaultsRoutes.cs:ThemeSettings",
        "src/Routes/InstallDefaultsRoutes.cs:MonitoringSettings",
        "src/Routes/InstallDefaultsRoutes.cs:PanelSettings",
        "src/Routes/LianLiRoutes.cs:LianLiPortLighting",
        "src/Routes/LianLiRoutes.cs:LianLiEffectSettings",
        "src/Routes/OpenRgbManualDeviceRoutes.cs:E131DeviceEntry",
        "src/Routes/PanelRoutes.cs:XeneonEdgeSettingsDto",
        "src/Routes/Slv3Routes.cs:LianLiWirelessLane",
        "src/Routes/TryxSplitRoutes.cs:TryxSplitAreaSettings",
        "src/Routes/ZoneRoutes.cs:DevicesSettings",
        "src/Sensors/Astral/AstralMonitor.cs:AstralSettings",
    ];

    [GeneratedRegex(@"\bnew\s+(?<type>\w+)\s*(\(\))?\s*\{", RegexOptions.None)]
    private static partial Regex ExplicitInitializer();

    [GeneratedRegex(@"^\s*(?<name>\w+)\s*=\s*[\w.?!]+\??\.\k<name>\b", RegexOptions.Multiline)]
    private static partial Regex SamePropertyCopy();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Nexus.Service.csproj")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Nexus.Service.csproj not found above the test output.");
    }

    private static string Block(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '{')
            {
                depth++;
            }
            else if (text[i] == '}' && --depth == 0)
            {
                return text.Substring(open, i - open + 1);
            }
        }
        return text[open..];
    }

    [Fact]
    public void FieldByFieldCopiesOfPersistedTypesCarryTheUnknownFields()
    {
        var persisted = PersistedTypeGraph.Walk(PersistedTypeGraph.Roots).ToDictionary(t => t.Name);
        var root = RepoRoot();
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (Match m in ExplicitInitializer().Matches(text))
            {
                var type = m.Groups["type"].Value;
                if (!persisted.ContainsKey(type) || Deliberate.Contains($"{rel}:{type}"))
                {
                    continue;
                }
                var body = Block(text, m.Index + m.Length - 1);
                if (SamePropertyCopy().Matches(body).Count >= 2 && !body.Contains("ExtensionData"))
                {
                    var line = text.AsSpan(0, m.Index).Count('\n') + 1;
                    offenders.Add($"{rel}:{line} new {type}");
                }
            }
        }

        Assert.True(offenders.Count == 0, "Copies of persisted types that drop ExtensionData (add ExtensionData = UnknownFields.Clone(...)):\n" + string.Join("\n", offenders));
    }
}
