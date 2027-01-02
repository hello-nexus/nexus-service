using System.Collections.Generic;

namespace Nexus.Service.Models.Devices;

// ----- /devices/all - unified device list -----

public sealed class DeviceListItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public bool Connected { get; set; }
    public string FirmwareVersion { get; set; } = "";
    /// <summary>Firmware-catalog key for available-version lookup. Equals Id for most devices; the connected variant ("q60"/"q80") for Q-series.</summary>
    public string FirmwareType { get; set; } = "";
    /// <summary>True when Nexus is allowed to claim/control this device. False means Nexus still detects it but never opens its port/handle.</summary>
    public bool NexusControlEnabled { get; set; } = true;
    /// <summary>True only for first-party handlers whose gate does something: claiming the device through a gate-honoring connection worker, or starting/stopping the vendor driver process that drives it. False when the switch would gate nothing - a plugin handler managing its own hardware - and the UI hides it.</summary>
    public bool SupportsNexusControl { get; set; }
    /// <summary>True for a Nexus Control device whose support is experimental (<see cref="Nexus.Service.Devices.DeviceControlPolicy.IsExperimental"/>). Drives the "Experimental" badge in the UI. Always false when SupportsNexusControl is false.</summary>
    public bool Experimental { get; set; }
    /// <summary>True for an experimental device on a stable build (<see cref="Nexus.Service.Devices.DeviceControlPolicy.RequiresBeta"/>): Nexus Control stays off and cannot be turned on. Always false when SupportsNexusControl is false.</summary>
    public bool RequiresBeta { get; set; }
    /// <summary>Short code for a partial-detection issue (e.g. "usb-disconnected"), or null when there is nothing to flag.</summary>
    public string? Warning { get; set; }
    /// <summary>"ok" or "missing" for a catalog touch panel: "missing" means its display is attached and its touch digitizer, once seen with that display model on this PC, has stayed absent past the debounce window (Windows only). Omitted when the panel is not attached or its digitizer was never seen with it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TouchState { get; set; }
    /// <summary>ConflictAppCatalog id of the third-party app that competes with this device (e.g. "icue", "lian-li-l-connect"), or null when none maps. Drives the device page's "close the app first" gate.</summary>
    public string? ConflictAppId { get; set; }
    /// <summary>False when the device's controls live on shared pages (Cooling/Lighting), so the sidebar omits its row rather than linking to an empty page.</summary>
    public bool HasPage { get; set; } = true;
    /// <summary>Interface the device hangs off: "usb" for every handler holding a USB handle, "smbus" for the chipset bus. A USB device is exclusive to whoever opens it, a shared bus is not, which is why turning Nexus Control off for one also stops its monitoring. Absent on an older service, which the UI reads as "usb".</summary>
    public string Bus { get; set; } = "usb";
    /// <summary>"failing" while this handler's controlled hardware writes fail in a sustained way (see LightingWriteHealth). Omitted from the wire when healthy.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WriteHealth { get; set; }
}

/// <summary>Body for POST /devices/control.</summary>
public sealed class DeviceControlRequest
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; }
}

// ----- /devices/firmware/status - current vs bundled-available firmware -----

