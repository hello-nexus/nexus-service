using System.Collections.Generic;
using Nexus.Service.Deck;
using Nexus.Service.Defaults;

namespace Nexus.Service.Persistence;

/// <summary>
/// Root settings document persisted to disk. Every controller that needs to remember
/// state across restarts reads/writes through IConfigStore, which mutates this object.
///
/// New fields are SAFE to add - JSON deserialization tolerates missing keys via the
/// default values on each property. Renamed or deleted fields are NOT safe; bump
/// SchemaVersion and write a migration in JsonConfigStore.Load() if you do that.
/// </summary>
public sealed class NexusSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Keys this build retired; a file that still carries one is not kept as unknown.</summary>
    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => UnknownFields.Drop(ExtensionData, "streamedPanelFpsCap", "lcdUploadHashes", "deck", "gameSyncRemovedNotice");

    /// <summary>Sections of the file this build could not read, written back as the file had them until the section is changed. Not part of the document: it never serializes, and a copy of the settings does not carry it.</summary>
    internal UnreadSections? Unread { get; set; }

    /// <summary>
    /// Latest persisted-settings schema number. Bump in lockstep when adding
    /// a migration in <c>JsonConfigStore.Load()</c>. Lives as a constant so
    /// tests and tooling can reference "current" without bit-rotting.
    /// </summary>
    public const int CurrentSchemaVersion = 35;

    /// <summary>Persisted profile schema. v2 nests Theme/Panel/Overlay/Monitoring out of UiSettings into matching top-level POCOs that mirror install-defaults.json. v3 drops the <c>{s/n/b}</c> wrapper on per-widget config values; values are raw JSON (string/number/bool/object/array). v4 retires the type-scoped marketplace <c>Widgets</c> bag - every placement keeps its own config under <see cref="Nexus.Service.Models.Panel.PanelWidgetDto.Config"/>. v5 renames the <c>performance</c> cooling preset to <c>turbo</c>. v6 re-keys per-card LED map overrides/aspect ratios into the device-scoped segment-local <see cref="DevicesSettings.DeviceLedOverrides"/> / <see cref="DevicesSettings.DeviceAspectRatios"/> (zones model). v8 marks any pre-existing settings.json as already-onboarded (see <see cref="OnboardingCompleted"/>) so the first-run welcome screen only shows for installs with no settings.json at all. v9 prunes <see cref="AnimateSettings.Templates"/> to user deltas against the canonical defaults (see <see cref="Nexus.Service.Lighting.AnimateTemplateDefaults"/>). v10 prunes <see cref="AnimateSettings.States"/> entries equal to the effect's resolved selected-slot look. v11 rewrites the legacy <c>marketplace:</c> app-placement prefix to <c>app:</c> across all persisted widget types (see <see cref="Nexus.Service.Widgets.AppPrefixMigration"/>). v12 adds the <see cref="ProfileSharing.Device"/> sharing category (Stream Deck bindings), defaulted to Shared so an upgrading install keeps today's workstation-global behavior. v13 marks any pre-existing settings.json as already lighting-onboarded (see <see cref="LightingOnboardingCompleted"/>) so the lighting device-selection screen only shows for fresh installs. v14 seeded a per-page density mode that was later removed; it is now a plain version bump. v15 seeds <see cref="UiSettings.LightingDashboardMode"/> and <see cref="UiSettings.CoolingDashboardMode"/> to "advanced" for any pre-existing settings.json, so the reintroduced per-page density mode default ("simple") only applies to fresh installs. v16 marks any pre-existing settings.json as already features-onboarded (see <see cref="FeaturesOnboardingCompleted"/>) so the feature-pillars onboarding screen only shows for fresh installs; <see cref="Features"/> itself is additive (every flag already defaults true) and carries no migration arm. v18 hoists per-serial Stream Deck presets/config into the host-wide <see cref="StreamDeckSettings.Presets"/> list plus per-instance <see cref="StreamDeckSettings.Instances"/>, and lifts every deck widget's inline layout config the same way (see <see cref="Nexus.Service.Deck.DeckModesMigration"/>). v19 keeps Stream Deck and Tryx on for an upgrading install that never chose (their default turned off) and seeds the default conflict whitelist (see <see cref="Nexus.Service.Conflicts.ConflictWhitelistMigration"/>). v20 keeps the NZXT Kraken and ZMatrices LCD on for an upgrading install that never chose, since their defaults turned off (see <see cref="Nexus.Service.Conflicts.ConflictWhitelistMigration.KeepThirdPartyDevicesOn"/>). v21 marks any pre-existing settings.json as features-onboarded again, since Lighting and Cooling now read off until that flag is set. v22 opts an existing install's mice into OpenRGB (see <see cref="Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.KeepMiceOn"/>), since new installs hold them off. v23 rewrites the removed Game Sync lighting mode to static. v24 moves the stored lighting render backend "wgl" (the old default) to "angle", the new default. v25 moves a stored keeb firmware brightness equal to the old default to the new default (the old default was always persisted). v26 was stamped by a branch build with another meaning, so v27 also whitelists the DeepCool app for an install whose Mystique is not on (idempotent, see <see cref="Nexus.Service.Conflicts.ConflictWhitelistMigration.WhitelistDeepCool"/>) and clears the retired desktop overlay's settings from a block that holds no widgets (see <see cref="LegacyOverlaySettings"/>). v28 folds simple mode's rainbow, bars and breathing tiles into the advanced rainbow, sharplines and breathing effects and moves the advanced rainbow's stored presets one slot up (see <see cref="Nexus.Service.Lighting.SimplePatternMigration"/>). v29 gives a USB device in secondary-monitor mode the panel look built on its virtual display (see <see cref="Nexus.Service.Panel.UsbMonitorPanelMigration"/>). v30 derives the stored simple-mode flag of the running sweep from the persisted lighting dashboard mode (see <see cref="Nexus.Service.Lighting.AnimateSimpleMigration"/>). v31 folds each panel record's Flip180 and Portrait into one clockwise Rotation (see <see cref="Nexus.Service.Panel.PanelRotationMigration"/>). v32 places the 8.8 inch strip's single layout in the slot of the orientation it is mounted in (see <see cref="Nexus.Service.Panel.PanelLayoutSlotsMigration"/>). v33 folds the keeb's keys zone level into the one shared <see cref="KeebSettings.FirmwareLighting"/> brightness, in the settings and in each layout preset (see <see cref="KeebSharedBrightness"/>). v34 keeps every Lian Li device off for an install upgrading from a stable build, where they were locked to beta builds (see <see cref="Nexus.Service.Devices.LianLiStableMigration"/>). v35 opts an existing install's MSI 761 motherboard into OpenRGB (see <see cref="Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults.KeepMsi761On"/>), since new installs hold it off so the board keeps its smooth built-in effect. The v1-v4 load-time migrations were removed; records now load as-is and a malformed/older file falls back to defaults (see <see cref="JsonConfigStore"/>).</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public ThemeSettings Theme { get; set; } = new();
    public MonitoringSettings Monitoring { get; set; } = new();
    public PanelSettings Panel { get; set; } = new();
    /// <summary>The retired desktop overlay's block, read by the desktop widgets migration; see <see cref="LegacyOverlaySettings"/>.</summary>
    public LegacyOverlaySettings Overlay { get; set; } = new();
    public AuthSettings? Auth { get; set; } = new();
    public LightingSettings Lighting { get; set; } = new();
    /// <summary>When on, master brightness multiplies each device's brightness
    /// (<c>device / 100 * master</c>) so the per-device level acts as a calibration
    /// offset; when off, master caps it. See <see cref="Nexus.Service.Lighting.MasterBrightness.Combine"/>.
    /// Lives beside <see cref="Lighting"/> rather than in it: profile switches, share-apply and
    /// category reset swap <see cref="Lighting"/> whole, and this is a whole-PC choice they must not touch.</summary>
    public bool MasterScalesDevices { get; set; }
    public KeebSettings Keeb { get; set; } = new();
    public CoolingSettings Cooling { get; set; } = new();
    public Y70Settings Y70 { get; set; } = new();
    public QSeriesSettings QSeries { get; set; } = new();
    public TryxSettings Tryx { get; set; } = new();
    public DevicesSettings Devices { get; set; } = new();
    public SmartLightsSettings SmartLights { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public UnitsSettings Units { get; set; } = new();
    public ScreenTimeSettings ScreenTime { get; set; } = new();
    /// <summary>Song lyrics on media widgets. NOT profile-scoped: a privacy choice for this PC.</summary>
    public MediaLyricsSettings MediaLyrics { get; set; } = new();
    public FpsSettings Fps { get; set; } = new();
    public FocusSettings Focus { get; set; } = new();
    public ObsSettings Obs { get; set; } = new();
    /// <summary>Per-app volume mixer: remembered levels and named presets. NOT profile-scoped (absent from ProfileManager.CloneSettings): which apps are loud is a property of this workstation, not of a lighting/cooling persona.</summary>
    public AudioMixerSettings AudioMixer { get; set; } = new();
    public SteamSettings Steam { get; set; } = new();
    public DiscordSettings Discord { get; set; } = new();
    public HomeAssistantSettings HomeAssistant { get; set; } = new();
    /// <summary>Saved weather locations shared by the weather page, immersive view and widget picker. NOT profile-scoped: workstation-level.</summary>
    public WeatherSettings Weather { get; set; } = new();
    public TelemetrySettings Telemetry { get; set; } = new();
    public DiagnosticsSettings Diagnostics { get; set; } = new();
    public FeaturesSettings Features { get; set; } = new();
    /// <summary>Sentry alert state: armed and the last alert time. NOT profile-scoped: it describes this workstation's lock state, not a persona.</summary>
    public SentrySettings Sentry { get; set; } = new();
    /// <summary>The in-game performance overlay. NOT profile-scoped: workstation-level.</summary>
    public PerfOverlaySettings PerfOverlay { get; set; } = new();
    /// <summary>Registered panel devices keyed by opaque deviceId. Each record carries the per-device layout + theme overrides + capabilities. NOT profile-scoped: device identity is hardware-level and survives profile switches.</summary>
    public Dictionary<string, Nexus.Service.Models.Panel.PanelDeviceRecord> PanelDevices { get; set; } = new();
    /// <summary>Written by the v29 migration, read to migrate profile files; null when nothing was paired.</summary>
    public List<Nexus.Service.Panel.UsbMonitorPanelPair>? UsbMonitorPanelPairs { get; set; }
    /// <summary>ROG Astral Power Detector choices. NOT profile-scoped: they protect this PC's hardware.</summary>
    public AstralSettings Astral { get; set; } = new();
    /// <summary>ROG Astral Level Sense calibrations keyed by AstralGpuSupplement.CalibrationKey. NOT profile-scoped: it describes how the card sits in this case.</summary>
    public Dictionary<string, AstralCalibration> AstralLevelSense { get; set; } = new();

    /// <summary>Hash of the picture last uploaded to the Glacial LCD (key: its handler id), so a reconnect or restart does not rewrite a picture the panel already holds. NOT profile-scoped: it describes hardware state.</summary>
    public Dictionary<string, string> GlacialLcdPictureHashes { get; set; } = new();
    /// <summary>Logitech speaker (G560) settings kept outside the speaker's audio effect. NOT profile-scoped: it describes this PC's speaker.</summary>
    public LogitechSpeakerSettings LogitechSpeaker { get; set; } = new();

    /// <summary>EDID model identities ("CRX:ED00") panel auto-promotion has already acted on (or first observed as user-managed). A listed model is never auto-promoted again, so deleting an auto-created panel record sticks across port changes. NOT profile-scoped.</summary>
    public List<string> AutoPromotedPanelModels { get; set; } = new();

    /// <summary>App ids the hardware auto-installer has settled for this machine's hardware (see <see cref="Nexus.Service.Store.HardwareAppCatalog"/>), plus any the user installed by hand from that same set. Drives the "placed for you" flag the dashboard reads to arrange the app. NOT profile-scoped: it tracks hardware, not a profile.</summary>
    public List<string> AutoInstalledApps { get; set; } = new();

    /// <summary>Hardware-app ids the user uninstalled by hand. Suppresses the auto-installer for good, so an app the user removed does not come back on the next boot even though its hardware is still attached. NOT profile-scoped.</summary>
    public List<string> UserRemovedApps { get; set; } = new();

    /// <summary>User-overridden display name for this host PC. Empty means "fall back to Environment.MachineName". Surfaced in the panel tray header and in the QR/claim payload paired phones see. NOT profile-scoped: a host has one name regardless of which profile is active.</summary>
    [SupportBundleSecret]
    public string HostDisplayName { get; set; } = "";

    /// <summary>Whether this machine reports its specs to the signed-in account, which then lists it among the account's Systems. NOT profile-scoped.</summary>
    public bool ReportSystem { get; set; } = true;

    /// <summary>Folder where phone→PC transfers land. Empty means auto-resolve (interactive user's Downloads/Nexus, falling back to CommonApplicationData/Nexus/inbox - see <see cref="Nexus.Service.Transfer.TransferInbox"/>). NOT profile-scoped.</summary>
    public string TransferInboxPath { get; set; } = "";

    /// <summary>Clipboard history capture is paused. Only this flag persists; the history itself is memory-only. Whole-PC, not profile-scoped.</summary>
    public bool ClipboardHistoryPaused { get; set; }

    /// <summary>Profile id designated as the source for any category currently in <c>SharedCategories</c>. When a category is shared, switching profiles still loads its values from this profile, and edits to that category save back here. NOT profile-scoped: this routing decision is workstation-level and survives profile switches. Null means no Primary; shared categories then fall back to the active profile.</summary>
    public string? PrimaryProfileId { get; set; }

    /// <summary>Category ids currently set to Shared. Allowed values: "lighting", "cooling", "theme", "dashboard", "device", "panels". Categories not in this list are per-profile (the default); "device" defaults to Shared so Stream Deck bindings and keyboard personalization start out workstation-global; every other category, Panels included, defaults to per-profile. NOT profile-scoped: workstation-level. Hardware-bound state (Y70, the rest of Devices, panel identity and hardware settings) always lives at workstation root and is never per-profile, so it never appears here.</summary>
    public List<string> SharedCategories { get; set; } = new() { ProfileSharing.Device };

    /// <summary>One-time flag: the device sharing category's initial seed of StreamDeck+Keeb into every profile file has run. Workstation-level, not profile-scoped.</summary>
    public bool DeviceCategorySeeded { get; set; }
    /// <summary>Retired marker of the old Panels-shared default. Kept so older settings.json round-trips, and set by the per-profile migration so a downgrade does not re-add Panels.</summary>
    public bool PanelsSharedByDefaultApplied { get; set; }
    /// <summary>Profile-to-login assignments, machine-wide. Never copied by profile sharing, export or cloud sync. At most one login per profile and one profile per login.</summary>
    public List<ProfileAssignment> ProfileAssignments { get; set; } = new();
    /// <summary>Last profile that was active while unassigned; where a login with no assignment lands. NOT profile-scoped.</summary>
    public string? LastUnassignedProfileId { get; set; }
    /// <summary>Set once the Panels per-profile default ran on this install; a later opt-in to Shared is never undone.</summary>
    public bool PanelsPerProfileDefaultApplied { get; set; }
    /// <summary>Set once the live panel looks were copied into every existing profile file, so the first switch after the Panels category appeared changes nothing.</summary>
    public bool PanelsCategorySeeded { get; set; }
    /// <summary>Profile files and exports only: the file carries Panels data (see <see cref="PanelProfileData"/>). Files written before the category lack it and leave live panels alone.</summary>
    public bool HasPanelsData { get; set; }

    /// <summary>One-time flag: profile files written before the keeb brightness default changed have had their stored old-default level moved to the new default. Workstation-level, not profile-scoped.</summary>
    public bool KeebBrightnessProfilesMigrated { get; set; }

    /// <summary>One-time flag: profile files have had their keys zone level and firmware level folded into the one shared keeb brightness (<see cref="KeebSharedBrightness"/>). Workstation-level, not profile-scoped.</summary>
    public bool KeebSharedBrightnessProfilesMigrated { get; set; }

    /// <summary>The keys zone level the workstation fold applied, kept so the profile files fold the same factor (<see cref="KeebSharedBrightness"/>). Full when nothing was folded.</summary>
    public int KeebSharedBrightnessFoldPercent { get; set; } = 100;

    /// <summary>OTA self-update settings. NOT profile-scoped: workstation-level.</summary>
    public UpdateSettings Update { get; set; } = new();

    /// <summary>BIOS version read at the last start, so a BIOS update shows in the log (<see cref="Nexus.Service.Diagnostics.BoardFirmware"/>). NOT profile-scoped: it describes this PC.</summary>
    public string? LastBiosVersion { get; set; }

    /// <summary>Seconds (0-60, 0 disables) to hold one-shot hardware enumeration - LHM's open and the OpenRGB spawn - after service start, so a boot-time bus burst from third-party vendor tools drains first. See <see cref="Nexus.Service.Lifecycle.StartupDelayGate"/>. NOT profile-scoped: workstation-level.</summary>
    public int StartupDelaySeconds { get; set; }

    /// <summary>Disables all GPU monitoring: LHM skips GPU hardware entirely (no
    /// ADL FrameMetrics/PMLog sessions, no per-node D3DKMT statistics) and the
    /// per-process PDH GPU counters never start. Diagnostic switch for boxes
    /// where driver-level GPU telemetry interacts badly with the graphics stack
    /// (AMD + HAGS TDR reports); GPU tiles and per-process GPU columns go
    /// empty. Read once at service start - a change takes effect next boot.
    /// NOT profile-scoped: workstation-level.</summary>
    public bool DisableGpuMonitoring { get; set; }

    /// <summary>False stops LHM from reading DIMM SPD temperatures, independent of the memory device's Nexus Control toggle. Defaults off on new installs (migrated to true for pre-existing settings files that lack the key). Applies live. NOT profile-scoped: workstation-level.</summary>
    public bool ReadRamTemperatures { get; set; }

    /// <summary>False stops LHM from opening matching STM32 serial ports to probe for a WireView Pro II. Applies live. NOT profile-scoped: workstation-level.</summary>
    public bool PowerMonitorsEnabled { get; set; } = true;

    /// <summary>Linux only. False keeps the AMD GPU I2C detectors force-disabled in OpenRGB; true lifts that hold. Ignored on every other OS. Applies live. NOT profile-scoped: workstation-level.</summary>
    public bool AmdGpuLighting { get; set; }

    /// <summary>True once the desktop first-run welcome screen has been shown and
    /// dismissed. Install-scoped, not cloud profile synced: excluded from
    /// <see cref="Nexus.Service.Persistence.ProfileManager"/>'s CloneSettings
    /// allowlist and from <see cref="ProfileSharing"/> categories, so it never
    /// rides a profile export/import or a cloud push/pull. Lives in
    /// settings.json (not a separate marker file) so a factory reset wipes it
    /// and the welcome screen reappears.</summary>
    public bool OnboardingCompleted { get; set; }

    /// <summary>True once the Nexus 2 (legacy HYTE Nexus) returning-user
    /// welcome screen has been shown and dismissed. Install-scoped like
    /// <see cref="OnboardingCompleted"/>: excluded from
    /// <see cref="Nexus.Service.Persistence.ProfileManager"/>'s CloneSettings
    /// allowlist and from <see cref="ProfileSharing"/> categories, so it never
    /// rides a profile export/import or a cloud push/pull, and a factory
    /// reset re-offers the screen.</summary>
    public bool Nexus2MigrationOffered { get; set; }

    /// <summary>True once the lighting device-selection onboarding screen (shown
    /// right after the welcome screen) has been dismissed. Same scoping rules as
    /// <see cref="OnboardingCompleted"/>: install-scoped, never profile-synced,
    /// wiped by factory reset so the screen reappears.</summary>
    public bool LightingOnboardingCompleted { get; set; }

    /// <summary>Set only when <see cref="JsonConfigStore"/> creates settings.json: a lighting device with no stored layout then covers the whole canvas instead of a grid slot. Install-scoped like <see cref="OnboardingCompleted"/>, never profile-synced.</summary>
    public bool MaximizedCanvasDefaults { get; set; }

    /// <summary>True once the feature-pillars onboarding screen ("How much
    /// control do you want?", shown right before the Import-from-apps step)
    /// has been dismissed. Same scoping rules as <see cref="OnboardingCompleted"/>:
    /// install-scoped, never profile-synced, wiped by factory reset so the
    /// screen reappears. Schema v16 marks any pre-existing settings.json as
    /// already-complete (see <see cref="JsonConfigStore"/>), so only a fresh
    /// install sees the screen.</summary>
    public bool FeaturesOnboardingCompleted { get; set; }

    /// <summary>Set by the onboarding replay, cleared when its features step completes. UI state only: it never feeds a feature gate.</summary>
    public bool FeaturesReplayPending { get; set; }

    /// <summary>True once a touch panel's actions tray has been opened; the
    /// panel shows a swipe-up hint until then. Same scoping as
    /// <see cref="OnboardingCompleted"/>. No schema migration on purpose:
    /// every install shows the hint until the tray is opened once.</summary>
    public bool PanelSwipeOnboardingCompleted { get; set; }

    /// <summary>True once the three default Stream Deck presets were added to the preset list (see <see cref="Nexus.Service.Deck.DeckDefaultPresets"/>). Install-scoped, never profile-synced; it is what stops a deleted or edited default from returning.</summary>
    public bool DeckDefaultPresetsSeeded { get; set; }

    /// <summary>True once a touch panel's fullscreen (immersive) view has been
    /// closed; the view shows a swipe-down hint until then. Same scoping and
    /// no-migration rule as <see cref="PanelSwipeOnboardingCompleted"/>.</summary>
    public bool ImmersiveSwipeOnboardingCompleted { get; set; }

    /// <summary>Key of the home-dashboard banner the user last closed or opened; a banner shows only while its key differs.</summary>
    public string DashboardBannerDismissed { get; set; } = "";

    /// <summary>Ids of floating onboarding hints the user dismissed. Global, not profile-scoped; replaced as a whole list on write.</summary>
    public List<string> DismissedOnboardingHints { get; set; } = new();

    /// <summary>True once at least one Nexus 2 personalization category has been
    /// imported through the migration screen. Install-scoped like
    /// <see cref="Nexus2MigrationOffered"/>: excluded from CloneSettings and
    /// ProfileSharing, so it never rides a profile export/import or a cloud
    /// push/pull, and a factory reset allows re-importing.</summary>
    public bool Nexus2MigrationCompleted { get; set; }

    /// <summary>True once the FanControl import has been offered and dismissed.
    /// Install-scoped like <see cref="Nexus2MigrationOffered"/>: never rides a
    /// profile export/import or a cloud push/pull, and a factory reset re-offers
    /// the screen.</summary>
    public bool FanControlImportOffered { get; set; }

    /// <summary>True once at least one FanControl category has been imported.
    /// Same scoping as <see cref="FanControlImportOffered"/>.</summary>
    public bool FanControlImportCompleted { get; set; }

    /// <summary>Global hotkeys (OS-registered key combos bound to a deck action or a deck slot). NOT profile-scoped: bindings follow the machine, so a profile switch never drops them. Additive, so it carries no schema migration; the defaults seed at service start.</summary>
    public Nexus.Service.Hotkeys.HotkeySettings Hotkeys { get; set; } = new();

    /// <summary>Physical Stream Deck bindings, keyed by device serial. Profile-scoped via the <see cref="ProfileSharing.Device"/> sharing category (defaults to Shared, so it behaves like a workstation-global setting until the user opts a profile out).</summary>
    public StreamDeckSettings StreamDeck { get; set; } = new();

    /// <summary>AI Integration (MCP server) configuration. NOT profile-scoped: the listener, its token, and consent toggles are workstation-level.</summary>
    public AiIntegrationSettings AiIntegration { get; set; } = new();
}

