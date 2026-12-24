using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Deck;

/// <summary>physical reserves key 0 for Back at folder depth >= 1 (DeckConfigNavigation.FitToGrid); widget does not.</summary>
public enum DeckTargetKind { Physical, Widget }

/// <summary>A deck's "Page keys: Off": Swipe when a touch strip or touch keys always turn pages, Encoders bounding which of a page's dials exist on the deck.</summary>
public sealed record PageKeysOff(bool Swipe, int Encoders);

/// <summary>
/// Walks a <see cref="DeckConfig"/> tree by page index + folder path /
/// dot-joined slot path, mirroring nexus-web's <c>deckLayout.ts</c>
/// resolution rules. Shared by the connection worker (physical key -> slot)
/// and the routes (test-press, image slot addressing). ParseSlotPath,
/// BuildSlotPath, ResolveView and ResolveSlot stay page-independent (the
/// page is always a separate argument) - that is the grammar test-press and
/// physical key resolution use. ParseImageRefSlotPath/BuildImageRefSlotPath
/// below are the separate, page-qualified grammar the ImageRefs wire
/// contract (v2) uses instead: the page leads the same dot-chain as its own
/// new first segment, matching nexus-web's deckImageSlotPath.
/// </summary>
public static class DeckConfigNavigation
{
    /// <summary>A preset always needs at least one page for its editor to add keys to; DeckConfigConverter.Write emits pages:[] for a bare `new DeckConfig()`, which only its own Read self-heals.</summary>
    public static DeckConfig EmptyConfig() => new() { Pages = { new DeckPage() } };

    /// <summary>
    /// The slot list at the given page + folder path, or null when the page
    /// is out of range or the folder path no longer resolves (a folder was
    /// removed or replaced by a leaf action).
    /// </summary>
    public static List<DeckSlot>? ResolveView(DeckConfig config, int page, IReadOnlyList<int> folderPath)
    {
        if (page < 0 || page >= config.Pages.Count)
        {
            return null;
        }
        var slots = config.Pages[page].Slots;
        foreach (var idx in folderPath)
        {
            if (idx < 0 || idx >= slots.Count)
            {
                return null;
            }
            var folder = slots[idx].Folder;
            if (folder is null)
            {
                return null;
            }
            slots = folder.Slots;
        }
        return slots;
    }

    /// <summary>The slot at a dot-joined index path from a page's root, or null if it does not resolve.</summary>
    public static DeckSlot? ResolveSlot(DeckConfig config, int page, IReadOnlyList<int> indices)
    {
        if (indices.Count == 0)
        {
            return null;
        }
        var parentPath = new List<int>(indices.Count - 1);
        for (var i = 0; i < indices.Count - 1; i++)
        {
            parentPath.Add(indices[i]);
        }
        var view = ResolveView(config, page, parentPath);
        if (view is null)
        {
            return null;
        }
        var last = indices[^1];
        return last >= 0 && last < view.Count ? view[last] : null;
    }

