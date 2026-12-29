using System.Collections.Generic;
using Nexus.Service.Persistence;

namespace Nexus.Service.Models.Panel;

/// <summary>Accent, font and background mode remembered for one skin.</summary>
public sealed class PanelSkinOverride
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string? Accent { get; set; }
    public string? Font { get; set; }
    /// <summary>"solid", "shader", "media" or "skin"; null = the skin's default.</summary>
    public string? BackgroundMode { get; set; }
    /// <summary>Shader effect key; only kept with BackgroundMode "shader".</summary>
    public string? BackgroundEffect { get; set; }
}

/// <summary>One colour stop of a panel's gauge gradient.</summary>
public sealed class PanelGaugeGradientStop
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Position along the gauge scale, 0 (empty) to 1 (full).</summary>
    public double At { get; set; }
    /// <summary>#rrggbb, or the literal <c>accent</c> for a stop that follows the panel accent.</summary>
    public string Color { get; set; } = "";
}

/// <summary>
/// One registered panel device. Keyed by an opaque <c>Id</c> the service
/// allocates on first connect; the device caches the id locally
/// (cookie + localStorage) so the URL <c>/panel/{Id}</c> stays stable
/// across reconnects. If the device clears its storage, it shows up as a
/// new record.
/// </summary>
public sealed class PanelDeviceRecord : IPanelPersonalization, System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Keys this build retired; a file that still carries one is not kept as unknown.</summary>
    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => UnknownFields.Drop(ExtensionData, "highResolution", "backgroundEffectState", "backgroundEnabled", "backgroundFrost", "skinAccent", "skinFont", "skinMode", "skinVariant", "widgetBlur", "maxFps");

    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public PanelLayoutDto? Layout { get; set; }
    public string? ThemeMode { get; set; }
    public string? AccentColor { get; set; }
    public string? BackgroundColor { get; set; }
    public string? BackgroundColorLight { get; set; }
    public string? BackgroundMode { get; set; }
    public string? BackgroundEffect { get; set; }
    public int? BackgroundTemplate { get; set; }
    /// <summary>
    /// Per-shader preset selection for THIS panel (effect key → preset index).
    /// The panel remembers which of the universal presets it points at for each
    /// shader, independent of the LEDs and other panels. The preset *contents*
    /// stay central (Lighting.Animate.Templates); this only records the choice.
    /// Absent/unset shaders default to preset 0. <see cref="BackgroundTemplate"/>
    /// is the active shader's entry, kept for rendering + back-compat.
    /// </summary>
    public Dictionary<string, int>? BackgroundTemplates { get; set; }
    public double? BackgroundOpacity { get; set; }
    /// <summary>What renders behind the widgets: "theme" (the panel's own
    /// background layer), "wallpaper" (the desktop wallpaper redrawn in-page),
    /// or "desktop" (the kiosk window itself is transparent, so the live
    /// desktop shows through). Null = the client's per-surface default, until
    /// WallpaperEngineBackdropLatch stores "desktop". Only kiosk-hosted panels
    /// offer wallpaper/desktop.</summary>
    public string? Backdrop { get; set; }
    /// <summary>Selected background-media asset id (PanelBgLibrary) for THIS
    /// panel; null = none. Only set for local panels (y70 / q-series).</summary>
    public string? BackgroundMediaId { get; set; }
    /// <summary>Type of the selected background-media asset: "static" or
    /// "animated". Null when no asset is selected. Stored so the render layer
    /// does not need to refetch the library to know whether to use an img or
    /// video element.</summary>
    public string? BackgroundMediaType { get; set; }
    /// <summary>The selected asset kept its transparency, so it is a png/gif and renders in an img even when animated.</summary>
    public bool? BackgroundMediaAlpha { get; set; }
    /// <summary>Cycle the whole background-media library; BackgroundMediaId is then the slide the cycle opens on.</summary>
    public bool? BackgroundMediaSlideshow { get; set; }
    /// <summary>Seconds each slide holds. Null is unset; the client applies its own default.</summary>
    public int? BackgroundMediaInterval { get; set; }
    /// <summary>Slideshow order is shuffled rather than import order.</summary>
    public bool? BackgroundMediaShuffle { get; set; }
    /// <summary>A video slide plays whole before the next instead of being cut at the interval. Null is unset.</summary>
    public bool? BackgroundMediaFinishVideos { get; set; }
    /// <summary>Asset ids in the order the grid shows and an in-order slideshow plays; ids not listed follow in import order.</summary>
    public List<string>? BackgroundMediaOrder { get; set; }
    /// <summary>Frosted-glass blur over the background layer (shader / media /
    /// desktop wallpaper), percent 0-100. Null is unset; the client applies its
    /// own default. Never rename this to "backgroundFrost": stored records hold
    /// a string under that key, which would not deserialize here.</summary>
    public double? BackgroundFrostLevel { get; set; }
    /// <summary>Immersive views paint the theme's solid backdrop. False shows the
    /// panel's background behind them instead. Null is unset (on).</summary>
    public bool? ImmersiveBackdrop { get; set; }
    /// <summary>Ids of the devices last selected on this panel's Lighting immersive view. Null is never set; an empty list is a real "nothing selected".</summary>
    public List<string>? LightingSelection { get; set; }
    /// <summary>Ids of the fans last selected on this panel's Cooling immersive view. Null is never set; an empty list is a real "nothing selected".</summary>
    public List<string>? CoolingSelection { get; set; }
    /// <summary>Colour stops the value-coloured monitoring gauges paint with, positioned
    /// 0-1 along a gauge's own scale, shared by every monitoring widget on this panel.
    /// Null is unset; the client applies its own default.</summary>
    public List<PanelGaugeGradientStop>? GaugeGradient { get; set; }
    public double? WidgetOpacity { get; set; }
    public bool? WidgetLabels { get; set; }
    /// <summary>Grow a round single-widget panel's tile to the display's sides. Null = off; ignored elsewhere.</summary>
    public bool? FitToSpace { get; set; }
    /// <summary>Percent 0-200. Null is unset; the client applies its own default.</summary>
    public double? WidgetPadding { get; set; }
    /// <summary>Widget text colour: "adaptive" (light or dark per widget from its backdrop), "theme", or "custom". Null is unset; the client applies its own default.</summary>
    public string? TextColorMode { get; set; }
    /// <summary>Hex colour for every widget text in "custom" mode, accent-coloured text included.</summary>
    public string? TextColor { get; set; }
    /// <summary>Font id for every widget on this panel. Null follows the app font; a patch of "" clears it.</summary>
    public string? Font { get; set; }
    /// <summary>Skin id (lowercase slug). Null is no skin; a patch of "" clears it.</summary>
    public string? Skin { get; set; }
    /// <summary>Accent and font remembered per skin id. Null or absent entries follow the skin default; a patch replaces the whole map and an empty object clears it.</summary>
    public Dictionary<string, PanelSkinOverride>? SkinOverrides { get; set; }
    public bool? ThemeSyncWithDesktop { get; set; }
    public bool? AccentSyncWithDesktop { get; set; }
    public long FirstSeenAt { get; set; }
    public long LastSeenAt { get; set; }
    public PanelDeviceCapabilities? Capabilities { get; set; }
    /// <summary>
    /// Stable display id (GET /displays id space) when this record was
    /// created by promoting an OS monitor to a panel. Mutated only via the
    /// /displays/{id}/panel endpoints, never via the patch route. The Y70's
    /// auto-managed record never carries one.
    /// </summary>
    public string? DisplayId { get; set; }
    /// <summary>
    /// Hardware identity of the monitor <see cref="DisplayId"/> named when last
    /// seen attached. Lets the record follow its monitor when the OS display id
    /// changes (port, driver, reinstall). Written only by the display relink and
    /// persisted only: the registry's response clone leaves it null.
    /// </summary>
    public Nexus.Service.Models.Displays.DisplayFingerprint? DisplayFingerprint { get; set; }
    /// <summary>
    /// Display ids seen attached in the same scan as <see cref="DisplayId"/>, newest last and
    /// bounded. A relink never targets one of them: they are other monitors. Persisted only.
    /// </summary>
    public List<string>? SiblingDisplayIds { get; set; }
    /// <summary>
    /// The record was last seen on a display with the Meridian's EDID id that is not a Meridian. With no family and
    /// without this, which of the two the record was made for is unknown.
    /// </summary>
    public bool? Lmk100Monitor { get; set; }
    /// <summary>
    /// Per-panel "keep panel clear of other windows": the overlay evicts
    /// foreign windows from this panel's monitor while its kiosk is up.
    /// Display-bound (monitor) records only; null = default (true). The Y70
    /// kiosk keeps using the global Panel.ReserveMonitor preference.
    /// </summary>
    public bool? ReserveMonitor { get; set; }
    /// <summary>
    /// Follow the panel's hardware orientation sensor and apply the matching
    /// Windows display rotation (currently the Corsair Xeneon Edge only).
    /// Display-bound records only; null = default (true).
    /// </summary>
    public bool? AutoOrient { get; set; }
    /// <summary>
    /// Per-panel "keep the mouse off the panel": the overlay stops the mouse
    /// entering this panel's monitor and moves the cursor off when it lands
    /// there. Display-bound records only; null = default (false). The Y70
    /// kiosk uses the global Y70.KeepCursorOff.
    /// </summary>
    public bool? KeepCursorOff { get; set; }
    /// <summary>
    /// Per-panel "keep the panel above other windows": the overlay hosts this
    /// kiosk topmost or as a normal window. Display-bound records only; null =
    /// default (true). The Y70 kiosk uses the global Panel.AlwaysOnTop.
    /// </summary>
    public bool? AlwaysOnTop { get; set; }
    /// <summary>Empty space passes input through to the desktop. Honored only while <see cref="Backdrop"/> is "desktop"
    /// on a display-bound record; null = false.</summary>
    public bool? ClickThrough { get; set; }
    /// <summary>The panel's widgets cannot be moved or resized while true. Display-bound records only; null = unlocked.
    /// Per-widget locks stay stored but the panel lock is what the page honors.</summary>
    public bool? WidgetsLocked { get; set; }
    /// <summary>Manual Restricted mode for this panel, set from the dashboard. Applies to every panel kind; the page ORs it with the system/session state. Null = off; kept null rather than false so default records serialize without the key and profile payload hashes do not move.</summary>
    public bool? RestrictedMode { get; set; }
    /// <summary>Short-axis cell count of the page grid, even and within <see cref="Nexus.Service.Panel.PanelDeviceRegistry.MinGridSlots"/> to <see cref="Nexus.Service.Panel.PanelDeviceRegistry.MaxGridSlots"/>. Overrides the count <see cref="WidgetSize"/>
    /// would derive; null = derive from <see cref="WidgetSize"/>.</summary>
    public int? GridSlots { get; set; }
    /// <summary>
    /// Storage slot for the layout of a glass mounted at 90 or 270 whose render size swaps (a non-square pushed-frame
    /// panel). <see cref="Layout"/>, <see cref="WidgetSize"/> and <see cref="GridSlots"/> stay the 0/180 slot, byte for
    /// byte what earlier builds stored. Persisted only: a response clone carries the slot for the record's current
    /// rotation in <see cref="Layout"/> and leaves these null.
    /// </summary>
    public PanelLayoutDto? PortraitLayout { get; set; }
    /// <summary>The 90/270 slot's <see cref="WidgetSize"/>; persisted only, see <see cref="PortraitLayout"/>.</summary>
    public string? PortraitWidgetSize { get; set; }
    /// <summary>The 90/270 slot's <see cref="GridSlots"/>; persisted only, see <see cref="PortraitLayout"/>.</summary>
    public int? PortraitGridSlots { get; set; }
    /// <summary>
    /// Persisted only. Set on a record whose glass has its own portrait mode (the 8.8 inch strip) once its layout is
    /// stored per orientation, so the schema 32 migration never copies a layout it has already placed.
    /// </summary>
    public bool? LayoutSlots { get; set; }
    /// <summary>
    /// Response-only: the size in CSS pixels this panel renders at for its current rotation, on glass that takes
    /// quarter turns. A non-square pushed-frame panel swaps width and height at 90 and 270 while
    /// <see cref="PanelDeviceCapabilities.CssWidth"/> and CssHeight keep the glass's native size. Null where the
    /// glass takes no quarter turn; read the capabilities then. Never persisted.
    /// </summary>
    public int? RenderWidth { get; set; }
    /// <summary>Response-only, see <see cref="RenderWidth"/>.</summary>
    public int? RenderHeight { get; set; }
    /// <summary>Downgrade guard. When non-null it replaces <see cref="Enabled"/> (see <see cref="Nexus.Service.Panel.PanelHosting"/>)
    /// and <see cref="Enabled"/> is stored false, so a build that predates it hosts no kiosk for this record. Persisted only.</summary>
    public bool? Hosted { get; set; }
    /// <summary>Legacy desktop widgets waiting for the panel's own web client to place them on the grid
    /// (planDesktopImport), which then clears it through <see cref="PanelDevicePatch.ClearDesktopImport"/>.</summary>
    public DesktopImportDto? DesktopImport { get; set; }
    /// <summary>How the glass is mounted: clockwise degrees, one of 0/90/180/270, within
    /// <see cref="SupportedRotations"/>. A cooler LCD's pump head rotates with the tubing. Applied
    /// by the transport (the panel's own firmware turn where it has one), not the renderer, so the
    /// editor and previews stay upright. Null = 0. Responses always carry a number.</summary>
    public int? Rotation { get; set; }
    /// <summary>
    /// Response-only: the rotations this glass takes, from its surface and size. Never persisted
    /// (null on stored records).
    /// </summary>
    public IReadOnlyList<int>? SupportedRotations { get; set; }
    /// <summary>Read from settings written by a build that predates <see cref="Rotation"/>, then
    /// folded into it by PanelRotationMigration and written no more. Never present in a response.</summary>
    public bool? Flip180 { get; set; }
    /// <summary>Mirror the pushed frame horizontally before it is rotated. Null = off.</summary>
    public bool? Mirror { get; set; }
    /// <summary>Backlight percent 0-100 for a cooler LCD whose panel takes a brightness
    /// command. Null = the panel's default. Ignored by surfaces that cannot dim.</summary>
    public int? LcdBrightness { get; set; }
    /// <summary>Put a dimmable cooler LCD dark while the PC is locked and restore it on unlock. Null = on.
    /// Only panels whose capabilities carry SupportsBrightness read it.</summary>
    public bool? SleepWhenLocked { get; set; }
    /// <summary>Service-internal. The backlight a panel with no <see cref="LcdBrightness"/> returns to after a lock
    /// darkened it. Written when the lock starts and cleared once restored, so a restart mid-lock still brings the
    /// glass back. Never the user's setting.</summary>
    public int? LockRestoreBrightness { get; set; }
    /// <summary>Windows drives this glass as a secondary monitor instead of Nexus content.
    /// Pushed-frame panels whose capabilities carry SupportsSecondaryMonitor; null = off.</summary>
    public bool? SecondaryMonitor { get; set; }
    /// <summary>Legacy, as <see cref="Flip180"/>: the strip's portrait mode is now <see cref="Rotation"/> of 90 or 270.</summary>
    public bool? Portrait { get; set; }
    /// <summary>Frame rate cap for this device: a streamed display's session rate and secondary-monitor pacing, or how often a display-bound panel page draws. Null = the device's own rate.</summary>
    public int? FpsCap { get; set; }
    /// <summary>"large", "midlarge", "medium", "small", "compact" or "xsmall"; null = the panel's
    /// default. Which panels offer it, and what each value lays out, is decided by the web.</summary>
    public string? WidgetSize { get; set; }
    /// <summary>The window size the kiosk on a display-bound record measured, reported by the kiosk itself. Kept apart from <see cref="Capabilities"/>, which the topology sync rebuilds from OS facts.</summary>
    public KioskViewportDto? KioskViewport { get; set; }
    /// <summary>Profile files only: hash of the monitor fingerprint this record was saved from (see <see cref="Nexus.Service.Persistence.PanelProfileData"/>). Never set on a live record.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? FingerprintKey { get; set; }
    /// <summary>
    /// Last known Corsair Xeneon Edge native display settings (vendor HID),
    /// applied/read through /displays/{id}/xeneon-settings. Display-bound
    /// xeneon-edge records only; a control's field is null until it has been
    /// read or set at least once through Nexus.
    /// </summary>
    public XeneonEdgeSettingsDto? XeneonEdgeSettings { get; set; }
    /// <summary>
    /// Whether this display-bound panel is currently turned ON (kiosk
    /// hosted). Turning a monitor's panel off keeps the record - layout,
    /// theme, and settings persist through off/on cycles; promote
    /// re-activates the same record. Null = enabled (back-compat).
    /// </summary>
    public bool? Enabled { get; set; }
    /// <summary>
    /// Route-computed on GET /panel/devices responses for display-bound
    /// records: false when the bound monitor is currently absent, null when
    /// topology is unknown. Never persisted (null on stored records).
    /// </summary>
    public bool? DisplayAttached { get; set; }
    /// <summary>
    /// Route-computed on GET /panel/devices for display-bound records: a
    /// device-level issue code ("touch-permission" when macOS has not granted
    /// the touch router's event tap), null when there is nothing to flag.
    /// Never persisted (null on stored records).
    /// </summary>
    public string? Warning { get; set; }
    /// <summary>
    /// Route-computed on GET /panel/devices: true while a streamed-panel
    /// session owns this record (a Kraken LCD, a D213 board). Such a record is
    /// backed by neither a curated handler nor a promoted monitor, so this is
    /// the only thing that tells the dashboard it is a live, editable panel.
    /// Never persisted (null on stored records).
    /// </summary>
    public bool? Streamed { get; set; }
    /// <summary>
    /// Route-computed on GET /panel/devices while <see cref="SecondaryMonitor"/> is on and a
    /// stream session owns the record: starting, active, driver-missing, in-use or failed. Never
    /// persisted (null on stored records).
    /// </summary>
    public string? SecondaryMonitorState { get; set; }
    /// <summary>
    /// Route-computed alongside <see cref="SecondaryMonitorState"/> "in-use": the display name of
    /// the device that holds the one virtual monitor. Never persisted.
    /// </summary>
    public string? SecondaryMonitorHolder { get; set; }
    /// <summary>
    /// Saved personalization snapshots for this panel, at most
    /// <see cref="Nexus.Service.Panel.PanelPresets.Cap"/>. Persisted only:
    /// registry snapshots leave it null, so it never rides a record response
    /// (GET /panel/devices/{id}/presets lists it). A layout migration must walk
    /// these layouts as well as <see cref="Layout"/>.
    /// </summary>
    public List<PanelPreset>? Presets { get; set; }
    /// <summary>
    /// The preset the live personalization belongs to: switching to another
    /// preset captures the live fields back into this one first. Null when
    /// none is loaded. Persisted only, like <see cref="Presets"/>.
    /// </summary>
    public string? ActivePresetId { get; set; }
}