/// <summary>
/// AI Integration: an in-process MCP (Model Context Protocol) server an AI
/// client can connect to for read/write access to this PC's hardware. Master
/// off by default; while off, <see cref="Nexus.Service.Mcp.McpServerHost"/>
/// does not bind any port. Each Allow* flag gates one <see cref="Nexus.Service.Mcp.McpCapability"/>
/// and is read live on every tool call, so a toggle flip takes effect on the
/// next call with no restart.
/// </summary>
public sealed class AiIntegrationSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Enabled { get; set; }
    /// <summary>Bearer token the MCP client presents on every request. Minted on first enable; empty until then.</summary>
    [SupportBundleSecret]
    public string Token { get; set; } = "";
    /// <summary>Port the MCP listener binds. 0 means an ephemeral port (test use only).</summary>
    public const int DefaultPort = 9420;
    public int Port { get; set; } = DefaultPort;
    /// <summary>Opt-in: bind all interfaces instead of loopback so an agent on another host (a tailnet or LAN peer) can reach the endpoint. The bearer token stays mandatory.</summary>
    public bool AllowRemote { get; set; }
    public bool AllowTelemetry { get; set; } = true;
    public bool AllowCooling { get; set; } = true;
    public bool AllowLighting { get; set; } = true;
    public bool AllowProfiles { get; set; } = true;
    public bool AllowHistory { get; set; } = true;
    /// <summary>Consent for the device-settings tools that change a device's own settings outside lighting (power, pump mode, sleep, speaker acoustics). Brightness and effect fields stay under <see cref="AllowLighting"/>.</summary>
    public bool AllowDevices { get; set; } = true;

    /// <summary>Active local assistant model id (e.g. "qwen3.5:4b"), or "" when
    /// none is selected. Runtime install state is derived, not persisted; only
    /// the user's model choice survives a restart.</summary>
    public string AssistantActiveModel { get; set; } = "";

    /// <summary>Port the managed (or detected system) Ollama runtime binds.
    /// 0 means the Ollama default (11434).</summary>
    public int AssistantRuntimePort { get; set; }

    /// <summary>Opt-in to adopt an Ollama already listening on the default port
    /// instead of the managed download. Off by default: the service runs as
    /// LocalSystem, and whatever answers on the default port would otherwise
    /// receive every prompt and drive the tool calls; any local process can
    /// bind that port first.</summary>
    public bool UseSystemOllama { get; set; }
}

/// <summary>Global on/off for each functional pillar. Additive, all default
/// true, no migration arm needed: absent on any pre-existing settings.json
/// deserializes every flag to true via these initializers.</summary>
public sealed class FeaturesSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Lighting { get; set; } = true;
    public bool Cooling { get; set; } = true;
    public bool Monitoring { get; set; } = true;
    public bool Diagnostics { get; set; } = true;
}

/// <summary>
/// Paired network ("smart") lights - Philips Hue and (later) Nanoleaf, WLED,
/// LIFX, etc. Each entry is one controllable light surfaced as a
/// <see cref="Nexus.Service.Models.Devices.LightingDevice"/> card alongside the
/// USB / serial RGB devices. Discovery + pairing populate this list; the
/// SmartLightProvider routes control + canvas frames to the owning driver.
/// </summary>
public sealed class SmartLightsSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public List<SmartLightConfig> Devices { get; set; } = new();
    /// <summary>Per-brand toggle (key = brand prefix like "hue"). A brand absent or
    /// false is OFF: not scanned, not probed, and its lights stay off the lighting
    /// canvas. Default off so a fresh install probes nothing until a brand is enabled.</summary>
    public Dictionary<string, bool> BrandEnabled { get; set; } = new();
}

public sealed class SmartLightConfig
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Stable device id, e.g. "hue:&lt;bridgeId&gt;:&lt;rid&gt;". The id prefix
    /// (brand) is how <see cref="Nexus.Service.Lighting.CompositeLightingDeviceProvider"/>
    /// routes control + frames.</summary>
    public string Id { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Last-known LAN host (ip or hostname) of the controller / bridge.</summary>
    public string Host { get; set; } = "";
    /// <summary>Hardware-stable key (bridge id / device serial / MAC) used to
    /// re-resolve the host when DHCP moves it.</summary>
    [SupportBundleSecret]
    public string StableKey { get; set; } = "";
    /// <summary>Auth credential (Hue app-key, Nanoleaf/Twinkly token). Wrapped at
    /// rest via <see cref="Nexus.Service.Security.SecretProtector"/> on Windows;
    /// plaintext on macOS/Linux (same as Steam/Discord secrets).</summary>
    [SupportBundleSecret]
    public string Token { get; set; } = "";
    /// <summary>Brand-specific opaque payload (Hue v2 resource id, LIFX zone
    /// count, Nanoleaf panel layout, …). Driver-defined contents.</summary>
    public string Extra { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class TelemetrySettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "fleetInventoryReadAt", "fleetSpecsSentAt");

    /// <summary>Default true only for a fresh install (JsonConfigStore.Load's !File.Exists branch); existing/migrated/corrupt-fallback settings keep this false until the user opts in.</summary>
    public bool CollectAnonymousData { get; set; }

    /// <summary>Anonymous per-install id; survives opt-out so a later opt-in resumes it instead of double-counting installs.</summary>
    [SupportBundleSecret]
    public string InstallId { get; set; } = "";

    /// <summary>True once the one-time "install" fleet event reached nexus-api; an existing opted-in install backfills it once after upgrading.</summary>
    public bool FleetInstallDelivered { get; set; }

    /// <summary>Hash of the specs summary last delivered to nexus-api; a changed hash triggers a re-send.</summary>
    public string FleetSpecsHash { get; set; } = "";

    /// <summary>Hash of (version, detected OpenRGB controllers) last delivered to nexus-api; a changed hash triggers a re-send once the daily rate limit allows.</summary>
    public string FleetOpenRgbHash { get; set; } = "";

    /// <summary>Round-trip UTC timestamp of the last specs send that included OpenRGB controllers; bounds OpenRGB controller updates to at most once per 24 hours per install.</summary>
    public string FleetOpenRgbSentAt { get; set; } = "";

    /// <summary>Hash of the profile signature last sent as the nexus-api profile event; persisted so a restart does not resend an unchanged profile.</summary>
    public string ProfileSignature { get; set; } = "";

    /// <summary>Round-trip UTC timestamp of the last profile send; a changed signature waits out a minimum interval after it.</summary>
    public string ProfileSentAt { get; set; } = "";

    /// <summary>Last installed-RAM total seen with DIMM detail; bridges reads that fall back to the OS-usable figure so specs do not alternate between the two.</summary>
    public long FleetRamBytes { get; set; }

    /// <summary>Last non-empty GPU list (sorted, " + " joined); bridges reads where GPU enumeration came back empty.</summary>
    public string FleetGpu { get; set; } = "";

    /// <summary>Last non-empty GPU board list sent in fleet specs; reused with <see cref="FleetGpu"/> when a read comes back without GPUs.</summary>
    public List<Nexus.Service.Telemetry.FleetEventGpuCard> FleetGpuCards { get; set; } = new();

    /// <summary>Last non-empty RAM module list sent in fleet specs; bridges a boot where the platform read came back empty so the stored inventory is not overwritten with nothing.</summary>
    public List<Nexus.Service.Telemetry.FleetEventRamModule> FleetRamModules { get; set; } = new();

    /// <summary>Populated module count that went with <see cref="FleetRamModules"/>, before its cap.</summary>
    public int FleetRamModuleTotal { get; set; }

    /// <summary>Last non-empty physical drive list sent in fleet specs; same role as <see cref="FleetRamModules"/>.</summary>
    public List<Nexus.Service.Telemetry.FleetEventDrive> FleetDrives { get; set; } = new();

    /// <summary>Round-trip UTC timestamp of the last process whose read returned RAM modules; <see cref="FleetRamModules"/> stops being reused once this is older than the fleet service's expiry.</summary>
    public string FleetRamReadAt { get; set; } = "";

    /// <summary>Same role as <see cref="FleetRamReadAt"/> for <see cref="FleetDrives"/>; the two lists expire independently.</summary>
    public string FleetDrivesReadAt { get; set; } = "";

    /// <summary>Device strings last delivered in fleet specs, for models that had any; stand in for a model whose string read failed this run.</summary>
    public List<Nexus.Service.Telemetry.FleetUsbModelStrings> FleetUsbStrings { get; set; } = new();

    /// <summary>Latched true by SystemProfileService the first time the Y70 handler reports connected; sent in fleet specs as y70Seen.</summary>
    public bool FleetY70Seen { get; set; }

    /// <summary>"opt_out"/"opt_in" fleet event awaiting delivery, persisted before CollectAnonymousData flips so a crash recovers on the next retry pass.</summary>
    public string FleetPendingConsentEvent { get; set; } = "";

    /// <summary>Round-trip UTC timestamp FleetPendingConsentEvent was armed; an opt_out undelivered past 7 days is abandoned instead of retried forever.</summary>
    public string FleetPendingConsentSince { get; set; } = "";
}

public sealed class MediaLyricsSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Opt-in: while false, no song metadata is sent to the lyrics source.</summary>
    public bool Enabled { get; set; }
}

public sealed class ScreenTimeSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>When false, providers stop writing new focus sessions to the store. Reads of existing history continue to work.</summary>
    public bool TrackingEnabled { get; set; } = InstallDefaults.ScreenTime.TrackingEnabled;
}

public sealed class FpsSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "holdBackgroundNetwork");

    /// <summary>When false, fps history sessions stop being recorded and uploaded; reads of existing history continue to work. Game reports have their own switch, <see cref="SessionReportsEnabled"/>.</summary>
    public bool TrackingEnabled { get; set; } = InstallDefaults.Fps.TrackingEnabled;

    /// <summary>Records one report per game run (launch to exit) with the hardware readings of that run; independent of TrackingEnabled.</summary>
    public bool SessionReportsEnabled { get; set; } = InstallDefaults.Fps.SessionReportsEnabled;
}

/// <summary>
/// Focus modes: named sets of "hold things back while I am busy" behavior.
/// Ships with a Game and a Streaming mode; the user can rename, retune, add
/// and remove them. At most one is active at a time - the first eligible mode
/// in list order wins, so ordering is the user's precedence control.
/// </summary>
public sealed class FocusSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public List<FocusModeSettings> Modes { get; set; } = FocusModeSettings.StockModes();
}

/// <summary>Trigger ids a mode can activate on. Persisted as strings so an unknown value from a newer build degrades to manual instead of failing the whole settings load.</summary>
public static class FocusTriggers
{
    public const string Manual = "manual";
    public const string Game = "game";
    public const string Obs = "obs";

    public static bool IsKnown(string? id) => id is Manual or Game or Obs;
}

public sealed class FocusModeSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "autoActivate");

    public const string GameModeId = "game";
    public const string StreamingModeId = "streaming";

    /// <summary>Stable id. The two stock ids are fixed; user modes get a guid.</summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>Icon key from the web's focus icon set, not a path.</summary>
    public string Icon { get; set; } = "gamepad";

    /// <summary>Stock modes can be renamed, retuned and disabled, never deleted: their ids are wired to triggers and a reset needs a known-good pair to restore.</summary>
    public bool BuiltIn { get; set; }

    /// <summary>What activates the mode. <see cref="FocusTriggers.Manual"/> means only the top bar switches it on.</summary>
    public string Trigger { get; set; } = FocusTriggers.Manual;

    public bool HoldNotifications { get; set; } = true;
    public bool HoldBackgroundTraffic { get; set; } = true;
    public bool TurnPanelDisplaysOff { get; set; }

    /// <summary>Panels Nexus renders (the Y70, cooler LCDs) swap an animated background for the solid one while the mode is active.</summary>
    public bool StaticPanelBackgrounds { get; set; }

    /// <summary>How long the mode stays active after its trigger clears.</summary>
    public int ExitGraceSeconds { get; set; } = 3;

    public static List<FocusModeSettings> StockModes() => new()
    {
        new FocusModeSettings
        {
            Id = GameModeId,
            Name = "Game Mode",
            Icon = "gamepad",
            BuiltIn = true,
            Trigger = FocusTriggers.Game,
            HoldNotifications = true,
            HoldBackgroundTraffic = true,
        },
        new FocusModeSettings
        {
            Id = StreamingModeId,
            Name = "Streaming",
            Icon = "broadcast",
            BuiltIn = true,
            Trigger = FocusTriggers.Obs,
            HoldNotifications = true,
            HoldBackgroundTraffic = true,
        },
    };
}

public sealed class ObsSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Host { get; set; } = InstallDefaults.Obs.Host;
    public int Port { get; set; } = InstallDefaults.Obs.Port;
    [SupportBundleSecret]
    public string Password { get; set; } = "";
}

public sealed class AudioMixerSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized()
    {
        Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "pinnedInputIds", "pinnedOutputIds");
        Levels?.Remove(Nexus.Service.Models.Activity.AudioMixerIds.SystemSounds);
    }

    /// <summary>Re-apply a remembered level when that app next opens a session.
    /// On by default: Windows resets app levels on relaunch and reboot, which is
    /// the complaint this feature exists to answer.</summary>
    public bool StickyLevels { get; set; } = true;

    /// <summary>Remembered levels keyed by strip id (process name, lowercased).
    /// Only apps the user has actually moved in the mixer land here.</summary>
    public Dictionary<string, Nexus.Service.Models.Activity.AudioMixerLevelDto> Levels { get; set; } = new();

    public List<Nexus.Service.Models.Activity.AudioMixerPresetDto> Presets { get; set; } = new();

    /// <summary>Endpoint ids in the order the user dragged them. Kept while a device
    /// is unplugged so it returns to its slot when it reappears.</summary>
    public List<string> OutputOrder { get; set; } = new();

    public List<string> InputOrder { get; set; } = new();
}

public sealed class SteamSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    [SupportBundleSecret]
    public string ApiKey { get; set; } = "";
    [SupportBundleSecret]
    public string SteamId { get; set; } = "";
}

public sealed class DiscordSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string ClientId { get; set; } = "";
    [SupportBundleSecret]
    public string ClientSecret { get; set; } = "";
    /// <summary>Rich Presence needs no OAuth, so it is independent of ClientId/ClientSecret above.</summary>
    public bool RichPresenceEnabled { get; set; }
    /// <summary>One of DiscordRichPresence.Presets; empty resolves to the first.</summary>
    public string RichPresencePreset { get; set; } = "";
}

public sealed class HomeAssistantSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "disableConflictAlerts");

    public string Url { get; set; } = "";
    /// <summary>Wrapped via SecretProtector on Windows; plaintext on macOS/Linux.</summary>
    [SupportBundleSecret]
    public string Token { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class WeatherSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>"auto" (per location country) | "C" | "F". Governs the weather page; each widget keeps its own unit.</summary>
    public string Unit { get; set; } = "auto";
    public List<WeatherSavedLocation> Locations { get; set; } = new();
}

/// <summary>Same field names as the widget's per-instance <c>config.location</c> so one object flows through every surface.</summary>
public sealed class WeatherSavedLocation
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    [SupportBundleSecret]
    public double Lat { get; set; }
    [SupportBundleSecret]
    public double Lon { get; set; }
    [SupportBundleSecret(Conditional = true)]
    public string Label { get; set; } = "";
    public string Cc { get; set; } = "";
}

/// <summary>
/// UI-only residual state that has no install-defaults equivalent. Everything
/// that mirrors install-defaults.json now lives on NexusSettings root in
/// <see cref="ThemeSettings"/>, <see cref="MonitoringSettings"/>,
/// <see cref="PanelSettings"/>, and <see cref="LegacyOverlaySettings"/>.
/// </summary>
public sealed class UiSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "dashboardMode", "showUncontrolledSidebarDevices");

    public bool ShowConflictAlerts { get; set; } = true;
    /// <summary>Shut down every catalog conflict app except the opted-out ones at service start and as they launch just after it or a logon. On by default for a fresh install; the sweep itself waits until onboarding has run, where the conflict step shows the user what it will end (see <see cref="Nexus.Service.Conflicts.ConflictStartupShutdown.SweepAllowed"/>).</summary>
    public bool AutoKillConflictsAtStartup { get; set; } = true;
    /// <summary>The conflict whitelist: catalog ids Nexus never ends (startup, logon window, Resolve all) nor announces. Workstation-level like the Nexus Control lists it is kept in step with, so no profile category carries it. Stored as exclusions, not as an allow-list, so an app added to the catalog later is covered without a settings migration. Non-null so a profile that never wrote one sends an empty list rather than nothing, which the client would merge as "keep whatever the last profile had".</summary>
    public List<string> ConflictAutoKillExclusions { get; set; } = Nexus.Service.Conflicts.ConflictAppCatalog.DefaultWhitelistedIds();
    /// <summary>Raise a Windows notification, with an End task button, when a catalog conflict app starts while the service runs (see <see cref="Nexus.Service.Conflicts.ConflictLaunchNotifier"/>).</summary>
    public bool NotifyConflictLaunches { get; set; } = true;
    /// <summary>End every non-whitelisted catalog conflict app whenever the watcher sees it running, at any time rather than only just after service start or a logon; turning it on ends the ones already open. Off by default (see <see cref="Nexus.Service.Conflicts.ConflictStartupShutdown.EndOnLaunchAllowed"/>).</summary>
    public bool EndConflictsOnLaunch { get; set; }
    /// <summary>True once the web has auto-placed the OEM app onto the dashboard.</summary>
    public bool OemAppSeeded { get; set; }
    /// <summary>Sidebar pinned-app tail (app keys / app:&lt;id&gt; placement types),
    /// in display order. Null when the client has never sent it - the web then
    /// falls back to its local copy, so a machine-wiped browser recovers the
    /// pin from here instead of losing it (OemAppSeeded blocks a reseed).</summary>
    public List<string>? PinnedSidebarApps { get; set; }
    /// <summary>User-dragged order of the sidebar's unpinned apps (below the separator). Null until the user reorders; the web then sorts them by name.</summary>
    public List<string>? SidebarAppOrder { get; set; }
    /// <summary>True while the user has collapsed the dashboard sidebar by hand; false leaves it to the window-width auto-collapse.</summary>
    public bool SidebarCollapsed { get; set; }
    /// <summary>Per-page density of the dashboard lighting/cooling pages, "simple" or "advanced"; migration seeds pre-existing installs to "advanced".</summary>
    public string LightingDashboardMode { get; set; } = "simple";
    public string CoolingDashboardMode { get; set; } = "simple";
    /// <summary>True packs the desktop home dashboard's widgets to the window width; false leaves them where the user dragged them. Off by default.</summary>
    public bool DashboardAutoArrange { get; set; }
    /// <summary>
    /// Superseded by the two per-page flags below. Kept, and still written by
    /// the client, so a build that predates the split keeps working and so the
    /// split has something to seed from; nothing reads it to decide what a
    /// page shows.
    /// </summary>
    public bool ShowUncontrolledDevices { get; set; } = true;
    /// <summary>
    /// False hides every device with Nexus Control off from that page's device
    /// rail. Per page: wanting every light listed says nothing about wanting
    /// every fan listed. Null means the user has not chosen since the split, so
    /// the page inherits <see cref="ShowUncontrolledDevices"/>.
    /// </summary>
    public bool? ShowUncontrolledLightingDevices { get; set; }
    /// <inheritdoc cref="ShowUncontrolledLightingDevices"/>
    public bool? ShowUncontrolledCoolingDevices { get; set; }
    /// <summary>True opens that page on its 3D view. Null until the user picks a view, so the client keeps its own default.</summary>
    public bool? LightingView3d { get; set; }
    /// <inheritdoc cref="LightingView3d"/>
    public bool? CoolingView3d { get; set; }
    /// <summary>What the cooling 3D scene draws, "both", "case" or "airflow". Null until chosen.</summary>
    public string? CoolingFlowMode { get; set; }
    /// <summary>True draws collision shapes in the cooling 3D scene. Null until chosen.</summary>
    public bool? CoolingCollisionShapes { get; set; }
    /// <summary>Sidebar DEVICES row keys the user hid. A row is omitted only while its Nexus Control is also off. Workstation-level: no profile category carries it. Non-null so the client always receives a list.</summary>
    public List<string> HiddenSidebarDevices { get; set; } = new();
    /// <summary>Static colors the user recently applied in the lighting widget, "#RRGGBB", newest first. Workstation-level. POST /preferences caps and validates through <see cref="UiRecents"/>.</summary>
    public List<string> RecentStaticColors { get; set; } = new();
    /// <summary>Animations the user recently applied in the lighting widget, newest first. An entry is an effect key, optionally followed by "@N" for the preset slot picked (a bare key means the effect's current preset). Workstation-level. POST /preferences caps and validates through <see cref="UiRecents"/>.</summary>
    public List<string> RecentAnimations { get; set; } = new();
}

/// <summary>Validation shared by every writer of the lighting widget's recently-used lists.</summary>
public static class UiRecents
{
    public const int MaxEntries = 32;
    public const int MaxKeyLength = 128;

    /// <summary>Keeps valid "#RRGGBB" entries in order, without case-insensitive duplicates, up to <see cref="MaxEntries"/>.</summary>
    public static List<string> SanitizeColors(IEnumerable<string?> source)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var c in source)
        {
            if (result.Count >= MaxEntries)
            {
                break;
            }
            if (IsHexColor(c) && seen.Add(c!))
            {
                result.Add(c!);
            }
        }
        return result;
    }

    /// <summary>Keeps non-empty keys of bounded length in order, without duplicates, up to <see cref="MaxEntries"/>.</summary>
    public static List<string> SanitizeKeys(IEnumerable<string?> source)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var k in source)
        {
            if (result.Count >= MaxEntries)
            {
                break;
            }
            if (!string.IsNullOrWhiteSpace(k) && k.Length <= MaxKeyLength && !k.Any(char.IsControl) && seen.Add(k))
            {
                result.Add(k);
            }
        }
        return result;
    }

    /// <summary>
    /// A copy without <paramref name="effectKey"/> and its "key@N" forms, or null when none matched.
    /// Never mutates the input: GET /preferences serializes the cached list outside the store lock.
    /// </summary>
    public static List<string>? PruneEffect(IReadOnlyList<string> keys, string effectKey)
    {
        var tagged = effectKey + "@";
        var kept = keys.Where(k => !(string.Equals(k, effectKey, StringComparison.Ordinal)
            || (k.StartsWith(tagged, StringComparison.Ordinal) && k.Length > tagged.Length && k.AsSpan(tagged.Length).IndexOf('@') < 0))).ToList();
        return kept.Count < keys.Count ? kept : null;
    }

    private static bool IsHexColor(string? c)
    {
        if (c is not { Length: 7 } || c[0] != '#')
        {
            return false;
        }
        for (var i = 1; i < 7; i++)
        {
            if (!char.IsAsciiHexDigit(c[i]))
            {
                return false;
            }
        }
        return true;
    }
}