public sealed class FirmwareStatusItem
{
    /// <summary>Device id matching IDeviceHandler.Id (e.g. "np50", "cnvs", "fan-hub"). Identity + icon key.</summary>
    public string DeviceType { get; set; } = "";
    /// <summary>Firmware-catalog key (connected variant, e.g. "cnvs-left", "q60"). Pass this to the flash endpoint.</summary>
    public string FirmwareType { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    /// <summary>Version the connected device reports, or empty when not yet read.</summary>
    public string CurrentVersion { get; set; } = "";
    /// <summary>Newest version bundled in this build for the device.</summary>
    public string AvailableVersion { get; set; } = "";
    /// <summary>True when the bundled version is strictly newer than the device's current version.</summary>
    public bool UpdateAvailable { get; set; }
    /// <summary>
    /// True when the available version could not be determined at all - the remote
    /// manifest fetch failed (offline host, CDN blip). Distinct from
    /// <see cref="UpdateAvailable"/> = false, which means "checked, nothing newer".
    /// Without the distinction a panel that needs its app installed renders as an
    /// inert "unknown" row with no action, because both states arrive as an empty
    /// <see cref="AvailableVersion"/>.
    /// </summary>
    public bool AvailableUnknown { get; set; }
    /// <summary>All bundled versions for this device's connected variant (newest first).</summary>
    public List<string> AvailableVersions { get; set; } = new();
    /// <summary>
    /// Every image the connected device can be flashed with - including
    /// sibling-variant images (e.g. a Gen1 CNVS can also take the Gen2 image).
    /// Drives the dev-only picker so cross-branch testing is possible; the prod
    /// Install path never uses these.
    /// </summary>
    public List<FlashableImage> DevImages { get; set; } = new();
    /// <summary>True on the row for a device stuck in its bootloader after an interrupted update.</summary>
    public bool NeedsRecovery { get; set; }
    /// <summary>
    /// "identifying" (reading the device), "ready" (FirmwareType identified, image bundled;
    /// recover via POST /devices/firmware/recover), "choose" (the user picks from
    /// <see cref="RecoveryCandidates"/>; FirmwareType stays empty) or "unsupported"; empty on normal rows.
    /// </summary>
    public string RecoveryState { get; set; } = "";
    /// <summary>
    /// Only when <see cref="RecoveryState"/> is "choose": the products the stranded board may be,
    /// the first one likeliest. Pass the chosen <see cref="RecoveryCandidate.FirmwareType"/> and
    /// <see cref="RecoveryCandidate.Version"/> to POST /devices/firmware/recover.
    /// </summary>
    public List<RecoveryCandidate> RecoveryCandidates { get; set; } = new();
    /// <summary>
    /// On the row of the device now running an image the user chose during a recovery: the other
    /// products it can be flashed back to via POST /devices/firmware/recover-again. Empty otherwise,
    /// and after a service restart.
    /// </summary>
    public List<RecoveryCandidate> RecoverAgain { get; set; } = new();
}

public sealed class RecoveryCandidate
{
    /// <summary>Firmware-catalog key.</summary>
    public string FirmwareType { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Latest bundled version.</summary>
    public string Version { get; set; } = "";
}

public sealed class FlashableImage
{
    /// <summary>Firmware-catalog key for this image (pass to the flash endpoint).</summary>
    public string FirmwareType { get; set; } = "";
    public string Version { get; set; } = "";
}

// ----- /devices/firmware/flash - flash orchestration -----

public sealed class FlashRequest
{
    /// <summary>Firmware-catalog key to flash (the connected variant, e.g. "cnvs-left").</summary>
    public string DeviceType { get; set; } = "";
    /// <summary>Bundled version to flash. Any bundled version is allowed (dev downgrade).</summary>
    public string Version { get; set; } = "";
}

/// <summary>
/// Global flash progress. A single flash runs at a time; the UI polls this so
/// progress survives tab navigation (it's server-side state, not component state).
/// </summary>
public sealed class FlashStatusDto
{
    public bool Active { get; set; }
    public string DeviceType { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>idle | preparing | entering-dfu | waiting-dfu | downloading | verifying | finalizing | done | failed</summary>
    public string Phase { get; set; } = "idle";
    public int Percent { get; set; }
    public string Message { get; set; } = "";
    public bool Success { get; set; }
    public string Error { get; set; } = "";
}

public sealed class FlashStartResponse : ApiResponse
{
    public bool Started { get; set; }
    /// <summary>
    /// Machine code for a refused recovery (see <see cref="RecoveryRefusal"/>); empty otherwise.
    /// <see cref="ApiResponse.Msg"/> stays English for logs.
    /// </summary>
    public string Reason { get; set; } = "";
}

// ----- /devices/usb/all - raw USB device list with full details -----

public sealed class UsbDeviceDetail
{
    public string VendorId { get; set; } = "";   // "0x3402"
    public string ProductId { get; set; } = "";  // "0x0BFF"
    public string Name { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string Serial { get; set; } = "";
    public string Location { get; set; } = "";
    public string Class { get; set; } = "";
    public string Speed { get; set; } = "";
    public string Driver { get; set; } = "";
    public string HardwareId { get; set; } = "";
}

// ----- /devices endpoints -----

public class GetCnvsSettingsResponse : ApiResponse
{
    public bool PlayAnimation { get; set; }
    public bool PlayWhenPCOff { get; set; }
    /// <summary>Reported CNVS firmware version (e.g. "1.0.2.2"), or empty when not yet probed / device offline.</summary>
    public string FirmwareVersion { get; set; } = "";
    /// <summary>
    /// True when the firmware honors the FF DC 07 / FF DC 08 settings
    /// commands (introduced in CNVS firmware v1.0.2.1 - see
    /// hyte-refs protocol doc CNVS/stm32-commands.md §3). The UI gates the
    /// two toggles on this: when false (older firmware) the writes silently
    /// no-op, so the toggles are disabled with a "Requires CNVS firmware
    /// 1.0.2.1+" hint.
    /// </summary>
    public bool SettingsSupported { get; set; }
}

public class SetCnvsSettingsBody
{
    public bool PlayAnimation { get; set; }
    public bool PlayWhenPCOff { get; set; }
}

public class MoboChannel
{
    public string Name { get; set; } = "";
    public int Max { get; set; }
    public int Count { get; set; }
}

public class SetChannel
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

public class CheckFirmwareFunctionBody
{
    public string Type { get; set; } = "";
    public string Version { get; set; } = "";
    public string FirmwareFunction { get; set; } = "";
}

// ----- /devices/lighting-devices -----

public class LightingDevice
{
    public string Id { get; set; } = "";
    /// <summary>The device byte the /lighting/output frame tags this device's LEDs with. Null when the engine has no frame for the device. Reassigned when the engine device set is rebuilt, so refetch on the lighting topic.</summary>
    public int? FrameIndex { get; set; }
    /// <summary>What the UI shows: the user's custom name when the card has been renamed, the hardware name otherwise.</summary>
    public string Name { get; set; } = "";
    /// <summary>The hardware name <see cref="Name"/> replaced, set only on a renamed card. Null means <see cref="Name"/> IS the hardware name.</summary>
    public string? OriginalName { get; set; }
    /// <summary>Retail brand of the card's hardware, for UI titles; null when unknown. Never the user's rename.</summary>
    public string? Brand { get; set; }
    /// <summary>Custom name for the group this card sits under, set only when <see cref="ParentDeviceId"/> itself has been renamed. The group header is otherwise derived from the members' hardware names.</summary>
    public string? ParentName { get; set; }
    /// <summary>Custom name for the DEVICE this card is a zone of, set only when <see cref="DeviceId"/> itself has been renamed. Carries a split card's header name, which belongs to no single card.</summary>
    public string? DeviceName { get; set; }
    public string Type { get; set; } = "";
    public string IconType { get; set; } = "";
    public bool LedsOn { get; set; }
    /// <summary>False when the user marked this device not controlled: Nexus stops pushing frames to it entirely so firmware/vendor lighting can take over. Distinct from <see cref="LedsOn"/> (power off still streams black).</summary>
    public bool Controlled { get; set; } = true;
    /// <summary>True when the device can hold its colors in onboard memory (Galleon 100 SD keyboard). The web shows the "Save colors to the keyboard" toggle only then; omitted from the wire otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SaveToDeviceSupported { get; set; }
    /// <summary>True while the toggle is on: a static look is held in hardware mode and written to the board, an animated look streams live. Omitted when false.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SavedToDevice { get; set; }
    /// <summary>True when an animated effect can stream live while the device keeps a still the user saves on request (Galleon 100 SD keyboard). Omitted otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SaveStillSupported { get; set; }
    /// <summary>Set while the toggle is on (<see cref="SavedToDevice"/> stays true) but the keyboard cannot hold the colors, so Nexus streams live instead: "foreign-host" (another program holds the command interface), "write-failed" (writes gave up), "write-cap" (write limit reached) or "animated" (an animated effect streams live; a still is saved on request). Omitted otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SavedToDeviceReason { get; set; }
    public int Brightness { get; set; }
    public float Hue { get; set; }
    public float Saturation { get; set; }
    /// <summary>True when the device honors a user update-rate cap (OpenRGB devices and the MK11).</summary>
    public bool RateCapSupported { get; set; }
    /// <summary>The user's cap in updates per second. Null means no cap.</summary>
    public int? MaxRateHz { get; set; }
    /// <summary>The cap in updates per second the device runs at until the user picks one. Null means none.</summary>
    public int? DefaultMaxRateHz { get; set; }
    /// <summary>The fastest cap this device accepts in Hz; null when any is allowed.</summary>
    public int? MaxRateCeilingHz { get; set; }
    /// <summary>True when the device shows an animated look as one paused frame (the MEK 4).</summary>
    public bool StaticOnly { get; set; }
    /// <summary>How the card's LEDs read the canvas: "led" (a small spot, the default), "nearest", "rows" or "columns" (the mean of the LED's nearest-LED cell, the last two with the cells stretched into bands).</summary>
    public string Sampling { get; set; } = Nexus.Service.Lighting.Engine.SamplingModes.Led;
    /// <summary>How the card's LED combines the canvas pixels it reads: "standard" (plain mean, the default), "vivid" (linear-light mean) or "ignore-black" (mean of the non-near-black pixels).</summary>
    public string ColorSampling { get; set; } = Nexus.Service.Lighting.Engine.ColorSamplings.Standard;
    /// <summary>Area sampling cells: one polygon per LED (exactly <see cref="LedCount"/> entries), each <c>[u,v,u,v,...]</c> vertices in order in the card's normalized unrotated frame space, v down. Empty for a disabled LED or one past the draft count. Null when <see cref="Sampling"/> is "led".</summary>
    public float[][]? AreaCells { get; set; }
    public int LedCount { get; set; }
    /// <summary>Number of the card's LEDs not disabled in the resolved layout (applied mapping's disabled set layered under user overrides, which win in both directions). Equals <see cref="LedCount"/> when no disable data exists.</summary>
    public int EnabledLedCount { get; set; }
    /// <summary>Card-local LEDs held on a colour (see LedColorLockTracker). Null when none is.</summary>
    public List<LedColorEntry>? LedColors { get; set; }
    /// <summary>The locks as the card strip shows them, one "#rrggbb" or "" per column (see LedColorStrip). Null when no column shows one.</summary>
    public List<string>? LedColorStrip { get; set; }
    public float CanvasX { get; set; }
    public float CanvasY { get; set; }
    public float CanvasW { get; set; } = 80;
    public float CanvasH { get; set; }
    public int CanvasRotation { get; set; }
    /// <summary>Set only for motherboard zone cards. Points at the parent OpenRGB device id (e.g. "openrgb-0") so the UI can group zones under a motherboard header.</summary>
    public string? ParentDeviceId { get; set; }
    /// <summary>Set only for motherboard zone cards. Zone index within the parent OpenRGB device (0..N-1).</summary>
    public int? ZoneIndex { get; set; }
    /// <summary>"single", "linear", or "matrix" - zone layout type reported by OpenRGB. Null for non-zone devices.</summary>
    public string? ZoneType { get; set; }
    /// <summary>True when the ARGB zone supports live resize via OpenRGB's RESIZEZONE opcode. Drives whether the UI shows the LED-count editor.</summary>
    public bool ZoneResizable { get; set; }
    /// <summary>Cross-install hardware fingerprint for community mapping lookup (see DeviceKeyComputer). Empty when the device cannot be fingerprinted; the mapping UI hides itself then.</summary>
    public string DeviceKey { get; set; } = "";
    /// <summary>Owning device for the device-level settings modal (zone editor routing target). Equals <see cref="Id"/> for single-zone standalone devices and non-partitionable cards.</summary>
    public string DeviceId { get; set; } = "";
    /// <summary>True when the owning device supports user zone partitions, including an ARGB port whose zones are the chain the user declared. False for smart lights, 1-LED devices, and any card whose provider builds a fixed list rather than resolving zones, so the UI hides zone management there.</summary>
    public bool ZoneCustomizable { get; set; }
    /// <summary>ConflictAppCatalog ids of the third-party apps that compete with Nexus for this card's hardware (see <see cref="Nexus.Service.Conflicts.ConflictDeviceOwnership"/>). Empty when none maps, and always empty on a card that carries <see cref="ControlHandlerId"/>.</summary>
    public List<string> ConflictAppIds { get; set; } = new();
    /// <summary>Id of the curated device handler whose Nexus Control gate claims this card's hardware (Lian Li / Corsair hubs). The conflict UI folds such cards into that handler's row, since turning the gate off disconnects the provider and drops the cards. Null for OpenRGB, smart-light and Hyte/iBUYPOWER cards.</summary>
    public string? ControlHandlerId { get; set; }
    /// <summary>Set when the card's lighting is set on its device page rather than by the Lighting page: <see cref="ReasonFirmware"/> (an effect the device plays itself) or <see cref="ReasonArgbInput"/> (follows a motherboard ARGB header). The engine has no structure or frame for such a card. Null when the Lighting page drives it; omitted from the wire then, because the HTTP options write nulls and the web reads a present null as a device-page card.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DevicePageReason { get; set; }

