using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexus.Service.Deck;

/// <summary>
/// C# mirror of nexus-web's <c>panel/widgets/deck/types.ts</c> - the binding
/// model both the virtual touch deck widget and physical Stream Deck configs
/// share. Keep field-for-field in sync with that file. The wire shape is
/// byte-for-byte the TS union (nexus-web's api/streamdeck.ts round-trips the
/// native <c>DeckConfig</c> with no adapter), even though the reused JSON key
/// "action" (system/nexus/power) needs three distinct C# properties -
/// <see cref="SystemAction"/>, <see cref="NexusAction"/>,
/// <see cref="PowerAction"/> - handled by <see cref="DeckActionConverter"/>.
/// </summary>
[JsonConverter(typeof(DeckActionConverter))]
public sealed class DeckAction
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// launchApp | openFile | openFolder | openUrl | system | hotkey | text |
    /// power | audioOutput | audioInput | nexus | sequence | toggle | page |
    /// pageIndicator | panelPage | deckBrightness | deckSleep | hotkeySwitch |
    /// monitoring | weather | playAudio | soundpad.
    /// </summary>
    public string Type { get; set; } = "";

    public string? AppId { get; set; }
    public string? Path { get; set; }
    public string? Url { get; set; }

    public DeckSystemAction? SystemAction { get; set; }
    public DeckNexusAction? NexusAction { get; set; }

    public string? Keys { get; set; }
    /// <summary>Package-only: the macOS combo for Keys (cmd where Windows uses ctrl); DeckPlatformKeys folds it into Keys when a template is instantiated or a package imported, so a stored preset carries one combo.</summary>
    public string? KeysMac { get; set; }
    /// <summary>text: always pastes immediately (clipboard set + paste chord injection).</summary>
    public string? Text { get; set; }

    /// <summary>lock | sleep | shutdown | restart | logout.</summary>
    public string? PowerAction { get; set; }

    /// <summary>audioOutput / audioInput device id, or panelPage target panel device id (unset targets the panel the deck sits on).</summary>
    public string? DeviceId { get; set; }

    public List<DeckSequenceStep>? Steps { get; set; }

    /// <summary>Branch taken when the toggle resolves on.</summary>
    public DeckAction? On { get; set; }
    /// <summary>Branch taken when the toggle resolves off.</summary>
    public DeckAction? Off { get; set; }
    public DeckToggleState? State { get; set; }

    /// <summary>page: next | prev | goto. panelPage: goto | next | prev. deckBrightness: set | up | down. soundpad: play | stop.</summary>
    public string? Op { get; set; }
    /// <summary>page goto: 0-based target page index.</summary>
    public int? Target { get; set; }
    /// <summary>panelPage goto: stable PanelPage.id (never a positional index).</summary>
    public string? PageId { get; set; }
    /// <summary>deckBrightness set: target percent, 0-100.</summary>
    public int? Value { get; set; }
    /// <summary>deckBrightness up/down: step percent; unset falls back to DeckActionExecutor.DeckBrightnessStep.</summary>
    public int? Step { get; set; }
    /// <summary>hotkeySwitch: first combo, same format as Keys.</summary>
    public string? KeysA { get; set; }
    /// <summary>hotkeySwitch: second combo, alternated with KeysA on each press.</summary>
    public string? KeysB { get; set; }

    /// <summary>monitoring: quick | cpu | gpu | memory | motherboard | storage.</summary>
    public string? Category { get; set; }
    /// <summary>monitoring: a concrete HardwareSensor.Id, never the "Temperature" preferred-temp sentinel.</summary>
    public string? Sensor { get; set; }
    /// <summary>monitoring: line | segments | backdrop | number. Legacy "radial" reads as segments, never written back.</summary>
    public string? Style { get; set; }
    /// <summary>monitoring: line/segments/backdrop accent hex color. Unset falls back to MonitoringTileRenderer.DefaultAccent.</summary>
    public string? Color { get; set; }
    /// <summary>monitoring: shows the sensor name label at top. Unset falls back to true.</summary>
    public bool? ShowName { get; set; }
    /// <summary>monitoring: none | taskManager | monitoringPage. Unset falls back to none.</summary>
    public string? Press { get; set; }

    /// <summary>monitoring: custom top label. Unset or empty falls back to the sensor's display name.</summary>
    public string? LabelText { get; set; }
    /// <summary>monitoring: adaptive | fixed. Unset falls back to adaptive, the existing pinned domain rules.</summary>
    public string? Scale { get; set; }
    /// <summary>monitoring: fixed-scale range floor. Ignored unless Scale is fixed and Max is a greater finite value.</summary>
    public double? Min { get; set; }
    /// <summary>monitoring: fixed-scale range ceiling. Ignored unless Scale is fixed and Min is a lesser finite value.</summary>
    public double? Max { get; set; }

    /// <summary>weather: manual location latitude. Unset falls back to IP geolocation.</summary>
    public double? Lat { get; set; }
    /// <summary>weather: manual location longitude. Unset falls back to IP geolocation.</summary>
    public double? Lon { get; set; }
    /// <summary>weather: manual location display label. Unset falls back to the provider's IP-derived label.</summary>
    public string? City { get; set; }
    /// <summary>weather: manual location ISO 3166-1 alpha-2 country code, used for the auto C/F unit pick.</summary>
    public string? Cc { get; set; }
    /// <summary>weather: C | F | auto. Unset falls back to auto.</summary>
    public string? Units { get; set; }

    /// <summary>playAudio: playback volume percent, 0-100. Unset falls back to AudioFilePlayer's default.</summary>
    public int? Volume { get; set; }

    /// <summary>soundpad play: 1-based index in Soundpad's "All sounds" list; Path holds the sound's file so a shifted index is re-found.</summary>
    public int? SoundIndex { get; set; }
}