/// <summary>
/// Partial update DTO for POST /preferences. Every field is nullable so the
/// handler can distinguish "client left this out" from "client explicitly sent value".
/// </summary>
public sealed class UiSettingsPatch
{
    public bool? ShowConflictAlerts { get; set; }
    public bool? AutoKillConflictsAtStartup { get; set; }
    /// <summary>Ignored by POST /preferences; edit through POST /conflicts/whitelist.</summary>
    public List<string>? ConflictAutoKillExclusions { get; set; }
    public bool? NotifyConflictLaunches { get; set; }
    public bool? EndConflictsOnLaunch { get; set; }
    public bool? OemAppSeeded { get; set; }
    public List<string>? PinnedSidebarApps { get; set; }
    public List<string>? SidebarAppOrder { get; set; }
    public bool? SidebarCollapsed { get; set; }
    public string? LightingDashboardMode { get; set; }
    public string? CoolingDashboardMode { get; set; }
    public bool? DashboardAutoArrange { get; set; }
    public bool? ShowUncontrolledDevices { get; set; }
    public bool? ShowUncontrolledLightingDevices { get; set; }
    public bool? ShowUncontrolledCoolingDevices { get; set; }
    public bool? LightingView3d { get; set; }
    public bool? CoolingView3d { get; set; }
    public string? CoolingFlowMode { get; set; }
    public bool? CoolingCollisionShapes { get; set; }
    public List<string>? HiddenSidebarDevices { get; set; }
    public List<string>? RecentStaticColors { get; set; }
    public List<string>? RecentAnimations { get; set; }
}

/// <summary>
/// User-unit display preferences. The service stores and echoes these
/// verbatim; it never interprets the values (the client owns the semantics
/// of each string).
/// </summary>
public sealed class UnitsSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>"c" | "f".</summary>
    public string MonitoringTempUnit { get; set; } = "c";
    /// <summary>"system" | "12h" | "24h".</summary>
    public string TimeFormat { get; set; } = "system";
    /// <summary>"system" | "dot" | "comma".</summary>
    public string NumberFormat { get; set; } = "system";
    /// <summary>"system" or a date pattern key such as "yyyy-mm-dd".</summary>
    public string DateFormat { get; set; } = "system";
    /// <summary>Round temperature, power, percent, flow, noise and frequency readings to integers. Null (absent) means off; stays null until first written so older stores round-trip unchanged.</summary>
    public bool? MonitoringWholeNumbers { get; set; }
}

/// <summary>Partial update DTO for the units block of POST /preferences.</summary>
public sealed class UnitsSettingsPatch
{
    public string? MonitoringTempUnit { get; set; }
    public string? TimeFormat { get; set; }
    public string? NumberFormat { get; set; }
    public string? DateFormat { get; set; }
    public bool? MonitoringWholeNumbers { get; set; }
}

/// <summary>Pin kinds a device can hold; see <see cref="DevicePin"/>.</summary>
public static class DevicePinKinds
{
    public const string Static = "static";
    public const string Animate = "animate";
    public const string Mirror = "mirror";
    public const string Media = "media";

    public static bool IsKnown(string? kind) => kind is Static or Animate or Mirror or Media;
}

/// <summary>A Linux i2c device whose saved keys moved to its bus-less id.</summary>
public sealed class SmbusMovedId
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>The bus-numbered id the device had when its keys moved; its keys win over other bus numbers.</summary>
    public string Origin { get; set; } = "";
    /// <summary>The bus-numbered ids its keys were saved under when they moved.</summary>
    public List<string>? MovedFrom { get; set; }
    /// <summary>OpenRGB reported RAM: keys under other bus numbers merge, Origin's winning; any other device moves only keys under Origin or MovedFrom.</summary>
    public bool Ram { get; set; }
    /// <summary>Set once the id named several devices: the bus-numbered ids its keys were copied to.</summary>
    public List<string>? CopiedTo { get; set; }

    public SmbusMovedId Clone() => new() { Origin = Origin, MovedFrom = MovedFrom is null ? null : [.. MovedFrom], Ram = Ram, CopiedTo = CopiedTo is null ? null : [.. CopiedTo], ExtensionData = UnknownFields.Clone(ExtensionData) };
}

/// <summary>
/// A device pinned to its own source instead of following the global mode, in
/// every mode, until the pin is cleared. <c>static</c> carries a whole Static
/// look (the fields below); <c>animate</c> names an Animate shader whose look
/// is that shader's global setting; <c>mirror</c> samples the screen capture at
/// the device's own spot with the global Mirror settings; <c>media</c> plays
/// the one Media source (the item global Media mode plays) with the global
/// Media filters. The same shape is the persisted form and the wire form.
/// </summary>
public sealed class DevicePin
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>"static", "animate", "mirror" or "media".</summary>
    public string Kind { get; set; } = "";
    /// <summary>Static: the effect key. Animate: the shader key. Unused for mirror and media.</summary>
    public string? Effect { get; set; }
    /// <summary>Static: a flat palette pick, "#rrggbb". Set means the look is that color and every field below is inert.</summary>
    public string? Color { get; set; }
    public float? Intensity { get; set; }
    public float? Hue { get; set; }
    public float? Colorize { get; set; }
    public float? Saturation { get; set; }
    public float? Contrast { get; set; }
    public Dictionary<string, float>? Params { get; set; }
    /// <summary>Animate: per sensor uniform, the user's pick over the preset look's binding. Unused by the other kinds.</summary>
    public Dictionary<string, SensorBinding>? Sensors { get; set; }
    /// <summary>Static: the template slot the look came from, carried for the UI.</summary>
    public int? Slot { get; set; }

    public DevicePin Copy() => new()
    {
        Kind = Kind,
        Effect = Effect,
        Color = Color,
        Intensity = Intensity,
        Hue = Hue,
        Colorize = Colorize,
        Saturation = Saturation,
        Contrast = Contrast,
        Params = Params is null ? null : new Dictionary<string, float>(Params),
        Sensors = SensorBinding.CopyMap(Sensors),
        Slot = Slot,
        ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData),
    };
}

/// <summary>Pre-pin per-device Static look. Read only so an older settings file,
/// profile or preset still loads; <see cref="Nexus.Service.Lighting.PinMigration"/>
/// turns every entry into a static <see cref="DevicePin"/> and clears the field.</summary>
public sealed class StaticDeviceLook
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Effect { get; set; } = "";
    /// <summary>Flat palette pick, "#rrggbb". Set means the look is that colour
    /// and every field below is inert.</summary>
    public string Color { get; set; } = "";
    public float Intensity { get; set; } = 1f;
    public float Hue { get; set; }
    public float Colorize { get; set; }
    public float Saturation { get; set; } = 1f;
    public float Contrast { get; set; } = 1f;
    public Dictionary<string, float> Params { get; set; } = new();
    public int Slot { get; set; }
}

/// <summary>
/// A user-made grouping of lighting cards or fan channels. <see cref="Members"/>
/// holds whatever id the page groups by: a card / channel id, or the device id of
/// a hardware group (a motherboard's headers, a hub's ports), which moves as one
/// unit and is never split across groups.
/// </summary>
public sealed class DeviceGroup
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Members { get; set; } = new();
    /// <summary>Id of the rail row this group sits after; the empty string pins it to the top and null means never placed. Holds an emptied group in place, where anchoring to its first member could not.</summary>
    public string? After { get; set; }
    /// <summary>The container this group sits in: null for the top level, another group's id, or a hardware group's block id. The client keeps nesting to two levels.</summary>
    public string? Parent { get; set; }
    /// <summary>Stacks only: how the members share the frame - "overlap" (every member on the whole frame), "parallel" (bands top to bottom) or "series" (columns left to right). Null on a rail group and on a stack that never chose, which reads as overlap.</summary>
    public string? Layout { get; set; }
}

public sealed class LightingSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "animateDeviceLocks", "deviceLinks");

    public string Sync { get; set; } = InstallDefaults.Lighting.Sync;
    public Dictionary<string, float> BrightnessScale { get; set; } = new();
    public bool BrightnessEnabled { get; set; } = InstallDefaults.Lighting.BrightnessEnabled;
    /// <summary>Master brightness applied to every LED channel before it
    /// leaves the RGB bridge. By default it caps per-device <see cref="LightingDevicePreference.Brightness"/>
    /// (<c>min(global, device / 100)</c>); with <see cref="NexusSettings.MasterScalesDevices"/> on it
    /// multiplies it (<c>global * device / 100</c>).
    /// Range 0..1; default 1.0 (no cap).</summary>
    public float GlobalBrightness { get; set; } = 1.0f;
    /// <summary>Time-of-day cap on <see cref="GlobalBrightness"/>: while enabled
    /// the effective master level is <c>min(GlobalBrightness, schedule(now))</c>,
    /// see <see cref="Nexus.Service.Lighting.MasterBrightness"/>. A whole-day
    /// preference rather than a look, so unlike the slider it is not captured
    /// into presets.</summary>
    public BrightnessSchedule BrightnessSchedule { get; set; } = new();
    /// <summary>Dims to <see cref="IdleDimSettings.Level"/> percent while the PC is idle, see
    /// <see cref="Nexus.Service.Lighting.IdleDim.IdleDimController"/>. Not captured into presets.</summary>
    public IdleDimSettings IdleDim { get; set; } = new();
    public Dictionary<string, int> SpeedScale { get; set; } = new();
    public bool SpeedEnabled { get; set; } = InstallDefaults.Lighting.SpeedEnabled;
    public int FrameRate { get; set; } = InstallDefaults.Lighting.FrameRate;
    public double ScaleRatio { get; set; } = InstallDefaults.Lighting.ScaleRatio;
    public Dictionary<string, DeviceLayout> DeviceLayouts { get; set; } = new();
    public SceneView SceneView { get; set; } = new();
    /// <summary>True once the layouts store the unturned frame (any rotation, turned about the centre); false marks a document whose 90/270 layouts still hold the turned footprint, which <see cref="Nexus.Service.Lighting.LayoutRotationMigration"/> unswaps.</summary>
    public bool FreeRotationLayouts { get; set; }
    /// <summary>
    /// User-renamed lighting cards, keyed by lighting-device id. Applied by the
    /// /devices/lighting-devices/all route only - every internal consumer
    /// (mappings, telemetry, diagnostics) keeps reading the hardware name, so a
    /// rename never leaks into a published community mapping. Mirrors
    /// <see cref="CoolingSettings.FanNames"/>.
    /// </summary>
    public Dictionary<string, string> DeviceNames { get; set; } = new();
    /// <summary>User-made card groups, in display order. Capped by the route layer; hardware groups are not listed here and cannot be dissolved.</summary>
    public List<DeviceGroup> DeviceGroups { get; set; } = new();
    /// <summary>Sets of cards stacked on one canvas frame and one selection. Same shape as the groups, no cap; a card is in at most one stack.</summary>
    public List<DeviceGroup> DeviceStacks { get; set; } = new();
    /// <summary>
    /// Per-device pins, keyed by lighting-device id. A pinned device shows its
    /// own source in every mode instead of the global one; an unlisted device
    /// follows the global mode. Persisted so the pin survives a restart.
    /// </summary>
    public Dictionary<string, DevicePin> DevicePins { get; set; } = new();
    /// <summary>Pre-pin per-device Static looks; migration input only, null once folded into <see cref="DevicePins"/>.</summary>
    public Dictionary<string, StaticDeviceLook>? StaticDeviceLooks { get; set; }
    /// <summary>Per-LED colour locks, "#rrggbb" by lighting-device id then LED index; held in every mode.</summary>
    public Dictionary<string, Dictionary<int, string>> LedColorLocks { get; set; } = new();
    /// <summary>Per-keyboard key reactions by lighting-device id; rendered by <see cref="Nexus.Service.Lighting.KeyReactive.KeyReactiveOverlay"/>.</summary>
    public Dictionary<string, KeyReaction> KeyReactions { get; set; } = new();
    // Named snapshots of DeviceLayouts. Capped by the route layer.
    public List<LayoutPreset> LayoutPresets { get; set; } = new();
    // Preset the live DeviceLayouts was last loaded from; null = none selected.
    public string? ActiveLayoutPresetId { get; set; }
    public string LastMediaId { get; set; } = "";
    public AnimateSettings Animate { get; set; } = new();
    /// <summary>Static-mode selection and per-key looks. Baselines resolve from
    /// <see cref="AnimateSettings.Templates"/> - template slots are keyed by effect
    /// and shared across modes, so a fill keeps the colours it had before Static
    /// existed - while States here stays separate, letting a pattern hold a
    /// different look frozen than it does animated.</summary>
    public StaticSettings Static { get; set; } = new();
    /// <summary>Last static colour the user picked (r,g,b 0..255).</summary>
    public StaticColorSettings StaticColor { get; set; } = new();
    /// <summary>When true, BeatsProvider runs audio capture + spectrum analysis and
    /// publishes to AudioState so shaders react via the u_audio* uniforms.</summary>
    public bool MusicReactive { get; set; } = InstallDefaults.Lighting.MusicReactive;
    /// <summary>Device audio-reactive capture listens to (Windows endpoint id, Linux
    /// sink/source name); empty follows the system default. An unplugged pick falls back to the default until it returns.</summary>
    public string AudioOutputDeviceId { get; set; } = "";
    /// <summary>Name captured with the pick, shown while the device is unplugged.</summary>
    public string AudioOutputDeviceName { get; set; } = "";
    /// <summary>"output" or "input"; empty means "output". Windows and Linux capture.</summary>
    public string AudioOutputDeviceDirection { get; set; } = "";
    /// <summary>Post-process applied to the Screen Mirror frame stream (hue / colorize / saturation / contrast). Persists across sessions so the user's tweak survives a service restart.</summary>
    public PostProcessSettings ScreenEffect { get; set; } = new();
    /// <summary>Screen the global Mirror mode captures; empty is the default screen. Mirror pins capture the same one, so the two agree after a restart.</summary>
    public string ScreenMonitor { get; set; } = "";
    /// <summary>Post-process applied to Media Library playback frames. Same shape as ScreenEffect but tracked independently - users typically tune media differently from screen capture.</summary>
    public PostProcessSettings MediaEffect { get; set; } = new();
    /// <summary>Which GPU renders the lighting shaders. "auto" = let the OS pick;
    /// otherwise the GpuReadout.Name of the chosen card. Keyed by name (not
    /// enumeration index) so it survives driver re-enumeration. Restart-to-apply:
    /// Windows writes the DirectX UserGpuPreferences key before the GL context
    /// inits; Linux matches it against the EGL device list. macOS ignores it.</summary>
    public string RenderGpu { get; set; } = "auto";
    /// <summary>Which API creates the lighting GL context on Windows: "angle"
    /// (default on win-x64: OpenGL ES 3 on Direct3D 11 through the bundled
    /// ANGLE), "wgl" (direct OpenGL, also what win-arm64 uses, a fallback if a
    /// driver refuses ANGLE). A stored "glfw" from older builds resolves like unset.
    /// Restart-to-apply. Ignored elsewhere: macOS uses CGL and Linux EGL.</summary>
    public string RenderBackend { get; set; } = "angle";
    /// <summary>
    /// When true, Nexus blanks every lighting device it drives as the host
    /// suspends, and restores the running effect on resume. Devices that keep
    /// their bus powered across S3 - RAM over SMBus above all - otherwise hold
    /// the last frame they were sent and stay lit through sleep. Transient at
    /// the hardware level: nothing about the active mode is persisted, so a
    /// crash or power loss while asleep comes back to the same effect.
    /// </summary>
    public bool SleepBlackout { get; set; } = InstallDefaults.Lighting.SleepBlackout;

    /// <summary>
    /// When true, Nexus fades every lighting device it drives to black when the
    /// session locks, and fades the running effect back in when it unlocks. The
    /// host stays powered throughout, so unlike <see cref="SleepBlackout"/> this
    /// fixes nothing - it is there because a machine nobody is at has no reason
    /// to be lit. Applied on lock TRANSITIONS only, never
    /// seeded from the lock state at startup, so a cold boot sitting at the
    /// login screen comes up lit.
    /// </summary>
    public bool LockBlackout { get; set; } = InstallDefaults.Lighting.LockBlackout;

    /// <summary>OpenRGB stable ids of MS-7E56 boards whose saved lighting zone keys were remapped once after the phantom JAF zone was removed. Travels with profiles so an older profile remaps once on load.</summary>
    public List<string> Msi761JafRemovedMigrated { get; set; } = new();
}

/// <summary>
/// Master brightness over a 24-hour day as a piecewise-linear curve. Points sit
/// on whole hours (0..23) and hold 0..100%; the engine interpolates between
/// them by the minute and wraps midnight, so the level drifts rather than
/// steps. Off by default. Routes replace <see cref="Points"/> as a whole
/// (frame writers iterate the list reference they read, unlocked).
/// </summary>
public sealed class BrightnessSchedule
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Enabled { get; set; }
    /// <summary>Whether the lighting master brightness follows the schedule while it is on. Null (a file from before the setting) reads as true, so existing installs keep capping lighting.</summary>
    public bool? LightingFollows { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LightingFollowsOn => LightingFollows ?? true;
    public List<BrightnessSchedulePoint> Points { get; set; } = Nexus.Service.Lighting.MasterBrightness.DefaultSchedule();
    /// <summary>Generated sun curve replaces <see cref="Points"/> while on; null follows <see cref="SunShiftOn"/>, resolved at read time because profiles and imports skip migrations.</summary>
    public bool? SunShift { get; set; }
    /// <summary>Floor of the generated sun curve, percent; null is the stock level.</summary>
    public int? SunNight { get; set; }
    /// <summary>Daytime plateau of the generated sun curve, percent; null is the stock level.</summary>
    public int? SunDay { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int SunNightLevel => Math.Clamp(SunNight ?? DefaultSunNight, 0, 100);
    [System.Text.Json.Serialization.JsonIgnore]
    public int SunDayLevel => Math.Clamp(SunDay ?? DefaultSunDay, SunNightLevel, 100);
    public const int DefaultSunNight = 10;
    public const int DefaultSunDay = 100;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SunShiftOn => SunShift ?? Nexus.Service.Lighting.MasterBrightness.IsDefaultSchedule(Points);
    /// <summary>Place the sun times are computed for; null follows the IP location.</summary>
    public WeatherSavedLocation? SunLocation { get; set; }
}

public sealed class IdleDimSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Enabled { get; set; }
    /// <summary>0 follows the OS screen-off; otherwise seconds of input idle, within the controller's timeout range.</summary>
    public int TimeoutSeconds { get; set; }
    /// <summary>Master brightness cap while idle, percent 0..100.</summary>
    public int Level { get; set; } = DefaultLevel;
    public const int DefaultLevel = 10;
}

public sealed class BrightnessSchedulePoint
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Whole hour of the day, 0..23.</summary>
    public int Hour { get; set; }
    /// <summary>0..100.</summary>
    public int Brightness { get; set; }
}

/// <summary>
/// Canvas post-process snapshot shared by Screen Mirror and Media modes. Defaults
/// are identity (no shift, full saturation, linear contrast) so new profiles
/// render exactly what the source frame contains.
/// </summary>
public sealed class PostProcessSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public float Hue { get; set; } = InstallDefaults.Lighting.PostProcess.Hue;
    public float Colorize { get; set; } = InstallDefaults.Lighting.PostProcess.Colorize;
    public float Saturation { get; set; } = InstallDefaults.Lighting.PostProcess.Saturation;
    public float Contrast { get; set; } = InstallDefaults.Lighting.PostProcess.Contrast;
    /// <summary>Mirror the frame horizontally before applying the colour post-process. Used by the Mirror-mode filter set.</summary>
    public bool FlipX { get; set; }
    /// <summary>Mirror the frame vertically before applying the colour post-process.</summary>
    public bool FlipY { get; set; }
    /// <summary>When true, the Reactive sub-mode replaces the standard post-process with a GPU-rendered glow driven by per-band colours extracted from the source frame.</summary>
    public bool Reactive { get; set; }
    public float Reactivity { get; set; } = InstallDefaults.Lighting.PostProcess.Reactivity;
    public float Intensity { get; set; } = InstallDefaults.Lighting.PostProcess.Intensity;
}

/// <summary>One keyboard's key-reaction look. Ids and bounds live in <see cref="Nexus.Service.Lighting.KeyReactive.KeyReactionCatalog"/>.</summary>
public sealed class KeyReaction
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Enabled { get; set; }
    public string Effect { get; set; } = Nexus.Service.Lighting.KeyReactive.KeyReactionCatalog.Ripple;
    /// <summary>"custom" paints <see cref="Color"/>; "rainbow" steps the hue per press; "random" picks one per press.</summary>
    public string ColorMode { get; set; } = Nexus.Service.Lighting.KeyReactive.KeyReactionCatalog.ColorCustom;
    public string Color { get; set; } = Nexus.Service.Lighting.KeyReactive.KeyReactionCatalog.DefaultColor;
    /// <summary>Time multiplier on every effect clock.</summary>
    public float Speed { get; set; } = 1f;
    /// <summary>Spatial multiplier on every effect's reach.</summary>
    public float Size { get; set; } = 1f;
    /// <summary>What the rest of the board shows: "effect", "dim", "dark", or "reveal" (the effect shows only where a reaction is).</summary>
    public string Background { get; set; } = Nexus.Service.Lighting.KeyReactive.KeyReactionCatalog.BackgroundEffect;
}

public sealed class StaticColorSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public byte R { get; set; } = InstallDefaults.Lighting.StaticColor.R;
    public byte G { get; set; } = InstallDefaults.Lighting.StaticColor.G;
    public byte B { get; set; } = InstallDefaults.Lighting.StaticColor.B;
}

public sealed class AnimateSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Key of the last-selected animate effect.</summary>
    public string Effect { get; set; } = InstallDefaults.Lighting.Animate.Effect;
    /// <summary>Whether <see cref="Effect"/> was started from simple mode, so a restored sweep keeps sampling the whole canvas on every device.</summary>
    public bool Simple { get; set; }
    /// <summary>Last-activated slider state keyed by effect name, sparse: an entry
    /// exists only when the look differs from the effect's resolved selected-slot
    /// look (see <see cref="Nexus.Service.Lighting.AnimateTemplateDefaults.ResolveSelected"/>);
    /// readers resolve absent entries the same way. Switching between effects
    /// restores exactly what the user last saw without storing default looks.</summary>
    public Dictionary<string, AnimateEffectState> States { get; set; } = new();
    /// <summary>Four pre-tweaked template slots per effect plus the currently-selected
    /// index. Drives the 1/2/3/4 button row in the animate drawer. Templates[effect].Slots[Selected]
    /// mirrors States[effect] for the currently-selected template; the other slots persist
    /// across sessions so the user can round-trip between their own presets.</summary>
    public Dictionary<string, AnimateEffectTemplates> Templates { get; set; } = new();
}

public sealed class StaticSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Key of the last-selected static fill or pattern.</summary>
    public string Effect { get; set; } = Nexus.Service.Lighting.StaticEffectCatalog.DefaultEffect;
    /// <summary>"#rrggbb" when the global Static look is one exact flat color (an unpinned device shows it instead of <see cref="Effect"/>); null when it is the effect. Mirrored into <see cref="LightingSettings.StaticColor"/>.</summary>
    public string? Color { get; set; }
    /// <summary>Sparse per-key look, same delta-from-resolved-slot rule as
    /// <see cref="AnimateSettings.States"/>. Speed is unused - static runs at 0.</summary>
    public Dictionary<string, AnimateEffectState> States { get; set; } = new();
}