/// <summary>
/// The personalization fields of a panel: what a panel preset captures and
/// applies, and what the personalization reset clears
/// (<see cref="Nexus.Service.Panel.PanelDeviceRegistry.ResetToDefaults"/>).
/// Identity, display binding, capabilities and hardware settings (mount
/// orientation, LCD brightness, monitor behaviour) are deliberately absent.
/// </summary>
public interface IPanelPersonalization
{
    /// <summary>Fields a newer build wrote that this one does not know. A look copy merges them between two presets only: a record's may be hardware-bound and never travels in a look.</summary>
    System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }
    PanelLayoutDto? Layout { get; set; }
    string? ThemeMode { get; set; }
    string? AccentColor { get; set; }
    string? BackgroundColor { get; set; }
    string? BackgroundColorLight { get; set; }
    string? BackgroundMode { get; set; }
    string? BackgroundEffect { get; set; }
    int? BackgroundTemplate { get; set; }
    Dictionary<string, int>? BackgroundTemplates { get; set; }
    double? BackgroundOpacity { get; set; }
    string? Backdrop { get; set; }
    string? BackgroundMediaId { get; set; }
    string? BackgroundMediaType { get; set; }
    bool? BackgroundMediaAlpha { get; set; }
    bool? BackgroundMediaSlideshow { get; set; }
    int? BackgroundMediaInterval { get; set; }
    bool? BackgroundMediaShuffle { get; set; }
    bool? BackgroundMediaFinishVideos { get; set; }
    List<string>? BackgroundMediaOrder { get; set; }
    double? BackgroundFrostLevel { get; set; }
    bool? ImmersiveBackdrop { get; set; }
    List<PanelGaugeGradientStop>? GaugeGradient { get; set; }
    double? WidgetOpacity { get; set; }
    bool? WidgetLabels { get; set; }
    double? WidgetPadding { get; set; }
    bool? FitToSpace { get; set; }
    string? TextColorMode { get; set; }
    string? TextColor { get; set; }
    string? Font { get; set; }
    string? Skin { get; set; }
    Dictionary<string, PanelSkinOverride>? SkinOverrides { get; set; }
    bool? ThemeSyncWithDesktop { get; set; }
    bool? AccentSyncWithDesktop { get; set; }
    /// <summary>Travels with <see cref="Layout"/>: the web re-plans and saves both together.</summary>
    string? WidgetSize { get; set; }
    int? GridSlots { get; set; }
    /// <summary>The layout for a glass turned a quarter whose render size swaps; <see cref="Layout"/> is the other slot.</summary>
    PanelLayoutDto? PortraitLayout { get; set; }
    string? PortraitWidgetSize { get; set; }
    int? PortraitGridSlots { get; set; }
    /// <summary>The 8.8 inch strip's layout in this payload is stored per orientation; absent on one an older build saved.</summary>
    bool? LayoutSlots { get; set; }
}

