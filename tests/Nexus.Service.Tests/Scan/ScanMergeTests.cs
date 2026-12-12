using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanMergeTests
{
    private const long Day = 86_400_000;

    private static ScanItem Item(string key, string name = "App", Action<ScanItem>? tweak = null)
    {
        var item = new ScanItem { Key = key, Name = name };
        tweak?.Invoke(item);
        return item;
    }

    private static ScanExplainResult Result(string key, string category = "optional") => new()
    {
        Key = key, What = "w", Category = category, GamingImpact = "none", SafeToRemove = "yes", Note = "n",
    };

    [Fact]
    public void First_scan_is_a_baseline_with_no_appeared_changes()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a"), Item("b|b") }, 1000);

        Assert.Empty(file.Changes);
        Assert.Equal(1000, file.BaselineUtcMs);
        Assert.Equal(1000, file.LastScanUtcMs);
    }

    [Fact]
    public void Later_scan_records_appeared_gone_and_returned()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a") }, 1000);
        ScanMerge.ApplyScan(file, new[] { Item("b|b") }, 2000);

        Assert.Equal(new[] { "appeared", "gone" }, file.Changes.Select(c => c.Type).OrderBy(t => t).ToArray());
        Assert.Equal("gone", file.Items.Single(i => i.Key == "a|a").Status);

        ScanMerge.ApplyScan(file, new[] { Item("a|a"), Item("b|b") }, 3000);

        var a = file.Items.Single(i => i.Key == "a|a");
        Assert.Equal("present", a.Status);
        Assert.Equal(1000, a.FirstSeenUtcMs);
        Assert.Contains(file.Changes, c => c.Type == "appeared" && c.Detail == "returned");
    }

    [Fact]
    public void Gone_item_is_kept_for_ninety_days_then_dropped_but_its_mark_stays()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a") }, 1000);
        ScanMerge.SetMark(file, "a|a", "ignored", null, 1500);
        ScanMerge.ApplyScan(file, Array.Empty<ScanItem>(), 2000);
        ScanMerge.ApplyScan(file, Array.Empty<ScanItem>(), 2000 + (89 * Day));
        Assert.Single(file.Items);

        ScanMerge.ApplyScan(file, Array.Empty<ScanItem>(), 2000 + (91 * Day));

        Assert.Empty(file.Items);
        Assert.Single(file.Marks);
    }

    [Fact]
    public void Scan_keeps_first_seen_and_the_ai_answer()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a") }, 1000);
        ScanMerge.ApplyAi(file, new[] { Result("a|a") }, 1100);
        ScanMerge.ApplyScan(file, new[] { Item("a|a", "Renamed", i => i.MemMb = 9) }, 2000);

        var a = file.Items.Single();
        Assert.Equal("Renamed", a.Name);
        Assert.Equal(9, a.MemMb);
        Assert.Equal(1000, a.FirstSeenUtcMs);
        Assert.NotNull(a.Ai);
    }

    [Fact]
    public void Pending_uninstall_turns_the_gone_change_into_uninstalled()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a") }, 1000);
        file.PendingUninstalls.Add(new ScanPendingUninstall { Key = "a|a", RequestedUtcMs = 1500 });
        ScanMerge.ApplyScan(file, Array.Empty<ScanItem>(), 2000);

        Assert.Contains(file.Changes, c => c.Type == "uninstalled");
        Assert.DoesNotContain(file.Changes, c => c.Type == "gone");
        Assert.Empty(file.PendingUninstalls);
    }

    [Fact]
    public void Changes_keep_the_newest_thousand()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a") }, 1);
        for (var i = 0; i < 1100; i++)
        {
            ScanMerge.SetMark(file, "a|a", "known", null, 10 + i);
        }

        Assert.Equal(ScanMerge.MaxChanges, file.Changes.Count);
        Assert.Equal(10 + 1099, file.Changes[^1].TUtcMs);
    }

    [Fact]
    public void Marks_set_replace_and_remove_with_change_records()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a", "Alpha") }, 1000);

        Assert.True(ScanMerge.SetMark(file, "a|a", "known", "mine", 1100));
        Assert.True(ScanMerge.SetMark(file, "a|a", "ignored", null, 1200));
        Assert.Equal("ignored", file.Marks.Single().Mark);
        Assert.False(ScanMerge.SetMark(file, "a|a", "bogus", null, 1300));
        Assert.False(ScanMerge.SetMark(file, "missing|x", "known", null, 1300));
        Assert.True(ScanMerge.RemoveMark(file, "a|a", 1400));
        Assert.False(ScanMerge.RemoveMark(file, "a|a", 1500));
        Assert.Equal(new[] { "marked", "marked", "unmarked" }, file.Changes.Select(c => c.Type).ToArray());
    }

    [Fact]
    public void Ai_merge_takes_valid_rows_and_leaves_invalid_and_unknown_unexplained()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a"), Item("b|b"), Item("c|c") }, 1000);
        var bad = Result("b|b", "not-a-category");

        var taken = ScanMerge.ApplyAi(file, new[] { Result("a|a"), bad, Result("zzz|zzz") }, 2000);

        Assert.Equal(1, taken);
        Assert.NotNull(file.Items.Single(i => i.Key == "a|a").Ai);
        Assert.Equal(new[] { "b|b", "c|c" }, file.Items.Where(ScanMerge.NeedsExplanation).Select(i => i.Key).ToArray());
    }

    [Fact]
    public void Ai_merge_does_not_overwrite_an_existing_answer_or_explain_local_classes()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a"), Item("n|n", "Nexus", i => i.LocalClass = ScanLocalClass.Nexus) }, 1000);
        ScanMerge.ApplyAi(file, new[] { Result("a|a", "useful") }, 1100);

        var taken = ScanMerge.ApplyAi(file, new[] { Result("a|a", "bloat"), Result("n|n") }, 1200);

        Assert.Equal(0, taken);
        Assert.Equal("useful", file.Items.Single(i => i.Key == "a|a").Ai!.Category);
        Assert.Null(file.Items.Single(i => i.Key == "n|n").Ai);
    }

    [Fact]
    public void Explained_change_is_logged_only_for_items_that_appeared_after_the_baseline()
    {
        var file = new ScanFindingsFile();
        ScanMerge.ApplyScan(file, new[] { Item("a|a") }, 1000);
        ScanMerge.ApplyScan(file, new[] { Item("a|a"), Item("b|b") }, 2000);
        ScanMerge.ApplyAi(file, new[] { Result("a|a"), Result("b|b") }, 3000);

        var explained = file.Changes.Where(c => c.Type == "explained").ToList();
        Assert.Single(explained);
        Assert.Equal("b|b", explained[0].Key);
    }

    [Theory]
    [InlineData("bloat", false, false, false, false, null, false, true)]
    [InlineData("suspicious", false, false, false, false, null, false, true)]
    [InlineData("useful", true, false, false, false, null, false, true)]
    [InlineData("useful", false, true, false, false, null, false, true)]
    [InlineData("useful", false, false, true, true, null, false, true)]
    [InlineData("useful", false, false, true, false, null, false, false)]
    [InlineData("bloat", false, false, false, false, null, true, false)]
    [InlineData("bloat", false, false, false, false, "nexus", false, false)]
    [InlineData("optional", false, true, false, false, "yours", false, true)]
    [InlineData("bloat", true, false, true, true, "yours", false, false)]
    public void Flagged_follows_the_contract(
        string category, bool orphan, bool missing, bool unsigned, bool system, string? local, bool marked, bool expected)
    {
        var item = new ScanItem
        {
            Key = "k",
            Ai = new ScanAi { Category = category },
            Orphan = orphan,
            MissingFile = missing,
            SignState = unsigned ? ScanSignStates.Unsigned : ScanSignStates.Signed,
            RunsAsSystem = system,
            LocalClass = local,
        };

        Assert.Equal(expected, ScanMerge.IsFlagged(item, marked));
    }

    [Fact]
    public void Gone_items_are_never_flagged() =>
        Assert.False(ScanMerge.IsFlagged(new ScanItem { Key = "k", Status = "gone", Orphan = true }, false));
}