public sealed class AnimateEffectState
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Speed { get; set; } = InstallDefaults.Lighting.Animate.State.Speed;
    public float Intensity { get; set; } = InstallDefaults.Lighting.Animate.State.Intensity;
    public float Hue { get; set; } = InstallDefaults.Lighting.Animate.State.Hue;
    public float Colorize { get; set; } = InstallDefaults.Lighting.Animate.State.Colorize;
    public float Saturation { get; set; } = InstallDefaults.Lighting.Animate.State.Saturation;
    public float Contrast { get; set; } = InstallDefaults.Lighting.Animate.State.Contrast;
    public Dictionary<string, float> Params { get; set; } = new();
    /// <summary>Per sensor uniform, the user's pick over the shader's default binding; absent keys keep the default. Null when nothing is overridden.</summary>
    public Dictionary<string, SensorBinding>? Sensors { get; set; }
}

public sealed class AnimateEffectTemplates
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Index of the currently-active slot, 0..3.</summary>
    public int Selected { get; set; }
    /// <summary>Preset slider states for this effect, sparse: only user-edited
    /// slots are stored. A null (or absent trailing) entry means "use the
    /// canonical default from <see cref="Nexus.Service.Lighting.AnimateTemplateDefaults"/>".
    /// Edits persist into whichever slot is currently Selected.</summary>
    public List<AnimateEffectState?> Slots { get; set; } = new();
}

public sealed class DeviceLayout
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public float X { get; set; }
    public float Y { get; set; }
    public float W { get; set; } = InstallDefaults.Cooling.DeviceLayoutSize.W;
    public float H { get; set; } = InstallDefaults.Cooling.DeviceLayoutSize.H;
    public int Rotation { get; set; }
}

/// <summary>The 3D lighting view: when on, devices placed in the scene sample the canvas where this camera sees them.</summary>
public sealed class SceneView
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Enabled { get; set; }
    public SceneCamera? Camera { get; set; }
}

/// <summary>Perspective camera in scene millimetres; Fov is vertical, in degrees.</summary>
public sealed class SceneCamera
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public float[] Position { get; set; } = [0f, 0f, 0f];
    public float[] Target { get; set; } = [0f, 0f, 0f];
    public float Fov { get; set; } = 40f;
}

/// <summary>
/// A preset that can auto-activate when one of its bound apps takes focus -
/// implemented by <see cref="LayoutPreset"/> (lighting) and
/// <see cref="DeckPreset"/> (deck), so AppPresetFocusTracker.Decide runs one
/// state machine for both instead of forking the logic per domain.
/// </summary>
public interface IAppBoundPreset
{
    string Id { get; }
    IReadOnlyList<PresetAppBinding>? Apps { get; }
}

public sealed class LayoutPreset : IAppBoundPreset, System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "animateDeviceLocks");

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public Dictionary<string, DeviceLayout> Layouts { get; set; } = new();
    // Per-device power captured at save time: ids that are off. Null on a
    // preset saved before per-preset power existed - activate then leaves the
    // global disabled list untouched (old behavior) instead of wiping it.
    public List<string>? DisabledDevices { get; set; }
    // Per-device ignore flag captured at save time: ids Nexus does not drive.
    // Null on a preset saved before per-preset ignore state existed - activate
    // then leaves the live list untouched.
    public List<string>? UncontrolledDevices { get; set; }
    // Mode + effect selection captured at save time. Null on a preset saved
    // before per-preset looks - activate then leaves the live look untouched.
    public LightingPresetLook? Look { get; set; }
    /// <summary>Per-device pins captured at save time. Null on a preset saved
    /// before per-preset pins; activate then leaves the live pins untouched.</summary>
    public Dictionary<string, DevicePin>? DevicePins { get; set; }
    /// <summary>Pre-pin Static looks of a preset; migration input only.</summary>
    public Dictionary<string, StaticDeviceLook>? StaticDeviceLooks { get; set; }
    /// <summary>Per-device brightness / hue / saturation captured at save time,
    /// same null-means-untouched contract as the fields above.</summary>
    public Dictionary<string, LightingDevicePreference>? DevicePrefs { get; set; }
    /// <summary>Apps that auto-activate this preset when they take focus. Null
    /// on a preset saved before per-app activation existed; an app appears
    /// under at most one preset (the route unbinds it elsewhere on assign).</summary>
    public List<PresetAppBinding>? Apps { get; set; }
    /// <summary>3D view captured at save time; null on a preset saved before it existed, which activate leaves untouched.</summary>
    public SceneView? SceneView { get; set; }

    IReadOnlyList<PresetAppBinding>? IAppBoundPreset.Apps => Apps;
}

/// <summary>One app bound to a <see cref="LayoutPreset"/>. <see cref="ProcessName"/>
/// is the match key against the focused window's process name, resolved once at
/// bind time (a Start-menu pick carries a display name, the focus signal carries
/// a process name). Empty when it could not be resolved - the switcher then
/// falls back to comparing normalized display names.</summary>
public sealed class PresetAppBinding
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Shortcut target id from <c>GET /shortcuts</c>, or
    /// <c>proc:&lt;name&gt;</c> for an app picked off the running list.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ProcessName { get; set; } = "";
}

/// <summary>Lighting selection a preset restores, captured whenever the active
/// preset is set and a mode starts.</summary>
public sealed class LightingPresetLook
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary><see cref="LightingSettings.Sync"/> at capture time: an animate
    /// effect key, or "static" / "screen" / "media" / "music" / "none".</summary>
    public string Sync { get; set; } = "";
    public string AnimateEffect { get; set; } = "";
    public string StaticEffect { get; set; } = "";
    /// <summary>Exact flat color of the global Static look, "#rrggbb"; null when it is <see cref="StaticEffect"/>.</summary>
    public string? StaticColor { get; set; }
    /// <summary>Resolved look for <see cref="AnimateEffect"/>, stored dense.
    /// <see cref="AnimateSettings.States"/> is keyed by effect and shared by every
    /// preset, so a reference would collide between two presets on one effect.</summary>
    public AnimateEffectState? AnimateState { get; set; }
    public AnimateEffectState? StaticState { get; set; }
    /// <summary>Selected template slot, or -1 when the effect has no slots.</summary>
    public int AnimateSlot { get; set; } = -1;
    /// <summary>Whether <see cref="AnimateEffect"/> runs as simple mode does, every device showing the whole pattern.</summary>
    public bool AnimateSimple { get; set; }
    public int StaticSlot { get; set; } = -1;
    /// <summary>Master brightness cap, 0..1. Null on a look captured before this
    /// was part of a preset - activate then leaves the live level alone rather
    /// than defaulting to 0 and blacking every device out.</summary>
    public float? GlobalBrightness { get; set; }
    /// <summary>Music-reactive capture toggle. Null on a look captured before it
    /// was part of a preset - activate then leaves the live setting alone.</summary>
    public bool? MusicReactive { get; set; }
    /// <summary>Media-mode clip. Without it two Media presets restore whichever
    /// clip was selected last, globally.</summary>
    public string LastMediaId { get; set; } = "";
    /// <summary>Mirror-mode post-process. Null on a look captured before this was
    /// part of a preset - activate then leaves the live filter alone.</summary>
    public PostProcessSettings? ScreenEffect { get; set; }
    /// <summary>Media-mode post-process, tracked separately from
    /// <see cref="ScreenEffect"/> the same way the live settings are.</summary>
    public PostProcessSettings? MediaEffect { get; set; }
}

public sealed class KeebSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "rotaryApps", "rotarySensitivity");

    public string RotaryLeft { get; set; } = InstallDefaults.Keeb.RotaryLeft;
    public string RotaryRight { get; set; } = InstallDefaults.Keeb.RotaryRight;

    public KeebGameMode GameMode { get; set; } = new();
    public KeebFirmwareLighting FirmwareLighting { get; set; } = new();
    // Keyed by the GLOBAL firmware macro slot (profile*16 + panel index).
    public Dictionary<int, KeebMacroDocument> Macros { get; set; } = new();

    // Per-cell key remaps, applied over the pristine layer tables below.
    public List<KeebKeyOverride> KeyOverrides { get; set; } = new();
    // Factory 0xF2 tables captured from the device before Nexus's first write,
    // keyed "<layout>|<profile>|<layer>", value = hex of the 520-byte page
    // buffer. The base for every layer write and the reset-to-default source.
    public Dictionary<string, string> PristineLayers { get; set; } = new();
}

public sealed class KeebKeyOverride
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Profile { get; set; }
    public int Layer { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public string Mode { get; set; } = "";
    public string Function { get; set; } = "";
    public int? Input { get; set; }
}

public sealed class KeebGameMode
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool AltF4 { get; set; }
    public bool AltTab { get; set; }
    public bool ShiftTab { get; set; }
    public bool WindowsKey { get; set; }
}

public sealed class KeebFirmwareLighting
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string AnimationMode { get; set; } = InstallDefaults.Keeb.FirmwareLighting.AnimationMode;
    public string Speed { get; set; } = InstallDefaults.Keeb.FirmwareLighting.Speed;
    public string Direction { get; set; } = InstallDefaults.Keeb.FirmwareLighting.Direction;
    public int Brightness { get; set; } = InstallDefaults.Keeb.FirmwareLighting.Brightness;
    public bool KeyReactive { get; set; } = InstallDefaults.Keeb.FirmwareLighting.KeyReactive;
    public bool KeyReactiveMask { get; set; } = InstallDefaults.Keeb.FirmwareLighting.KeyReactiveMask;
    public string KeyReactiveMode { get; set; } = InstallDefaults.Keeb.FirmwareLighting.KeyReactiveMode;
    public RgbaColor KeyReactiveColor { get; set; } = new();
}

public sealed class KeebMacroDocument
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Index { get; set; }
    public List<KeebMacroKey> Keys { get; set; } = new();
}

public sealed class KeebMacroKey
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Key { get; set; } = "";
    public int Duration { get; set; }
    public string Type { get; set; } = "KeyDown";
}

public sealed class CoolingSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "guardCurveLimitC", "miniHubLayout");

    internal CoolingSettings ShallowClone()
    {
        var copy = (CoolingSettings)MemberwiseClone();
        copy.ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData);
        return copy;
    }

    public double GlobalSpeedModifier { get; set; } = InstallDefaults.Cooling.GlobalSpeedModifier;
    public List<CurveDocument> Curves { get; set; } = new();
    /// <summary>True once first-run preset seeding has run. Distinguishes a
    /// fresh install (seed Silent/Balanced/Turbo/Max) from a profile the user has
    /// since emptied (leave it empty - do not resurrect the presets).</summary>
    public bool CurvesSeeded { get; set; }
    /// <summary>User-defined fan names keyed by channel id, by the device id of a group header, or by the cooling page's synthetic block id for the board's own headers. Only valid while the hardware mapping is unchanged.</summary>
    public Dictionary<string, string> FanNames { get; set; } = new();
    /// <summary>User-made fan groups, in display order. Capped by the route layer; the per-device hub groups are not listed here and cannot be dissolved.</summary>
    public List<DeviceGroup> FanGroups { get; set; } = new();
    public Dictionary<string, Nexus.Service.Models.Cooling.FanCalibration> FanCalibrations { get; set; } = new();
    /// <summary>Manually-set fan duty percentages keyed by channel ID. Persisted so they survive restarts and profile switches.</summary>
    public Dictionary<string, int> ManualSpeeds { get; set; } = new();
    /// <summary>Per-channel duty offset in points, added to whatever a curve computes for that channel and clamped at the write. Absent entry means 0.</summary>
    public Dictionary<string, int> FanOffsets { get; set; } = new();
    /// <summary>Per-channel pin override keyed by channel ID. A pinned channel is exempt from Silent/Balanced/Turbo/Max/Off/Custom preset applies. An absent entry defaults to pinned for pumps and GPU fans, unpinned otherwise; see <see cref="Nexus.Service.Cooling.FanProfiles.IsPinned"/>.</summary>
    public Dictionary<string, bool> FanPinOverrides { get; set; } = new();
    /// <summary>Pre-rename name of <see cref="FanPinOverrides"/>. Read only so an older settings file or profile still loads; <see cref="Nexus.Service.Lighting.PinMigration"/> folds it into the new field and clears it.</summary>
    public Dictionary<string, bool>? FanLockOverrides { get; set; }
    /// <summary>Channel ids Nexus stops driving entirely, so the motherboard or a vendor app owns them. Distinct from an unassigned channel, which is merely idle: this survives preset applies. Mirrors <see cref="DevicesSettings.UncontrolledLightingDevices"/>; see <see cref="Nexus.Service.Cooling.FanControlledState"/>.</summary>
    public List<string> UncontrolledFanChannels { get; set; } = new();
    /// <summary>Where a hub with a shared control mode goes when Nexus stops driving it, keyed by device id: "firmware" (the cooler's onboard curve) or "motherboard" (PWM pass-through). An absent entry means firmware wherever the hub has one, so a stock install and a cooling reset both land there; only an explicit Hardware-control pick writes an entry. See <see cref="Nexus.Service.Cooling.QSeriesCoolerCoolingProvider"/>.</summary>
    public Dictionary<string, string> HubControlModes { get; set; } = new();
    /// <summary>User-assigned display/monitoring-grouping role keyed by raw channel ID: one of <see cref="Nexus.Service.Models.Cooling.FanRoleKind.Cpu"/> / <see cref="Nexus.Service.Models.Cooling.FanRoleKind.Gpu"/>. An absent entry means <see cref="Nexus.Service.Models.Cooling.FanRoleKind.None"/>. Metadata only - does not affect fan control, pinning, or preset logic.</summary>
    public Dictionary<string, string> FanRoles { get; set; } = new();
    /// <summary>Active cooling preset: "off" | "silent" | "balanced" | "turbo" | "max" | "custom".</summary>
    public string ActivePreset { get; set; } = InstallDefaults.Cooling.ActivePreset;
    /// <summary>Last-known custom mapping of fan channel id -> curve id. Empty entries mean the fan was on BIOS Control. Used to restore custom assignments when leaving Silent/Balanced/Performance/Off.</summary>
    public Dictionary<string, string> CustomFanCurveAssignments { get; set; } = new();
    /// <summary>Snapshot of <see cref="ManualSpeeds"/> taken when leaving the Custom preset, keyed by channel id. Restored (and re-driven) when Custom is re-applied - the manual-fan counterpart of <see cref="CustomFanCurveAssignments"/>, and the only copy that survives the Off preset, which clears the live entries.</summary>
    public Dictionary<string, int> CustomManualSpeeds { get; set; } = new();
    /// <summary>User-saved cooling configurations, selectable from the Cooling page's preset dropdown. Distinct from <see cref="ActivePreset"/>, which is the built-in mode (off/silent/balanced/turbo/max/custom) the UI calls a mode.</summary>
    public List<CoolingPreset> Presets { get; set; } = new();
    /// <summary>Id of the <see cref="Presets"/> entry currently loaded, or null when none is.</summary>
    public string? ActivePresetId { get; set; }
    /// <summary>User-defined display order for fan channels in the Cooling view. Nullable so a partial POST /preferences that omits this field doesn't clobber the saved order.</summary>
    public List<string>? FanChannelOrder { get; set; }
    /// <summary>User-chosen sensor id for the CPU "temperature" reading shown across the Cooling page, Monitoring dashboard, and Cooling widget. Storage layer: null = auto (UI falls back to its default picker), non-null = pinned sensor id. The patch layer collapses an inbound empty string to null on write so the persisted JSON only ever holds null or a real id.</summary>
    public string? PreferredCpuTempSensorId { get; set; }
    /// <summary>User-chosen sensor id for the GPU "temperature" reading shown across the Cooling page, Monitoring dashboard, and Cooling widget. Same nullable semantics as <see cref="PreferredCpuTempSensorId"/>.</summary>
    public string? PreferredGpuTempSensorId { get; set; }
    /// <summary>User-chosen "primary" GPU (by model name) used wherever a single GPU's sensors are shown: the Monitoring widget, sensors/Detailed view, and the GPU temp display. Keyed by model name (not enumeration index) so the choice survives reboots / driver re-enumeration. Same nullable semantics as the temp prefs: null = auto (client defaults to the first discrete GPU), empty string on PATCH collapses to null.</summary>
    public string? PreferredGpuId { get; set; }
    /// <summary>CPU thermal guard master switch. On by default; a settings file without the key reads as on.</summary>
    public bool ThermalGuardEnabled { get; set; } = true;
    /// <summary>Whether the cooling page warns before saving a curve config that can stall a CPU fan. Advisory only: the lint route and auto-heal are unaffected. A missing key counts as on.</summary>
    public bool CurveLintWarnings { get; set; } = true;
    /// <summary>User-set CPU limit in C, null = automatic. Wins over the detected limit, whatever its source.</summary>
    public double? ThermalGuardLimitOverrideC { get; set; }
    /// <summary>The curves as they were before the last auto-heal, restored by undo. Null when there is nothing to undo.</summary>
    public List<CurveDocument>? HealSnapshot { get; set; }
    public long? HealedAtUtcMs { get; set; }
    /// <summary>Manual speeds the last heal dropped (channel id to duty), put back by undo.</summary>
    public Dictionary<string, int> HealDroppedManualSpeeds { get; set; } = new();
    public List<HealedChannelRecord> HealedChannels { get; set; } = new();
    /// <summary>The most recent guard trip, kept across restarts so diagnostics can report it for a day.</summary>
    public ThermalGuardTripRecord? LastThermalTrip { get; set; }
    /// <summary>Manual fan duties of GPU fans the thermal guard handed back to the driver, keyed by channel id, restored when the GPU cools. Persisted so a restart mid-handback does not lose them.</summary>
    public Dictionary<string, int> GpuManualBackup { get; set; } = new();

    /// <summary>Forget the auto-heal undo state: undo is valid only until the next edit of the curves.</summary>
    public void ClearHeal(string reason)
    {
        if (HealSnapshot is not null)
        {
            // The one place an undo snapshot is dropped by an edit: name the writer.
            Console.Error.WriteLine($"[thermal-guard] heal undo cleared ({reason})");
        }
        HealSnapshot = null;
        HealDroppedManualSpeeds = new Dictionary<string, int>();
        HealedAtUtcMs = null;
        HealedChannels = new List<HealedChannelRecord>();
    }
}

public sealed class HealedChannelRecord
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Hazard { get; set; } = "";
}

public sealed class ThermalGuardTripRecord
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public long AtUtcMs { get; set; }
    public double PeakC { get; set; }
    /// <summary>"limit" or "cooling-loss".</summary>
    public string Reason { get; set; } = "";
    public bool Escalated { get; set; }
    /// <summary>Null while the trip is still active.</summary>
    public long? EndedAtUtcMs { get; set; }
    /// <summary>Set when the user acknowledged the ended trip; Diagnostics stops reporting it. A new trip replaces the record.</summary>
    public long? AcknowledgedAtUtcMs { get; set; }
}

/// <summary>One user-saved cooling configuration. Holds fan-to-curve assignments rather than copies of the curves, so the curve library stays shared and editing a curve is visible to every preset that uses it.</summary>
public sealed class CoolingPreset
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Fan channel id -> curve id, in <see cref="CoolingSettings.CustomFanCurveAssignments"/> format. A fan absent from the map falls through to BIOS control on activate.</summary>
    public Dictionary<string, string> FanCurveAssignments { get; set; } = new();
    public Dictionary<string, int> ManualSpeeds { get; set; } = new();
    public Dictionary<string, int> FanOffsets { get; set; } = new();
    public double GlobalSpeedModifier { get; set; } = InstallDefaults.Cooling.GlobalSpeedModifier;
    /// <summary>Built-in mode active when the preset was saved, applied on activate. Same value space as <see cref="CoolingSettings.ActivePreset"/>.</summary>
    public string Mode { get; set; } = "custom";
}

public sealed class CurveDocument
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>"Flat", "Linear", "Graph", "Mixed", "Trigger", "Sync", "Auto"</summary>
    public string Type { get; set; } = "Flat";
    public CurveInputDocument Input { get; set; } = new();
    public List<CurveOutputDocument> Outputs { get; set; } = new();
    public FlatCurveData? Flat { get; set; }
    public LinearCurveData? Linear { get; set; }
    public GraphCurveData? Graph { get; set; }
    public MixedCurveData? Mixed { get; set; }
    public TriggerCurveData? Trigger { get; set; }
    public SyncCurveData? Sync { get; set; }
    public AutoCurveData? Auto { get; set; }
    /// <summary>One of "silent" | "balanced" | "turbo" | "max" when this curve is the shared preset curve; null for user-authored curves. Independent of Type: Max defaults to Flat, the rest to Graph, and any of them can be switched.</summary>
    public string? Preset { get; set; }
}

public sealed class MixedCurveData
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public double ResponseTime { get; set; } = 1.0;
    public List<string> CurveIds { get; set; } = new();
    public string Fn { get; set; } = "max";
}

/// <summary>
/// Two-state latch: hold the current speed until the temperature crosses a
/// threshold for <see cref="ResponseTime"/> seconds, then step to that side's
/// speed. Ported from FanControl's TriggerFanCurve so an imported curve behaves
/// the same here.
/// </summary>
public sealed class TriggerCurveData
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Debounce a threshold crossing must hold for, in seconds.</summary>
    public double ResponseTime { get; set; } = 1.0;
    public double IdleTemp { get; set; }
    public double LoadTemp { get; set; }
    public double IdleSpeed { get; set; }
    public double LoadSpeed { get; set; }
}

/// <summary>
/// Mirrors another fan channel's duty. <see cref="Proportional"/> scales by
/// <c>1 + Offset/100</c>; otherwise <see cref="Offset"/> is added in points.
/// </summary>
public sealed class SyncCurveData
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Fan channel whose applied duty this curve follows.</summary>
    public string SourceChannelId { get; set; } = "";
    public double Offset { get; set; }
    public bool Proportional { get; set; }
}

/// <summary>
/// Stepping controller that holds a target temperature: ramps linearly between
/// idle and load below the load latch, and steps by <see cref="Step"/> while
/// under load. Ported from FanControl's AutoFanCurve.
/// </summary>
public sealed class AutoCurveData
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Trend window and step debounce base, in seconds.</summary>
    public double ResponseTime { get; set; } = 5.0;
    public double IdleTemp { get; set; }
    public double LoadTemp { get; set; }
    public double MinSpeed { get; set; }
    public double MaxSpeed { get; set; }
    /// <summary>Duty points added per step up; a step down is half this.</summary>
    public double Step { get; set; } = 5.0;
    /// <summary>Degrees below <see cref="LoadTemp"/> still treated as "at load".</summary>
    public double Deadband { get; set; } = 2.0;
}

public sealed class CurveInputDocument
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Device { get; set; } = "";
}

public sealed class CurveOutputDocument
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
}

public sealed class FlatCurveData
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Speed { get; set; }
}

public sealed class LinearCurveData
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public double ResponseTime { get; set; } = 1.0;
    public double MinTemp { get; set; }
    public double MaxTemp { get; set; }
    public double MinSpeed { get; set; }
    public double MaxSpeed { get; set; }
}

public sealed class GraphCurveData
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public double ResponseTime { get; set; } = 1.0;
    public double SpeedModifier { get; set; } = 1.0;
    public List<GraphPoint> Points { get; set; } = new();
}

public sealed class GraphPoint
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public double Temp { get; set; }
    public double Speed { get; set; }
}

