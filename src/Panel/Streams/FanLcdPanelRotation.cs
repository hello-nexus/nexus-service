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
public sealed class FanLcdPanelRotation : IFirmwareRotationSource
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

    /// <summary>
    /// Panel record id to streamed key for the firmware-rotated screens only. One rule for every lookup:
    /// non-firmware keys are skipped and the first key in ordinal order wins.
    /// </summary>
    internal static Dictionary<string, string> IndexFirmwareKeys(IReadOnlyDictionary<string, StreamedPanelRecord> streamed)
    {
        var keys = new List<string>(streamed.Keys);
        keys.Sort(StringComparer.Ordinal);
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var id = streamed[key].PanelDeviceId;
            if (!string.IsNullOrEmpty(id) && TrySplit(key, out _, out _))
            {
                index.TryAdd(id, key);
            }
        }
        return index;
    }

    internal static bool TrySplit(string key, out string family, out string serial)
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
        if (_streamed.TryFindFirmwareKey(panelDeviceId, out var key))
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
        if (!TryLocate(panelDeviceId, out var family, out var serial))
        {
            return null;
        }
        int? degrees = null;
        // Under the store lock: Set and the screen-settings routes mutate these dictionaries in Update.
        _store.Read(s =>
        {
            if (SettingsOf(family, s.Devices) is { } screens)
            {
                degrees = (screens.TryGetValue(serial, out var screen) ? screen.Rotation & 3 : 0) * 90;
            }
        });
        return degrees;
    }

    /// <summary>False when the record's screen cannot be found.</summary>
    public bool Set(string panelDeviceId, int degrees)
    {
        if (!TryLocate(panelDeviceId, out var family, out var serial))
        {
            return false;
        }
        var turns = (byte)((degrees / 90) & 3);
        var written = false;
        _store.Update(s =>
        {
            if (SettingsOf(family, s.Devices) is { } screens && screens.TryGetValue(serial, out var screen))
            {
                screen.Rotation = turns;
                written = true;
            }
        });
        return written;
    }

    /// <summary>Tells an open panel page that a screen's rotation changed on its device page.</summary>
    public void NotifyScreenRotated(string family, string serial)
    {
        if (_hub is null)
        {
            return;
        }
        if (_streamed.TryGetPanelId($"{family}:{serial}", out var panelId))
        {
            PanelTopics.BroadcastPanelDevice(_hub, panelId);
        }
    }

    /// <summary>Folds stored half turns into the firmware rotation once at startup; see <see cref="FanLcdHardwareRotationMigration"/>.</summary>
    public void FoldStoredHalfTurns()
    {
        var needed = false;
        _store.Read(s => needed = FanLcdHardwareRotationMigration.NeedsApply(s));
        if (!needed)
        {
            return;
        }
        var streamed = _streamed.Load();
        _store.Update(s => FanLcdHardwareRotationMigration.Apply(s, streamed));
    }
}

/// <summary>Where the panel registry reads a firmware-rotated screen's rotation from.</summary>
public interface IFirmwareRotationSource
{
    /// <summary>Degrees (0/90/180/270) of the screen behind a panel record, or null when it is not a known screen.</summary>
    int? DegreesOf(string panelDeviceId);
}
