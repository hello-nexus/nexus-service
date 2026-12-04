using Nexus.Service.Mcp.DeviceSettings;
using Nexus.Service.Models.Displays;
using Nexus.Service.Models.Panel;
using Nexus.Service.Panel;

namespace Nexus.Service.Platform.Displays;

/// <summary>The streamed-panel backlight calls the panel routes make: the cheap live step and the committed write.</summary>
public interface IStreamedPanelBrightnessPort
{
    /// <summary>Panel record ids whose glass is attached right now (a withheld panel is not).</summary>
    IReadOnlyCollection<string> AttachedPanelIds();

    /// <summary>Puts the level on the backlight with no record write or broadcast, as POST /panel/devices/{id}/backlight-preview.
    /// False when the panel could not take it (no session, or it cannot dim).</summary>
    bool Preview(string panelId, int percent);

    /// <summary>Writes the level to the record and the backlight, as POST /panel/devices/{id} with lcdBrightness.
    /// False when the record is gone.</summary>
    bool Commit(string panelId, int percent);
}

/// <summary>The Q-series panel's stored display brightness; the production binding is <see cref="QSeriesDisplayPort"/>.</summary>
public interface IQSeriesDisplayPort
{
    bool Online { get; }
    int Brightness { get; }
    void SetBrightness(int percent);
}

/// <summary>
/// Panels with a host-settable backlight that are not OS monitors, listed beside the DDC displays for widget
/// actions and set through the call the family's own route makes: streamed panels through the coordinator,
/// Tryx Panorama through its hub, the Q-series panel through its stored display setting. Ids are
/// <c>panel:&lt;record id&gt;</c>, <c>tryx</c> and <c>qseries</c>; a DDC display id never takes those shapes.
/// </summary>
public sealed class PanelBrightnessTargets
{
    public const string PanelPrefix = "panel:";
    public const string TryxId = "tryx";
    public const string QSeriesId = "qseries";

    private readonly PanelDeviceRegistry? _registry;
    private readonly IStreamedPanelBrightnessPort? _streams;
    private readonly ITryxSettingsPort? _tryx;
    private readonly IQSeriesDisplayPort? _qseries;

    public PanelBrightnessTargets(
        PanelDeviceRegistry? registry = null,
        IStreamedPanelBrightnessPort? streams = null,
        ITryxSettingsPort? tryx = null,
        IQSeriesDisplayPort? qseries = null)
    {
        _registry = registry;
        _streams = streams;
        _tryx = tryx;
        _qseries = qseries;
    }

    public bool Owns(string id) =>
        id.StartsWith(PanelPrefix, StringComparison.Ordinal) || id == TryxId || id == QSeriesId;

    public IReadOnlyList<DisplayDto> List()
    {
        var list = new List<DisplayDto>();
        if (_registry is not null && _streams is not null)
        {
            foreach (var id in _streams.AttachedPanelIds())
            {
                if (_registry.Get(id) is { Capabilities.SupportsBrightness: true } record)
                {
                    list.Add(Entry(PanelPrefix + id, record.DisplayName, record.LcdBrightness, DisplayBrightnessControlPaths.StreamedPanel));
                }
            }
        }
        if (_tryx is { Connected: true })
        {
            list.Add(Entry(TryxId, "Tryx Panorama", _tryx.Brightness, DisplayBrightnessControlPaths.DeviceHub));
        }
        if (_qseries is { Online: true })
        {
            list.Add(Entry(QSeriesId, "Q-series panel", _qseries.Brightness, DisplayBrightnessControlPaths.QSeries));
        }
        return list;
    }