public sealed class Y70Settings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "overlayPosX", "overlayPosY", "overlayStats");

    /// <summary>"Landscape", "Portrait", "LandscapeFlipped", "PortraitFlipped"</summary>
    public string Orientation { get; set; } = InstallDefaults.Y70.Orientation;
    public int Brightness { get; set; } = InstallDefaults.Y70.Brightness;
    public bool ScreenOff { get; set; } = InstallDefaults.Y70.ScreenOff;
    /// <summary>When true, the effective orientation applied to hardware is
    /// always PortraitFlipped regardless of <see cref="Orientation"/>.</summary>
    public bool ForceOrientation { get; set; } = InstallDefaults.Y70.ForceOrientation;
    /// <summary>When true, nexus-overlay starts the panel kiosk's WebView2
    /// with DirectComposition disabled, in its own user-data folder. Works
    /// around an AMD driver fault that scrambles a full-screen DirectComposition
    /// window on a rotated display once focus or input changes.</summary>
    public bool CompatibilityRendering { get; set; } = InstallDefaults.Y70.CompatibilityRendering;
    /// <summary>When true, nexus-overlay moves the mouse cursor off the panel
    /// whenever it lands there and another monitor is attached, so neither a
    /// touch nor a mouse move can leave it on the panel.</summary>
    public bool KeepCursorOff { get; set; } = InstallDefaults.Y70.KeepCursorOff;
}

public sealed class QSeriesSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>"Portrait" or "PortraitFlipped" - the Q60/Q80 panel has no landscape mode.</summary>
    public string Orientation { get; set; } = Nexus.Service.Models.Displays.DisplayOrientations.Portrait;

    /// <summary>0-100, mapped to the 0-255 byte `settings put system screen_brightness` expects.</summary>
    public int Brightness { get; set; } = 100;

    public bool ScreenOff { get; set; }

    /// <summary>When true, the panel screen sleeps when Windows suspends (or
    /// shuts down) and wakes on resume.</summary>
    public bool SleepWithHost { get; set; } = true;

    /// <summary>When true, the panel screen sleeps while the desktop session is
    /// locked and wakes on unlock. Separate from <see cref="SleepWithHost"/>:
    /// the host stays up here, so this is about not lighting a room nobody is
    /// in, not about following the host's power state.</summary>
    public bool SleepWhenLocked { get; set; } = true;
}

/// <summary>Persisted shape of one Tryx overlay item; see
/// <see cref="Nexus.Service.Peripherals.Tryx.Panorama.TryxOverlaySensorItem"/> for the
/// runtime equivalent.</summary>
public sealed class TryxOverlaySensorItemSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string SensorId { get; set; } = "";
    public string Device { get; set; } = "";
    public string Label { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
}

public sealed class TryxSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public List<TryxOverlaySensorItemSettings> OverlayItems { get; set; } = new();
    public string OverlayColor { get; set; } = "#ffffff";
    /// <summary>"left", "center", or "right".</summary>
    public string OverlayAlign { get; set; } = "left";
    public string? OverlayFilter { get; set; }
    public int OverlayOpacity { get; set; } = 100;
    public string OverlayFont { get; set; } = "roboto-regular";
    public int OverlaySize { get; set; } = 100;
    /// <summary>Web-only UX state; the service never reads this for rendering.</summary>
    public bool OverlayDocked { get; set; }
    /// <summary>Last-selected preset id or custom filename, re-applied on connect.</summary>
    public string CurrentMedia { get; set; } = "";
    public bool CurrentMediaIsCustom { get; set; }
    /// <summary>The built-in preset and the custom clip most recently on screen, whichever path put them there; the Deck source key returns to them.</summary>
    public string LastPresetMedia { get; set; } = "";
    public string LastCustomMedia { get; set; } = "";
    public int Brightness { get; set; } = 100;
    /// <summary>Clockwise degrees (0, 90, 180, 270) the overlay layout and new uploads are turned for a screen mounted rotated.</summary>
    public int ScreenRotation { get; set; }
    /// <summary>Cloud material ids installed on the panel; drives the catalog's installed
    /// badge (the panel's media-list push reports only built-in presets, not downloads).</summary>
    public List<int> InstalledCloudIds { get; set; } = new();
    /// <summary>Custom-upload slideshow (see
    /// <see cref="Nexus.Service.Peripherals.Tryx.Panorama.TryxSlideshowConfig"/>).</summary>
    public bool SlideshowEnabled { get; set; }
    public int SlideshowIntervalSec { get; set; } = Nexus.Service.Peripherals.Tryx.Panorama.TryxSlideshowConfig.DefaultIntervalSec;
    public bool SlideshowShuffle { get; set; }
    public bool SlideshowFinishVideos { get; set; } = true;
    /// <summary>Turn the Panorama screen off while the PC is locked and restore its prior state on unlock.</summary>
    public bool SleepWhenLocked { get; set; } = true;
    /// <summary>Full-screen play mode the panel runs itself (single, loop or shuffle).</summary>
    public string PlayMode { get; set; } = "single";
    /// <summary>Screen Splitting (two side-by-side areas); see <see cref="TryxSplitSettings"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TryxSplitSettings Split { get; set; } = new();

    /// <summary>The persisted form of <see cref="Split"/>: absent from the file until split has been used,
    /// so an install that never touches it keeps a file byte-identical to before. A loaded block is
    /// cleaned on the way in, so damaged or old-shape files never reach the hub.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("split")]
    public TryxSplitSettings? SplitStored
    {
        get => Split?.IsUntouched == false ? Split : null;
        set => Split = Nexus.Service.Peripherals.Tryx.Panorama.TryxPanoramaHub.NormalizeSplit(value);
    }
}

/// <summary>Persisted Screen Splitting state. <see cref="Enabled"/> is the Full Screen / Split switch;
/// the area clips are 1:1 panel file names and stay stored while the switch is off.</summary>
public sealed class TryxSplitSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    // A damaged file can carry an explicit null for any of these; the setters keep them usable.
    private string _leftMedia = "";
    private string _rightMedia = "";
    private TryxSplitAreaSettings _left = new();
    private TryxSplitAreaSettings _right = new();
    private Dictionary<string, string> _mediaAreas = new();

    public bool Enabled { get; set; }
    public string LeftMedia { get => _leftMedia; set => _leftMedia = value ?? ""; }
    public string RightMedia { get => _rightMedia; set => _rightMedia = value ?? ""; }
    public TryxSplitAreaSettings Left { get => _left; set => _left = value ?? new(); }
    public TryxSplitAreaSettings Right { get => _right; set => _right = value ?? new(); }
    /// <summary>1:1 clip name to the area ("left" or "right") whose gallery section holds it; a clip not listed belongs to both.</summary>
    public Dictionary<string, string> MediaAreas { get => _mediaAreas; set => _mediaAreas = value ?? new(); }

    /// <summary>True while every field still holds its default.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUntouched
        => !Enabled && LeftMedia.Length == 0 && RightMedia.Length == 0 && MediaAreas.Count == 0
           && Left.IsUntouched && Right.IsUntouched;
}

/// <summary>One split area's overlay, stored like the full-screen one (same items, color, font, size,
/// align and docked flag).</summary>
public sealed class TryxSplitOverlaySettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    private List<TryxOverlaySensorItemSettings> _items = new();
    private string _color = "#ffffff";
    private string _align = "left";
    private string _font = "roboto-regular";

    public List<TryxOverlaySensorItemSettings> Items { get => _items; set => _items = value ?? new(); }
    public string Color { get => _color; set => _color = value ?? "#ffffff"; }
    /// <summary>Left, center or right.</summary>
    public string Align { get => _align; set => _align = value ?? "left"; }
    public string Font { get => _font; set => _font = value ?? "roboto-regular"; }
    public int Size { get; set; } = 100;
    public bool Docked { get; set; }

    /// <summary>True while every field still holds its default.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUntouched
        => Items.Count == 0 && Color == "#ffffff" && Align == "left" && Font == "roboto-regular" && Size == 100 && !Docked;
}

/// <summary>One split area: its overlay, the badges and the clip cycle.</summary>
public sealed class TryxSplitAreaSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    private TryxSplitOverlaySettings _overlay = new();
    private string _badgeSize = "normal";

    public TryxSplitOverlaySettings Overlay { get => _overlay; set => _overlay = value ?? new(); }
    // Early test builds stored a fixed sensor menu (catalog ids, white or black text) directly on the area.
    // Read once from an old file and folded into Overlay on load; never written back.
    public List<string>? Sensors { get; set; }
    public string? Color { get; set; }
    public string? Align { get; set; }
    public string? Font { get; set; }
    public bool CpuBadge { get; set; }
    public bool GpuBadge { get; set; }
    /// <summary>"normal" or "large".</summary>
    public string BadgeSize { get => _badgeSize; set => _badgeSize = value ?? "normal"; }
    /// <summary>Host-side clip cycle for this area while split is on; same knobs as the full-screen slideshow.</summary>
    public bool SlideshowEnabled { get; set; }
    public int SlideshowIntervalSec { get; set; } = Nexus.Service.Peripherals.Tryx.Panorama.TryxSlideshowConfig.DefaultIntervalSec;
    public bool SlideshowShuffle { get; set; }
    public bool SlideshowFinishVideos { get; set; } = true;

    /// <summary>True while every field still holds its default.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUntouched
        => Overlay.IsUntouched && Sensors is null && Color is null && Align is null && Font is null
           && !CpuBadge && !GpuBadge && BadgeSize == "normal"
           && !SlideshowEnabled && SlideshowIntervalSec == Nexus.Service.Peripherals.Tryx.Panorama.TryxSlideshowConfig.DefaultIntervalSec
           && !SlideshowShuffle && SlideshowFinishVideos;
}

/// <summary>One NZXT Kraken channel's firmware animation. <see cref="Colors"/> holds
/// "#rrggbb" entries in the order the animation reads them.</summary>
public sealed class KrakenFirmwareLighting
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Effect { get; set; } = "fixed";
    /// <summary>0 slowest to 4 fastest, matching the cooler's five animation speeds.</summary>
    public int Speed { get; set; } = 2;
    public bool Forward { get; set; } = true;
    public List<string> Colors { get; set; } = new();
}

/// <summary>The firmware animation last written to the Galahad II LCD pump ring. An empty <see cref="Effect"/> means none was set from the device page.</summary>
public sealed class Galahad2LcdRingEffectSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Effect { get; set; } = "";
    public int Speed { get; set; } = Nexus.Service.Lighting.Galahad2LcdRingEffects.DefaultSpeed;
    public int Brightness { get; set; } = Nexus.Service.Lighting.Galahad2LcdRingEffects.MaxLevel;
    public List<string> Colors { get; set; } = new();
}

public sealed class DevicesSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized()
    {
        Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "ledMapOverrides", "ledMapAspectRatios", "ledChains", "flexThermalAlert", "glacialLcdPaceScalePercent", "scheduleUnfollowed", "smartHubFirmwareControl", "undrivenLightingDevices");
        OpenRgbMouseDpiStages ??= new();
        foreach (var key in new List<string>(OpenRgbMouseDpiStages.Keys))
        {
            var list = OpenRgbMouseDpiStages[key];
            list?.RemoveAll(e => e is null || !Nexus.Service.Lighting.Rgb.DpiStage.TryParseColor(e.Color, out _, out _, out _));
            if (list is null || list.Count == 0)
            {
                OpenRgbMouseDpiStages.Remove(key);
            }
        }
    }

    /// <summary>
    /// Hidden, no UI. Pacing of the Glacial LCD picture upload as a percent of the gaps copied
    /// from the vendor app's capture. 0 or less means unset, which is the default, so files store
    /// 0 and a later change of the default reaches every install; see
    /// <see cref="ResolveGlacialLcdUploadPace"/>.
    /// </summary>
    public int GlacialLcdUploadPacePercent { get; set; }

    public const int DefaultGlacialLcdUploadPacePercent = 4;

    /// <summary>
    /// Hidden. Off, the Glacial LCD keeps only its native modes: nothing streams or uploads to it,
    /// no panel record is kept for it, and the Nexus panel mode is unavailable. Read at start.
    /// </summary>
    public bool GlacialLcdNexusPanel { get; set; }

    /// <summary>The pace to use for a stored value: unset (0 or less) is the default, and the top is capped.</summary>
    public static int ResolveGlacialLcdUploadPace(int stored) =>
        stored <= 0 ? DefaultGlacialLcdUploadPacePercent : Math.Min(stored, 1000);

    public List<string> DisabledLightingDevices { get; set; } = new();
    /// <summary>Device ids (the owning device, for example the Galleon 100 SD keyboard) whose colors are saved to the hardware rather than streamed live. Absent is off, so the default streams as before and no migration is needed.</summary>
    public List<string> SaveToDeviceLightingDevices { get; set; } = new();
    /// <summary>Onboard lighting state Nexus keeps per Galleon 100 SD serial while saved colors are on: the raw backup taken before the first write and the layers Nexus owns. Replaced whole on every change, never mutated in place.</summary>
    public Dictionary<string, GalleonOnboardRecord> GalleonOnboard { get; set; } = new();
    /// <summary>Per-card sampling mode by card id ("nearest", "rows" or "columns"); only non-default entries are stored, a card absent here reads the plain spot ("led").</summary>
    public Dictionary<string, string> SamplingModes { get; set; } = new();
    /// <summary>Per-card color sampling by card id ("vivid" or "ignore-black"); only non-default entries are stored, a card absent here combines pixels with the plain mean ("standard"). Independent of <see cref="SamplingModes"/>.</summary>
    public Dictionary<string, string> ColorSamplingModes { get; set; } = new();
    /// <summary>Pre-modes list of area-sampled card ids. Read only so an older file or profile still loads; <see cref="Nexus.Service.Lighting.PinMigration"/> moves each to "nearest" and clears it.</summary>
    public List<string>? AreaSamplingDevices { get; set; }
    /// <summary>Stable display ids the user turned brightness control off for. Nexus issues no DDC/CI transaction to a listed display - not even the capability probe - which is the escape hatch for a monitor whose firmware hangs on DDC. NOT profile-scoped: a panel's tolerance for DDC is a property of the hardware, not of a lighting/cooling persona.</summary>
    public List<string> DdcDisabledDisplays { get; set; } = new();
    /// <summary>Brightness-schedule follow opt-ins by device key (the Y70, the Corsair LCD, a display id). A device follows only once its key is listed here, so the default is off. Hardware-tied like <see cref="DdcDisabledDisplays"/>, so not profile-scoped.</summary>
    public List<string> ScheduleFollowing { get; set; } = new();
    /// <summary>The user's own slider value, percent, per schedule key: a display id, or a device key such as "nzxt-kraken-lcd". The hardware keeps only the scaled level, so the ceiling the schedule scales is remembered here; the schedule never overwrites it.</summary>
    public Dictionary<string, int> DisplaySliderBrightness { get; set; } = new();
    /// <summary>Ids Nexus stops pushing frames to entirely, so firmware/vendor lighting can take over. Distinct from <see cref="DisabledLightingDevices"/>, which still streams black.</summary>
    public List<string> UncontrolledLightingDevices { get; set; } = new();
    /// <summary>Stable ids of Logitech G560 speakers whose stored mode Nexus set to Off at OS shutdown. The Off stays in the speaker's flash, so it is undone (<see cref="Nexus.Service.Lighting.Rgb.RgbBridge"/>) when Nexus stops driving the device, and a listed device is not written again at the next shutdown. Hardware state, so not profile-scoped.</summary>
    public List<string> OffSavedLightingDevices { get; set; } = new();
    /// <summary>Touch panel display identities ("family:EDID fragment") whose touch digitizer has been seen on this PC; only these can report touch "missing". Never cleared on detach, sleep or restart. Hardware state, so not profile-scoped.</summary>
    public List<string> TouchDigitizerSeenDisplays { get; set; } = new();
    /// <summary>Handler ids the user explicitly opted out of (Nexus Control off). Overrides the brand default; a Hyte/iBUYPOWER handler absent here stays on.</summary>
    public List<string> NexusControlDisabled { get; set; } = new();
    /// <summary>Handler ids the user explicitly opted into (Nexus Control on). Overrides the brand default; a handler that defaults off stays off while absent here.</summary>
    public List<string> NexusControlEnabled { get; set; } = new();
    /// <summary>Conflict apps a stable build put on the whitelist because every device they compete for is locked to beta builds (<see cref="Nexus.Service.Conflicts.ConflictWhitelistMigration.ReconcileBetaLock"/>); an unlocked build takes them off again.</summary>
    public List<string> BetaLockWhitelisted { get; set; } = new();
    /// <summary>Set by <see cref="Nexus.Service.Devices.LianLiStableMigration"/> on an install whose Lian Li devices it kept off; the dashboard then offers them once, until one is turned on.</summary>
    public bool LianLiAvailableNotice { get; set; }
    public Dictionary<string, LightingDevicePreference> LightingDevicePrefs { get; set; } = new();
    /// <summary>
    /// Firmware animation last written to each NZXT Kraken RGB channel, keyed by zone id.
    /// The cooler keeps playing it whenever Nexus is not driving that zone, but offers no
    /// way to read it back, so the last write is remembered here to seed the settings UI.
    /// </summary>
    public Dictionary<string, KrakenFirmwareLighting> KrakenFirmwareLighting { get; set; } = new();
    /// <summary>Put the NZXT Kraken LCD dark while the PC is locked and restore its backlight on unlock. The service drives one Kraken, so this is not keyed per device.</summary>
    public bool KrakenLcdSleepWhenLocked { get; set; } = true;
    /// <summary>Service-internal: the Kraken backlight to return to after a lock darkened it. Set while dark, cleared once restored; never the user's brightness.</summary>
    public int? KrakenLcdLockRestore { get; set; }
    /// <summary>
    /// User-defined zone partition per partitionable device, keyed by device id
    /// (keeb hub id, OpenRGB stable id). Absent key = the provider's default
    /// partition (today's cards). Slices are segment-local and must satisfy the
    /// index-stability rules in <see cref="Nexus.Service.Lighting.Zones.ZonePartitionValidator"/>.
    /// </summary>
    public Dictionary<string, List<ZoneDef>> ZonePartitions { get; set; } = new();

    /// <summary>
    /// Ordered product chain wired to one ARGB port, keyed "{deviceId}:seg{index}".
    /// Values are built-in catalog keys in wire order, so a chain of three QX
    /// fans is three entries. The chain OWNS the port's LED count (it is the sum
    /// of the products' counts) and the port's partition (one zone per entry),
    /// which is what makes a multi-zone partition safe on a resizable segment:
    /// the count can no longer drift out from under the slices.
    /// </summary>
    public Dictionary<string, List<ChainEntry>> PortChains { get; set; } = new();

    /// <summary>
    /// Cap on frame pushes per second, keyed by lighting card id; an absent key means no cap.
    /// Values come from <see cref="Nexus.Service.Lighting.DeviceRateCap.AllowedHz"/>. Replaced
    /// wholesale on write, never mutated, because RgbBridge reads it lock-free. Deliberately
    /// outside LightingDevicePrefs so layout presets never capture or overwrite it.
    /// </summary>
    public Dictionary<string, int> LightingMaxRates { get; set; } = new();

    /// <summary>
    /// GPU zones on the attached Strimer harness: 6 for the triple 8-pin (the default) or 4
    /// for the dual. The controller reports nothing that distinguishes them, so this is the
    /// user's choice; a wrong value stretches the LED map over a strip that is not there.
    /// </summary>
    public int StrimerGpuZones { get; set; } = Nexus.Service.Peripherals.Strimer.StrimerProtocol.GpuZoneCount;
    /// <summary>
    /// Per-LED user overrides keyed by device id, each local to a hardware
    /// segment so they survive any re-partition.
    /// </summary>
    public Dictionary<string, List<SegmentLedOverride>> DeviceLedOverrides { get; set; } = new();
    /// <summary>Editor canvas aspect ratio per device id.</summary>
    public Dictionary<string, float> DeviceAspectRatios { get; set; } = new();
    public List<MotherboardLedChannel> MotherboardLeds { get; set; } = new();
    /// <summary>
    /// User-configured LED count per motherboard ARGB zone, keyed by split device id
    /// ("openrgb-N-Z"). Applied via OpenRGB's RESIZEZONE opcode every time the device
    /// list refreshes so the choice survives subprocess bounces and service restarts.
    /// </summary>
    public Dictionary<string, int> ZoneLedCounts { get; set; } = new();
    public CnvsSettings Cnvs { get; set; } = new();
    public LianLiSettings LianLi { get; set; } = new();
    public LianLiWirelessSettings LianLiWireless { get; set; } = new();
    public LianLiLightingSettings LianLiLighting { get; set; } = new();
    /// <summary>Uni hubs past the first, keyed by hub id; the first hub keeps <see cref="LianLi"/> and <see cref="LianLiLighting"/>.</summary>
    public Dictionary<string, LianLiHubSettings> LianLiExtraHubs { get; set; } = new();
    /// <summary>The key of the hub pinned to each slot, first slot first: its USB serial, or its device path when it reports none.</summary>
    public List<string> LianLiHubKeys { get; set; } = new();
    public TlLightingSettings TlLighting { get; set; } = new();
    /// <summary>Uni Fan TL LCD screens by screen key (L-Connect's serial, else port and fan); same content model as the SL wireless screens.</summary>
    public Dictionary<string, LianLiWirelessScreenSettings> TlLcdScreens { get; set; } = new();
    /// <summary>TL / SL-INF LCD Flex fans' lighting by receiver MAC hex (uppercase).</summary>
    public Dictionary<string, LianLiFlexUnitSettings> FlexUnits { get; set; } = new();
    /// <summary>TL / SL-INF LCD Flex screens by screen serial; same content model as the SL wireless screens.</summary>
    public Dictionary<string, LianLiWirelessScreenSettings> FlexLcdScreens { get; set; } = new();
    /// <summary>The Quick/Sync group switch of the Flex fans, mirrored for the UI.</summary>
    public bool FlexSyncEnabled { get; set; }
    public StrimerLightingSettings StrimerLighting { get; set; } = new();
    public Galahad2LightingSettings Galahad2Lighting { get; set; } = new();
    public MsiMysticLightLightingSettings MsiMysticLightLighting { get; set; } = new();
    public Galahad2LcdRingEffectSettings Galahad2LcdRingEffect { get; set; } = new();
    /// <summary>What the ROG Crosshair X870E Glacial LCD shows. Service-side so it survives a restart; only what differs from the panel's own state is sent, and a monitor the user chose is resumed on connect.</summary>
    public GlacialLcdSettings GlacialLcd { get; set; } = new();
    /// <summary>What the DeepCool Mystique screen shows. Service-side so it survives a restart and is re-applied on connect.</summary>
    public DeepCoolMystiqueSettings DeepCoolMystique { get; set; } = new();
    /// <summary>What the ROG Ryujin III Extreme's screen is set to. The device cannot be read back, so this is what Nexus last sent, not a reading.</summary>
    public RyujinDisplaySettings RyujinDisplay { get; set; } = new();
    public AsiahorseUmbraSettings AsiahorseUmbra { get; set; } = new();
    public HydroShift2LightingSettings HydroShift2Lighting { get; set; } = new();
    public HydroShift2CurveSettings HydroShift2Curve { get; set; } = new();
    public CorsairSettings Corsair { get; set; } = new();
    public NollieSettings Nollie { get; set; } = new();
    /// <summary>
    /// Per-hub channel composition (mirror ports / combine rings), keyed by hub
    /// id ("lianli", "smarthub:{serial}"). Absent key = the hub's default
    /// composition. Orthogonal to <see cref="ZonePartitions"/>: composition sets
    /// the device set and each device's default partition; the user still
    /// re-zones on top.
    /// </summary>
    public Dictionary<string, HubCompositionSettings> LightingComposition { get; set; } = new();
    /// <summary>
    /// Community / file mapping applied per device, keyed by lighting-device
    /// id. The full artifact is embedded so applied mappings keep working
    /// with the registry unreachable or gone. User deltas
    /// (<see cref="DeviceLedOverrides"/>, <see cref="LedGroups"/>) layer on top.
    /// </summary>
    public Dictionary<string, Lighting.Mappings.AppliedMappingRef> AppliedMappings { get; set; } = new();
    /// <summary>
    /// Named LED groups per lighting-device id. Presence of a key means the
    /// user edited groups for that device (an empty list = explicitly
    /// cleared); absent = fall back to the applied mapping's groups.
    /// </summary>
    public Dictionary<string, List<Lighting.Mappings.MappingGroup>> LedGroups { get; set; } = new();
    /// <summary>Device ids where the user undid an auto-applied mapping; suppresses future auto-apply for that device.</summary>
    public List<string> MappingAutoApplyDeclined { get; set; } = new();
    /// <summary>Lighting-device ids ever seen on this install. A device not in this list is "new" and eligible for community-mapping auto-match.</summary>
    public List<string> MappingKnownDevices { get; set; } = new();
    /// <summary>
    /// OpenRGB devices excluded from the bundled daemon's detection because the
    /// user turned Nexus Control off for every card they emit. Keyed by the
    /// device's OpenRGB stable id; the value snapshots identity at exclusion
    /// time so the card keeps rendering (and the exclusion can be lifted) while
    /// the hardware is deliberately no longer detected. DetectorName feeds the
    /// detector denylist + placeholder_only list in the daemon's OpenRGB.json;
    /// DeviceName is what the card shows.
    /// </summary>
    public Dictionary<string, OpenRgbDetectorExclusion> OpenRgbDetectorExclusions { get; set; } = new();

    /// <summary>"{device name}#{same-name ordinal}" -> the "openrgb-N" id a serial- and location-less OpenRGB device first had, kept for good so its settings stay put when the list reorders.</summary>
    public Dictionary<string, string> OpenRgbPinnedIds { get; set; } = new();

    /// <summary>Bus-less Linux i2c ids whose saved keys moved to them; outside <see cref="SmbusSharedIds"/> these devices drop the /dev/i2c bus number.</summary>
    public Dictionary<string, SmbusMovedId> SmbusBuslessIds { get; set; } = new();

    /// <summary>Bus-less Linux i2c ids ever seen on two devices, or saved under two bus numbers; these keep the bus-numbered id for good.</summary>
    public List<string> SmbusSharedIds { get; set; } = new();

    /// <summary>Detector names from <see cref="Nexus.Service.Lighting.Rgb.OpenRgbGamepadDefaults"/> the user turned on; every other one stays disabled.</summary>
    public List<string> OpenRgbGamepadDetectorsAllowed { get; set; } = new();

    /// <summary>Devices OpenRGB cannot auto-detect and only finds through a user registration in its own config; written into the daemon's OpenRGB.json at launch.</summary>
    public OpenRgbManualDevices OpenRgbManualDevices { get; set; } = new();

    /// <summary>OpenRGB stable ids of MS-7E56 boards already settled for the JAF-removal migration (stops per-refresh scanning on new-layout installs too).</summary>
    public List<string> Msi761JafRemovedMigrated { get; set; } = new();

    /// <summary>OpenRGB stable ids of MS-7E56 boards that actually upgraded from the old layout, used so older saved profiles without a trailing zone key still remap once on load.</summary>
    public List<string> Msi761JafRemovedRemapped { get; set; } = new();

    /// <summary>
    /// User DPI stages per OpenRGB device stable id, for mice that refuse the stage properties so the stages live here.
    /// Absence of a key means the daemon-reported default stages apply.
    /// </summary>
    public Dictionary<string, List<MouseDpiStageEntry>> OpenRgbMouseDpiStages { get; set; } = new();
}

