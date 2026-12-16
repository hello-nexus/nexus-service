using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lighting;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Sockets;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Write tool: the master brightness level and the scales-devices switch, through the same <see cref="MasterBrightnessSettings.Apply"/> as POST /lighting/global-brightness.</summary>
public sealed class SetBrightnessTool : IMcpTool
{
    private readonly IConfigStore _store;
    private readonly MultiplexHub _hub;

    public SetBrightnessTool(IConfigStore store, MultiplexHub hub)
    {
        _store = store;
        _hub = hub;
    }

    public string Name => "set_brightness";
    public string Title => "Set Lighting Brightness";

    public string Description =>
        "Sets the master brightness cap applied to every synced RGB device, as a percentage (percent), and/or whether " +
        "the master scales each device's own brightness instead of capping it (masterScalesDevices). Send at least one. " +
        "Use when the user asks to dim, brighten, or set a specific brightness for the lighting.";

    public McpCapability Capability => McpCapability.Lighting;
    public bool ReadOnly => false;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"percent\":{\"type\":\"number\",\"minimum\":0,\"maximum\":100}," +
        "\"masterScalesDevices\":{\"type\":\"boolean\",\"description\":\"true: the master multiplies each device's brightness; false: it caps it.\"}" +
        "},\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var percent = McpArgs.NumberArg(args, "percent");
        bool? scales = null;
        if (args is { ValueKind: JsonValueKind.Object } scaleArgs && scaleArgs.TryGetProperty("masterScalesDevices", out var scaleEl))
        {
            if (scaleEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return Task.FromResult(McpToolExecutionResult.Error("'masterScalesDevices' must be true or false."));
            }
            scales = scaleEl.ValueKind == JsonValueKind.True;
        }
        if (args is { ValueKind: JsonValueKind.Object } given && given.TryGetProperty("percent", out _) && percent is null)
        {
            return Task.FromResult(McpToolExecutionResult.Error("'percent' must be a number between 0 and 100."));
        }
        if (percent is null && scales is null)
        {
            return Task.FromResult(McpToolExecutionResult.Error("Send 'percent' (0 to 100) and/or 'masterScalesDevices' (true or false)."));
        }
        if (percent is { } p && (!double.IsFinite(p) || p < 0 || p > 100))
        {
            return Task.FromResult(McpToolExecutionResult.Error(
                "'percent' must be a number between 0 and 100."));
        }

        MasterBrightnessSettings.Apply(_store, _hub, percent is { } v ? (float)(v / 100.0) : null, scales);

        var now = MasterBrightnessSettings.Read(_store.Load());
        var result = new McpSetBrightnessResult { Percent = (int)Math.Round((now.Value ?? 0f) * 100.0), MasterScalesDevices = now.MasterScalesDevices ?? false };
        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpSetBrightnessResult);
        return Task.FromResult(McpToolExecutionResult.Ok(json));
    }
}
