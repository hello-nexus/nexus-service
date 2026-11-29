using System;
using System.Collections.Generic;
using Nexus.Service.Models.Panel;
using Nexus.Service.Peripherals.FanLcd;
using Nexus.Service.Peripherals.JpegPanels;
using Nexus.Service.Peripherals.LianLiFlex;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Sockets;

namespace Nexus.Service.Panel.Streams;

/// <summary>
/// A Lian Li square LCD's panel rotation: the screen's firmware rotation, one value shared with the
/// device page. The panel record never stores it; it is read and written on the screen's settings.
/// </summary>
public sealed class FanLcdPanelRotation
{
    private readonly IConfigStore _store;
    private readonly StreamedPanelStore _streamed;
    private readonly MultiplexHub? _hub;

    public FanLcdPanelRotation(IConfigStore store, StreamedPanelStore streamed, MultiplexHub? hub = null)
    {
        _store = store;
        _streamed = streamed;
        _hub = hub;
    }

    /// <summary>The settings dictionary of a firmware-rotated family, or null for any other family.</summary>
    internal static Dictionary<string, LianLiWirelessScreenSettings>? SettingsOf(string family, DevicesSettings devices)
    {
        if (string.Equals(family, JpegPanelModel.TlLcd.HandlerId, StringComparison.Ordinal))
        {
            return devices.TlLcdScreens;
        }
        if (string.Equals(family, FlexScreens.PanelFamilyId, StringComparison.Ordinal))
        {
            return devices.FlexLcdScreens;
        }
        if (string.Equals(family, Slv3LcdScreens.PanelFamilyId, StringComparison.Ordinal))
        {
            return devices.LianLiWireless.Screens;
        }
        return null;
    }

    /// <summary>The family and screen serial a panel record was minted for, from the streamed panel's <c>family:serial</c> key.</summary>
    internal static bool TryLocate(
        IReadOnlyDictionary<string, StreamedPanelRecord> streamed, string panelDeviceId, out string family, out string serial)
    {
        foreach (var (key, record) in streamed)
        {
            if (string.Equals(record.PanelDeviceId, panelDeviceId, StringComparison.Ordinal) && TrySplit(key, out family, out serial))
            {
                return true;
            }
        }
        family = "";
        serial = "";
        return false;
    }

    private static bool TrySplit(string key, out string family, out string serial)
    {
        var colon = key.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && PanelRotation.IsFirmwareRotatedFamily(key[..colon]))
        {
            family = key[..colon];
            serial = key[(colon + 1)..];
            return true;
        }
        family = "";
        serial = "";
        return false;
    }

    private bool TryLocate(string panelDeviceId, out string family, out string serial)
    {
        if (_streamed.TryFindKey(panelDeviceId, out var key))
        {
            return TrySplit(key, out family, out serial);
        }
        family = "";
        serial = "";
        return false;
    }

    /// <summary>The screen's firmware rotation in degrees for a panel record, or null when it is not a known firmware-rotated screen.</summary>
    public int? DegreesOf(string panelDeviceId)
    {
        if (!TryLocate(panelDeviceId, out var family, out var serial)
            || SettingsOf(family, _store.Load().Devices) is not { } screens)
        {
            return null;
        }
        return (screens.TryGetValue(serial, out var screen) ? screen.Rotation & 3 : 0) * 90;
    }

    /// <summary>False when the record's screen cannot be found.</summary>
    public bool Set(string panelDeviceId, int degrees)
    {
        if (!TryLocate(panelDeviceId, out var family, out var serial))
        {
            return false;
        }
        var turns = (byte)((degrees / 90) & 3);
        _store.Update(s =>
        {
            if (SettingsOf(family, s.Devices) is not { } screens)
            {
                return;
            }
            if (!screens.TryGetValue(serial, out var screen))
            {
                screen = new LianLiWirelessScreenSettings();
                screens[serial] = screen;
            }
            screen.Rotation = turns;
        });
        return true;
    }

    /// <summary>Tells an open panel page that a screen's rotation changed on its device page.</summary>
    public void NotifyScreenRotated(string family, string serial)
    {
        if (_hub is null)
        {
            return;
        }
        foreach (var (key, record) in _streamed.Load())
        {
            if (string.Equals(key, $"{family}:{serial}", StringComparison.Ordinal))
            {
                PanelTopics.BroadcastPanelDevice(_hub, record.PanelDeviceId);
                return;
            }
        }
    }

    /// <summary>Folds stored half turns into the firmware rotation once at startup; see <see cref="FanLcdHardwareRotationMigration"/>.</summary>
    public void FoldStoredHalfTurns()
    {
        var streamed = _streamed.Load();
        if (streamed.Count == 0)
        {
            return;
        }
        _store.Update(s => FanLcdHardwareRotationMigration.Apply(s, streamed));
    }
}