/// <summary>One stored DPI stage: the DPI and the <c>#rrggbb</c> color of the DPI indicator dots.</summary>
public sealed class MouseDpiStageEntry
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Dpi { get; set; }
    public string Color { get; set; } = "#00ffff";
}

/// <summary>
/// Registrations the bundled daemon needs because the hardware advertises
/// nothing a detector can match on: a QMK-OpenRGB board answers only on the
/// vid/pid the user flashed, and an E1.31 device is a bare IP. OpenRGB's own
/// GUI stores the same two lists, so <see cref="Nexus.Service.Lighting.Rgb.OpenRgbConfigImport"/>
/// can adopt a user's existing config wholesale.
/// </summary>
public sealed class OpenRgbManualDevices
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public List<QmkOpenRgbDeviceEntry> Qmk { get; set; } = new();
    public List<E131DeviceEntry> E131 { get; set; } = new();
}

/// <summary>One QMK-OpenRGB keyboard. Ids are hex strings without a prefix, matching what OpenRGB parses with std::stoi(s, 0, 16).</summary>
public sealed class QmkOpenRgbDeviceEntry
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Name { get; set; } = "";
    public string UsbVid { get; set; } = "";
    public string UsbPid { get; set; } = "";
}

/// <summary>One E1.31 / WLED device. Field names and defaults mirror E131ControllerDetect.cpp.</summary>
public sealed class E131DeviceEntry
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public int NumLeds { get; set; }
    public int StartUniverse { get; set; } = 1;
    public int StartChannel { get; set; } = 1;
    public int KeepaliveTime { get; set; }
    public int UniverseSize { get; set; } = 512;
}

/// <summary>Identity snapshot of an OpenRGB device taken when its detector was excluded.</summary>
public sealed class OpenRgbDetectorExclusion
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Name of the detector to denylist in the daemon's OpenRGB.json, resolved through its detector-map.json; not the device name wherever one detector emits several models.</summary>
    public string DetectorName { get; set; } = "";
    /// <summary>OpenRGB device name, for the synthesized card. Empty on snapshots taken before the two were told apart, where DetectorName held it.</summary>
    public string DeviceName { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string Serial { get; set; } = "";
    public string Location { get; set; } = "";
    public int LedCount { get; set; }
    /// <summary>OpenRGB device type; drives the synthesized card's icon.</summary>
    public uint Type { get; set; }
    /// <summary>Zones at exclusion time, so a split motherboard keeps one card per header while undetected. Null on snapshots taken without them, which render as one card.</summary>
    public List<OpenRgbExcludedZone>? Zones { get; set; }
    /// <summary>Detector of a device released alone (by location, name and serial) while other devices of its detector stay in control; <see cref="DetectorName"/> is then empty, so no version disables the detector for it.</summary>
    public string ReleasedFromDetector { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PerDevice => ReleasedFromDetector.Length > 0;
}

/// <summary>One zone of a detector-excluded device's snapshot.</summary>
public sealed class OpenRgbExcludedZone
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Name { get; set; } = "";
    public uint ZoneType { get; set; }
    public int LedCount { get; set; }
    public uint LedsMin { get; set; }
    public uint LedsMax { get; set; }
    /// <summary>ZONE_FLAG_* bits, so an excluded port controller still rebuilds as split.</summary>
    public uint Flags { get; set; }
}

/// <summary>One user-defined zone of a device partition: an ordered run of segment-local slices. One zone = one lighting card = one engine frame.</summary>
public sealed class ZoneDef
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Name { get; set; } = "";
    public List<ZoneSlice> Slices { get; set; } = new();
}

/// <summary>
/// One link in a port's chain. Every link names something: a catalog product,
/// or one of the two generic keys whose geometry follows a count the user types
/// (a bare run of LEDs is <c>generic:strip</c>). Each occupies a zone, so a
/// chain of "fan, 20 LEDs, fan" is three zones like any other.
/// </summary>
public sealed class ChainEntry
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Catalog product key, or a <c>generic:</c> key. Nullable only so a record written by a build that allowed keyless links still loads; it reads as a generic strip.</summary>
    public string? Key { get; set; }
    /// <summary>LEDs this link occupies. Authoritative for a generic link; a mirror of the product's count otherwise.</summary>
    public int LedCount { get; set; }
}

/// <summary>A run of LEDs local to one hardware segment of a device.</summary>
public sealed class ZoneSlice
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Segment { get; set; }
    public int Start { get; set; }
    public int Count { get; set; }
}

/// <summary>
/// Per-LED user override in the device's stable space: the index is local to
/// a hardware segment, so the entry stays valid no matter how the user
/// re-partitions the device into zones.
/// </summary>
public sealed class SegmentLedOverride
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Segment { get; set; }
    public int LedIndex { get; set; }
    public float U { get; set; }
    public float V { get; set; }
    /// <summary>Same semantics as <see cref="LedPositionOverride.Disabled"/>.</summary>
    public bool Disabled { get; set; }
}

public sealed class LedPositionOverride
{
    public int LedIndex { get; set; }
    public float U { get; set; }
    public float V { get; set; }
    /// <summary>
    /// When true, this LED is logically removed from the effect mapping: the
    /// render loop writes (0,0,0) instead of sampling the canvas. Frontends
    /// park disabled LEDs below the device frame so the user can drag them
    /// back in to re-enable without re-picking indices. U/V still round-trip
    /// so the last-known position isn't lost across disable/re-enable.
    /// </summary>
    public bool Disabled { get; set; }
}

public sealed class LightingDevicePreference : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "maxRateHz");

    public int Brightness { get; set; } = InstallDefaults.Lighting.DevicePreference.Brightness;
    public float Hue { get; set; }
    public float Saturation { get; set; } = InstallDefaults.Lighting.DevicePreference.Saturation;
    // Colour-tuning trims, applied to the frame on its way to the hardware.
    // Distinct from Hue/Saturation above, which are a smart light's own colour
    // rather than a correction: these five never change what the canvas shows.
    // Neutral defaults, and DeviceColorAdjust owns the bounds these clamp to.
    public float AdjustRed { get; set; } = 1f;
    public float AdjustGreen { get; set; } = 1f;
    public float AdjustBlue { get; set; } = 1f;
    /// <summary>Negative is cooler, positive warmer.</summary>
    public float AdjustTemperature { get; set; }
    public float AdjustSaturation { get; set; } = 1f;
    /// <summary>Channel order the device expects on the wire. Null is RGB; otherwise one of the names in DeviceColorAdjust.OrderNames.</summary>
    public string? ColorOrder { get; set; }
}

public sealed class MotherboardLedChannel
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Name { get; set; } = "";
    public int Count { get; set; }
}

public sealed class CnvsSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool PlayAnimation { get; set; } = InstallDefaults.Cnvs.PlayAnimation;
    public bool PlayWhenPCOff { get; set; } = InstallDefaults.Cnvs.PlayWhenPCOff;
}

public sealed class LianLiSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "stopConflictingApps");

    public int Port0Fans { get; set; } = 4;
    public int Port1Fans { get; set; } = 4;
    public int Port2Fans { get; set; } = 4;
    public int Port3Fans { get; set; } = 4;

    public int GetFans(int port) => port switch
    {
        0 => Port0Fans,
        1 => Port1Fans,
        2 => Port2Fans,
        3 => Port3Fans,
        _ => 0,
    };

    public void SetFans(int port, int qty)
    {
        switch (port)
        {
            case 0: Port0Fans = qty; break;
            case 1: Port1Fans = qty; break;
            case 2: Port2Fans = qty; break;
            case 3: Port3Fans = qty; break;
        }
    }
}

public sealed class LianLiHubSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public LianLiSettings Fans { get; set; } = new();
    public LianLiLightingSettings Lighting { get; set; } = new();
}

public sealed class LianLiWirelessSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "strimers");

    /// <summary>Per-screen LCD content and display settings, keyed by the SL-LCD Wireless screen's 16-hex serial.</summary>
    public Dictionary<string, LianLiWirelessScreenSettings> Screens { get; set; } = new();

    /// <summary>Lighting mode per bound wireless chain (Strimer cable or fan chain), keyed by its MAC hex (uppercase).</summary>
    public Dictionary<string, LianLiWirelessChainLighting> Chains { get; set; } = new();

    /// <summary>HydroShift II screen settings, keyed by the AIO's MAC hex (uppercase).</summary>
    public Dictionary<string, LianLiAioScreenSettings> AioScreens { get; set; } = new();

    /// <summary>Devices Nexus bound to its dongle, by MAC hex (uppercase), with the slot each last held; an unbound one is bound back.</summary>
    public Dictionary<string, int> OwnedDevices { get; set; } = new();

    /// <summary>L-Connect's device lock: owned devices are bound back from any state, including another master. A missing value reads as on.</summary>
    public bool LockBoundDevices { get; set; } = true;

    /// <summary>SL-INF Flex chains (MAC hex, uppercase) whose saved zone data was moved to the Center / Inner / Outer split.</summary>
    public List<string> FlexZonesMigrated { get; set; } = new();

    /// <summary>LANCOOL 217 chains (MAC hex, uppercase) whose saved state from the old two-ring fan layout was cleared.</summary>
    public List<string> Lancool217Migrated { get; set; } = new();

    /// <summary>Built-in wireless themes of TL / SL-INF LCD Flex chains on the radio, keyed by chain MAC hex (uppercase).</summary>
    public Dictionary<string, LianLiFlexWirelessLcdSettings> FlexLcd { get; set; } = new();
}

/// <summary>One LCD Flex chain's wireless themes: off leaves the screens to USB content.</summary>
public sealed class LianLiFlexWirelessLcdSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Enabled { get; set; }
    /// <summary>Backlight, percent.</summary>
    public int Brightness { get; set; } = 60;
    /// <summary>0..3, quarter turns.</summary>
    public int Rotation { get; set; } = 3;
    /// <summary>By fan position, left to right as the page lists them.</summary>
    public List<LianLiFlexWirelessLcdFan> Fans { get; set; } = new();
}

public sealed class LianLiFlexWirelessLcdFan
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Built-in theme index, 0..28.</summary>
    public int Theme { get; set; }
    /// <summary>Index into L-Connect's 25 data sources.</summary>
    public int Source { get; set; }
    /// <summary>"#RRGGBB" per editable color of the theme; null = the theme's defaults.</summary>
    public List<string>? Colors { get; set; }
}

/// <summary>What a HydroShift II's screen shows while Nexus drives its pump.</summary>
public sealed class LianLiAioScreenSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Backlight, percent.</summary>
    public int Brightness { get; set; } = Nexus.Service.Peripherals.LianLiWireless.Slv3Protocol.AioLcdBrightness;
    /// <summary>Put the screen dark while the PC is locked and restore <see cref="Brightness"/> on unlock; the stored brightness is never changed.</summary>
    public bool SleepWhenLocked { get; set; } = true;
    /// <summary>Index of one of the AIO's built-in screen themes.</summary>
    public int Theme { get; set; }
    public string LabelColor { get; set; } = "#FFFFFF";
    public string ValueColor { get; set; } = "#FFFFFF";
    public string UnitColor { get; set; } = "#FFFFFF";
    public bool ShowCpuTemp { get; set; } = true;
    public bool ShowCpuLoad { get; set; } = true;
    public bool ShowGpuTemp { get; set; } = true;
    public bool ShowGpuLoad { get; set; } = true;
    /// <summary>Shows the radiator fans' speed.</summary>
    public bool ShowFanSpeed { get; set; }
    /// <summary>How long each shown reading stays up before the screen moves to the next.</summary>
    public int LoopInterval { get; set; } = Nexus.Service.Peripherals.LianLiWireless.Slv3Protocol.AioLcdLoopInterval;
    /// <summary>With the AIO's USB cable also connected, Nexus widgets own the glass; false gives it to this screen instead.</summary>
    public bool NexusWidgets { get; set; } = true;
}

/// <summary>
/// What a wireless chain shows: the lighting engine's live frames
/// (<see cref="ModeCustom"/>), or an animation uploaded once and played by the
/// chain on its own (an effect key, or <see cref="ModePerLane"/> on a Strimer).
/// </summary>
public sealed class LianLiWirelessChainLighting
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public const string ModeCustom = "custom";
    public const string ModePerLane = "perLane";

    public string Mode { get; set; } = ModeCustom;
    /// <summary>Last mode other than the Lighting page one, restored when Lighting page control is turned off.</summary>
    public string? EffectMode { get; set; }
    /// <summary>0 slowest .. 4 fastest.</summary>
    public int Speed { get; set; } = 2;
    /// <summary>0 forward, 1 reverse.</summary>
    public int Direction { get; set; }
    /// <summary>0 off .. 4 full.</summary>
    public int Brightness { get; set; } = 4;
    /// <summary>"#RRGGBB" user colours; empty = the effect's default palette.</summary>
    public List<string> Colors { get; set; } = new();
    /// <summary>A mergeable effect runs as one animation across the chain's fans instead of one per fan.</summary>
    public bool Merge { get; set; }
    /// <summary>One entry per lane, used by <see cref="ModePerLane"/>.</summary>
    public List<LianLiWirelessLane> Lanes { get; set; } = new();
    /// <summary>The chain plays the motherboard ARGB header through its sync cable instead of Nexus; null leaves the chain's own state alone.</summary>
    public bool? MotherboardArgb { get; set; }
}

/// <summary>
/// What a Flex fan shows: the lighting engine's live frames (<see cref="LianLiWirelessChainLighting.ModeCustom"/>),
/// one stored effect for the whole fan (an effect key), or one stored effect per zone (<see cref="ModePerZone"/>).
/// </summary>
public sealed class LianLiFlexUnitSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public const string ModePerZone = "perZone";

    public string Mode { get; set; } = LianLiWirelessChainLighting.ModeCustom;
    public string? EffectMode { get; set; }
    /// <summary>0 slowest .. 4 fastest.</summary>
    public int Speed { get; set; } = 3;
    public int Direction { get; set; }
    /// <summary>0 off .. 4 full.</summary>
    public int Brightness { get; set; } = 4;
    public List<string> Colors { get; set; } = new();
    /// <summary>The effect runs as one animation across every participating Flex fan.</summary>
    public bool Merge { get; set; }
    /// <summary>TL only: swaps which half is first.</summary>
    public bool UpDownSwap { get; set; }
    /// <summary>Position among the fans for merged effects and chained fan blocks.</summary>
    public int SortIndex { get; set; }
    /// <summary>One entry per zone in zone order, used by <see cref="ModePerZone"/>.</summary>
    public List<LianLiFlexZoneSettings> Zones { get; set; } = new();
    /// <summary>Signature of the stored package last uploaded, and the effect index it carried, so a restart with an unchanged look does not rewrite the receiver's flash.</summary>
    public string? PackageSignature { get; set; }
    public string? PackageEffectIndex { get; set; }
    /// <summary>0 or 1: this unit reads its slice of a merged strip back to front.</summary>
    public int MergeDirection { get; set; }
    /// <summary>The unit plays the motherboard ARGB input through its sync cable instead of Nexus; null leaves the unit's own state alone.</summary>
    public bool? MotherboardArgb { get; set; }

    /// <summary>Shallow copy; the lists are replaced, never edited, so sharing them is safe.</summary>
    public LianLiFlexUnitSettings Clone()
    {
        var copy = (LianLiFlexUnitSettings)MemberwiseClone();
        copy.ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData);
        return copy;
    }
}

public sealed class LianLiFlexZoneSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Mode { get; set; } = "rainbow";
    public int Speed { get; set; } = 3;
    public int Direction { get; set; }
    public int Brightness { get; set; } = 4;
    public List<string> Colors { get; set; } = new();
}

public sealed class LianLiWirelessLane
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Mode { get; set; } = "rainbow";
    public int Direction { get; set; }
    public string Color { get; set; } = "#FF0000";
}

public sealed class StreamDeckSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Per-deck HID prefs, keyed by device serial. Presets moved to <see cref="Presets"/> in schema v18.</summary>
    public Dictionary<string, PhysicalDeckSettings> Decks { get; set; } = new();
    /// <summary>Host-wide preset list shared by every physical deck AND the on-screen Deck widget instances.</summary>
    public List<DeckPreset> Presets { get; set; } = new();
    /// <summary>Per-instance mode + active preset, keyed "streamdeck:&lt;serial&gt;" or "widget:&lt;panelWidgetId&gt;".</summary>
    public Dictionary<string, DeckInstance> Instances { get; set; } = new();
    /// <summary>Host-wide MRU app ring for Recent Apps mode instances, cap 64 (enforced by the ring writer, not here).</summary>
    public List<RecentApp> RecentApps { get; set; } = new();
    /// <summary>Process keys excluded from the Recent Apps ring, in addition to the built-in shell denylist.</summary>
    public List<string> RecentAppsExcluded { get; set; } = new();
}

/// <summary>One physical Stream Deck's persisted name, brightness and HID prefs. Layout lives on <see cref="StreamDeckSettings.Presets"/>/<see cref="StreamDeckSettings.Instances"/> since schema v18.</summary>
public sealed class PhysicalDeckSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public const int DefaultBrightness = 60;

    /// <summary>Empty falls back to the model name.</summary>
    public string Name { get; set; } = "";
    public int Brightness { get; set; } = DefaultBrightness;
    /// <summary>User rotation composed on top of the model's wire Transform, in quarter-turn degree steps. Applied by both the service's rendered key bitmaps and its monitoring tile renders.</summary>
    public int Orientation { get; set; }
    /// <summary>Seconds of no key input before the deck blanks the display. A non-positive value disables sleep-after.</summary>
    public int SleepAfterSeconds { get; set; }
    /// <summary>Blank the display while the desktop session is locked; input at the lock screen brings it back for a while.</summary>
    public bool SleepWhenLocked { get; set; } = true;
    /// <summary>Neo info screen content: clock | page | off.</summary>
    public string InfoScreen { get; set; } = "clock";
    /// <summary>Dial screen background, "#rrggbb"; null is the default dark background.</summary>
    public string? DialScreenBackground { get; set; }
    /// <summary>Deck image store id drawn across the dial screen; null for none.</summary>
    public string? DialScreenBackgroundImage { get; set; }
    /// <summary>A stacked dial shows two entries at once, top and bottom, on a dial screen without touch (Galleon).</summary>
    public bool DialScreenSplit { get; set; }
    public const string PageKeysAuto = "auto";
    public const string PageKeysOff = "off";
    /// <summary>auto | off. Off drops the automatic page keys on a page that can turn without them (StreamDeckModel.PageKeysOffFor); any other value reads as auto.</summary>
    public string PageKeys { get; set; } = PageKeysAuto;
    /// <summary>Last-known StreamDeckModel.ProductId, so a disconnected deck can still report its layout via StreamDeckModels.ByProductId.</summary>
    public int ProductId { get; set; }

    /// <summary>Pre-v18 live config, wire name "deck" (the pre-rename property). Read once by DeckModesMigration, then nulled.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("deck")]
    public DeckConfig? LegacyDeck { get; set; }
    /// <summary>Pre-v18 keyed by "{slotPath}/{state}", wire name "imageRefs"; value is the StreamDeckImageCache content hash. Read once, then nulled.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("imageRefs")]
    public Dictionary<string, string>? LegacyImageRefs { get; set; }
    /// <summary>Pre-v18 per-serial preset list, wire name "presets". Read once, then nulled.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("presets")]
    public List<DeckPreset>? LegacyPresets { get; set; }
    /// <summary>Pre-v18 selected preset id, wire name "activePresetId". Read once, then nulled.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("activePresetId")]
    public string? LegacyActivePresetId { get; set; }
}

