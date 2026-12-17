using System.Linq;
using Nexus.Service.Models.Panel;
using Nexus.Service.Persistence;

namespace Nexus.Service.Panel;

/// <summary>
/// v32: the 8.8 inch strip stores its layout per orientation (it kept one for both mountings before).
/// A record in landscape is untouched. A record in portrait gets the layout copied into the portrait slot,
/// keeping the original page and widget ids, because state outside the service is keyed by them; the
/// landscape fields stay filled with a re-identified copy (ids derived from the originals), so a downgraded
/// build still finds a layout and each slot is independent. A downgrade permanently moves a portrait user
/// onto the copy's ids: the next placement treats what the old build left in the landscape fields as the
/// layout on show, and id-keyed state from before the downgrade is orphaned. The copy's deck row is created
/// only when absent; the deck preset itself is host-wide. <see cref="PanelDeviceRecord.LayoutSlots"/> marks
/// a placed record, which keeps the pass idempotent on current documents.
/// </summary>
public static class PanelLayoutSlotsMigration
{
    public const int SchemaVersion = 32;

    /// <summary>True when a record would have its layout copied, which is what the pre-v32 backup guards.</summary>
    public static bool WouldMove(NexusSettings doc) =>
        doc.PanelDevices.Values.Any(r => NeedsPlacing(r) && PanelRotation.IsPortrait(PanelRotation.Effective(r)) && HasLandscapeLook(r))
        || doc.PanelDevices.Values.Any(NeedsClamp);

    /// <summary>True when any record changed.</summary>
    public static bool Apply(NexusSettings doc)
    {
        var changed = false;
        foreach (var record in doc.PanelDevices.Values)
        {
            if (!NeedsPlacing(record))
            {
                continue;
            }
            if (PanelRotation.IsPortrait(PanelRotation.Effective(record)) && HasLandscapeLook(record))
            {
                // Portrait is on show and keeps the ids; the landscape copy is the one re-identified.
                record.PortraitLayout = PanelPresets.CloneLayout(record.Layout);
                record.Layout = CopyWithFreshIds(doc, record.PortraitLayout);
                record.PortraitWidgetSize = record.WidgetSize;
                record.PortraitGridSlots = record.GridSlots;
            }
            record.LayoutSlots = true;
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// A copy of the layout with its own page and widget ids so each slot is fully independent: a widget's
    /// settings are found by id, and a deck widget's mode and preset live in a row keyed by id, which the copy
    /// gets as well, unless it already has one. The ids derive from the old ones, so the same input always gives
    /// the same copy.
    /// </summary>
    private static PanelLayoutDto? CopyWithFreshIds(NexusSettings doc, PanelLayoutDto? source)
    {
        var copy = PanelPresets.CloneLayout(source);
        if (copy is null)
        {
            return null;
        }
        var widgetIds = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.Ordinal);
        void ReidentifyWidget(PanelWidgetDto widget)
        {
            var old = widget.Id;
            widget.Id = FreshId(old);
            widgetIds[old] = widget.Id;
            var oldRow = Deck.DeckInstanceResolver.WidgetInstanceId(old);
            var newRow = Deck.DeckInstanceResolver.WidgetInstanceId(widget.Id);
            if (doc.StreamDeck.Instances.TryGetValue(oldRow, out var row) && !doc.StreamDeck.Instances.ContainsKey(newRow))
            {
                doc.StreamDeck.Instances[newRow] = new DeckInstance
                {
                    Mode = row.Mode,
                    ActivePresetId = row.ActivePresetId,
                    PageSwitcherDeck = row.PageSwitcherDeck is null ? null : Deck.DeckConfigNavigation.DeepCopyConfig(row.PageSwitcherDeck),
                    ExtensionData = UnknownFields.Clone(row.ExtensionData),
                };
            }
        }
        foreach (var page in copy.Pages)
        {
            var newPage = FreshId(page.Id);
            if (copy.ActivePageId == page.Id)
            {
                copy.ActivePageId = newPage;
            }
            page.Id = newPage;
            foreach (var widget in page.Widgets)
            {
                ReidentifyWidget(widget);
            }
        }
        if (copy.Docked is not null)
        {
            foreach (var widget in copy.Docked)
            {
                ReidentifyWidget(widget);
            }
        }
        if (copy.ImmersiveOnLoadWidgetId is { } mark && widgetIds.TryGetValue(mark, out var moved))
        {
            copy.ImmersiveOnLoadWidgetId = moved;
        }
        return copy;
    }

    private static string FreshId(string id) =>
        new System.Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(id + "/portrait"))).ToString();

    /// <summary>
    /// Non-square glass takes quarter turns from this version on, so a quarter stored on one before it was
    /// never shown as a quarter: earlier builds clamped it to the half turn on a rectangle (a record reused
    /// by another family keeps its old value). The turn it displayed is kept. Runs once, with the version
    /// bump only, since a quarter on this glass is a real choice afterwards.
    /// </summary>
    public static bool ClampRectangular(NexusSettings doc)
    {
        var changed = false;
        foreach (var record in doc.PanelDevices.Values.Where(NeedsClamp))
        {
            record.Rotation = record.Rotation >= 180 ? 180 : null;
            changed = true;
        }
        return changed;
    }

    private static bool NeedsClamp(PanelDeviceRecord record) =>
        record.Rotation is 90 or 270
        && record.Capabilities is { SupportsPortrait: not true, CssWidth: > 0, CssHeight: > 0 } caps
        && caps.CssWidth != caps.CssHeight
        && caps.Surface is PanelSurfaces.LcdRound or PanelSurfaces.LcdSquare or PanelSurfaces.LcdWide;

    private static bool NeedsPlacing(PanelDeviceRecord record) =>
        record.Capabilities?.SupportsPortrait == true && record.LayoutSlots != true;

    // Only a record with nothing in the portrait slot has a single layout to place.
    private static bool HasLandscapeLook(PanelDeviceRecord record) =>
        record.PortraitLayout is null && record.PortraitWidgetSize is null && record.PortraitGridSlots is null
        && (record.Layout is not null || record.WidgetSize is not null || record.GridSlots is not null);
}