public sealed class DeckSystemAction
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// volumeUp | volumeDown | volumeSet | muteToggle | mediaPlayPause |
    /// mediaNext | mediaPrev | brightnessUp | brightnessDown | brightnessSet |
    /// openSettings | screenshot | screenRecord | taskManager.
    /// </summary>
    public string Op { get; set; } = "";

    /// <summary>volumeSet (0..1), brightnessSet (0..100).</summary>
    public double? Value { get; set; }
    /// <summary>Up/down increment as a percent (0..100) of the target's own range, for both volume* and brightness*.</summary>
    public double? Step { get; set; }
    /// <summary>brightness* target display id.</summary>
    public string? DisplayId { get; set; }
    /// <summary>media* source id; omitted picks the active session.</summary>
    public string? Source { get; set; }
}

public sealed class DeckNexusAction
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// rgbEffect | lightingBrightness | lightingPreset | fanProfile |
    /// coolingPreset | y70Power | y70Brightness | y70Rotation | toggleWindow |
    /// lightingPowerToggle | lightingBrightnessStep | displayPreset | perfOverlayToggle |
    /// perfOverlayNextPreset | tryxSource | deviceSetting.
    /// Op ids are the stored wire contract; nexus-web labels rgbEffect
    /// "Lighting effect" and fanProfile "Cooling mode".
    /// </summary>
    public string Op { get; set; } = "";

    /// <summary>rgbEffect: animate | gif | screen. Absent means animate. tryxSource: gallery | presets | toggle. deviceSetting: set | toggle | step, absent means set.</summary>
    public string? Mode { get; set; }
    /// <summary>rgbEffect, mode animate.</summary>
    public string? Effect { get; set; }
    /// <summary>lightingPreset (layout preset id), coolingPreset (saved preset id), displayPreset (that display's saved preset id).</summary>
    public string? PresetId { get; set; }
    /// <summary>fanProfile: off | silent | balanced | turbo | max | custom.</summary>
    public string? Profile { get; set; }
    /// <summary>lightingBrightness (0..1), y70Brightness (0..100), lightingBrightnessStep (signed fraction of full scale added to the master level). deviceSetting: the int value to set, or the signed step.</summary>
    public double? Value { get; set; }
    /// <summary>displayPreset: the panel device record id whose preset is activated. deviceSetting: the settings device id.</summary>
    public string? DeviceId { get; set; }
    /// <summary>tryxSource: a specific clip name (gallery) or preset id (presets); absent picks the last one shown. deviceSetting, enum field: the option to set.</summary>
    public string? Item { get; set; }
    /// <summary>deviceSetting: the field name within the device's own settings (see GET /devices/settings).</summary>
    public string? SettingId { get; set; }
    /// <summary>y70Power. deviceSetting, bool field, mode set: the value.</summary>
    public bool? On { get; set; }
    /// <summary>y70Rotation.</summary>
    public string? Orientation { get; set; }
}

public sealed class DeckSequenceStep
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public DeckAction Action { get; set; } = new();
    /// <summary>Milliseconds this step's action is held before release.</summary>
    public int? PressMs { get; set; }
    /// <summary>Milliseconds idled before the next step.</summary>
    public int? GapAfterMs { get; set; }
}

public sealed class DeckToggleState
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>mute | lightingPower | internal.</summary>
    public string Kind { get; set; } = "";
    /// <summary>lightingPower.</summary>
    public string? DeviceId { get; set; }
}

public sealed class DeckIcon
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>lucide | emoji | app | image -> the uploaded image id (sha256 hex), served from /deck/images/{id}.</summary>
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed class DeckSlot
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>Unset falls back to an auto icon by action category.</summary>
    public DeckIcon? Icon { get; set; }
    /// <summary>Id of the global hotkey binding that runs this key's action (see HotkeyTarget.Tag). Travels with the slot when it moves.</summary>
    public string? HotkeyTag { get; set; }
    public string? Label { get; set; }
    /// <summary>Unset falls back to an auto color by action category.</summary>
    public string? Color { get; set; }
    /// <summary>Styling for Label. Unset falls back to nexus-web's deckTitleStyle.ts defaults.</summary>
    public DeckTitleStyle? Title { get; set; }
    /// <summary>A slot is an action, a folder, or empty - never both.</summary>
    public DeckAction? Action { get; set; }
    public DeckFolder? Folder { get; set; }
    /// <summary>True on a page-next/prev key DeckConfigNavigation.FitToGrid synthesizes for overflow; never set on a persisted slot, so a fitted config only carries it transiently.</summary>
    public bool? Auto { get; set; }
}