    /// <summary>Curated handler id of the device page that sets this card's lighting, when it is not <see cref="ParentDeviceId"/>'s: a board header chain of Lian Li TL fans while they play their own effect. Omitted from the wire otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DevicePageId { get; set; }

    /// <summary>"failing" while the card's hardware writes fail in a sustained way (see LightingWriteHealth). Omitted from the wire when healthy, so a build that predates it reads absent as healthy.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WriteHealth { get; set; }

    /// <summary>True on a keyboard whose volume dial is dead while Nexus drives its lighting; omitted from the wire otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LightingStopsVolumeDial { get; set; }

    public const string ReasonFirmware = "firmware";
    public const string ReasonArgbInput = "argbInput";
}

public class GetLightingDevicesResponse
{
    public bool IsInit { get; set; }
    public List<LightingDevice> Devices { get; set; } = new();
    /// <summary>User-made card groups, in display order. Rides the device list so the page needs no second fetch and the lighting topic already refreshes it.</summary>
    public List<Nexus.Service.Persistence.DeviceGroup> Groups { get; set; } = new();
    /// <summary>Cards stacked on one canvas frame and one selection, riding the list the same way.</summary>
    public List<Nexus.Service.Persistence.DeviceGroup> Stacks { get; set; } = new();
    /// <summary>The active profile the layouts above were read under, so a response that straddled a profile switch is detectable. Omitted when unset.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ActiveProfileId { get; set; }
}

/// <summary>POST /devices/lighting-devices/max-rate. A null <see cref="MaxRateHz"/> removes the cap.</summary>
public class SetLightingDeviceMaxRateBody
{
    public string Id { get; set; } = "";
    public int? MaxRateHz { get; set; }
}

/// <summary>Response of POST /devices/lighting-devices/{id}/led-preview-layout: the envelope plus the draft layout's area cells (see <see cref="LightingDevice.AreaCells"/>), null when the card is not area sampled.</summary>
public class LedPreviewLayoutResponse : Nexus.Service.Models.ApiResponse
{
    public float[][]? AreaCells { get; set; }
}

/// <summary>POST /devices/lighting-devices/sampling. <see cref="Mode"/> is one of "led", "nearest", "rows", "columns".</summary>
public class SetLightingDeviceSamplingBody
{
    public string Id { get; set; } = "";
    public string Mode { get; set; } = "";
}

/// <summary>POST /devices/lighting-devices/color-sampling. <see cref="Mode"/> is one of "standard", "vivid", "ignore-black".</summary>
public class SetLightingDeviceColorSamplingBody
{
    public string Id { get; set; } = "";
    public string Mode { get; set; } = "";
}

/// <summary>Whole-list replace for the user-made groups; the client owns order and membership.</summary>
public class SetDeviceGroupsBody
{
    public List<Nexus.Service.Persistence.DeviceGroup> Groups { get; set; } = new();
}

/// <summary>Whole-list replace for the device stacks; the client owns membership.</summary>
public class SetDeviceStacksBody
{
    public List<Nexus.Service.Persistence.DeviceGroup> Stacks { get; set; } = new();
}

public class SetLightingDevicePowerBody { public string Id { get; set; } = ""; public bool On { get; set; } }
public class SetLightingDeviceControlledBody
{
    public string Id { get; set; } = "";
    public bool Controlled { get; set; }
    /// <summary>Set by a client that showed the card's volume dial notice; without it a keyboard held off for its dial is not turned on.</summary>
    public bool VolumeDialNoticeShown { get; set; }
}
/// <summary>POST /devices/lighting-devices/save-to-device. <see cref="Id"/> is the owning device id (the card's <c>deviceId</c>).</summary>
public class SetLightingDeviceSaveToDeviceBody { public string Id { get; set; } = ""; public bool Enabled { get; set; } }
/// <summary>POST /devices/lighting-devices/still/preview and /still/save. <see cref="Token"/> names the previewed capture (save only).</summary>
public class GalleonStillBody { public string Id { get; set; } = ""; public string Token { get; set; } = ""; }
/// <summary>One key of a still preview: its position (0..1) and its color live and as saved.</summary>
public class GalleonStillKeyDto { public float U { get; set; } public float V { get; set; } public string Live { get; set; } = ""; public string Saved { get; set; } = ""; }
/// <summary>A still preview or save outcome. <see cref="Error"/> is a stable code, null on success.</summary>
public class GalleonStillResponse
{
    public string? Error { get; set; }
    public string? Token { get; set; }
    /// <summary>The saved colors, most keys first.</summary>
    public List<string>? Colors { get; set; }
    public List<GalleonStillKeyDto>? Keys { get; set; }
    /// <summary>The keyboard already held these colors; nothing was written.</summary>
    public bool Unchanged { get; set; }
}
/// <summary>Rename one lighting card. An empty name clears the rename and the card falls back to its hardware name.</summary>
public class SetLightingDeviceNameBody { public string Id { get; set; } = ""; public string Name { get; set; } = ""; }
public class SetLightingDeviceBrightness { public string Id { get; set; } = ""; public int Brightness { get; set; } }
public class SetLightingDeviceColor
{
    public string Id { get; set; } = "";
    public float Hue { get; set; }
    public float Saturation { get; set; }
}

/// <summary>One card's colour-tuning trim. Every value is a multiplier around
/// its neutral (1 for the channels and saturation, 0 for temperature), so an
/// all-neutral entry means the device is untouched.</summary>
public class LightingColorAdjustDto
{
    public float Red { get; set; } = 1f;
    public float Green { get; set; } = 1f;
    public float Blue { get; set; } = 1f;
    public float Temperature { get; set; }
    public float Saturation { get; set; } = 1f;
    /// <summary>Channel order the device expects on the wire; always present, "RGB" when unset.</summary>
    public string ColorOrder { get; set; } = "RGB";
}

/// <summary>GET /devices/lighting-devices/color-adjust: the trims of every card
/// that has one. Cards absent from the map are untouched - the client renders
/// neutral for them rather than needing a row per device.</summary>
public class LightingColorAdjustResponse
{
    public Dictionary<string, LightingColorAdjustDto> Adjustments { get; set; } = new();
}

/// <summary>POST /devices/lighting-devices/color-adjust. Takes a list of ids so
/// tuning a multi-device selection is one write, not one per device.
///
/// Every value is optional and only the ones sent are applied: dragging one
/// slider must not overwrite the four the user did not touch, which for a
/// multi-device scope would flatten values that differ between devices.
/// Brightness rides along so the modal's whole control set is one round trip.</summary>
public class SetLightingColorAdjustBody
{
    public List<string> Ids { get; set; } = new();
    public float? Red { get; set; }
    public float? Green { get; set; }
    public float? Blue { get; set; }
    public float? Temperature { get; set; }
    public float? Saturation { get; set; }
    /// <summary>One of <see cref="Nexus.Service.Lighting.DeviceColorAdjust.OrderNames"/>; null leaves the stored order alone.</summary>
    public string? ColorOrder { get; set; }
    public int? Brightness { get; set; }
}

/// <summary>GET /devices/lighting-devices/pins: every pinned device, keyed by id.</summary>
public class DevicePinsResponse
{
    public Dictionary<string, Nexus.Service.Persistence.DevicePin> Pins { get; set; } = new();
}

/// <summary>POST /devices/lighting-devices/pins. Pins every id the same, replacing any pin it held; a null Pin clears them.</summary>
public class SetDevicePinsBody
{
    public List<string>? Ids { get; set; }
    public Nexus.Service.Persistence.DevicePin? Pin { get; set; }
}

public class SetZoneLedCountBody { public string Id { get; set; } = ""; public int Count { get; set; } }
public class IdentifyLightingDeviceBody { public string Id { get; set; } = ""; public int DurationMs { get; set; } = 2000; }

public class SaveDeviceLayoutBody
{
    public string Id { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float W { get; set; }
    public float H { get; set; }
    public int Rotation { get; set; }
}

// ----- /devices/lighting-devices/layout-presets -----

public sealed class LayoutPresetDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public Dictionary<string, Nexus.Service.Persistence.DeviceLayout> Layouts { get; set; } = new();
    /// <summary>Apps that auto-activate this preset on focus. Always serialized
    /// so the web can tell "no bindings" from a preset it has not loaded.</summary>
    public List<PresetAppDto> Apps { get; set; } = new();
}

public sealed class PresetAppDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Resolved match key, so the client can spot the same app picked
    /// two ways (running list vs installed list) before it hits the server.</summary>
    public string ProcessName { get; set; } = "";
}

/// <summary>An app in the request that already triggers another preset.
/// Assigning it is refused rather than silently moved.</summary>
public sealed class PresetAppConflictResponse : ApiResponse
{
    public string AppName { get; set; } = "";
    public string PresetName { get; set; } = "";
}

public sealed class SetPresetAppsBody
{
    public List<PresetAppDto> Apps { get; set; } = new();
}

public sealed class LayoutPresetsResponse
{
    public List<LayoutPresetDto> Presets { get; set; } = new();
    // Always serialize; null = no preset selected. WhenWritingNull would omit it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? ActiveId { get; set; }
}

public sealed class CreateLayoutPresetBody
{
    public string Name { get; set; } = "";
    /// <summary>Reset the looks to clean-install defaults and apply them, keeping layouts, scene view and device slices; false snapshots the live state.</summary>
    public bool Fresh { get; set; }
}

public sealed class CreateLayoutPresetResponse
{
    public LayoutPresetDto? Preset { get; set; }
    public string? ActiveId { get; set; }
}

public sealed class UpdateLayoutPresetBody
{
    public string? Name { get; set; }
    public bool SaveCurrent { get; set; }
    /// <summary>Whether a SaveCurrent also overwrites the preset's per-device
    /// assignments. The undo/redo reconcile passes false: it replays geometry
    /// and power but not colours, so a blanket save would write the OTHER
    /// preset's colours over this one's. Defaults true for a plain save.</summary>
    public bool SaveDeviceLooks { get; set; } = true;
}

public sealed class SetActivePresetBody
{
    public string? Id { get; set; }
}

public sealed class DeletePresetResponse
{
    // Always serialize; null = no preset selected. WhenWritingNull would omit it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? ActiveId { get; set; }
}

// Batch-apply a full layouts map (used by undo/redo and preset load on the client).
public sealed class BatchApplyLayoutsBody
{
    public Dictionary<string, Nexus.Service.Persistence.DeviceLayout> Layouts { get; set; } = new();
}

// ----- /devices/lighting-devices/{id}/led-map -----

public sealed class LedMapResponse
{
    public string Id { get; set; } = "";
    public int LedCount { get; set; }
    public List<LedMapEntry> Leds { get; set; } = new();
    public bool HasCustomOverrides { get; set; }
    public float AspectRatio { get; set; }
    /// <summary>Named LED segments (resolved: user delta wins over the applied mapping's groups).</summary>
    public List<Nexus.Service.Lighting.Mappings.MappingGroup> Groups { get; set; } = new();
    /// <summary>Set when a community/file mapping is applied to this device.</summary>
    public AppliedMappingSummary? Applied { get; set; }
    public string DeviceKey { get; set; } = "";
}

public sealed class LedMapEntry
{
    public int Index { get; set; }
    public float U { get; set; }
    public float V { get; set; }
    public string Name { get; set; } = "";
    public string ZoneType { get; set; } = "";
    public bool IsCustom { get; set; }
    /// <summary>True when the LED is "parked" / removed from the effect mapping. The render engine writes black for these LEDs; the editor lays them out in a row below the device frame so the user can drag them back in to re-enable.</summary>
    public bool Disabled { get; set; }
}

public sealed class SaveLedMapBody
{
    public List<Nexus.Service.Persistence.LedPositionOverride> Overrides { get; set; } = new();
    public float AspectRatio { get; set; }
    /// <summary>Optional group save: null leaves the stored groups untouched (older clients), a list (even empty) replaces them.</summary>
    public List<Nexus.Service.Lighting.Mappings.MappingGroup>? Groups { get; set; }
}

public sealed class LedHighlightBody
{
    public List<int> Indices { get; set; } = new();
}

/// <summary>Locks <see cref="Indices"/> to <see cref="Color"/> ("#rrggbb"); an empty colour unlocks them.</summary>
public sealed class SetLedColorsBody
{
    public List<int>? Indices { get; set; }
    public string? Color { get; set; }
}

public sealed class LedColorEntry
{
    public int Index { get; set; }
    public string Color { get; set; } = "";
}

public sealed class LedColorsResponse
{
    public List<LedColorEntry> Leds { get; set; } = new();
}

public sealed class LedTestPatternBody
{
    public string Pattern { get; set; } = "horizontal";
}

public sealed class LedPreviewPosition
{
    public int Index { get; set; }
    public float U { get; set; }
    public float V { get; set; }
    public bool Disabled { get; set; }
}

public sealed class LedPreviewLayoutBody
{
    public int LedCount { get; set; }
    public List<LedPreviewPosition> Leds { get; set; } = new();
}

/// <summary>Registrations for hardware OpenRGB can only find when told it exists.</summary>
public sealed class OpenRgbManualDevicesResponse : ApiResponse
{
    public List<QmkDeviceDto> Qmk { get; set; } = new();
    public List<E131DeviceDto> E131 { get; set; } = new();
    /// <summary>Where an existing OpenRGB install would keep its config on this OS.</summary>
    public string ImportSourcePath { get; set; } = "";
    /// <summary>True when that file exists, so the UI can offer the import without probing.</summary>
    public bool ImportSourceAvailable { get; set; }
}

/// <summary>OpenRGB devices that have at least one user-sizable zone.</summary>
public sealed class OpenRgbZonesResponse : ApiResponse
{
    public List<OpenRgbZoneDeviceDto> Devices { get; set; } = new();
}

public sealed class OpenRgbZoneDeviceDto
{
    /// <summary>Stable OpenRGB device id (the card id of an unsplit device).</summary>
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>True for a split motherboard or port controller whose zone counts the LED map editor already owns (ZoneLedCounts), so a second editor would diverge.</summary>
    public bool SplitOwned { get; set; }
    public List<OpenRgbZoneDto> Zones { get; set; } = new();
}

public sealed class OpenRgbZoneDto
{
    /// <summary>Zone index within the device, the value the size POST takes.</summary>
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int LedCount { get; set; }
    public int LedsMin { get; set; }
    public int LedsMax { get; set; }
    /// <summary>True when the controller allows a size and advertises a range (leds_min != leds_max).</summary>
    public bool Resizable { get; set; }
    /// <summary>OpenRGB's Zone Initialization rule: sizable and never sized by a user yet.</summary>
    public bool NeedsSize { get; set; }
}

public sealed class SetOpenRgbZoneSizeBody
{
    public string DeviceId { get; set; } = "";
    public int ZoneIndex { get; set; }
    public int LedCount { get; set; }
}

public sealed class DpiStageDto
{
    public int Dpi { get; set; }
    /// <summary><c>#rrggbb</c>.</summary>
    public string Color { get; set; } = "#00ffff";
}

public sealed class SetDpiStagesBody
{
    public List<DpiStageDto>? Stages { get; set; }
}

/// <summary>Host-kept DPI stages of one mouse. See the DPI stages HTTP contract.</summary>
public sealed class DpiStagesResponse : ApiResponse
{
    public string DeviceId { get; set; } = "";
    /// <summary>The daemon keeps host DPI for this mouse and the mouse has no stages of its own; the UI shows the section only then.</summary>
    public bool Editable { get; set; }
    public int MinDpi { get; set; }
    public int MaxDpi { get; set; }
    public int StepDpi { get; set; }
    public int MaxStages { get; set; }
    /// <summary>Zero-based stage the mouse is on, -1 unknown.</summary>
    public int CurrentStage { get; set; } = -1;
    /// <summary>True when a user list is stored.</summary>
    public bool Custom { get; set; }
    public List<DpiStageDto> Stages { get; set; } = new();
    public List<DpiStageDto> Defaults { get; set; } = new();
    /// <summary>Stages a mouse reports itself; read only, non-empty only when <see cref="Editable"/> is false.</summary>
    public List<DpiStageDto> OwnStages { get; set; } = new();
    /// <summary>Set on PUT and reset: false when the daemon did not take the list yet; the service retries on its own.</summary>
    public bool? Applied { get; set; }
}

public sealed class QmkDeviceDto
{
    public string Name { get; set; } = "";
    public string UsbVid { get; set; } = "";
    public string UsbPid { get; set; } = "";
}

public sealed class E131DeviceDto
{
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public int NumLeds { get; set; }
    public int StartUniverse { get; set; } = 1;
    public int StartChannel { get; set; } = 1;
    public int KeepaliveTime { get; set; }
    public int UniverseSize { get; set; } = 512;
}

public sealed class AddQmkDeviceBody
{
    public string Name { get; set; } = "";
    public string UsbVid { get; set; } = "";
    public string UsbPid { get; set; } = "";
}

public sealed class AddE131DeviceBody
{
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public int NumLeds { get; set; }
    public int StartUniverse { get; set; } = 1;
    public int StartChannel { get; set; } = 1;
    public int KeepaliveTime { get; set; }
    public int UniverseSize { get; set; } = 512;
}

public sealed class RemoveManualDeviceBody
{
    /// <summary>"qmk" or "e131".</summary>
    public string Kind { get; set; } = "";
    /// <summary>QMK: the vid. E1.31: the ip.</summary>
    public string Key { get; set; } = "";
    /// <summary>QMK: the pid. E1.31: the start universe.</summary>
    public string Key2 { get; set; } = "";
}

/// <summary>Outcome of adopting an existing OpenRGB install's registrations.</summary>
public sealed class ImportOpenRgbConfigResponse : ApiResponse
{
    public bool SourceFound { get; set; }
    public string Path { get; set; } = "";
    public int Added { get; set; }
    public int QmkSeen { get; set; }
    public int E131Seen { get; set; }
}

public sealed class ImportOpenRgbConfigBody
{
    /// <summary>Optional override; blank uses this OS's default OpenRGB config location.</summary>
    public string Path { get; set; } = "";
}