/// <summary>One host-wide deck preset: config-only and grid-independent, shared by any physical deck or widget instance that points at it via <see cref="DeckInstance.ActivePresetId"/>.</summary>
public sealed class DeckPreset : IAppBoundPreset
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The grid this preset was authored in (seeded from the creating deck/widget); DeckConfigNavigation.FitToGrid chunks it onto whatever grid an instance actually has.</summary>
    public int Cols { get; set; }
    public int Rows { get; set; }
    public DeckConfig Deck { get; set; } = new();
    /// <summary>App Aware bindings. Null means unbound; an app appears under at most one preset (the apps route unbinds it elsewhere on assign).</summary>
    public List<PresetAppBinding>? Apps { get; set; }
    /// <summary>Set when this preset was created from a bundled/imported package (data/deck-presets/&lt;id&gt;.nexus-deck).</summary>
    public string? TemplateId { get; set; }
    public string? Author { get; set; }
    public string? Version { get; set; }
    public string? Description { get; set; }

    IReadOnlyList<PresetAppBinding>? IAppBoundPreset.Apps => Apps;
}

/// <summary>One deck instance's mode + active preset. Keyed "streamdeck:&lt;serial&gt;" (never GC'd) or "widget:&lt;panelWidgetId&gt;" (GC'd when the widget id no longer appears in any layout).</summary>
public sealed class DeckInstance
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>"custom" | "recentApps" | "appAware" | "pageSwitcher". Unrecognized reads as "custom".</summary>
    public string Mode { get; set; } = "custom";
    /// <summary>The preset this instance shows in Custom/App Aware mode. Null only transiently, before the first preset is assigned.</summary>
    public string? ActivePresetId { get; set; }
    /// <summary>Whether keys in "pageSwitcher" mode display page numbers. Null defaults to true on clients.</summary>
    public bool? ShowPageNumbers { get; set; }
}

/// <summary>One entry of the host-wide Recent Apps MRU ring.</summary>
public sealed class RecentApp
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>AppPresetMatching.ProcessKey identity - the ring's dedup key.</summary>
    public string ProcessKey { get; set; } = "";
    public string Name { get; set; } = "";
    public int? Pid { get; set; }
    public string? ExePath { get; set; }
    /// <summary>GET /shortcuts id, resolved once by process name against IShortcutsProvider.GetAll().</summary>
    public string? ShortcutId { get; set; }
    public long LastFocusedUtcMs { get; set; }
}

/// <summary>One Lian Li fan screen's persisted content selection and display settings (SL wireless and Uni Fan TL).</summary>
public sealed class LianLiWirelessScreenSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "screenSource");

    /// <summary>The screen is a streamed Nexus panel; <see cref="ContentType"/> is what it shows when this is off.</summary>
    public bool NexusPanel { get; set; }
    /// <summary>"off" | "image" | "gif" | "video" | "sensor" | "clock" | "animation".</summary>
    public string ContentType { get; set; } = "off";
    public string? MediaId { get; set; }
    /// <summary>0-100.</summary>
    public byte Brightness { get; set; } = 100;
    /// <summary>Put the screen dark while the PC is locked and restore <see cref="Brightness"/> on unlock; the stored brightness is never changed.</summary>
    public bool SleepWhenLocked { get; set; } = true;
    /// <summary>0 = 0 deg, 1 = 90 deg, 2 = 180 deg, 3 = 270 deg.</summary>
    public byte Rotation { get; set; }
    /// <summary>"cpuLoad" | "cpuTemp" | "gpuLoad" | "gpuTemp" | "memoryUsage" | "vramUsage" | "fanRpm". Used when ContentType is "sensor".</summary>
    public string? SensorSource { get; set; }
    /// <summary>"ring" | "bar". Used when ContentType is "sensor".</summary>
    public string? SensorStyle { get; set; }
    /// <summary>"digital" | "digitalMinimal" | "analogClassic" | "analogMinimal". Used when ContentType is "clock".</summary>
    public string? ClockFace { get; set; }
    /// <summary>"pulse" | "spectrum" | "spin". Used when ContentType is "animation".</summary>
    public string? AnimationId { get; set; }
    /// <summary>Accent hex color "#RRGGBB": gauge fill, clock hands/digits, animation primary color.</summary>
    public string? ColorA { get; set; }
    /// <summary>Secondary hex color "#RRGGBB": gauge/clock text color, animation secondary color.</summary>
    public string? ColorB { get; set; }
    /// <summary>"c" | "f". Display unit for a temperature sensor source.</summary>
    public string? TempUnit { get; set; }
    /// <summary>User-chosen list position (0-based) so the numbered tiles match the physical fans; -1 = not set.</summary>
    public int Order { get; set; } = -1;
    /// <summary>Clip frame-rate cap in fps. Null = the default, 0 = Off (the clip plays at its own rate).</summary>
    public int? FpsCap { get; set; }
}

public sealed class LianLiLightingSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Mode { get; set; } = "rainbowWave";
    /// <summary>Last mode other than the Lighting page one, restored when Lighting page control is turned off.</summary>
    public string? EffectMode { get; set; }
    public int Speed { get; set; } = 2;
    public int Direction { get; set; } = 0;
    public int Brightness { get; set; } = 4;
    public List<string> Colors { get; set; } = new();

    /// <summary>Run a mergeable mode as one animation across every port instead of one per port.</summary>
    public bool Merge { get; set; }

    /// <summary>
    /// The hub plays its motherboard ARGB input instead of Nexus streaming to
    /// it; every port shows that input from its first LED, fan by fan in chain
    /// order. <see cref="ArgbSyncSource"/> is the lighting card driving the header.
    /// </summary>
    public bool ArgbSync { get; set; }
    public string? ArgbSyncSource { get; set; }

    /// <summary>Every port's rings play these instead of <see cref="Mode"/>; both set or both null.</summary>
    public LianLiEffectSettings? InnerRing { get; set; }
    public LianLiEffectSettings? OuterRing { get; set; }

    /// <summary>Per-port looks by port index; a null entry plays the hub's.</summary>
    public List<LianLiPortLighting?> Ports { get; set; } = new();

    /// <summary>Ports in the order a merged animation runs through; empty runs them in index order.</summary>
    public List<int> MergeOrder { get; set; } = new();
}

/// <summary>A firmware animation and its parameters.</summary>
public sealed class LianLiEffectSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Mode { get; set; } = "static";
    public int Speed { get; set; } = 2;
    public int Direction { get; set; }
    public int Brightness { get; set; } = 4;
    public List<string> Colors { get; set; } = new();

    public LianLiEffectSettings Clone() => new()
    {
        Mode = Mode,
        Speed = Speed,
        Direction = Direction,
        Brightness = Brightness,
        Colors = new List<string>(Colors),
        ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData),
    };
}

/// <summary>A port's own look in place of the hub's.</summary>
public sealed class LianLiPortLighting
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public LianLiEffectSettings Whole { get; set; } = new();
    /// <summary>The port's rings play these instead of <see cref="Whole"/>; both set or both null.</summary>
    public LianLiEffectSettings? InnerRing { get; set; }
    public LianLiEffectSettings? OuterRing { get; set; }
}

public sealed class TlLightingSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Mode { get; set; } = "rainbow";
    public int Speed { get; set; } = 2;
    public int Direction { get; set; } = 0;
    public int Brightness { get; set; } = 4;

    /// <summary>"all" drives each fan whole; "top"/"bottom" drive the halves through the declared groups.</summary>
    public string Scope { get; set; } = "all";

    public List<string> Colors { get; set; } = new();

    /// <summary>The fans play the motherboard ARGB header through the controller's sync cable instead of the saved look.</summary>
    public bool ArgbSync { get; set; }

    /// <summary>The motherboard header feeding the sync cable, sized to carry the longest fan chain; null until picked.</summary>
    public string? ArgbSyncSource { get; set; }
}

public sealed class StrimerLightingSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Mode { get; set; } = "rainbow";
    /// <summary>Last mode other than the Lighting page one, restored when Lighting page control is turned off.</summary>
    public string? EffectMode { get; set; }
    public int Speed { get; set; } = 2;
    public int Direction { get; set; } = 0;
    public int Brightness { get; set; } = 4;
    /// <summary>Palette shared by every mode before each mode kept its own; moved into <see cref="ModeColors"/> by <c>StrimerEffectsMigration</c> and empty afterwards.</summary>
    public List<string> Colors { get; set; } = new();
    /// <summary>Each mode's own palette by mode key.</summary>
    public Dictionary<string, List<string>> ModeColors { get; set; } = new();
    /// <summary>Each mode's own speed level by mode key; a mode with no entry starts at its own default.</summary>
    public Dictionary<string, int> ModeSpeeds { get; set; } = new();
    /// <summary>Cables ("ch0" 24-pin, "ch1" 8-pin) and single ports ("p0".."p11") that play their own effect instead of the shared one.</summary>
    public Dictionary<string, StrimerTargetLook> Targets { get; set; } = new();
    /// <summary>The cable plays the motherboard ARGB header through the controller's sync cable instead of Nexus.</summary>
    public bool ArgbSync { get; set; }
}

/// <summary>The effect one cable or port plays in place of the shared one.</summary>
public sealed class StrimerTargetLook
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Mode { get; set; } = "rainbow";
    public int Direction { get; set; }
    public int Brightness { get; set; } = 4;
    public Dictionary<string, int> ModeSpeeds { get; set; } = new();
    public Dictionary<string, List<string>> ModeColors { get; set; } = new();
}

/// <summary>The HydroShift II pump ring: "canvas" follows the Lighting page, any other mode is a ring effect the pump head plays on its own.</summary>
public sealed class HydroShift2LightingSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public const string CanvasMode = "canvas";

    public string Mode { get; set; } = "rainbow";
    /// <summary>Last mode other than the Lighting page one, restored when Lighting page control is turned off.</summary>
    public string? EffectMode { get; set; }
    /// <summary>Level on the ring's speed scale, up to <c>HydroShift2RingEffects.MaxLevel</c>.</summary>
    public int Speed { get; set; } = 2;
    /// <summary>0 clockwise, 1 counter-clockwise.</summary>
    public int Direction { get; set; } = 0;
    /// <summary>Level on the ring's brightness scale, up to <c>HydroShift2RingEffects.MaxLevel</c>.</summary>
    public int Brightness { get; set; } = 4;
    /// <summary>"#RRGGBB" palette; missing entries fall back to the effect's defaults.</summary>
    public List<string> Colors { get; set; } = new();
}

/// <summary>The HydroShift II OLED Curved head position Nexus last drove; the motors have no position readback.</summary>
public sealed class HydroShift2CurveSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "offlineClock");

    /// <summary>Degrees.</summary>
    public int Tilt { get; set; }
    /// <summary>0 is the middle of the slide's range.</summary>
    public int Slide { get; set; }
    /// <summary>A recalibration was under way; Tilt and Slide are unknown until it runs again.</summary>
    public bool Recalibrating { get; set; }

    public const string ScreenNexus = "nexus";
    public const string ScreenVideo = "video";

    /// <summary><see cref="ScreenNexus"/> streams the Nexus panel; <see cref="ScreenVideo"/> loops <see cref="Video"/> on the glass's own decoder.</summary>
    public string ScreenMode { get; set; } = ScreenNexus;
    /// <summary>Media library item played in video mode.</summary>
    public string? Video { get; set; }
    /// <summary>Minutes between screen-saver plays; 0 is off.</summary>
    public int ScreenSaverMinutes { get; set; }
    public string? ScreenSaverVideo { get; set; }
    /// <summary>Backlight percent while the screen saver plays.</summary>
    public int ScreenSaverBrightness { get; set; } = 50;
    /// <summary>When Nexus is not driving the pump: true follows the motherboard header, false runs the
    /// power-on speed, null leaves the board as found.</summary>
    public bool? PumpFollowsMotherboard { get; set; }
    /// <summary>The glass's Offline Mode (date and time shown while the PC is off). Null until set in Nexus, so a flag set in L-Connect is left alone.</summary>
    public bool? OfflineMode { get; set; }
}

/// <summary>One hardware-monitor widget: the sensor it shows and the label sent to the panel.</summary>
public sealed class GlacialLcdSlot
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Monitoring category ("cpu", "gpu", "motherboard"); empty falls back to the slot's default sensor.</summary>
    public string Category { get; set; } = "";

    /// <summary>Sensor id within <see cref="Category"/>.</summary>
    public string Sensor { get; set; } = "";

    /// <summary>Label text. Empty uses the sensor's own name.</summary>
    public string Label { get; set; } = "";

    public GlacialLcdSlot Copy() => new() { Category = Category, Sensor = Sensor, Label = Label, ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData) };
}

/// <summary>
/// The Glacial LCD's native modes. Until the user changes something in Nexus the panel is
/// only read: brightness, display and sleep are seeded from what it reports, and nothing is
/// written back.
/// </summary>
public sealed class GlacialLcdSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public const string ModeStatic = "static";
    public const string ModeAnimated = "animated";
    public const string ModeMonitor = "monitor";

    /// <summary>A Nexus Panel streams to the display as its stored custom picture; the user picks this explicitly.</summary>
    public const string ModePanel = "panel";

    /// <summary>The animation the vendor app starts on.</summary>
    public const int FirstRunAnimation = 1;

    /// <summary>Set the first time the user changes any control; from then on Nexus writes to the panel.</summary>
    public bool UserEdited { get; set; }

    /// <summary>Set once the user has picked a mode or asset, so the panel's mode is known and may be reselected.</summary>
    public bool ModeChosen { get; set; }

    /// <summary>The saved mode, asset or widgets changed and the change has not reached the panel yet; survives a restart.</summary>
    public bool ModePending { get; set; }

    /// <summary>Per field: the user set it, so Nexus writes it. A field the user never set follows the panel instead.</summary>
    public bool BrightnessEdited { get; set; }
    public bool DisplayEdited { get; set; }
    public bool SleepEdited { get; set; }

    public bool DisplayOn { get; set; } = true;
    public string Mode { get; set; } = ModeAnimated;
    public int StaticAsset { get; set; } = 3;
    public int AnimatedAsset { get; set; } = FirstRunAnimation;
    public int SlotCount { get; set; } = 3;
    public List<GlacialLcdSlot> Slots { get; set; } = DefaultSlots();
    public int Brightness { get; set; } = 50;
    public bool StayOnWhileAsleep { get; set; }

    /// <summary>True when the user has picked the Nexus Panel mode, which is when the stream may own the display.</summary>
    public static bool StreamChosen(GlacialLcdSettings s) => s.UserEdited && s.ModeChosen && s.Mode == ModePanel;

    public static List<GlacialLcdSlot> DefaultSlots() => new()
    {
        new() { Category = "cpu", Label = "CPU" },
        new() { Category = "cpu", Label = "CPU Package" },
        new() { Category = "gpu", Label = "GPU" },
    };

    /// <summary>A deep copy with nulls from an old or hand-edited file replaced and the widget list filled out.</summary>
    public GlacialLcdSettings Copy()
    {
        var copy = (GlacialLcdSettings)MemberwiseClone();
        copy.ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData);
        copy.Mode = Mode ?? ModeAnimated;
        copy.Slots = new List<GlacialLcdSlot>();
        var defaults = DefaultSlots();
        for (int i = 0; i < defaults.Count; i++)
        {
            var slot = Slots is not null && i < Slots.Count ? Slots[i] : null;
            copy.Slots.Add(slot is null
                ? defaults[i]
                : new GlacialLcdSlot { Category = slot.Category ?? "", Sensor = slot.Sensor ?? "", Label = slot.Label ?? "", ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(slot.ExtensionData) });
        }
        return copy;
    }
}

/// <summary>What the ROG Ryujin III Extreme's screen is set to, as Nexus last sent it.</summary>
public sealed class RyujinDisplaySettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Armoury Crate's default, and the value assumed until the user changes it.</summary>
    public int Brightness { get; set; } = Nexus.Service.Peripherals.Ryujin.RyujinMonitorProtocol.DefaultBrightness;

    /// <summary>0 or 90 on Extreme; 0, 90, 180, or 270 on STRIX LC III.</summary>
    public int Rotation { get; set; }

    /// <summary>True once the user has set <see cref="Brightness"/> in Nexus; until then it is only the default.</summary>
    public bool BrightnessSet { get; set; }

    /// <summary>STRIX LC III "Screen off during sleep": Nexus darkens the screen as the PC suspends and restores it on wake.</summary>
    public bool ScreenOffDuringSleep { get; set; }

    /// <summary>Nexus darkened the STRIX LC III screen for sleep and has not restored it yet.</summary>
    public bool ScreenDarkForSleep { get; set; }

    /// <summary>Brightness the STRIX LC III reported just before Nexus darkened it; 0 when unknown.</summary>
    public int BrightnessBeforeSleep { get; set; }

    /// <summary>How many readings the screen shows, from MinCount to MaxCount.</summary>
    public int SensorCount { get; set; } = Nexus.Service.Peripherals.Ryujin.RyujinMonitorSensors.MaxCount;

    /// <summary>Sensor ids, one per screen slot; only the first <see cref="SensorCount"/> are shown.</summary>
    public List<string> Slots { get; set; } = new(Nexus.Service.Peripherals.Ryujin.RyujinMonitorSensors.DefaultSlots);

    /// <summary>"monitor" for the built-in hardware-monitor layout, "image" for the stored picture or GIF.</summary>
    public string ScreenMode { get; set; } = "monitor";

    /// <summary>Original file name of the picked picture or GIF, for display.</summary>
    public string MediaName { get; set; } = "";

    /// <summary>SHA-256 of the encoded AVI kept in the device store; empty when none is picked.</summary>
    public string MediaSha { get; set; } = "";

    /// <summary>SHA-256 of the AVI the last successful upload left on the cooler; flash is only written when it differs from <see cref="MediaSha"/>.</summary>
    public string UploadedSha { get; set; } = "";

    /// <summary>SHA-256 of the AVI whose last upload failed; it is not sent again until a new file is picked.</summary>
    public string UploadFailedSha { get; set; } = "";

    /// <summary>Override of the slot the select plays; unset plays the slot Nexus uploads to. The upload slot is not affected.</summary>
    public int? StoredSlot { get; set; }

    /// <summary>USB product id of the cooler the picked file was encoded for; 0 for a pick made before this was recorded, which was always for the Extreme.</summary>
    public int MediaPid { get; set; }

    /// <summary>Byte size of the file Nexus last stored in the White Edition's slot; 0 when it has stored none.</summary>
    public long StoredBytes { get; set; }

    /// <summary>Product id of the cooler <see cref="StoredBytes"/> was stored on.</summary>
    public int StoredPid { get; set; }

    /// <summary>The slot <see cref="StoredBytes"/> was stored in.</summary>
    public int StoredFileSlot { get; set; }

    /// <summary>Product id of the White Edition on which Nexus switched the screen to its stored GIF and has not put the built-in animation back; 0 when none.</summary>
    public int ImageModePid { get; set; }
}

/// <summary>A picture or GIF uploaded to the Mystique screen from this PC.</summary>
public sealed class DeepCoolMystiqueMediaItem
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public const string KindPicture = "picture";
    public const string KindGif = "gif";

    /// <summary><see cref="KindPicture"/> or <see cref="KindGif"/>.</summary>
    public string Kind { get; set; } = KindPicture;

    /// <summary>Names the item; a picture goes up on the screen under <see cref="DeepCoolMystiqueSettings.PictureSlot"/>, a GIF under an id of its own.</summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>Extension of the kept source file, for re-cropping; empty when none was kept.</summary>
    public string Ext { get; set; } = "";

    /// <summary>The crop the item was last encoded with, in <see cref="Nexus.Service.Media.CropRect"/> text form; empty for the whole frame.</summary>
    public string Crop { get; set; } = "";

    public DeepCoolMystiqueMediaItem Copy() => new() { Kind = Kind ?? KindPicture, Id = Id ?? "", Name = Name ?? "", Ext = Ext ?? "", Crop = Crop ?? "", ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData) };
}

/// <summary>A motherboard or cooler sensor picked to feed one of the Mystique's RPM readouts.</summary>
public sealed class DeepCoolMystiqueSensorPick
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Monitoring category; empty selects the automatic pick.</summary>
    public string Category { get; set; } = "";

    public string Sensor { get; set; } = "";

    public DeepCoolMystiqueSensorPick Copy() => new() { Category = Category ?? "", Sensor = Sensor ?? "", ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData) };
}