/// <summary>
/// A named snapshot of one panel's personalization. Loaded from the panel's
/// device page, or by <see cref="Nexus.Service.Panel.PanelPresetSwitcher"/>
/// when a bound app takes focus.
/// </summary>
public sealed class PanelPreset : IAppBoundPreset, IPanelPersonalization
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Apps that load this preset while they hold focus. An app
    /// appears under at most one of the panel's presets.</summary>
    public List<PresetAppBinding>? Apps { get; set; }
    public PanelLayoutDto? Layout { get; set; }
    public string? ThemeMode { get; set; }
    public string? AccentColor { get; set; }
    public string? BackgroundColor { get; set; }
    public string? BackgroundColorLight { get; set; }
    public string? BackgroundMode { get; set; }
    public string? BackgroundEffect { get; set; }
    public int? BackgroundTemplate { get; set; }
    public Dictionary<string, int>? BackgroundTemplates { get; set; }
    public double? BackgroundOpacity { get; set; }
    public string? Backdrop { get; set; }
    public string? BackgroundMediaId { get; set; }
    public string? BackgroundMediaType { get; set; }
    public bool? BackgroundMediaAlpha { get; set; }
    public bool? BackgroundMediaSlideshow { get; set; }
    public int? BackgroundMediaInterval { get; set; }
    public bool? BackgroundMediaShuffle { get; set; }
    public bool? BackgroundMediaFinishVideos { get; set; }
    public List<string>? BackgroundMediaOrder { get; set; }
    public double? BackgroundFrostLevel { get; set; }
    public bool? ImmersiveBackdrop { get; set; }
    public List<PanelGaugeGradientStop>? GaugeGradient { get; set; }
    public double? WidgetOpacity { get; set; }
    public bool? WidgetLabels { get; set; }
    public double? WidgetPadding { get; set; }
    public bool? FitToSpace { get; set; }
    public string? TextColorMode { get; set; }
    public string? TextColor { get; set; }
    public string? Font { get; set; }
    public string? Skin { get; set; }
    public Dictionary<string, PanelSkinOverride>? SkinOverrides { get; set; }
    public bool? ThemeSyncWithDesktop { get; set; }
    public bool? AccentSyncWithDesktop { get; set; }
    public string? WidgetSize { get; set; }
    public int? GridSlots { get; set; }
    public PanelLayoutDto? PortraitLayout { get; set; }
    public string? PortraitWidgetSize { get; set; }
    public int? PortraitGridSlots { get; set; }
    public bool? LayoutSlots { get; set; }

    IReadOnlyList<PresetAppBinding>? IAppBoundPreset.Apps => Apps;
}

