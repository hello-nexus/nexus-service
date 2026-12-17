using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Models.Panel;
using Nexus.Service.Widgets;

namespace Nexus.Service.Panel;

/// <summary>
/// Wingman widgets deleted since the service started. An editor that was open during the delete may still send a whole
/// layout holding one, and a panel save names no revision to judge it by; such a tile has nothing behind it, so saves
/// drop it. A type the registry lists again (the widget was made again) is left alone.
/// </summary>
public sealed class DeletedWidgetTypes
{
    private const int MaxTypes = 64;

    private readonly AppRegistry? _registry;
    private readonly object _gate = new();
    private readonly List<string> _types = new();

    public DeletedWidgetTypes(AppRegistry? registry = null)
    {
        _registry = registry;
    }

    public void Add(string type)
    {
        lock (_gate)
        {
            _types.Remove(type);
            _types.Add(type);
            if (_types.Count > MaxTypes)
            {
                _types.RemoveAt(0);
            }
        }
    }

    public void DropFrom(PanelLayoutDto layout)
    {
        List<string> types;
        lock (_gate)
        {
            types = _types.ToList();
        }
        foreach (var type in types)
        {
            if (_registry?.TryGet(type[WidgetSettingsService.AppTypePrefix.Length..], out _) != true)
            {
                PanelDeviceRegistry.RemoveFromLayout(layout, type);
            }
        }
    }
}
