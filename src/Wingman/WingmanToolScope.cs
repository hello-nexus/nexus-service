using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Mcp;

namespace Nexus.Service.Wingman;

/// <summary>The tools Wingman advertises to a model. Every advertised schema is resent on each model
/// call, so tools no Wingman ask needs (event writing, memory detail covered by the
/// sensor tool) stay out. Names the registry does not hold are ignored, so one list serves every build.</summary>
public static class WingmanToolScope
{
    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal)
    {
        // Reads
        "get_system_overview", "get_sensors", "get_cooling_state", "get_lighting_state", "list_profiles",
        "get_system_specs", "list_device_settings", "get_health", "get_storage_health", "get_gpu_health", "get_conflicts", "get_update_status",
        "get_incidents", "get_temperature_history", "get_history_summary", "query_sensor_history", "query_events",
        "get_game_sessions", "query_app_history", "get_top_apps", "get_process_info", "get_screen_time", "get_scan_findings", "get_app_palette",
        // Writes
        "set_static_color", "set_brightness", "set_device_setting", "stop_lighting", "apply_lighting_scenario", "create_app_lighting_preset",
        "set_global_fan_speed", "set_fan_curve", "apply_cooling_preset", "calibrate_fans", "apply_profile", "end_process", "set_thermal_guard", "nexus_action", "create_lighting_effect",
        "list_nexus_settings", "set_nexus_setting",
        // Widget authoring: advertised only while the active provider supports authoring
        "get_widget_authoring_guide", "create_widget", "update_widget", "list_widgets", "get_widget_errors", "delete_widget", "place_widget", "render_widget",
    };

    /// <summary>Terse descriptions for the advertised tools. The full ones teach an external MCP client
    /// when to call each tool; a model that already has Wingman's prompt and the snapshot needs only
    /// what the tool does, its arguments' catch and the tool to call first. They shrink the tool
    /// block every model call re-reads. A tool without an entry keeps its own description.</summary>
    private static readonly IReadOnlyDictionary<string, string> ShortDescriptions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["get_system_overview"] = "CPU, GPU and memory load plus the active cooling preset.",
        ["get_sensors"] = "Full sensor list (value, min, max, average) for one device: cpu, gpu, memory, motherboard or storage. " +
            "A sensor's historyId (null for fans and storage) or id works as query_sensor_history's sensorId; for one drive's SMART data pass its id as 'drive'.",
        ["get_cooling_state"] = "Fan channels (ids for set_fan_curve), temperature sources, fan curves, active preset and global speed modifier.",
        ["get_lighting_state"] = "Lighting sync mode, active effect, global brightness and static color.",
        ["list_profiles"] = "Saved profiles (id, name, active). Call before apply_profile for a name you have not confirmed.",
        ["get_system_specs"] = "PC identity: name, OS, CPU, motherboard, memory, storage, GPU, monitor, network, boot time and uptime. No live load or temperature.",
        ["get_health"] = "Overall health verdict (ok, watch, act, unknown) with status and reasons per component. Call first for 'is anything wrong'.",
        ["get_storage_health"] = "Per-drive SMART health, status with reasons, flagged attributes and NVMe wear. WearPercentUsed is endurance consumed (0 new, 100+ worn); " +
            "HealthPercent is life remaining.",
        ["get_gpu_health"] = "Per-GPU driver, temperature, power, throttle reasons and TDR (driver reset) count over 30 days. NVIDIA only; An empty result means unsupported.",
        ["get_conflicts"] = "Third-party RGB, fan or peripheral apps running that compete with Nexus. Check when lighting or fan changes do not take effect.",
        ["get_update_status"] = "Nexus and device firmware versions and whether updates are available. check:true asks the update server again, at most once per 10 minutes; it never installs.",
        ["get_incidents"] = "Crash, BSOD, WHEA and GPU TDR incidents over a window in days, repeats collapsed with counts.",
        ["get_temperature_history"] = "Temperature history per component over a window in hours or one 'date': average, peak and dominant foreground app per bucket.",
        ["get_history_summary"] = "Per sensor over a window: min, max (true peak) with maxAt (slot start), average, latest. Window: minutes or from/to (ISO, offset-less = PC local time, or unix). Call first for sensor ids.",
        ["query_sensor_history"] = "One sensor as {t, avg, max} points, plus peak, peakAt (slot start, as exact as stepSeconds) and local times. Window: minutes or from/to. historyId from get_history_summary or get_sensors, or a raw cpu/gpu id.",
        ["query_events"] = "Audit log of Wingman and AI write calls and lifecycle events over a window in minutes, newest first. Shows what changed and whether it succeeded.",
        ["get_game_sessions"] = "Per-game fps rollup; with 'game' (a gameKey from it), that game's sessions. reports=true: recent runs with avg fps, 1% low, max CPU and GPU temp. currentFps is the live rate. Empty means no recorder.",
        ["query_app_history"] = "One app's {t, avg, max} points for one metric, plus peak, exact peakAt and stepSeconds. Window: minutes or from/to (offset-less ISO = PC local). Call get_top_apps first for the exact name.",
        ["get_top_apps"] = "Top apps by average usage for one metric over a window (minutes or from/to), each with max and maxAt. gpu and vram take a :<gpuId> suffix. Disk and network totals: query_sensor_history.",
        ["get_screen_time"] = "Per-app focus time: 'date' (a day), 'date'+'hour', 'from'+'to' (per-day totals), or 'app'+'from'+'to' (one app's days). trackingEnabled false: tracking is off.",
        ["get_scan_findings"] = "Last PC scan: what each installed app, service, task and startup item is, category, gaming impact, safe to remove, memory and CPU cost, flagged first. 'query' finds one app by name.",
        ["get_process_info"] = "File, version, signature and path detail for a process by exact name. Call get_top_apps first for the name.",
        ["set_thermal_guard"] = "Thermal guard on/off (enabled), CPU limit in C (limitC) or automatic (autoLimit); endFullSpeed ends full-speed cooling, acknowledgeTrip dismisses a trip. Off, raising the limit and endFullSpeed ask the user first. State: get_cooling_state.",
        ["end_process"] = "Ends every instance of an app by exact process name (like End task). You can close apps. To free RAM or CPU: get_top_apps, say which to close, then call this; the user approves each call and can decline. Use get_process_info if unsure what an app is.",
        ["apply_cooling_preset"] = "Applies a preset (off, silent, balanced, turbo, max) to every unpinned fan channel. Pinned fans and fans on their own curve are left alone.",
        ["set_global_fan_speed"] = "Scales every curve-driven fan by a percentage (100 normal, 50 half, 0 stopped). Manually set fans are unaffected.",
        ["set_fan_curve"] = "Creates or updates a temperature-to-speed curve and attaches it to fan channels (ids from get_cooling_state). Reusing a 'name' updates that curve.",
        ["calibrate_fans"] = "Starts a background pass that learns each fan's RPM range, for every fan or one channel. Errors if one is running; read get_cooling_state after.",
        ["set_static_color"] = "Fills every synced RGB device with one flat color (e.g. red, #ff8800). For a named animated look use apply_lighting_scenario; for app- or game-specific lighting use create_app_lighting_preset.",
        ["set_brightness"] = "Sets the master brightness cap for every synced RGB device, in percent, and whether master scales device brightness (masterScalesDevices). For one device (keyboard, mouse, monitor) use set_device_setting.",
        ["list_device_settings"] = "Settings Nexus itself can change on each connected device (keyboard brightness and effect, per-device and monitor brightness): id, field, type (bool=on, int=number, enum=option), range or options, value. Call before set_device_setting.",
        ["set_device_setting"] = "Sets one device setting by device id and field from list_device_settings, e.g. keyboard brightness 20. Send one of on (bool), number (int) or option (enum), per the field's type.",
        ["get_app_palette"] = "Dominant colors of a game's or app's icon (game: gameKey, or process: name from get_top_apps) plus 2 to 3 gradient looks. Use for lighting tied to an app or game; offer the looks as choices, then create_app_lighting_preset.",
        ["create_app_lighting_preset"] = "The way to do lighting for one game or app: on while it has focus, reverts after. Never change the global look for such requests. app: gameKey or process name; effect and params from a get_app_palette look. Errors if the app is bound or presets are full.",
        ["stop_lighting"] = "Stops every lighting effect and turns the LEDs off.",
        ["apply_lighting_scenario"] = "Starts a shipped animated effect on every synced RGB device. For one flat color use set_static_color; for app- or game-specific lighting use create_app_lighting_preset.",
        ["get_widget_authoring_guide"] = "Runtime contract, components, hooks, manifest fields, capability rules and examples for writing a widget. Call before create_widget. Pass section for the extra parts the core lists (shapes, icons, actions).",
        ["create_widget"] = "Creates a dashboard widget from widget.mjs source plus name, sizes and capabilities, validates it and adds it to the user's dashboard. Hosts and device actions it declares wait for the user's approval.",
        ["update_widget"] = "Changes a Wingman widget by id; send only what changes ('capabilities' replaces the whole set). Bumps the version.",
        ["list_widgets"] = "Wingman widgets with version, sizes and approved or pending hosts and actions. With 'id', also the current source.",
        ["get_widget_errors"] = "Last load and runtime errors a widget reported, newest last. Read after a widget is blank or broken, then fix with update_widget.",
        ["render_widget"] = "Renders a widget at each of its sizes with the real panel renderer and returns one PNG per size plus runtime errors. Call after every create_widget or update_widget and fix what looks wrong.",
        ["delete_widget"] = "Deletes a Wingman widget and removes it from every dashboard. Only on the user's request.",
        ["place_widget"] = "Adds an existing Wingman widget to the user's desktop dashboard at its first free spot, at one of its sizes.",
        ["create_lighting_effect"] = "Saves a custom animated lighting effect from GLSL shader code you write and optionally applies it; it can give the user a color wheel and sliders. Call with no source first for the guide. Only when no listed effect fits.",
        ["nexus_action"] = "Runs one Nexus host action: per-device lighting color and effect, lighting sync mode, presets, per-fan speed, audio, media, focus, panel and Stream Deck pages, OBS, Home Assistant, a notification. List actions return the ids write actions take.",
        ["list_nexus_settings"] = "Settings Wingman can change, with current value, type and range: sound, lighting switches, tracking, app preferences, health notifications, performance overlay, fan names. 'group' narrows it. Call before set_nexus_setting.",
        ["set_nexus_setting"] = "Changes one setting by key from list_nexus_settings; some changes ask the user first (noted there). send one of on (boolean), number (integer) or option (string), per sendAs; target: fan channel id for cooling.fanName. Unlisted keys and bad values are refused.",
        ["apply_profile"] = "Switches the active profile (fans, lighting and all per-profile settings), by name or id from list_profiles.",
    };

    public static bool Contains(string name) => Names.Contains(name);

    /// <summary>Whether a tool may be advertised or called right now: an authoring tool only while the gate is open.</summary>
    public static bool IsAvailable(IMcpTool tool) => tool is not IWingmanAuthoringTool authoring || authoring.Active;

    /// <summary>What a model is told this tool does.</summary>
    public static string DescriptionFor(IMcpTool tool) =>
        ShortDescriptions.TryGetValue(tool.Name, out var text) ? text : tool.Description;

    /// <summary>The input schema a model is told for this tool: the Wingman shape when the tool has one.</summary>
    public static string SchemaFor(IMcpTool tool) =>
        tool is IWingmanSchemaTool scoped ? scoped.WingmanInputSchemaJson : tool.InputSchemaJson;

    /// <summary>The registry's tools that Wingman advertises, in registry order (a stable order keeps the
    /// provider's prompt prefix cacheable).</summary>
    public static IReadOnlyList<IMcpTool> Select(McpToolRegistry registry) =>
        registry.Tools.Where(t => Names.Contains(t.Name) && IsAvailable(t)).ToList();
}