public sealed class PanelPresetDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<Nexus.Service.Models.Devices.PresetAppDto> Apps { get; set; } = new();
}

public sealed class PanelPresetsResponse
{
    public List<PanelPresetDto> Presets { get; set; } = new();
    // Always serialize; null = no preset loaded. WhenWritingNull would omit it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? ActiveId { get; set; }
}

public sealed class PanelPresetNameBody
{
    public string Name { get; set; } = "";
    /// <summary>Create the preset with the clean-install starter layout instead of snapshotting the live one. Only the create routes read it.</summary>
    public bool Fresh { get; set; }
}

/// <summary>POST /panel/devices/{id}/page body: switch active page by stable id or step next/prev.</summary>
public sealed class PanelPageSwitchBody
{
    /// <summary>goto | next | prev.</summary>
    public string Op { get; set; } = "goto";
    /// <summary>Stable PanelPage.id for op "goto".</summary>
    public string? PageId { get; set; }
}

/// <summary>
/// Last-reported viewport hints from the device. Stored alongside the
/// device record so the dashboard can show "this is a 2x4 portrait
/// touch panel" without polling the device. <c>Surface</c> is the
/// widget-filtering classification (y70 / q60 / phone) the SPA infers
/// from its own viewport on first connect; widget filtering and size
/// constraints continue to switch on it unchanged.
/// </summary>
public sealed class PanelDeviceCapabilities : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "dock", "supportsRenderScale");

    public string? Surface { get; set; }
    public string? Grid { get; set; }
    public bool? Touch { get; set; }
    public string? Orientation { get; set; }
    // Viewport hints reported by the kiosk SPA itself - the kiosk knows its
    // own CSS viewport and devicePixelRatio (== Windows display scaling on
    // the panel monitor). The dashboard reads these to size the simulator
    // iframe to match the actual hardware instead of the hardcoded profile.
    public int? CssWidth { get; set; }
    public int? CssHeight { get; set; }
    public double? Dpr { get; set; }
    // Physical density (native px/inch) of a curated known display (see
    // KnownPanelDisplays). The grid capacity math needs real density and
    // Windows only exposes the scaling DPI, so it cannot come from the OS.
    public double? Dpi { get; set; }
    /// <summary>Curated display family id (e.g. "xeneon-edge") driving
    /// web-side branding (sidebar name + icon).</summary>
    public string? Family { get; set; }
    /// <summary>The panel's backlight is host-settable, so the dashboard offers the
    /// brightness control. Null/false on every surface that cannot dim.</summary>
    public bool? SupportsBrightness { get; set; }
    /// <summary>The service can turn this panel into a Windows secondary monitor.</summary>
    public bool? SupportsSecondaryMonitor { get; set; }
    /// <summary>The glass can be mounted either way up and the record's Rotation of 90 or 270 picks the tall render shape.</summary>
    public bool? SupportsPortrait { get; set; }
}

