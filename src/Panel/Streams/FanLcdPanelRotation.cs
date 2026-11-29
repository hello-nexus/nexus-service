using System;
using System.Collections.Generic;
using Nexus.Service.Models.Panel;
using Nexus.Service.Peripherals.FanLcd;
using Nexus.Service.Peripherals.JpegPanels;
using Nexus.Service.Peripherals.LianLiFlex;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;

namespace Nexus.Service.Panel.Streams;

/// <summary>
/// A Lian Li square LCD's panel rotation: the screen's firmware rotation, one value shared with the
/// device page. The panel record never stores it; it is read and written on the screen's settings.
/// </summary>
public sealed class FanLcdPanelRotation
{
    private readonly IConfigStore _store;
    private readonly StreamedPanelStore _streamed;

    public FanLcdPanelRotation(IConfigStore store, StreamedPanelStore streamed)
    {
        _store = store;
        _streamed = streamed;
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
            if (!string.Equals(record.PanelDeviceId, panelDeviceId, StringComparison.Ordinal))
            {
                continue;
            }
            var colon = key.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && PanelRotation.IsFirmwareRotatedFamily(key[..colon]))
            {
                family = key[..colon];
                serial = key[(colon + 1)..];
                return true;
            }
        }
        family = "";
        serial = "";
        return false;
    }

    /// <summary>Sets the record's Rotation to the screen's firmware rotation in degrees; other families are left alone.</summary>
    public void Overlay(IEnumerable<PanelDeviceRecord> records)
    {
        IReadOnlyDictionary<string, StreamedPanelRecord>? streamed = null;
        DevicesSettings? devices = null;
        foreach (var record in records)
        {
            if (!PanelRotation.IsFirmwareRotatedFamily(record.Capabilities?.Family))
            {
                continue;
            }
            streamed ??= _streamed.Load();
            devices ??= _store.Load().Devices;
            if (TryLocate(streamed, record.Id, out var family, out var serial)
                && SettingsOf(family, devices) is { } screens)
            {
                record.Rotation = (screens.TryGetValue(serial, out var screen) ? screen.Rotation & 3 : 0) * 90;
            }
        }
    }

    /// <summary>False when the record's screen cannot be found.</summary>
    public bool Set(string panelDeviceId, int degrees)
    {
        if (!TryLocate(_streamed.Load(), panelDeviceId, out var family, out var serial))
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
