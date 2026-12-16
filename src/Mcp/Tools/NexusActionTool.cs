using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.Integrations.HomeAssistant;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Obs;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Widgets;
using Nexus.Service.Widgets.AppActions;
using Nexus.Service.Wingman;

namespace Nexus.Service.Mcp.Tools;

/// <summary>
/// Wingman's bridge to the host actions apps use (<see cref="AppActionRegistry"/>), limited to an explicit
/// allowlist of actions that need no confirmation: per-device lighting color and effect, lighting and cooling
/// presets, per-fan speed, audio, media, focus mode, and panel and Stream Deck pages. The handlers are the
/// SDK's own, so lighting pins, the fan write path (and with it the thermal guard) and every gate behave
/// exactly as they do for an app. Power, launching, key presses and anything else that asks the user to
/// confirm are not on the list, and an action that registers as confirm-gated is refused even if listed.
/// Wingman's scope only: the caller is fixed to the "wingman" app id.
/// </summary>
public sealed class NexusActionTool : IWingmanOnlyTool
{
    public const string CallerId = "wingman";

    private readonly record struct Entry(McpCapability Capability, bool Write);

    // Reads of device state sit under telemetry, writes to audio, media and panels under the device
    // toggle; lighting and cooling follow their own toggles.
    private static readonly Dictionary<string, Entry> Allowed = new(StringComparer.Ordinal)
    {
        ["lighting.devices"] = new(McpCapability.Lighting, false),
        ["lighting.effects"] = new(McpCapability.Lighting, false),
        ["lighting.presets"] = new(McpCapability.Lighting, false),
        ["lighting.setColor"] = new(McpCapability.Lighting, true),
        ["lighting.setEffect"] = new(McpCapability.Lighting, true),
        ["lighting.applyPreset"] = new(McpCapability.Lighting, true),
        ["lighting.setMode"] = new(McpCapability.Lighting, true),
        ["cooling.presets"] = new(McpCapability.Cooling, false),
        ["cooling.applyPreset"] = new(McpCapability.Cooling, true),
        ["cooling.setFanSpeed"] = new(McpCapability.Cooling, true),
        ["cooling.releaseFan"] = new(McpCapability.Cooling, true),
        ["audio.volume"] = new(McpCapability.Telemetry, false),
        ["audio.mic"] = new(McpCapability.Telemetry, false),
        ["audio.mixer"] = new(McpCapability.Telemetry, false),
        ["audio.devices"] = new(McpCapability.Telemetry, false),
        ["audio.setMute"] = new(McpCapability.Devices, true),
        ["audio.setMicMute"] = new(McpCapability.Devices, true),
        ["audio.setAppVolume"] = new(McpCapability.Devices, true),
        ["audio.setAppMute"] = new(McpCapability.Devices, true),
        ["audio.setDefaultOutput"] = new(McpCapability.Devices, true),
        ["audio.setDefaultInput"] = new(McpCapability.Devices, true),
        ["media.nowPlaying"] = new(McpCapability.Telemetry, false),
        ["media.transport"] = new(McpCapability.Devices, true),
        ["media.seek"] = new(McpCapability.Devices, true),
        ["media.setVolume"] = new(McpCapability.Devices, true),
        ["focus.state"] = new(McpCapability.Telemetry, false),
        ["focus.setActive"] = new(McpCapability.Devices, true),
        ["panel.pages"] = new(McpCapability.Telemetry, false),
        ["panel.activatePage"] = new(McpCapability.Devices, true),
        ["streamdeck.pages"] = new(McpCapability.Telemetry, false),
        ["streamdeck.setPage"] = new(McpCapability.Devices, true),
        ["fps.current"] = new(McpCapability.Telemetry, false),
        ["obs.status"] = new(McpCapability.Telemetry, false),
        ["obs.setScene"] = new(McpCapability.Devices, true),
        ["obs.toggleRecording"] = new(McpCapability.Devices, true),
        ["obs.toggleStreaming"] = new(McpCapability.Devices, true),
        ["homeAssistant.entities"] = new(McpCapability.Telemetry, false),
        ["homeAssistant.setEntity"] = new(McpCapability.Devices, true),
        ["notify.show"] = new(McpCapability.Devices, true),
    };

    // lighting.setMode also starts any effect key; here it is the four sync modes, and "none" stays with stop_lighting.
    private static readonly HashSet<string> SyncModes = new(StringComparer.Ordinal) { "static", "music", "screen", "media" };