/// <summary>
/// Corsair Xeneon Edge native display settings. Used both as the persisted
/// snapshot on <see cref="PanelDeviceRecord.XeneonEdgeSettings"/> and as the
/// GET/POST body for /displays/{id}/xeneon-settings - a POST only carries
/// the fields being changed, the rest are left null and untouched.
/// </summary>
public sealed class XeneonEdgeSettingsDto
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int? Brightness { get; set; }
    public int? Backlight { get; set; }
    public int? Contrast { get; set; }
    public int? Red { get; set; }
    public int? Green { get; set; }
    public int? Blue { get; set; }
}

/// <summary>
/// Partial update body for POST /panel/devices/{id}. Every field is
/// nullable so the handler can tell "client left this out" from "client
/// explicitly cleared this".
/// </summary>
public sealed class PanelDevicePatch
{
    public string? DisplayName { get; set; }
    public PanelLayoutDto? Layout { get; set; }
    public string? ThemeMode { get; set; }
    public string? AccentColor { get; set; }
    public string? BackgroundColor { get; set; }
    public string? BackgroundColorLight { get; set; }
    public string? BackgroundMode { get; set; }
    public string? BackgroundEffect { get; set; }
    public int? BackgroundTemplate { get; set; }
    /// <summary>Full per-shader preset map to replace this panel's selection
    /// (effect key → preset index). The client sends the whole map.</summary>
    public Dictionary<string, int>? BackgroundTemplates { get; set; }
    public double? BackgroundOpacity { get; set; }
    /// <summary>"theme", "wallpaper", or "desktop"; see the record.</summary>
    public string? Backdrop { get; set; }
    public string? BackgroundMediaId { get; set; }
    public string? BackgroundMediaType { get; set; }
    public bool? BackgroundMediaAlpha { get; set; }
    public bool? BackgroundMediaSlideshow { get; set; }
    public int? BackgroundMediaInterval { get; set; }
    public bool? BackgroundMediaShuffle { get; set; }
    public bool? BackgroundMediaFinishVideos { get; set; }
    /// <summary>Full order list to replace this panel's; the client sends the whole list.</summary>
    public List<string>? BackgroundMediaOrder { get; set; }
    public double? BackgroundFrostLevel { get; set; }
    public bool? ImmersiveBackdrop { get; set; }
    /// <summary>Full id list to replace this panel's Lighting selection; empty clears it.</summary>
    public List<string>? LightingSelection { get; set; }
    /// <summary>Full id list to replace this panel's Cooling selection; empty clears it.</summary>
    public List<string>? CoolingSelection { get; set; }
    /// <summary>Full stop list to replace this panel's; the client sends the whole list.</summary>
    public List<PanelGaugeGradientStop>? GaugeGradient { get; set; }
    public double? WidgetOpacity { get; set; }
    public bool? WidgetLabels { get; set; }
    public double? WidgetPadding { get; set; }
    public bool? FitToSpace { get; set; }
    public string? TextColorMode { get; set; }
    public string? TextColor { get; set; }
    public string? Font { get; set; }
    /// <summary>Skin id (lowercase slug). Null is no skin; a patch of "" clears it.</summary>
    public string? Skin { get; set; }
    /// <summary>Accent and font remembered per skin id. Null or absent entries follow the skin default; a patch replaces the whole map and an empty object clears it.</summary>
    public Dictionary<string, PanelSkinOverride>? SkinOverrides { get; set; }
    public bool? ThemeSyncWithDesktop { get; set; }
    public bool? AccentSyncWithDesktop { get; set; }
    /// <summary>Display-bound records only; ignored for other panels.</summary>
    public bool? ReserveMonitor { get; set; }
    /// <summary>Display-bound records only; ignored for other panels.</summary>
    public bool? AutoOrient { get; set; }
    /// <summary>Display-bound records only; ignored for other panels.</summary>
    public bool? KeepCursorOff { get; set; }
    /// <summary>Display-bound records only; ignored for other panels.</summary>
    public bool? AlwaysOnTop { get; set; }
    /// <summary>Display-bound records only; ignored for other panels.</summary>
    public bool? ClickThrough { get; set; }
    /// <summary>Display-bound records only; ignored for other panels.</summary>
    public bool? WidgetsLocked { get; set; }
    /// <summary>Any panel kind. Desktop token only: PanelRoutes rejects it from panel sessions.</summary>
    public bool? RestrictedMode { get; set; }
    /// <summary>Even and within the registry's grid slot bounds; anything else is ignored.</summary>
    public int? GridSlots { get; set; }
    /// <summary>True drops the record's pending <see cref="PanelDeviceRecord.DesktopImport"/>; sent with the planned Layout and GridSlots.</summary>
    public bool? ClearDesktopImport { get; set; }
    /// <summary>Clockwise degrees, 0/90/180/270; anything outside the record's SupportedRotations is rejected with a 400. Null = leave it.</summary>
    public int? Rotation { get; set; }
    /// <summary>Legacy alias kept for one release: true is rotation 180, false is 0 (keeping a portrait turn). Ignored when <see cref="Rotation"/> is sent.</summary>
    public bool? Flip180 { get; set; }
    /// <summary>Mirror the pushed frame horizontally before it is rotated. Null = off.</summary>
    public bool? Mirror { get; set; }
    /// <summary>Backlight percent 0-100 for a cooler LCD whose panel takes a brightness
    /// command. Null = the panel's default. Ignored by surfaces that cannot dim.</summary>
    public int? LcdBrightness { get; set; }
    /// <summary>Put a dimmable cooler LCD dark while the PC is locked and restore it on unlock. Null = on.
    /// Only panels whose capabilities carry SupportsBrightness read it.</summary>
    public bool? SleepWhenLocked { get; set; }
    /// <summary>Windows drives this glass as a secondary monitor instead of Nexus content.
    /// Pushed-frame panels whose capabilities carry SupportsSecondaryMonitor; null = off.</summary>
    public bool? SecondaryMonitor { get; set; }
    /// <summary>Legacy alias kept for one release: true is rotation 90 (270 with a half turn already set) on panels whose capabilities carry SupportsPortrait. Ignored when <see cref="Rotation"/> is sent.</summary>
    public bool? Portrait { get; set; }
    /// <summary>Ignored: every streamed panel renders at native resolution.</summary>
    public bool? HighResolution { get; set; }
    /// <summary>Frame rate cap in fps, clamped to PanelDeviceRegistry.MaxFpsCap; 0 or less clears it (the device's own rate). Null = leave it.</summary>
    public int? FpsCap { get; set; }
    /// <summary>"large", "midlarge", "medium", "small", "compact" or "xsmall"; anything else is ignored. Null = leave it.</summary>
    public string? WidgetSize { get; set; }
    /// <summary>Kiosk-measured window size; applied to display-bound records only.</summary>
    public KioskViewportDto? KioskViewport { get; set; }
    public PanelDeviceCapabilities? Capabilities { get; set; }
}