    /// <summary>Parses a route's dot-joined slotPath ("3" or "2.5") into indices, or null if malformed.</summary>
    public static List<int>? ParseSlotPath(string slotPath)
    {
        var parts = slotPath.Split('.');
        var result = new List<int>(parts.Length);
        foreach (var part in parts)
        {
            if (!int.TryParse(part, out var idx) || idx < 0)
            {
                return null;
            }
            result.Add(idx);
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>Builds the dot-joined slotPath for a slot at folderPath + slotIndex.</summary>
    public static string BuildSlotPath(IReadOnlyList<int> folderPath, int slotIndex)
    {
        if (folderPath.Count == 0)
        {
            return slotIndex.ToString();
        }
        var sb = new System.Text.StringBuilder();
        foreach (var idx in folderPath)
        {
            sb.Append(idx).Append('.');
        }
        sb.Append(slotIndex);
        return sb.ToString();
    }

    /// <summary>
    /// Splits a page-qualified ImageRefs slot path ("0.3", "2.1.5" - the
    /// page leads the dot-chain) into the page index plus the page-relative
    /// folder path and slot index that ResolveView/ResolveSlot expect. The
    /// reserved "back" key never reaches this - callers special-case it
    /// first, since it stays page-independent. Returns null when the string
    /// does not parse into at least a page segment and a slot index (a
    /// legacy pre-v2 single-segment path has no page and is treated as an
    /// orphan, not resolved).
    /// </summary>
    public static (int Page, List<int> FolderPath, int SlotIndex)? ParseImageRefSlotPath(string slotPath)
    {
        var indices = ParseSlotPath(slotPath);
        if (indices is null || indices.Count < 2)
        {
            return null;
        }
        var page = indices[0];
        var folderPath = indices.GetRange(1, indices.Count - 2);
        var slotIndex = indices[^1];
        return (page, folderPath, slotIndex);
    }

    /// <summary>Builds the page-qualified ImageRefs slot path ("0.3", "2.1.5") for a slot at folderPath + slotIndex on the given page, matching nexus-web's deckImageSlotPath.</summary>
    public static string BuildImageRefSlotPath(int page, IReadOnlyList<int> folderPath, int slotIndex) =>
        $"{page}.{BuildSlotPath(folderPath, slotIndex)}";

    /// <summary>Inner icon-grid dimensions for a Deck widget's panel size, matching nexus-web's innerGridForSize (deckLayout.ts).</summary>
    public static (int Cols, int Rows) InnerGridForSize(string size) => size switch
    {
        "4x4" => (4, 4),
        "4x1" => (4, 1),
        "4x2" => (4, 2),
        "2x4" => (2, 4),
        _ => (2, 2),
    };

    /// <summary>Cap on fitted pages a single overflowing authored page can expand into, guarding against a pathological (near-zero key count) target.</summary>
    private const int MaxFittedPagesPerAuthoredPage = 64;

    /// <summary>True when a slot carries anything a trailing-empty trim or fit-capacity truncation must preserve, matching nexus-web's deckLayout.ts slotHasContent (color alone does not count).</summary>
    public static bool SlotHasContent(DeckSlot slot) =>
        slot.Action is not null || slot.Folder is not null || slot.Icon is not null || !string.IsNullOrEmpty(slot.Label);

    /// <summary>True when any page of a config has a slot with content, recursing into folders - matching nexus-web's deckLayout.ts pageHasContent. Used by migrations deciding whether a legacy live config is worth hoisting into a preset.</summary>
    public static bool HasContent(DeckConfig config) =>
        config.Pages.Any(page => page.Slots.Any(SlotHasContentRecursive));

    private static bool SlotHasContentRecursive(DeckSlot slot) =>
        SlotHasContent(slot) || (slot.Folder?.Slots.Any(SlotHasContentRecursive) ?? false);

    /// <summary>The deck swipes, or this page has a Page dial the deck has, alone or in a stack (every dial deck can cycle a stack to it).</summary>
    public static bool TurnsWithoutPageKeys(DeckPage page, PageKeysOff off) =>
        off.Swipe || (page.Dials?.Take(off.Encoders).Any(HasPageDial) ?? false);

    private static bool HasPageDial(DeckDial? dial) =>
        dial?.Stack is { Count: >= 2 } stack
            ? stack.Any(e => e?.Action?.Type == DeckDialTypes.Page)
            : dial?.Action?.Type == DeckDialTypes.Page;

    /// <summary>
    /// Projects a host-wide preset (authored at presetCols x presetRows) onto a
    /// concrete instance grid: pages are trimmed, padded, or chunked across
    /// synthetic next/prev pages (DeckSlot.Auto) when they overflow. With
    /// pageNav, every page of a multi-page deck also gets auto prev/next keys
    /// and goto targets follow the displayed pages. When the key count matches
    /// the preset's own grid and there is no nav to add (single page, or a
    /// surface without pageNav) the preset's config is returned unchanged,
    /// same reference, so callers must treat it as read-only. Folders are
    /// trimmed and truncated to the target's folder capacity (slotCountAtDepth
    /// semantics), not paginated. Never persisted: callers resolve this fresh
    /// from the stored preset on every read. pageKeysOff drops the neighbour
    /// nav only on pages that <see cref="TurnsWithoutPageKeys"/>.
    /// </summary>
    public static DeckConfig FitToGrid(int presetCols, int presetRows, DeckConfig presetDeck, int targetCols, int targetRows, DeckTargetKind kind, bool pageNav = true, PageKeysOff? pageKeysOff = null)
    {
        var targetKeyCount = targetCols * targetRows;
        if (targetKeyCount <= 0)
        {
            return new DeckConfig();
        }
        // A multi-page deck needs auto nav keys even on its own grid, so only a
        // single-page deck (or one on a surface without nav) of the same key
        // count is returned as-is.
        if (presetCols * presetRows == targetKeyCount && (presetDeck.Pages.Count <= 1 || !pageNav))
        {
            return presetDeck;
        }

        var outPages = new List<DeckPage>();
        // Every page of a multi-page deck reaches its neighbours by tap: prev on
        // all but the first page, next on all but the last, unless the page's
        // own key sits in the chunk that would carry the auto one. Fit-time
        // only; the stored preset never holds these keys. Nav does not wrap
        // (the first page has no prev, the last no next), same as overflow
        // chunks. Without pageNav only overflow chunks get nav.
        var lastPage = presetDeck.Pages.Count - 1;
        var pageStarts = new List<int>();
        for (var pageIndex = 0; pageIndex < presetDeck.Pages.Count; pageIndex++)
        {
            var page = presetDeck.Pages[pageIndex];
            var trimmed = TrimTrailingEmpty(page.Slots);
            pageStarts.Add(outPages.Count);
            var nav = pageNav && (pageKeysOff is null || !TurnsWithoutPageKeys(page, pageKeysOff));
            foreach (var chunk in ChunkRoot(trimmed, targetKeyCount, nav && pageIndex > 0, nav && pageIndex < lastPage))
            {
                var fitted = chunk.Select(slot => FitSlot(slot, kind, targetKeyCount, depth: 0)).ToList();
                outPages.Add(new DeckPage { Slots = PadTo(fitted, targetKeyCount), Dials = CopyDials(page.Dials), KeptDials = CopyDials(page.KeptDials), ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(page.ExtensionData) });
            }
        }
        // A goto target is an authored page index; once earlier pages split
        // into chunks the displayed index of that page moves, so retarget it
        // onto the page's first chunk.
        foreach (var outPage in outPages)
        {
            outPage.Slots = RetargetGoto(outPage.Slots, pageStarts);
        }
        if (outPages.Count == 0)
        {
            outPages.Add(new DeckPage { Slots = PadTo(new List<DeckSlot>(), targetKeyCount) });
        }
        return new DeckConfig { Pages = outPages, DefaultTitleStyle = presetDeck.DefaultTitleStyle, ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(presetDeck.ExtensionData) };
    }

    private static List<DeckDial>? CopyDials(List<DeckDial>? dials) => dials is null ? null : new List<DeckDial>(dials);

    /// <summary>Removes trailing slots with no content (SlotHasContent false); interior gaps are kept.</summary>
    private static List<DeckSlot> TrimTrailingEmpty(List<DeckSlot> slots)
    {
        var end = slots.Count;
        while (end > 0 && !SlotHasContent(slots[end - 1]))
        {
            end--;
        }
        return slots.Take(end).ToList();
    }

    private static List<DeckSlot> PadTo(List<DeckSlot> slots, int count)
    {
        var result = slots.Take(count).ToList();
        while (result.Count < count)
        {
            result.Add(new DeckSlot());
        }
        return result;
    }

    private static DeckSlot NavKey(string op) => new() { Action = new DeckAction { Type = "page", Op = op }, Auto = true };

    private static bool IsOwnPageKey(DeckSlot slot, string op) =>
        slot.Auto != true && slot.Action is { Type: "page" } a && a.Op == op;

    /// <summary>
    /// Splits an authored (already trimmed) root slot list into fitted pages
    /// of exactly targetKeyCount slots each. Every non-final chunk reserves
    /// its last slot for a "next" key and every non-initial chunk its first
    /// slot for a "prev" key. hasPrevNeighbour / hasNextNeighbour (an authored
    /// page before / after this one) reserve the same keys on the first / last
    /// chunk even when nothing overflows, displacing content onto an extra
    /// chunk. The page's own page key suppresses the matching auto key only
    /// when it sits in the chunk that would carry it (own prev in the first
    /// chunk, own next in the last); otherwise the neighbour would be
    /// unreachable.
    /// </summary>
    private static List<List<DeckSlot>> ChunkRoot(List<DeckSlot> slots, int targetKeyCount, bool hasPrevNeighbour, bool hasNextNeighbour)
    {
        if (slots.Count <= targetKeyCount && !hasPrevNeighbour && !hasNextNeighbour)
        {
            return new List<List<DeckSlot>> { slots };
        }
        // Below the minimum for a middle chunk (prev, one key, next) a nav
        // split cannot make progress; split flat without nav instead.
        if (targetKeyCount < 3)
        {
            if (slots.Count <= targetKeyCount)
            {
                return new List<List<DeckSlot>> { slots };
            }
            var flat = new List<List<DeckSlot>>();
            for (var i = 0; i < slots.Count && flat.Count < MaxFittedPagesPerAuthoredPage; i += targetKeyCount)
            {
                flat.Add(slots.Skip(i).Take(targetKeyCount).ToList());
            }
            return flat;
        }

        var hasOwnPrev = slots.Any(s => IsOwnPageKey(s, "prev"));
        var hasOwnNext = slots.Any(s => IsOwnPageKey(s, "next"));
        var navPrev = hasPrevNeighbour && !hasOwnPrev;
        var navNext = hasNextNeighbour && !hasOwnNext;
        // The flags only ever turn on, so this settles within a few passes.
        while (true)
        {
            var chunks = ChunkWithNav(slots, targetKeyCount, navPrev, navNext);
            var firstOk = !hasPrevNeighbour || navPrev || chunks[0].Any(s => IsOwnPageKey(s, "prev"));
            var lastOk = !hasNextNeighbour || navNext || chunks[^1].Any(s => IsOwnPageKey(s, "next"));
            if (firstOk && lastOk)
            {
                return chunks;
            }
            navPrev |= !firstOk;
            navNext |= !lastOk;
        }
    }

    private static List<List<DeckSlot>> ChunkWithNav(List<DeckSlot> slots, int targetKeyCount, bool navPrev, bool navNext)
    {
        var chunks = new List<List<DeckSlot>>();
        var idx = 0;
        while ((chunks.Count == 0 || idx < slots.Count) && chunks.Count < MaxFittedPagesPerAuthoredPage)
        {
            var prev = chunks.Count > 0 || navPrev;
            var remaining = slots.Count - idx;
            var isLast = remaining <= targetKeyCount - (prev ? 1 : 0) - (navNext ? 1 : 0);
            var take = isLast ? remaining : targetKeyCount - (prev ? 1 : 0) - 1;
            var chunk = new List<DeckSlot>();
            if (prev)
            {
                chunk.Add(NavKey("prev"));
            }
            chunk.AddRange(slots.GetRange(idx, take));
            idx += take;
            if (isLast && navNext)
            {
                // The next key sits in the last slot, after any blank padding.
                while (chunk.Count < targetKeyCount - 1)
                {
                    chunk.Add(new DeckSlot());
                }
                chunk.Add(NavKey("next"));
            }
            else if (!isLast)
            {
                chunk.Add(NavKey("next"));
            }
            chunks.Add(chunk);
            if (isLast)
            {
                break;
            }
        }
        return chunks;
    }

    /// <summary>Retargets every goto page key (folders included) from an authored page index to that page's first fitted chunk. Slots needing no change pass through; a changed slot is a copy, never a mutation of the stored preset.</summary>
    private static List<DeckSlot> RetargetGoto(List<DeckSlot> slots, List<int> pageStarts) =>
        slots.Select(slot => RetargetGoto(slot, pageStarts)).ToList();

    private static DeckSlot RetargetGoto(DeckSlot slot, List<int> pageStarts)
    {
        if (!NeedsRetarget(slot, pageStarts))
        {
            return slot;
        }
        var wrapper = new DeckConfig { Pages = { new DeckPage { Slots = { slot } } } };
        var copy = DeepCopyConfig(wrapper).Pages[0].Slots[0];
        ApplyRetarget(copy, pageStarts);
        return copy;
    }

    private static bool IsRetargetableGoto(DeckSlot slot, List<int> pageStarts) =>
        slot.Action is { Type: "page", Op: "goto", Target: { } t } && t >= 0 && t < pageStarts.Count && pageStarts[t] != t;

    private static bool NeedsRetarget(DeckSlot slot, List<int> pageStarts) =>
        IsRetargetableGoto(slot, pageStarts) || (slot.Folder?.Slots.Any(s => NeedsRetarget(s, pageStarts)) ?? false);

    private static void ApplyRetarget(DeckSlot slot, List<int> pageStarts)
    {
        if (IsRetargetableGoto(slot, pageStarts))
        {
            slot.Action!.Target = pageStarts[slot.Action.Target!.Value];
        }
        if (slot.Folder is not null)
        {
            foreach (var child in slot.Folder.Slots)
            {
                ApplyRetarget(child, pageStarts);
            }
        }
    }

    /// <summary>Fits one slot for display at the given depth: a leaf/action slot passes through verbatim, a folder's own slots are trimmed and truncated (not paginated) to the target's folder capacity at depth+1.</summary>
    private static DeckSlot FitSlot(DeckSlot slot, DeckTargetKind kind, int targetKeyCount, int depth)
    {
        if (slot.Folder is null)
        {
            return slot;
        }
        var capacity = kind == DeckTargetKind.Physical ? Math.Max(0, targetKeyCount - 1) : targetKeyCount;
        var trimmed = TrimTrailingEmpty(slot.Folder.Slots);
        var limited = trimmed.Take(capacity).Select(s => FitSlot(s, kind, targetKeyCount, depth + 1)).ToList();
        return new DeckSlot
        {
            Icon = slot.Icon,
            Label = slot.Label,
            Color = slot.Color,
            Title = slot.Title,
            Action = slot.Action,
            Auto = slot.Auto,
            Folder = new DeckFolder { Slots = PadTo(limited, capacity), Dials = CopyDials(slot.Folder.Dials), ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(slot.Folder.ExtensionData) },
            ExtensionData = Nexus.Service.Persistence.UnknownFields.Clone(slot.ExtensionData),
        };
    }

    /// <summary>Deep-copies a DeckConfig by round-tripping it through DeckConfigConverter - the tree nests DeckFolder/DeckSlot/DeckAction/DeckSequenceStep, so a hand-rolled clone would have to mirror every branch of that converter.</summary>
    public static DeckConfig DeepCopyConfig(DeckConfig source) =>
        System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(source, Nexus.Service.Serialization.AppJsonContext.Default.DeckConfig),
            Nexus.Service.Serialization.AppJsonContext.Default.DeckConfig)!;
}