    /// <summary>
    /// Sets one panel. <paramref name="live"/> marks a drag step. Only a streamed panel has a cheap preview path
    /// (no record write, no broadcast); Tryx Panorama and the Q-series panel answer a live step with
    /// <see cref="DisplayBrightnessWriteStatuses.Ignored"/> and write nothing, so only the committing call
    /// reaches the hardware or the store.
    /// </summary>
    public DisplayBrightnessDto Set(string id, int percent, bool live)
    {
        var requested = Math.Clamp(percent, 0, 100);
        if (!List().Any(d => d.Id == id))
        {
            return Result(id, requested, DisplayBrightnessWriteStatuses.Failed, "This panel is not connected.");
        }
        if (id.StartsWith(PanelPrefix, StringComparison.Ordinal))
        {
            var panelId = id[PanelPrefix.Length..];
            if (live)
            {
                return _streams!.Preview(panelId, requested)
                    ? Result(id, requested, DisplayBrightnessWriteStatuses.Applied, "")
                    : Result(id, requested, DisplayBrightnessWriteStatuses.Failed, "The panel could not take the brightness change.");
            }
            return _streams!.Commit(panelId, requested)
                ? Result(id, requested, DisplayBrightnessWriteStatuses.Applied, "")
                : Result(id, requested, DisplayBrightnessWriteStatuses.Failed, "This panel is no longer known.");
        }
        if (live)
        {
            return Result(id, requested, DisplayBrightnessWriteStatuses.Ignored, "");
        }
        if (id == TryxId)
        {
            return _tryx!.SetBrightness(requested)
                ? Result(id, requested, DisplayBrightnessWriteStatuses.Applied, "")
                : Result(id, requested, DisplayBrightnessWriteStatuses.Failed, "The panel did not take the brightness change.");
        }
        _qseries!.SetBrightness(requested);
        return Result(id, requested, DisplayBrightnessWriteStatuses.Applied, "");
    }

    private static DisplayDto Entry(string id, string name, int? current, string path) => new()
    {
        Id = id,
        Name = name,
        Capabilities = new DisplayCapabilitiesDto { Brightness = true },
        BrightnessControl = new DisplayBrightnessControlDto
        {
            Supported = true,
            Current = current,
            ControlPath = path,
            WriteMode = DisplayBrightnessWriteModes.Immediate,
        },
    };

    private static DisplayBrightnessDto Result(string id, int requested, string status, string error) => new()
    {
        Id = id,
        RequestedBrightness = requested,
        AppliedBrightness = status == DisplayBrightnessWriteStatuses.Applied ? requested : 0,
        Brightness = status == DisplayBrightnessWriteStatuses.Applied ? requested : 0,
        Status = status,
        Error = error,
    };
}

/// <summary>Production binding of <see cref="IStreamedPanelBrightnessPort"/>: the coordinator and registry calls the panel routes make.</summary>
public sealed class StreamedPanelBrightnessPort : IStreamedPanelBrightnessPort
{
    private readonly Nexus.Service.Panel.Streams.StreamedPanelCoordinator _streams;
    private readonly PanelDeviceRegistry _registry;
    private readonly Nexus.Service.Sockets.MultiplexHub _hub;

    public StreamedPanelBrightnessPort(
        Nexus.Service.Panel.Streams.StreamedPanelCoordinator streams,
        PanelDeviceRegistry registry,
        Nexus.Service.Sockets.MultiplexHub hub)
    {
        _streams = streams;
        _registry = registry;
        _hub = hub;
    }

    public IReadOnlyCollection<string> AttachedPanelIds() => _streams.AttachedPanelDeviceIds();

    public bool Preview(string panelId, int percent) => _streams.PreviewBrightness(panelId, percent);

    public bool Commit(string panelId, int percent)
    {
        var updated = _streams.CommitBrightness(panelId, () => _registry.Patch(panelId, new PanelDevicePatch { LcdBrightness = percent }));
        if (updated is null)
        {
            return false;
        }
        Nexus.Service.Sockets.PanelTopics.BroadcastPanelDevice(_hub, panelId);
        return true;
    }
}

/// <summary>Production binding of <see cref="IQSeriesDisplayPort"/>: the same store write and watcher nudge as POST /qseries/display.</summary>
public sealed class QSeriesDisplayPort : IQSeriesDisplayPort
{
    private readonly Nexus.Service.Persistence.IConfigStore _store;
    private readonly IServiceProvider _services;

    public QSeriesDisplayPort(Nexus.Service.Persistence.IConfigStore store, IServiceProvider services)
    {
        _store = store;
        _services = services;
    }

    // The watcher is registered on Windows and Linux only; without it the panel is never reported online.
    public bool Online => _services.GetService(typeof(Nexus.Service.QSeries.QSeriesPortWatcher)) is Nexus.Service.QSeries.QSeriesPortWatcher w
        && w.GetLinkStatus().AdbOnline;

    public int Brightness => _store.Load().QSeries.Brightness;

    public void SetBrightness(int percent) =>
        Nexus.Service.Routes.DisplayRoutes.ApplyQSeriesDisplay(_store, _services, new Nexus.Service.Models.Peripherals.QSeries.QSeriesDisplayParams { Brightness = percent });
}