public sealed class DeckTitleStyle
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public bool? Show { get; set; }
    /// <summary>top | middle | bottom.</summary>
    public string? Align { get; set; }
    public string? Font { get; set; }
    public int? Size { get; set; }
    public bool? Bold { get; set; }
    public bool? Italic { get; set; }
    public bool? Underline { get; set; }
    public string? Color { get; set; }
}

public sealed class DeckFolder
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public List<DeckSlot> Slots { get; set; } = new();
    /// <summary>Dials shown while inside this folder; null keeps the page's dials.</summary>
    [JsonConverter(typeof(DeckDialListConverter))]
    public List<DeckDial>? Dials { get; set; }
}

/// <summary>One page's grid. Folders still nest within a page via DeckSlot.Folder.</summary>
public sealed class DeckPage
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public List<DeckSlot> Slots { get; set; } = new();
    /// <summary>Dial i of the deck's encoders; null or short lists leave the remaining dials empty.</summary>
    [JsonConverter(typeof(DeckDialListConverter))]
    public List<DeckDial>? Dials { get; set; }
    /// <summary>This page's own dials, set aside while the deck shares page 1's (nexus-web setDialsShared); they come back when it switches to per page.</summary>
    [JsonConverter(typeof(DeckDialListConverter))]
    public List<DeckDial>? KeptDials { get; set; }
}

/// <summary>
/// One encoder binding. A dial whose <see cref="Stack"/> has 2+ entries shows
/// one entry at a time and ignores its own Label/Icon/Color/Action.
/// </summary>
public sealed class DeckDial
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>Segment title; unset falls back to the action's default title.</summary>
    public string? Label { get; set; }
    public DeckIcon? Icon { get; set; }
    /// <summary>Accent hex for bar, ring and feedback; unset falls back to the theme accent.</summary>
    public string? Color { get; set; }
    public DeckDialAction? Action { get; set; }
    /// <summary>Entries never nest another stack.</summary>
    public List<DeckDial>? Stack { get; set; }
}

/// <summary>
/// Flat mirror of nexus-web's DeckDialAction union, keyed by <see cref="Type"/>:
/// volume | micVolume | appVolume | displayBrightness | deckBrightness |
/// lightingBrightness | y70Brightness | page | monitoring | custom.
/// </summary>
public sealed class DeckDialAction
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public string Type { get; set; } = "";

    /// <summary>volume / micVolume: endpoint id; unset is the default device.</summary>
    public string? DeviceId { get; set; }
    /// <summary>Percent points per tick; unset uses the worker default. Fractions are tolerated on read.</summary>
    public double? Step { get; set; }
    /// <summary>appVolume: AudioMixerService session id.</summary>
    public string? AppId { get; set; }
    public string? AppName { get; set; }
    /// <summary>displayBrightness: target display id.</summary>
    public string? DisplayId { get; set; }

    /// <summary>monitoring: quick | cpu | gpu | memory | motherboard | storage.</summary>
    public string? Category { get; set; }
    public string? Sensor { get; set; }
    /// <summary>monitoring: none | taskManager | monitoringPage.</summary>
    public string? Press { get; set; }
    public string? LabelText { get; set; }

    /// <summary>custom: run once per clockwise tick.</summary>
    public DeckAction? TurnRight { get; set; }
    /// <summary>custom: run once per counter-clockwise tick.</summary>
    public DeckAction? TurnLeft { get; set; }
    /// <summary>custom: run on dial press release.</summary>
    public DeckAction? Push { get; set; }
    /// <summary>custom: run on touch tap; falls back to <see cref="Push"/>.</summary>
    public DeckAction? Touch { get; set; }
    /// <summary>custom: ids of the global hotkey bindings that run each event's action.</summary>
    public DeckDialHotkeyTags? HotkeyTags { get; set; }
    /// <summary>media: false keeps the plain Media look; unset shows the song on a dial screen.</summary>
    public bool? NowPlaying { get; set; }
}

/// <summary>Global hotkey binding ids per custom dial event.</summary>
public sealed class DeckDialHotkeyTags
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public string? Push { get; set; }
    public string? TurnLeft { get; set; }
    public string? TurnRight { get; set; }
    public string? Touch { get; set; }
}

/// <summary>
/// An ordered list of pages, the axis a deck's page-navigation keys move
/// between. See <see cref="DeckConfigConverter"/> for the wire shape and its
/// legacy-slots back-compat.
/// </summary>
[JsonConverter(typeof(DeckConfigConverter))]
public sealed class DeckConfig
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public List<DeckPage> Pages { get; set; } = new();
    /// <summary>Deck-wide default title style seeded onto newly bound keys. Web-owned; the service only persists it.</summary>
    public DeckTitleStyle? DefaultTitleStyle { get; set; }
}