/// <summary>CSS-px size of the kiosk window and its device pixel ratio.</summary>
public sealed class KioskViewportDto
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int CssWidth { get; set; }
    public int CssHeight { get; set; }
    public double Dpr { get; set; } = 1;
}

/// <summary>
/// Legacy desktop widgets handed to a panel record for placement. <see cref="CellPx"/> is the legacy cell
/// edge in <see cref="CellUnits"/> ("device" px on Windows, "css" px on macOS); <see cref="Merge"/> means
/// the record already had a layout, so the planner keeps its grid and adds to it.
/// </summary>
public sealed class DesktopImportDto
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Version { get; set; } = 1;
    public double CellPx { get; set; }
    public string CellUnits { get; set; } = "device";
    public bool Merge { get; set; }
    public List<LegacyOverlayWidget> Widgets { get; set; } = new();
}

public sealed class PanelDeviceListResponse
{
    public List<PanelDeviceRecord> Devices { get; set; } = new();
}

public sealed class PanelDeviceCreateBody
{
    public string? DisplayName { get; set; }
    public PanelDeviceCapabilities? Capabilities { get; set; }
}

/// <summary>
/// Multiplex frame: control-state mutation happened. Subscribers refetch
/// the canonical resource. <c>Revision</c> is unix-ms so clients can
/// echo-suppress their own writes.
/// </summary>
public sealed class PrefsChangedFrame
{
    public long Revision { get; set; }
}