    // media.transport reaches a player by name (on macOS through a script), so a model may name only a transport
    // verb and the player that has focus.
    private static readonly HashSet<string> TransportVerbs = new(StringComparer.Ordinal) { "play", "pause", "playpause", "next", "prev", "previous" };

    /// <summary>The action names a model may pass, for tests and the schema.</summary>
    public static IReadOnlyCollection<string> AllowedActions => Allowed.Keys;

    private readonly AppActionRegistry _actions;
    private readonly IServiceProvider _services;
    private readonly IConfigStore _store;
    private readonly WingmanAuthoringGate _jobs;
    private readonly AppDispatchRateLimiter? _limiter;
    private readonly WingmanConfirmGate _confirm;

    public NexusActionTool(AppActionRegistry actions, IServiceProvider services, IConfigStore store, WingmanAuthoringGate jobs, WingmanConfirmGate confirm, AppDispatchRateLimiter? limiter = null)
    {
        _confirm = confirm;
        _actions = actions;
        _services = services;
        _store = store;
        _jobs = jobs;
        _limiter = limiter;
    }

    public string Name => "nexus_action";
    public string Title => "Nexus Action";

    public string Description =>
        "Runs one Nexus host action: per-device lighting color and effect, lighting sync mode, lighting and cooling presets, per-fan speed, " +
        "audio, media, focus mode, panel and Stream Deck pages, OBS, Home Assistant and a Nexus notification. List actions return ids to pass to the write actions.";

    public McpCapability Capability => McpCapability.Devices;

    public bool IsAllowed(AiIntegrationSettings settings) =>
        settings.AllowLighting || settings.AllowCooling || settings.AllowDevices || settings.AllowTelemetry;

    public bool ReadOnly => false;

    /// <summary>Over /mcp/wingman only the running job's token reaches it, as with the other Wingman-only tools.</summary>
    public bool AcceptsToken(string? jobToken) => _jobs.Accepts(jobToken);

    public bool IsAudited(JsonElement? args) => !(Allowed.TryGetValue(McpArgs.StringArg(args, "action") ?? "", out var entry) && !entry.Write);

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"action\":{\"type\":\"string\",\"description\":\"" +
        "Read (no args unless shown): lighting.devices, lighting.effects {key?} (entries carry animates, colors when 2 or more, and a short look; false and 1 are left out; key adds params and ranges), lighting.presets, cooling.presets, " +
        "audio.volume, audio.mic, audio.mixer, audio.devices, media.nowPlaying, focus.state, panel.pages, streamdeck.pages, fps.current, obs.status, homeAssistant.entities. " +
        "Write: lighting.setColor {hex, devices?}; lighting.setEffect {key, params?{hue,speed,...}, devices?} or {followGlobal:true, devices} to unpin (animates missing or false = still pattern, never moves and speed is refused; for motion pick animates true; for two-color looks pick colors >= 2 and set aHue and bHue; hue values run 0..1 around the color wheel: red 0, yellow 0.17, green 0.33, cyan 0.5, blue 0.67, magenta 0.83); " +
        "lighting.applyPreset {id}; lighting.setMode {mode: static|music|screen|media}; cooling.applyPreset {id}; cooling.setFanSpeed {channel, percent} (thermal guard may hold it faster); cooling.releaseFan {channel}; " +
        "audio.setMute {muted}; audio.setMicMute {muted}; audio.setAppVolume {id, volume 0-1}; audio.setAppMute {id, muted}; audio.setDefaultOutput {id}; audio.setDefaultInput {id}; " +
        "media.transport {action: play|pause|playpause|next|prev}; media.seek {positionMs}; media.setVolume {value 0-1}; focus.setActive {id|null}; " +
        "panel.activatePage {panel, page}; streamdeck.setPage {deck, page}; " +
        "obs.setScene {name from obs.status}; obs.toggleRecording and obs.toggleStreaming flip the state and ask the user first (read obs.status first, and only toggle streaming when asked); " +
        "homeAssistant.setEntity {id, on?, brightnessPct?, colorTempK?, rgb?, action?: run|close|stop|lock} (a dimmable light or a fan with speed runs at once; any other entity asks the user first; unlock and open are refused); notify.show {title, body?}.\"}," +
        "\"args\":{\"type\":\"object\",\"description\":\"Arguments for the action, as shown. Booleans and numbers are JSON booleans and numbers, never text.\"}" +
        "},\"required\":[\"action\"],\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var action = McpArgs.StringArg(args, "action");
        if (string.IsNullOrEmpty(action) || !Allowed.TryGetValue(action, out var entry))
        {
            return McpToolExecutionResult.Error($"'action' must be one of: {string.Join(", ", Allowed.Keys)}.");
        }
        var settings = _store.Load().AiIntegration;
        if (!entry.Capability.IsAllowed(settings))
        {
            return McpToolExecutionResult.Error($"{entry.Capability.ToggleLabel()} is turned off in AI Integration settings. Enable it to use {action}.");
        }
        // Defense in depth: an action that has become confirm-gated is never run from here.
        if (_actions.RequiresConfirmation(action) || !_actions.TryGet(action, out var handler))
        {
            return McpToolExecutionResult.Error($"'{action}' is not available here.");
        }
        if (_limiter is not null && !_limiter.TryAcquire(CallerId))
        {
            return McpToolExecutionResult.Error("Too many actions at once; try again in a second.");
        }