/// <summary>
/// The Mystique screen's settings. The device cannot be read back, so each command group is
/// written only after the user has changed something in it; a group the user never touched
/// keeps whatever the screen already holds.
/// </summary>
public sealed class DeepCoolMystiqueSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "pictureIds", "quietSinceFormat");

    public const string ModeMonitor = "monitor";
    public const string ModeMedia = "media";
    public const string ModeRecording = "recording";

    public const string ReadoutTemperature = "temperature";
    public const string ReadoutFrequency = "frequency";
    public const string ReadoutTime = "time";
    public const string ReadoutPump = "pump";
    public const string ReadoutFan = "fan";
    public const string ReadoutFanPump = "fanPump";

    public const string StyleNormal = "normal";
    public const string StyleRing = "ring";
    public const string StyleStopwatch = "stopwatch";

    public const string AuxVoltage = "voltage";
    public const string AuxSystemMonitor = "systemMonitor";
    public const string AuxCoreData = "coreData";

    public const string AnimationSplit = "split";
    public const string AnimationScroll = "scroll";
    public const string AnimationFade = "fade";

    public const string SourceImages = "images";
    public const string SourceGif = "gif";

    /// <summary>The user picked a screen mode, so it is written on connect.</summary>
    public bool ModeEdited { get; set; }

    /// <summary>The user changed the monitor readout, its style or the auxiliary area, which share one command.</summary>
    public bool ReadoutEdited { get; set; }

    /// <summary>The user changed the image switch time or animation, which share one command.</summary>
    public bool MediaEdited { get; set; }

    /// <summary>The user picked whether the pictures or the GIF plays.</summary>
    public bool SourceEdited { get; set; }

    /// <summary>The user changed a recording-tab readout.</summary>
    public bool RecordingEdited { get; set; }

    /// <summary>The user changed brightness, rotation, RGB sync or edge picking, which share one command.</summary>
    public bool DeviceEdited { get; set; }

    public string Mode { get; set; } = ModeMonitor;
    public string Readout { get; set; } = ReadoutTemperature;
    public string ReadoutStyle { get; set; } = StyleNormal;
    public string AuxArea { get; set; } = AuxCoreData;
    public int SwitchSeconds { get; set; } = 3;
    public string Animation { get; set; } = AnimationSplit;
    public string MediaSource { get; set; } = SourceImages;
    public bool EdgePicking { get; set; }

    /// <summary>Pictures and GIFs this PC keeps for the screen, which holds one picture and the GIFs in <see cref="GifOrder"/>, and cannot be read back.</summary>
    public List<DeepCoolMystiqueMediaItem> Media { get; set; } = new();

    /// <summary>Legacy only: screen ids earlier builds freed, which a slot is taken from before a recorded one exists; nothing adds to it.</summary>
    public List<DeepCoolMystiqueMediaItem> Freed { get; set; } = new();

    /// <summary>Legacy only: the one screen id earlier builds sent every GIF under.</summary>
    public string GifSlot { get; set; } = "";

    /// <summary>
    /// The <see cref="Media"/> ids of the GIFs the screen holds, in the order it stored them, as the source command picks one
    /// by its place; empty for one no longer listed. Cleared by a format.
    /// </summary>
    public List<string> GifOrder { get; set; } = new();

    /// <summary>The place in <see cref="GifOrder"/> the last source command picked, which the screen plays while GIFs play.</summary>
    public int GifPlace { get; set; }

    /// <summary>The screen may hold GIFs <see cref="GifOrder"/> does not list, so the next new GIF goes up after a format, which clears it.</summary>
    public bool GifOrderUnsure { get; set; } = true;

    /// <summary>The screen may hold pictures or GIFs from before Nexus kept track of them, so what it shows is a guess; a format clears it. Named for GIFs, as saved settings use it.</summary>
    public bool GifSlotUnsure { get; set; } = true;

    /// <summary>The screen id every picture goes up under, so showing another picture replaces the one it holds. Empty until the first picture after a format.</summary>
    public string PictureSlot { get; set; } = "";

    /// <summary>The <see cref="Media"/> id of the picture <see cref="PictureSlot"/> holds, empty when unknown or when its stream failed.</summary>
    public string ShownPicture { get; set; } = "";

    /// <summary>The <see cref="Media"/> id of the GIF the screen plays when GIFs play, empty when unknown.</summary>
    public string ShownGif { get; set; } = "";
    public bool RecordFrequency { get; set; } = true;
    public bool RecordTemperature { get; set; } = true;
    public int Brightness { get; set; } = 70;
    // Off as the screen ships (the recorded first start sends it off); no reply reports the current value.
    public bool Gyroscope { get; set; }
    public bool RgbSync { get; set; }

    /// <summary>Sensor behind the CPU temperature readout; empty category picks the CPU package temperature.</summary>
    public DeepCoolMystiqueSensorPick CpuTemperature { get; set; } = new();

    /// <summary>Sensor behind the CPU frequency readout; empty category picks the highest core clock.</summary>
    public DeepCoolMystiqueSensorPick CpuFrequency { get; set; } = new();

    /// <summary>Sensor behind the CPU usage readout; empty category picks the total CPU load.</summary>
    public DeepCoolMystiqueSensorPick CpuUsage { get; set; } = new();

    /// <summary>Sensor behind the RAM usage readout; empty category picks the memory load.</summary>
    public DeepCoolMystiqueSensorPick RamUsage { get; set; } = new();

    /// <summary>Sensor behind the CPU fan readout; empty category picks the motherboard CPU fan header.</summary>
    public DeepCoolMystiqueSensorPick CpuFan { get; set; } = new();

    /// <summary>Sensor behind the pump readout; empty category picks the motherboard pump or CPU_OPT header.</summary>
    public DeepCoolMystiqueSensorPick Pump { get; set; } = new();

    /// <summary>A deep copy with nulls from an old or hand-edited file replaced.</summary>
    public DeepCoolMystiqueSettings Copy()
    {
        var copy = (DeepCoolMystiqueSettings)MemberwiseClone();
        copy.ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(ExtensionData);
        copy.Mode = Mode ?? ModeMonitor;
        copy.Readout = Readout ?? ReadoutTemperature;
        copy.ReadoutStyle = ReadoutStyle ?? StyleNormal;
        copy.AuxArea = AuxArea ?? AuxCoreData;
        copy.Animation = Animation ?? AnimationSplit;
        copy.MediaSource = MediaSource ?? SourceImages;
        copy.Media = Media is null ? new List<DeepCoolMystiqueMediaItem>() : Media.ConvertAll(m => m.Copy());
        copy.Freed = Freed is null ? new List<DeepCoolMystiqueMediaItem>() : Freed.ConvertAll(m => m.Copy());
        copy.GifSlot = GifSlot ?? "";
        copy.GifOrder = GifOrder is null ? new List<string>() : GifOrder.ConvertAll(id => id ?? "");
        copy.ShownGif = ShownGif ?? "";
        copy.PictureSlot = PictureSlot ?? "";
        copy.ShownPicture = ShownPicture ?? "";
        copy.CpuTemperature = CpuTemperature?.Copy() ?? new DeepCoolMystiqueSensorPick();
        copy.CpuFrequency = CpuFrequency?.Copy() ?? new DeepCoolMystiqueSensorPick();
        copy.CpuUsage = CpuUsage?.Copy() ?? new DeepCoolMystiqueSensorPick();
        copy.RamUsage = RamUsage?.Copy() ?? new DeepCoolMystiqueSensorPick();
        copy.CpuFan = CpuFan?.Copy() ?? new DeepCoolMystiqueSensorPick();
        copy.Pump = Pump?.Copy() ?? new DeepCoolMystiqueSensorPick();
        return copy;
    }
}

public sealed class Galahad2LightingSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Mode { get; set; } = "canvas";
    /// <summary>Last mode other than the Lighting page one, restored when Lighting page control is turned off.</summary>
    public string? EffectMode { get; set; }
    public int Speed { get; set; } = 2;
    public int Direction { get; set; } = 0;
    public int Brightness { get; set; } = 4;
    public string InnerColor { get; set; } = "#FFFFFF";
    public string OuterColor { get; set; } = "#FFFFFF";
    public List<string> Colors { get; set; } = new();
}

public sealed class MsiMysticLightLightingSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Selected built-in effect id ("off", "wave", "steady", "flame", "lightning", "meteor"), or null when untouched.</summary>
    public string? Effect { get; set; }
    /// <summary>True while the board runs a user-selected built-in hardware effect instead of Nexus Control streaming.</summary>
    public bool HardwareModeActive { get; set; }
    public List<string> Colors { get; set; } = new() { "#FF0000", "#FF6400" };
    public int Speed { get; set; } = 1;
    public int Brightness { get; set; } = 5;
    public bool Rainbow { get; set; }
    public int Direction { get; set; }
    /// <summary>Canonical signature of the last built-in effect committed to board flash via SaveMode.</summary>
    public string? LastSavedSignature { get; set; }
    /// <summary>First non-Direct built-in mode observed on the board before Nexus took control; restore target when Effect is null.</summary>
    public MsiMysticLightBaselineSettings? PreNexusBaseline { get; set; }
}

public sealed class MsiMysticLightBaselineSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Effect { get; set; } = "wave";
    public List<string> Colors { get; set; } = new();
    public int Speed { get; set; } = 1;
    public int Brightness { get; set; } = 5;
    public bool Rainbow { get; set; }
    public int Direction { get; set; }
}

public sealed class AsiahorseUmbraSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>"nexus" streams the lighting engine, "firmware" runs a device effect, "argbInput" passes the ARGB input header through.</summary>
    public string Source { get; set; } = "nexus";
    public bool LightOn { get; set; } = true;
    /// <summary>"sync", "async" or "merge": which firmware effect group Source "firmware" plays.</summary>
    public string Group { get; set; } = "sync";
    public UmbraEffectGroupSettings Sync { get; set; } = new();
    public UmbraEffectGroupSettings Merge { get; set; } = new();
    /// <summary>Per-port effect state keyed by 0-based port index.</summary>
    public Dictionary<string, UmbraEffectGroupSettings> Async { get; set; } = new();
    /// <summary>True lets the fans follow the motherboard PWM header, which withholds the cooling channel.</summary>
    public bool FanSyncMb { get; set; }
    /// <summary>True on an install upgraded from a build without V1 fan control: the first V1 connect turns FanSyncMb on so its fans stay on the motherboard header.</summary>
    public bool V1KeepMbOnConnect { get; set; }
}

public sealed class UmbraEffectGroupSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Effect { get; set; } = "rainbow";
    /// <summary>Last values per effect key, so switching back restores them.</summary>
    public Dictionary<string, UmbraEffectValues> Values { get; set; } = new();
}

public sealed class UmbraEffectValues
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Speed { get; set; } = 3;
    public int Brightness { get; set; } = 3;
    public string Direction { get; set; } = "forward";
    public List<string> Colors { get; set; } = new();
}

public sealed class NollieSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Standalone lighting per controller, keyed by controller id. Absent = <see cref="NollieStandaloneSettings"/>'s defaults.</summary>
    public Dictionary<string, NollieStandaloneSettings> Standalone { get; set; } = new();
}

/// <summary>
/// What a Nollie board runs on its own once Nexus lets go of it (service
/// stop, Nexus Control off): a colour it holds, or its built-in effect.
/// </summary>
public sealed class NollieStandaloneSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public const string ModeStatic = "static";
    public const string ModeBuiltIn = "builtin";

    /// <summary>"static" or "builtin".</summary>
    public string Mode { get; set; } = ModeStatic;
    /// <summary>"#RRGGBB" held in static mode; the default is off.</summary>
    public string Color { get; set; } = "#000000";
}

public sealed class CorsairSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Put the LCD dark while the PC is locked and restore <see cref="LcdBrightness"/> on unlock; the stored brightness is never changed.</summary>
    public bool SleepWhenLocked { get; set; } = true;
    public string? LcdSelectedMediaId { get; set; }
    /// <summary>LCD brightness 0-100. 0 = display off, 100 = maximum.</summary>
    public byte LcdBrightness { get; set; } = 100;
    /// <summary>LCD rotation: 0 = 0 deg, 1 = 90 deg, 2 = 180 deg, 3 = 270 deg.</summary>
    public byte LcdRotation { get; set; }
    /// <summary>Media stored in the LCD's flash and shown while no host drives it; null = the coolant screen.</summary>
    public string? LcdDeviceMediaId { get; set; }
    /// <summary>USB serial (or HID path) of the LINK hub that owns the unqualified "corsair:ch{N}" ids.</summary>
    public string? PrimaryHubKey { get; set; }
}

/// <summary>
/// How a multi-channel lighting hub's physical channels collapse into logical
/// devices. <see cref="Mirror"/> broadcasts one device to every active port;
/// <see cref="CombineRings"/> (ring hubs only) makes a port's inner+outer rings
/// one device (its 1-zone default partition) instead of two. Both are starting
/// points - the user re-zones each device on top.
/// </summary>
public sealed class HubCompositionSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Mirror { get; set; }
    public bool CombineRings { get; set; }
}

public sealed class AuthSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    [SupportBundleSecret]
    public string Token { get; set; } = "";
    /// <summary>
    /// Whether Nexus is reachable from the local subnet on Windows networks
    /// marked as Public. True by default (existing installs upgrade with it on).
    /// When true, Windows Firewall keeps Private+Domain unrestricted and adds a
    /// LocalSubnet-scoped rule for Public; when false, the Public rule is removed.
    /// </summary>
    public bool AllowPublicNetworkLocalSubnet { get; set; } = true;

    public List<PanelPhoneSessionToken> PanelPhoneSessions { get; set; } = new();
    /// <summary>
    /// Master killswitch for the Pair Remote feature. When false, any
    /// request authenticated via a phone-session cookie/bearer is rejected
    /// with 403 RemoteDisabled and every active phone-session WebSocket is
    /// closed. Paired devices remain in <see cref="PanelPhoneSessions"/> so
    /// they can resume automatically when the switch goes back on. Workstation-level.
    /// </summary>
    public bool RemoteControlEnabled { get; set; } = InstallDefaults.Auth.RemoteControlEnabled;

    /// <summary>
    /// Opt-in cloud-relay transport. When true AND
    /// <see cref="RemoteControlEnabled"/> is also true, the service holds one
    /// outbound relay socket per paired phone session so the panel can connect
    /// when both ends have internet but cannot reach each other on the LAN
    /// (hotel / client-isolated Wi-Fi). Default OFF for cost + privacy: the
    /// relay forwards opaque end-to-end-encrypted frames and never parses
    /// payloads, but holding the socket still costs bandwidth, so the user
    /// turns it on deliberately in the Pair Remote modal. Workstation-level.
    /// </summary>
    public bool RelayEnabled { get; set; }

    /// <summary>
    /// Controls whether the iOS companion app can find this host via
    /// Bonjour / mDNS over Wi-Fi. AirDrop-style three-state preference:
    /// <c>"never"</c>, <c>"always"</c> (default), or <c>"until"</c> with
    /// <see cref="PairBroadcastSettings.UntilUnixSeconds"/> set to the
    /// expiry. The QR + manual pair-code flows are unaffected.
    /// </summary>
    public PairBroadcastSettings PairBroadcast { get; set; } = new();

    /// <summary>Stored Nexus cloud accounts (register/login via /cloud/...). Refresh tokens live here; access tokens are memory-only. Workstation-level.</summary>
    public List<CloudAccountRecord> CloudAccounts { get; set; } = new();

    /// <summary>Id of the currently active cloud account, or null when logged out of all. Must match the <see cref="CloudAccountRecord.AccountId"/> of an entry in <see cref="CloudAccounts"/>.</summary>
    [SupportBundleSecret]
    public string? ActiveCloudAccountId { get; set; }

    /// <summary>The cloud account the local profile library belongs to; survives logout, null until the first account adopts it. Install-scoped, never profile-synced.</summary>
    [SupportBundleSecret]
    public string? LibraryOwnerAccountId { get; set; }

    /// <summary>The account whose edits are held out of the owner's profile; lives in settings.json so it travels with the held edits.</summary>
    [SupportBundleSecret]
    public string? LibraryHeldFor { get; set; }

    /// <summary>Names the staging directory of a library swap whose owner change is already stored; boot finishes the swap, then clears it.</summary>
    public string? LibrarySwapPending { get; set; }
}

/// <summary>
/// One stored Nexus cloud account/session on this machine. The service is the
/// token holder: <see cref="RefreshToken"/> is the only credential persisted
/// (access tokens are 15 min JWTs kept in memory only, re-derived via refresh
/// on restart). <see cref="ProfileSync"/> tracks the last known-synced state
/// per profile so a restart can resume without re-downloading unchanged data
/// or mistaking a stale local copy for a fresh edit.
/// </summary>
public sealed class CloudAccountRecord
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    [SupportBundleSecret]
    public string AccountId { get; set; } = "";
    [SupportBundleSecret]
    public string Email { get; set; } = "";
    [SupportBundleSecret]
    public string Username { get; set; } = "";
    [SupportBundleSecret]
    public string AvatarLarge { get; set; } = "";
    [SupportBundleSecret]
    public string AvatarSmall { get; set; } = "";
    public bool IsPrivate { get; set; }
    public bool EmailVerified { get; set; }
    [SupportBundleSecret]
    public string RefreshToken { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string LastSyncAt { get; set; } = "";

    /// <summary>Per-profile sync bookkeeping, keyed by profileId (shared between local id and cloud id - pulled profiles adopt the cloud id).</summary>
    public Dictionary<string, CloudProfileSyncRecord> ProfileSync { get; set; } = new();
}

/// <summary>
/// Last known-synced state for one profile under one cloud account.
/// <see cref="LastSyncedHash"/> is the SHA-256 of the exported profile payload
/// at <see cref="Revision"/> - comparing it to the current local export is how
/// <c>CloudSyncDecision</c> tells "clean" (matches) from "dirty" (differs)
/// without persisting the full payload a second time.
/// </summary>
public sealed class CloudProfileSyncRecord
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Revision { get; set; }
    public string LastSyncedAt { get; set; } = "";
    public string LastSyncedHash { get; set; } = "";

    /// <summary>Digest of the PC setup record as last attached to a push of this profile; empty when none was. Only a manual Back up compares it.</summary>
    public string LastPushedSetupHash { get; set; } = "";

    /// <summary>Same as <see cref="LastPushedSetupHash"/> for the cooling layout document.</summary>
    public string LastPushedCoolingHash { get; set; } = "";
}

public sealed class PairBroadcastSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>"never" | "always" | "until"</summary>
    public string Mode { get; set; } = "always";

    /// <summary>
    /// Expiry timestamp (Unix seconds, UTC) for the <c>"until"</c> mode.
    /// Ignored for other modes. When <c>Mode == "until"</c> and the
    /// current time exceeds this value, the broadcast is treated as off
    /// and the next setting write should revert <c>Mode</c> to <c>"never"</c>.
    /// </summary>
    public long UntilUnixSeconds { get; set; }
}

public sealed class SentrySettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>True while Sentry is waiting for input on a locked PC. Survives restarts; an unlock clears it.</summary>
    public bool Armed { get; set; }

    /// <summary>Epoch ms of the last alert the cloud accepted or rate-limited. Null until one has gone out. Drives the one-alert-per-hour cooldown.</summary>
    public long? LastAlertAt { get; set; }
}

/// <summary>See <see cref="NexusSettings.LogitechSpeaker"/>.</summary>
public sealed class LogitechSpeakerSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>The subwoofer level (0-100) last set from Nexus; null until then, so a level set elsewhere is left alone.</summary>
    public int? SubwooferLevel { get; set; }
    /// <summary>The preset the current EQ bands came from; null once a band was moved by hand.</summary>
    public string? EqPreset { get; set; }
    public List<LogitechEqPreset> CustomPresets { get; set; } = new();
}

/// <summary>A named ten-band EQ, dB per band.</summary>
public sealed class LogitechEqPreset
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Name { get; set; } = "";
    public List<float> Bands { get; set; } = new();
}

/// <summary>Where a phone's Sentry alerts are pushed, as the phone's panel page registered it. Title and body are already translated; <c>{pc}</c> is filled at send time.</summary>
public sealed class PanelPhonePushTarget
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Platform { get; set; } = "";
    [SupportBundleSecret]
    public string Token { get; set; } = "";
    public string Environment { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
}

public sealed class PanelPhoneSessionToken
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Push target for Sentry alerts. Lives and dies with the session: unpair and revoke remove the record, and this with it.</summary>
    [SupportBundleSecret]
    public PanelPhonePushTarget? PushTarget { get; set; }

    public string Id { get; set; } = "";
    [SupportBundleSecret]
    public string Hash { get; set; } = "";
    [SupportBundleSecret]
    public string Name { get; set; } = "";

    /// <summary>
    /// Device class frozen at claim time (e.g. "iPad", "Android tablet"). Unlike
    /// <see cref="Name"/>, it is never overwritten by a user rename, so the
    /// session list can show the original class alongside a custom name. Set from
    /// the client-detected label when present, else the UA descriptor. Empty for
    /// sessions claimed before this field existed - those fall back to the UA.
    /// </summary>
    public string DeviceType { get; set; } = "";
    public string UserAgent { get; set; } = "";
    public string RemoteAddress { get; set; } = "";
    public string DeviceFingerprint { get; set; } = "";

    /// <summary>
    /// Client-provided stable device id (a UUID the phone/app persists across
    /// re-pairings). Used to dedup authorized sessions on the relay path, where
    /// there is no usable client IP/UA and so <see cref="DeviceFingerprint"/> is
    /// empty: re-pairing the same device replaces its prior session instead of
    /// accumulating duplicates. Empty for legacy sessions and for clients that
    /// do not send one - those fall back to fingerprint-only dedup.
    /// </summary>
    public string DeviceId { get; set; } = "";
    public long CreatedAt { get; set; }
    public long LastSeenAt { get; set; }
    /// <summary>
    /// True when the session was claimed over HTTPS (native iOS app, SPKI
    /// pinned). False when claimed over plain HTTP (browser fallback). HTTP
    /// sessions get a shorter idle TTL and a hard IP+UA bind on every
    /// request; HTTPS sessions keep the legacy 30-day idle behavior because
    /// transport-level pinning already covers the threat.
    /// </summary>
    public bool ClaimedOverHttps { get; set; } = true;

    /// <summary>
    /// Per-device permission for power actions (lock/sleep/shutdown/restart/logout).
    /// Defaults to <c>true</c> for newly paired sessions; <c>null</c> means a legacy
    /// session persisted before this field existed and is also treated as allowed.
    /// Can be revoked per device via <c>POST /panel/phone/sessions/{id}/permissions</c>.
    /// </summary>
    public bool? AllowPower { get; set; }

    /// <summary>
    /// Per-device permission for OS screen capture / screen record triggers.
    /// Defaults to <c>true</c> for newly paired sessions; <c>null</c> means a legacy
    /// session persisted before this field existed and is also treated as allowed.
    /// Can be revoked per device via <c>POST /panel/phone/sessions/{id}/permissions</c>.
    /// </summary>
    public bool? AllowScreenCapture { get; set; }

    /// <summary>
    /// Base64 (standard, padded) of the relay root key for this session,
    /// derived at claim time from the transient plaintext session token via
    /// HKDF (<c>nexus-relay-root-v1</c>). The token itself is never stored
    /// (only its <see cref="Hash"/>), so this is the one place the relay
    /// client can recover the per-session E2E key without the token. The
    /// browser client re-derives the same root from the token it holds, so the
    /// relay (a dumb byte-forwarder) never sees either. Empty for sessions
    /// claimed before the relay feature shipped - those simply can't relay
    /// until they re-pair, which is the correct fail-closed behavior.
    /// </summary>
    [SupportBundleSecret]
    public string RelayKey { get; set; } = "";
}

/// <summary>RGBA color used in firmware lighting + animations. Bytes for RGB, double for A (0..1).</summary>
public sealed class RgbaColor
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public byte R { get; set; }
    public byte G { get; set; }
    public byte B { get; set; }
    public double A { get; set; } = 1.0;
}

/// <summary>
/// OTA self-update preferences. Adding fields is schema-safe; no SchemaVersion bump needed.
/// </summary>
public sealed class UpdateSettings : System.Text.Json.Serialization.IJsonOnDeserialized
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    void System.Text.Json.Serialization.IJsonOnDeserialized.OnDeserialized() => Nexus.Service.Persistence.UnknownFields.Drop(ExtensionData, "autoUpdateDisabled");

    /// <summary>
    /// Auto-update behavior: "notify" (detect only), "download" (stage but don't install),
    /// "always" (download and install automatically). Default "always".
    /// </summary>
    public string UpdateMode { get; set; } = "always";

    /// <summary>"production" or "beta". Production maps to the GitHub latest-release
    /// endpoint (excludes prereleases); beta picks the highest prerelease and never
    /// a stable.</summary>
    public string UpdateChannel { get; set; } = "production";

    /// <summary>
    /// Version tag the user last dismissed ("Later") the auto-update popup for.
    /// Prevents the popup from re-appearing for the same version after dismissal.
    /// </summary>
    public string LastDismissedUpdateVersion { get; set; } = "";

    /// <summary>
    /// Version string of the build that last ran. Used to detect a new-build
    /// first run (OTA or fresh install) so UpdateChannel can be derived from
    /// the build's prerelease status instead of erasing a manual channel choice
    /// on every restart.
    /// </summary>
    public string LastRunVersion { get; set; } = "";
}

/// <summary>ROG Astral Power Detector settings; also the wire shape of the Astral state's settings. Limits are fixed, a ROG Equalizer cable raises them. Both shutdowns are off until the user turns them on.</summary>
public sealed class AstralSettings
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public bool Alerts { get; set; } = true;
    public bool Equalizer { get; set; }
    public bool OvercurrentShutdown { get; set; }
    public int OvercurrentSeconds { get; set; } = 60;
    public int CountdownSeconds { get; set; } = 60;
    public bool CriticalShutdown { get; set; }
}

/// <summary>Body of POST /astral/settings: only the fields present change.</summary>
public sealed class AstralSettingsPatch
{
    public bool? Alerts { get; set; }
    public bool? Equalizer { get; set; }
    public bool? OvercurrentShutdown { get; set; }
    public int? OvercurrentSeconds { get; set; }
    public int? CountdownSeconds { get; set; }
    public bool? CriticalShutdown { get; set; }
}

/// <summary>One card's Level Sense calibration: smoothed X, Y and Z angles in degrees and when it was taken (Unix ms).</summary>
public sealed class AstralCalibration
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public long CalibratedAtMs { get; set; }
}