public sealed class LightingChangedFrame
{
    public long Revision { get; set; }
}

/// <summary>
/// Multiplex frame: a community LED mapping was auto-applied to a newly seen
/// device. Carries the payload directly (toast UX with one-click undo);
/// subscribers also refetch lighting state via the regular lighting topic.
/// </summary>
public sealed class MappingAutoAppliedFrame
{
    public long Revision { get; set; }
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string MappingId { get; set; } = "";
    public string MappingName { get; set; } = "";
    public int AdopterCount { get; set; }
}

/// <summary>
/// An app the hardware auto-installer fetched because its hardware is attached.
/// Carries the name inline so the toast needs no follow-up request.
/// </summary>
public sealed class AppAutoInstalledFrame
{
    public long Revision { get; set; }
    public string AppId { get; set; } = "";
    public string AppName { get; set; } = "";

    /// <summary>True when the widget was also placed on the Y70 panel.</summary>
    public bool Placed { get; set; }
}

/// <summary>
/// The installed-app set changed. A subscriber reloads its app registry before
/// re-reading a layout: a placement it cannot resolve renders as nothing.
/// </summary>
public sealed class AppsChangedFrame
{
    public long Revision { get; set; }
}

public sealed class CoolingChangedFrame
{
    public long Revision { get; set; }
}

