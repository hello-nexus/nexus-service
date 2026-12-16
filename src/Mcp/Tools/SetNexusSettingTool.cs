using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.Settings;
using Nexus.Service.Persistence;
using Nexus.Service.Wingman;

namespace Nexus.Service.Mcp.Tools;

/// <summary>
/// Write tool: one Nexus setting from the explicit allowlist in <see cref="NexusSettingsCatalog"/>, through the code its own route
/// runs. Each key declares its consent toggle, type and range; an unlisted key, a wrong type or an out-of-range value is refused.
/// Wingman's scope only.
/// </summary>
public sealed class SetNexusSettingTool : IWingmanOnlyTool
{
    private const int MaxTextChars = 128;
    private const int MaxKeyEchoChars = 48;

    private readonly IServiceProvider _services;
    private readonly IConfigStore _store;
    private readonly WingmanAuthoringGate _jobs;
    private readonly WingmanConfirmGate _confirm;

    public SetNexusSettingTool(IServiceProvider services, IConfigStore store, WingmanAuthoringGate jobs, WingmanConfirmGate confirm)
    {
        _confirm = confirm;
        _services = services;
        _store = store;
        _jobs = jobs;
    }

    public string Name => "set_nexus_setting";
    public string Title => "Set Nexus Setting";

    public string Description =>
        "Changes one Nexus setting by key from list_nexus_settings: sound levels, lighting switches (pause, music reactive, " +
        "lights off on sleep or lock, idle dim, brightness schedule on/off), tracking, app preferences (theme, language, " +
        "accent, units, startup, updates), health notifications, the performance overlay, and fan names. 'value' is a JSON boolean (true or false) for on/off settings, " +
        "a JSON number in the listed range for number settings (never text such as \"false\" or \"10\"), or one of the listed options; 'target' is the fan channel id for cooling.fanName.";

    public McpCapability Capability => McpCapability.Devices;

    public bool IsAllowed(AiIntegrationSettings settings) =>
        settings.AllowDevices || settings.AllowLighting || settings.AllowCooling || settings.AllowHistory;

    public bool ReadOnly => false;

    public bool AcceptsToken(string? jobToken) => _jobs.Accepts(jobToken);

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"key\":{\"type\":\"string\",\"description\":\"A key from list_nexus_settings.\"}," +
        "\"value\":{\"type\":[\"boolean\",\"integer\",\"string\"],\"description\":\"A JSON boolean for on/off settings, a JSON number for number settings (never text such as \\\"false\\\" or \\\"10\\\"), an option string for choice settings, as list_nexus_settings shows for the key.\"}," +
        "\"target\":{\"type\":\"string\",\"description\":\"Fan channel id, for cooling.fanName only.\"}" +
        "},\"required\":[\"key\",\"value\"],\"additionalProperties\":false}";

    public async Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var key = McpArgs.StringArg(args, "key");
        if (string.IsNullOrEmpty(key) || !NexusSettingsCatalog.TryGet(key, out var entry))
        {
            var shown = key is null ? "" : key.Length > MaxKeyEchoChars ? key[..MaxKeyEchoChars] + "..." : key;
            return Fail($"'{shown}' is not a setting Wingman can change. Call list_nexus_settings for the keys.");
        }

        var settings = _store.Load().AiIntegration;
        if (!entry.Capability.IsAllowed(settings))
        {
            return Fail($"{entry.Capability.ToggleLabel()} is turned off in AI Integration settings. Enable it to change {entry.Key}.");
        }

        if (args is not { ValueKind: JsonValueKind.Object } given || !given.TryGetProperty("value", out var raw))
        {
            return Fail($"'value' is required for {entry.Key}.");
        }
        var target = McpArgs.StringArg(args, "target");
        if (!entry.NeedsTarget && target is not null)
        {
            return Fail($"{entry.Key} takes no 'target'.");
        }
        if (target is { Length: > MaxTextChars })
        {
            return Fail("'target' is too long.");
        }

        var error = TryParse(entry, raw, out var value);
        if (error is not null)
        {
            return Fail(error);
        }

        var context = new SettingContext(_services, _store);
        if (entry.Confirm?.Invoke(context, value!) is { } ask)
        {
            var declined = await WingmanActionCodes.AskAsync(_confirm, Name, ask.Code, ask.Target, $"changing {entry.Key}", ct).ConfigureAwait(false);
            if (declined is not null)
            {
                return McpToolExecutionResult.Error(declined);
            }
        }
        error = entry.Write(context, value!, target);
        if (error is not null)
        {
            return Fail(error);
        }

        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteString("key", entry.Key);
            w.WritePropertyName("value");
            ListNexusSettingsTool.WriteValue(w, entry.NeedsTarget ? value : entry.Read(context));
            if (target is not null)
            {
                w.WriteString("target", target);
            }
            w.WriteEndObject();
        }
        return McpToolExecutionResult.Ok(Encoding.UTF8.GetString(stream.ToArray()));
    }

    private static string? TryParse(SettingEntry entry, JsonElement raw, out object? value)
    {
        value = null;
        switch (entry.Type)
        {
            case SettingType.Bool:
                if (raw.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    value = raw.ValueKind == JsonValueKind.True;
                    return null;
                }
                return McpArgs.NotBoolean(entry.Key, raw);
            case SettingType.Int:
                if (raw.ValueKind == JsonValueKind.Number && raw.TryGetDouble(out var d) && double.IsFinite(d) && d == Math.Floor(d)
                    && d >= entry.Min && d <= entry.Max)
                {
                    value = (int)d;
                    return null;
                }
                return raw.ValueKind == JsonValueKind.Number
                    ? $"{entry.Key} takes a whole number from {entry.Min:0} to {entry.Max:0}."
                    : $"{entry.Key} takes a JSON number (a whole number from {entry.Min:0} to {entry.Max:0}), not {McpArgs.Describe(raw)}.";
            case SettingType.Choice:
                if (raw.ValueKind == JsonValueKind.String
                    && entry.Choices!.FirstOrDefault(c => string.Equals(c, raw.GetString(), StringComparison.OrdinalIgnoreCase)) is { } match)
                {
                    value = match;
                    return null;
                }
                return $"{entry.Key} takes one of: {string.Join(", ", entry.Choices!)}.";
            default:
                if (raw.ValueKind == JsonValueKind.String && raw.GetString() is { } text && text.Length <= MaxTextChars)
                {
                    value = text.Trim();
                    return null;
                }
                return $"{entry.Key} takes text of at most {MaxTextChars} characters.";
        }
    }

    private static McpToolExecutionResult Fail(string message) => McpToolExecutionResult.Error(message);
}