        var actionArgs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (args is { } a && a.TryGetProperty("args", out var given) && given.ValueKind != JsonValueKind.Null)
        {
            if (given.ValueKind != JsonValueKind.Object)
            {
                return McpToolExecutionResult.Error("'args' must be an object.");
            }
            foreach (var prop in given.EnumerateObject())
            {
                actionArgs[prop.Name] = prop.Value.Clone();
            }
        }
        if (action.StartsWith("media.", StringComparison.Ordinal))
        {
            // Naming a player is not offered; the one with focus is used.
            actionArgs.Remove("source");
        }
        if (action == "lighting.setMode")
        {
            actionArgs.Remove("sync");
            if (!(actionArgs.TryGetValue("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String && SyncModes.Contains(modeEl.GetString() ?? "")))
            {
                return McpToolExecutionResult.Error("lighting.setMode needs mode: static, music, screen or media.");
            }
        }
        if (action == "media.transport"
            && !(actionArgs.TryGetValue("action", out var verb) && verb.ValueKind == JsonValueKind.String && TransportVerbs.Contains(verb.GetString() ?? "")))
        {
            return McpToolExecutionResult.Error("media.transport needs action: play, pause, playpause, next or prev.");
        }

        if (WrongKind(actionArgs) is { } wrong)
        {
            return McpToolExecutionResult.Error(wrong);
        }

        var declined = await ConfirmAsync(action, actionArgs, ct).ConfigureAwait(false);
        if (declined is not null)
        {
            return declined.Value;
        }

        // The caller is the host's, never the model's: __appId (and every other __ key) is set here.
        foreach (var key in actionArgs.Keys.Where(k => k.StartsWith("__", StringComparison.Ordinal)).ToList())
        {
            actionArgs.Remove(key);
        }
        var enriched = AppRoutes.EnrichArgs(actionArgs, CallerId);

        var result = await handler(_services, enriched, ct).ConfigureAwait(false);
        return Shape(action, actionArgs, result);
    }

    /// <summary>
    /// Refusal for percent, brightnessPct or colorTempK that is not a JSON number, or on that is not a JSON boolean, naming what
    /// arrived. Runs before any prompt, so a wrong kind is never confirmed and never coerced.
    /// </summary>
    private static string? WrongKind(Dictionary<string, JsonElement> args)
    {
        foreach (var name in new[] { "percent", "brightnessPct", "colorTempK" })
        {
            if (args.TryGetValue(name, out var el) && el.ValueKind != JsonValueKind.Number)
            {
                return McpArgs.NotNumber(name, el);
            }
        }
        return args.TryGetValue("on", out var on) && on.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ? McpArgs.NotBoolean("on", on) : null;
    }

    /// <summary>Null when the action may run: it needs no prompt, or the user approved it. Otherwise the refusal or declined result.</summary>
    private async Task<McpToolExecutionResult?> ConfirmAsync(string action, Dictionary<string, JsonElement> args, CancellationToken ct)
    {
        string code;
        string? target = null;
        string what;
        Func<Task<bool>>? stillTrue = null;
        switch (action)
        {
            case "obs.toggleStreaming":
            case "obs.toggleRecording":
            {
                var streaming = action == "obs.toggleStreaming";
                code = streaming ? WingmanActionCodes.ObsStreaming : WingmanActionCodes.ObsRecording;
                what = streaming ? "toggling the OBS stream" : "toggling the OBS recording";
                var obs = _services.GetRequiredService<IObsProvider>();
                async Task<string?> Direction()
                {
                    try
                    {
                        var status = await obs.GetStatusAsync(ct).ConfigureAwait(false);
                        return status.Connected ? ((streaming ? status.Streaming : status.Recording) ? "stop" : "start") : null;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return null;
                    }
                }
                target = await Direction().ConfigureAwait(false);
                if (target is null)
                {
                    return McpToolExecutionResult.Error("OBS is not reachable, so it cannot be toggled. Check obs.status and ask the user to open OBS.");
                }
                var approvedFor = target;
                stillTrue = async () => await Direction().ConfigureAwait(false) == approvedFor;
                break;
            }
            case "homeAssistant.setEntity":
            {
                var decision = DecideHomeAssistant(args, out var haCode, out var friendly, out var refusal);
                if (decision == HomeAssistantDecision.Refuse)
                {
                    return McpToolExecutionResult.Error(refusal!);
                }
                if (decision != HomeAssistantDecision.Confirm)
                {
                    return null;
                }
                code = haCode!;
                target = friendly;
                what = "that Home Assistant command";
                break;
            }
            default:
                return null;
        }
        var message = await WingmanActionCodes.AskAsync(_confirm, Name, code, target, what, ct).ConfigureAwait(false);
        if (message is not null)
        {
            return McpToolExecutionResult.Error(message);
        }
        if (stillTrue is not null && !await stillTrue().ConfigureAwait(false))
        {
            return McpToolExecutionResult.Error("The OBS state changed while the user was deciding, so nothing was applied. Read obs.status and ask again if it is still wanted.");
        }
        return null;
    }

    /// <summary>The Home Assistant action verbs Wingman may send: the handler's own, minus the two it always refuses.</summary>
    private static readonly string[] WingmanHaVerbs = HomeAssistantActions.Commands.Where(c => c is not ("open" or "unlock")).ToArray();

    private enum HomeAssistantDecision { Run, Confirm, Refuse }

    private const string UnlockRefusal = "Unlocking and opening are not available here; the user does that in Home Assistant or Nexus.";

    // A real light or fan is the everyday toggle and runs at once. Everything else asks, including input_boolean (helpers
    // often drive alarms and garage doors). The prompt code comes from the domain and service the hub resolves, never
    // from the model's own 'action' word. Unlock and open are refused by name for any entity, and an entity the hub has
    // not cached is refused, so a lock that appears between this check and the handler cannot be unlocked unprompted.
    private HomeAssistantDecision DecideHomeAssistant(Dictionary<string, JsonElement> args, out string? code, out string? friendlyName, out string? refusal)
    {
        code = null;
        friendlyName = null;
        refusal = null;
        var action = args.TryGetValue("action", out var verb) && verb.ValueKind == JsonValueKind.String ? verb.GetString() : null;
        if (action is "unlock" or "open")
        {
            refusal = UnlockRefusal;
            return HomeAssistantDecision.Refuse;
        }
        // Refused here, before the handler, so its own messages (which list the verbs Wingman never runs) are never shown.
        if (!args.TryGetValue("id", out var idEl) || idEl.ValueKind != JsonValueKind.String || idEl.GetString()?.Trim() is not { Length: > 0 } id)
        {
            refusal = "homeAssistant.setEntity: missing id.";
            return HomeAssistantDecision.Refuse;
        }
        if (args.TryGetValue("action", out var given) && (action is null || !WingmanHaVerbs.Contains(action)))
        {
            refusal = $"homeAssistant.setEntity: action must be one of {string.Join(", ", WingmanHaVerbs)}, not {McpArgs.Describe(given)}.";
            return HomeAssistantDecision.Refuse;
        }
        // The handler's own argument checks run first, so a wrong kind or range is refused here and never shown as a prompt.
        if (!HomeAssistantActions.TryBuild(args, out _, out var invalid))
        {
            refusal = $"homeAssistant.setEntity: {invalid}.";
            return HomeAssistantDecision.Refuse;
        }
        var snapshot = _services.GetRequiredService<HomeAssistantHub>().GetEntitiesResponse();
        if (!snapshot.Configured)
        {
            return HomeAssistantDecision.Run;
        }
        var entity = snapshot.Entities.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entity is null)
        {
            refusal = "That entity is not in Nexus's Home Assistant list. Call homeAssistant.entities to refresh it first.";
            return HomeAssistantDecision.Refuse;
        }
        var body = new HaSetEntityBody
        {
            On = args.TryGetValue("on", out var on) && on.ValueKind is JsonValueKind.True or JsonValueKind.False ? on.GetBoolean() : null,
            Action = action,
        };
        var (service, ok) = HomeAssistantHub.ResolveService(entity.Domain, body, entity.CodeRequired);
        if (!ok)
        {
            refusal = entity.CodeRequired ? "This lock needs a code, which Nexus cannot supply." : $"That command does not apply to a {entity.Domain}.";
            return HomeAssistantDecision.Refuse;
        }
        if (service is "unlock" or "open_cover")
        {
            refusal = UnlockRefusal;
            return HomeAssistantDecision.Refuse;
        }
        // switch_as_x and template entities can put a heater or relay under light.* or fan.*, so the domain alone is not
        // trusted: a light counts only when the hub saw a dimming or color mode, a fan only when it can set a speed.
        if ((entity.Domain == "light" && entity.SupportsBrightness) || (entity.Domain == "fan" && entity.SupportsSpeed))
        {
            return HomeAssistantDecision.Run;
        }
        code = service switch
        {
            "turn_on" when entity.Domain is "scene" or "script" => WingmanActionCodes.HomeAssistantRun,
            "turn_on" => WingmanActionCodes.HomeAssistantTurnOn,
            "turn_off" => WingmanActionCodes.HomeAssistantTurnOff,
            "press" => WingmanActionCodes.HomeAssistantPress,
            "close_cover" => WingmanActionCodes.HomeAssistantClose,
            "stop_cover" => WingmanActionCodes.HomeAssistantStop,
            "lock" => WingmanActionCodes.HomeAssistantLock,
            _ => WingmanActionCodes.HomeAssistantControl,
        };
        friendlyName = string.IsNullOrWhiteSpace(entity.Name) ? entity.Id : entity.Name;
        return HomeAssistantDecision.Confirm;
    }

    private static McpToolExecutionResult Shape(string action, Dictionary<string, JsonElement> args, JsonElement? result)
    {
        if (result is not { } element)
        {
            return McpToolExecutionResult.Ok("{}");
        }
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
        {
            var message = element.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            return McpToolExecutionResult.Error(string.IsNullOrEmpty(message) ? $"{action} was refused." : message);
        }
        var text = element.GetRawText();
        var node = JsonNode.Parse(text);
        if (node is null)
        {
            return McpToolExecutionResult.Ok(WingmanToolResult.Compact(text));
        }
        if (action == "lighting.effects" && !args.ContainsKey("key") && node is JsonObject listing && listing["effects"] is JsonArray effects)
        {
            // The full list carries every effect's parameters; the model asks for one effect's parameters by key.
            foreach (var effect in effects.OfType<JsonObject>())
            {
                effect.Remove("params");
            }
        }
        // A model reads text: cover art and any other embedded binary would be megabytes of tokens.
        node = StripBinary(node);
        return McpToolExecutionResult.Ok(WingmanToolResult.Compact(node?.ToJsonString() ?? "{}"));
    }

    /// <summary>Largest string a result may carry; anything longer that looks like base64, and any data: URL, is dropped.</summary>
    internal const int MaxStringChars = 512;

    internal static JsonNode? StripBinary(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (IsBinary(obj[key], key))
                    {
                        obj.Remove(key);
                    }
                    else
                    {
                        StripBinary(obj[key]);
                    }
                }
                break;
            case JsonArray array:
                for (var i = array.Count - 1; i >= 0; i--)
                {
                    if (IsBinary(array[i], null))
                    {
                        array.RemoveAt(i);
                    }
                    else
                    {
                        StripBinary(array[i]);
                    }
                }
                break;
        }
        return node;
    }

    private static bool IsBinary(JsonNode? value, string? key)
    {
        if (value is not JsonValue v || !v.TryGetValue<string>(out var text))
        {
            return false;
        }
        if (key is not null && (key.EndsWith("art", StringComparison.OrdinalIgnoreCase) || key.Contains("image", StringComparison.OrdinalIgnoreCase)
                || key.Contains("icon", StringComparison.OrdinalIgnoreCase) || key.Contains("thumb", StringComparison.OrdinalIgnoreCase)) && text.Length > 64)
        {
            return true;
        }
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return text.Length > MaxStringChars && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '-' or '_');
    }
}