public sealed class VolumeChangedFrame
{
    public long Revision { get; set; }
}

public sealed class GalleryChangedFrame
{
    public long Revision { get; set; }
}

public sealed class MediaLibraryChangedFrame
{
    public long Revision { get; set; }
}

/// <summary>
/// Multiplex frame: the console user's desktop wallpaper changed. Panels in
/// wallpaper-background mode refetch <c>GET /panel/desktop-wallpaper</c>.
/// </summary>
public sealed class DesktopWallpaperChangedFrame
{
    public long Revision { get; set; }
}

/// <summary>
/// Multiplex frame: the host's network address changed (VPN toggle, Wi-Fi↔wired
/// switch, DHCP renew), so any displayed pairing QR now embeds a stale LAN IP.
/// Subscribers re-fetch <c>GET /panel/phone/pair-qr</c> to mint a fresh QR for
/// the current address. Content-less beyond the echo-suppress revision.
/// </summary>
public sealed class PairQrRefreshFrame
{
    public long Revision { get; set; }
}

/// <summary>
/// Multiplex frame: the OS accent colour changed. Only the Linux service emits
/// it - Windows/macOS push the accent straight from their native shell. The
/// dashboard applies <see cref="Hex"/> live when the accent source is "system",
/// matching how light/dark already tracks the OS in real time.
/// </summary>
public sealed class SystemAccentFrame
{
    public string Hex { get; set; } = "";
}

/// <summary>
/// Multiplex frame: cooling-device warning state changed (e.g. NP50 AmpScale
/// current overload, LED count exceeded). Subscribers refetch
/// <c>GET /cooling/warnings</c>; <c>DeviceId</c> lets a UI scope the refetch
/// or restrict toast firing.
/// </summary>
public sealed class CoolingWarningsChangedFrame
{
    public long Revision { get; set; }
    public string DeviceId { get; set; } = "";
}

public sealed class DevicesChangedFrame
{
    public long Revision { get; set; }
}

/// <summary>
/// Multiplex frame: a per-device record changed (layout, theme, name,
/// capabilities). <c>DeviceId</c> lets a panel filter to its own record
/// and ignore frames meant for other devices.
/// </summary>
public sealed class PanelDeviceChangedFrame
{
    public long Revision { get; set; }
    public string DeviceId { get; set; } = "";
}
