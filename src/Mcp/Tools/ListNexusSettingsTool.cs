using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp.Settings;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Nexus.Service.Wingman;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read tool: the Nexus settings Wingman may change with set_nexus_setting, with their current values. Wingman's scope only.</summary>
public sealed class ListNexusSettingsTool : IWingmanOnlyTool
{
    private readonly IServiceProvider _services;
    private readonly IConfigStore _store;
    private readonly WingmanAuthoringGate _jobs;

    public ListNexusSettingsTool(IServiceProvider services, IConfigStore store, WingmanAuthoringGate jobs)
    {
        _services = services;
        _store = store;
        _jobs = jobs;
    }

    public string Name => "list_nexus_settings";
    public string Title => "List Nexus Settings";

    public string Description =>
        "Lists the Nexus settings Wingman can change (sound levels, lighting switches, tracking, app preferences, health notifications, " +
        "the performance overlay, fan names) with their current values, types and ranges. Pass 'group' to list one group. " +
        "Each key's type says which set_nexus_setting field takes it (see sendAs): bool is 'on', int is 'number', choice and text are 'option'. " +
        "Call it before set_nexus_setting and to answer whether a setting is on.";

    public McpCapability Capability => McpCapability.Devices;

    public bool IsAllowed(AiIntegrationSettings settings) =>
        settings.AllowDevices || settings.AllowLighting || settings.AllowCooling || settings.AllowHistory;

    public bool ReadOnly => true;

    public bool AcceptsToken(string? jobToken) => _jobs.Accepts(jobToken);

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{\"group\":{\"type\":\"string\",\"enum\":[" +
        string.Join(",", NexusSettingsCatalog.Groups.Select(g => "\"" + g + "\"")) +
        "]}},\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var group = McpArgs.StringArg(args, "group");
        if (group is not null && !NexusSettingsCatalog.Groups.Contains(group))
        {
            return Task.FromResult(McpToolExecutionResult.Error($"'group' must be one of: {string.Join(", ", NexusSettingsCatalog.Groups)}."));
        }

        var settings = _store.Load().AiIntegration;
        var context = new SettingContext(_services, _store);
        var turnedOff = new System.Collections.Generic.SortedSet<string>(StringComparer.Ordinal);

        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteStartObject("sendAs");
            w.WriteString("bool", "on");
            w.WriteString("int", "number");
            w.WriteString("choice", "option");
            w.WriteString("text", "option");
            w.WriteEndObject();
            w.WriteStartArray("settings");
            foreach (var entry in NexusSettingsCatalog.All)
            {
                if (group is not null && entry.Group != group)
                {
                    continue;
                }
                if (!entry.Capability.IsAllowed(settings))
                {
                    turnedOff.Add(entry.Capability.ToggleLabel());
                    continue;
                }
                WriteEntry(w, entry, context);
            }
            w.WriteEndArray();
            if (turnedOff.Count > 0)
            {
                w.WriteStartArray("hiddenUntilAllowed");
                foreach (var label in turnedOff)
                {
                    w.WriteStringValue(label);
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return Task.FromResult(McpToolExecutionResult.Ok(Encoding.UTF8.GetString(stream.ToArray())));
    }

    private static void WriteEntry(Utf8JsonWriter w, SettingEntry entry, SettingContext context)
    {
        w.WriteStartObject();
        w.WriteString("key", entry.Key);
        w.WriteString("type", entry.Type switch
        {
            SettingType.Bool => "bool",
            SettingType.Int => "int",
            SettingType.Choice => "choice",
            _ => "text",
        });
        object? value = null;
        try
        {
            value = entry.Read(context);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ServiceLog.Warn($"[nexus-settings] reading {entry.Key} failed: {ex.GetType().Name}");
        }
        w.WritePropertyName("value");
        WriteValue(w, value);
        if (entry.Type == SettingType.Int)
        {
            w.WriteNumber("min", entry.Min);
            w.WriteNumber("max", entry.Max);
        }
        if (entry.Choices is { } choices)
        {
            w.WriteStartArray("options");
            foreach (var choice in choices)
            {
                w.WriteStringValue(choice);
            }
            w.WriteEndArray();
        }
        if (entry.NeedsTarget)
        {
            w.WriteBoolean("needsTarget", true);
        }
        if (entry.Note is not null)
        {
            w.WriteString("note", entry.Note);
        }
        w.WriteEndObject();
    }

    internal static void WriteValue(Utf8JsonWriter w, object? value)
    {
        switch (value)
        {
            case null:
                w.WriteNullValue();
                break;
            case bool b:
                w.WriteBooleanValue(b);
                break;
            case int i:
                w.WriteNumberValue(i);
                break;
            case string s:
                w.WriteStringValue(s);
                break;
            default:
                w.WriteNullValue();
                break;
        }
    }
}
