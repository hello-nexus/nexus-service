using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.CustomEffects;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Gpu;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Routes;
using Nexus.Service.Serialization;
using Nexus.Service.Widgets.AppActions;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read-only telemetry tool: sync mode, active effect, brightness, and static color.</summary>
public sealed class GetLightingStateTool : IMcpTool
{
    private readonly ILightingProvider _lighting;
    private readonly LightingEngine _engine;
    private readonly IConfigStore _store;
    private readonly ILightingDeviceProvider? _devices;
    private readonly AppDeviceIds? _ids;
    private readonly CustomEffectStore? _custom;

    public GetLightingStateTool(ILightingProvider lighting, LightingEngine engine, IConfigStore store,
        ILightingDeviceProvider? devices = null, AppDeviceIds? ids = null, CustomEffectStore? custom = null)
    {
        _custom = custom;
        _lighting = lighting;
        _engine = engine;
        _store = store;
        _devices = devices;
        _ids = ids;
    }

    public string Name => "get_lighting_state";
    public string Title => "Lighting State";

    public string Description =>
        "Returns the current lighting sync mode, active effect, global brightness, static color, saved presets " +
        "with the active one, and every lighting device (id, name, brightness, and its own pin when it has one). " +
        "Call this before proposing or explaining any lighting change so the change is grounded in " +
        "what is actually running. previewProblems lists custom effects whose code the effect preview could not compile; " +
        "fix one with byWingman true by saving corrected code under the same name with create_lighting_effect; " +
        "for the user's own effects, tell the user what fails and offer a corrected copy.";

    public McpCapability Capability => McpCapability.Telemetry;
    public bool ReadOnly => true;
    public string InputSchemaJson => "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var settings = _store.Load();
        var lighting = settings.Lighting;
        var color = lighting.StaticColor;
        var result = new McpLightingStateResult
        {
            Sync = _lighting.GetSync(),
            CurrentEffect = _engine.CurrentEffectName,
            GlobalBrightness = lighting.GlobalBrightness,
            MasterScalesDevices = settings.MasterScalesDevices,
            StaticColor = $"#{color.R:x2}{color.G:x2}{color.B:x2}",
            Presets = lighting.LayoutPresets.Select(p => new McpLightingPreset { Id = p.Id, Name = p.Name }).ToList(),
        };
        if (lighting.LayoutPresets.Find(p => p.Id == lighting.ActiveLayoutPresetId) is { } active)
        {
            result.ActivePreset = new McpLightingPreset { Id = active.Id, Name = active.Name };
        }
        foreach (var e in _custom?.List() ?? [])
        {
            if (_custom!.PreviewError(e.Id) is { } error)
            {
                result.PreviewProblems.Add(new McpLightingPreviewProblem { Effect = ShaderLibrary.CustomPrefix + e.Id, Name = e.Name, Error = error,
                    ByWingman = e.Id.StartsWith(CreateLightingEffectTool.IdPrefix, System.StringComparison.Ordinal) });
            }
        }
        if (_devices is not null && _ids is not null)
        {
            // The ids are the ones the SDK's lighting actions take, so nexus_action can target a device from this list.
            foreach (var d in DevicesRoutes.NamedLightingDevices(_devices, _store).Devices)
            {
                result.Devices.Add(new McpLightingDevice
                {
                    Id = _ids.ToOpaque(LightingDeviceActions.IdKind, d.Id),
                    Name = d.Name,
                    Type = d.Type,
                    On = d.LedsOn,
                    Brightness = d.Brightness,
                    Controlled = d.Controlled,
                    Pin = lighting.DevicePins.TryGetValue(d.Id, out var pin) ? $"{pin.Kind}:{pin.Color ?? pin.Effect}" : "",
                });
            }
        }
        var json = JsonSerializer.Serialize(result, AppJsonContext.Default.McpLightingStateResult);
        return Task.FromResult(McpToolExecutionResult.Ok(json));
    }
}
