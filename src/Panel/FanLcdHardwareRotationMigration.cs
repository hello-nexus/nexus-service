using System.Collections.Generic;
using Nexus.Service.Panel.Streams;
using Nexus.Service.Peripherals.FanLcd;
using Nexus.Service.Persistence;

namespace Nexus.Service.Panel;

/// <summary>
/// The Lian Li square LCDs' panel rotation became the screen's firmware rotation. A screen in panel mode
/// that stored a software half turn on its panel record had the two stacked, so the half turn folds into
/// the firmware rotation and the screen looks the same. Both turn clockwise, but a half turn is the same
/// either way. A screen outside panel mode never showed the half turn, so its firmware rotation stays and
/// the stored half turn is dropped, as it is for a record whose screen is unknown. Idempotent: the cleared record is the marker. Needs the streamed panel
/// map, which is what ties a record to its screen, so it runs at startup rather than in the schema pass.
/// </summary>
public static class FanLcdHardwareRotationMigration
{
    /// <summary>True when any record or screen changed.</summary>
    public static bool Apply(NexusSettings doc, IReadOnlyDictionary<string, StreamedPanelRecord> streamed)
    {
        var changed = false;
        var keys = FanLcdPanelRotation.IndexFirmwareKeys(streamed);
        foreach (var record in doc.PanelDevices.Values)
        {
            var family = record.Capabilities?.Family;
            if (!PanelRotation.IsFirmwareRotatedFamily(family))
            {
                continue;
            }
            var halfTurn = PanelRotation.Effective(record) == 180;
            if (!halfTurn && record.Rotation is null && record.Flip180 is null && record.Portrait is null)
            {
                continue;
            }
            // A record with no known screen has nothing to fold into; the transport no longer turns frames, so the stored turn is dropped.
            if (halfTurn
                && keys.TryGetValue(record.Id, out var key)
                && FanLcdPanelRotation.TrySplit(key, out var located, out var serial)
                && FanLcdPanelRotation.SettingsOf(located, doc.Devices) is { } screens
                && screens.TryGetValue(serial, out var screen)
                && FanLcdContent.IsPanel(screen))
            {
                screen.Rotation = (byte)((screen.Rotation + 2) & 3);
            }
            record.Rotation = null;
            record.Flip180 = null;
            record.Portrait = null;
            changed = true;
        }
        return changed;
    }
}
