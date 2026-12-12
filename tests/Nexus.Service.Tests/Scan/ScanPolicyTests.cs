using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Scan;
using Xunit;

namespace Nexus.Service.Tests.Scan;

public sealed class ScanPolicyTests
{
    private const long Now = 1_800_000_000_000;
    private static readonly long Day = (long)TimeSpan.FromDays(1).TotalMilliseconds;

    private static ScanItem Item(string category, Action<ScanItem>? tweak = null)
    {
        var item = new ScanItem
        {
            Key = "k", Name = "Some App", Publisher = "Some Vendor", HasUninstaller = true, HasStartupEntries = true, HasRunning = true,
            StartupEntryKinds = { "run-user" },
            Ai = new ScanAi { Category = category },
        };
        tweak?.Invoke(item);
        return item;
    }

    private static ScanRecommendation? Recommend(ScanItem item, bool marked = false)
    {
        ScanPolicy.ApplyCapabilities(item, marked);
        return ScanPolicy.Recommend(item, marked, Now);
    }

    [Theory]
    [InlineData("bloat", "category-bloat")]
    [InlineData("suspicious", "category-suspicious")]
    public void Bloat_and_suspicious_are_recommended_for_removal(string category, string reason)
    {
        var rec = Recommend(Item(category));

        Assert.Equal(ScanActions.Uninstall, rec!.Action);
        Assert.Contains(reason, rec.Reasons);
    }

    [Fact]
    public void Optional_needs_known_disuse_over_sixty_days_and_no_present_hardware()
    {
        Assert.Null(Recommend(Item("optional", i => i.LastUsedUtcMs = Now - (10 * Day))));
        Assert.Null(Recommend(Item("optional", i => i.LastUsedUtcMs = Now - (59 * Day))));
        Assert.Null(Recommend(Item("optional", i =>
        {
            i.LastUsedUtcMs = Now - (90 * Day);
            i.HardwareLink = new ScanHardwareLink { Vendor = "NZXT", Present = true };
        })));

        var unused = Recommend(Item("optional", i => i.LastUsedUtcMs = Now - (61 * Day)));
        Assert.Equal(new[] { "category-optional", "unused-60d", "hardware-absent" }, unused!.Reasons);

        Assert.NotNull(Recommend(Item("optional", i =>
        {
            i.LastUsedUtcMs = Now - (90 * Day);
            i.HardwareLink = new ScanHardwareLink { Vendor = "NZXT", Present = false };
        })));
    }

    [Fact]
    public void An_app_the_history_never_recorded_is_unknown_not_unused()
    {
        Assert.Null(Recommend(Item("optional", i => i.LastUsedUtcMs = null)));

        var bloat = Recommend(Item("bloat", i => i.LastUsedUtcMs = null));
        Assert.Contains("usage-unknown", bloat!.Reasons);
        Assert.DoesNotContain("unused-60d", bloat.Reasons);
    }

    [Fact]
    public void Security_software_is_never_recommended()
    {
        Assert.Null(Recommend(Item("bloat", i => i.IsSecurity = true)));
    }

    [Theory]
    [InlineData("useful")]
    [InlineData("essential")]
    [InlineData("driver-hardware")]
    [InlineData("game-launcher")]
    [InlineData("unknown")]
    public void Other_categories_are_never_recommended(string category) =>
        Assert.Null(Recommend(Item(category, i => i.LastUsedUtcMs = Now - (200 * Day))));

    [Fact]
    public void Marked_needed_by_games_local_and_unexplained_items_are_never_recommended()
    {
        Assert.Null(Recommend(Item("bloat"), marked: true));
        Assert.Null(Recommend(Item("bloat", i => i.NeededByGames = true)));
        Assert.Null(Recommend(Item("bloat", i => i.LocalClass = ScanLocalClass.Yours)));
        Assert.Null(Recommend(Item("bloat", i => i.Ai = null)));
        Assert.Null(Recommend(Item("bloat", i => i.Status = "gone")));
    }

    [Fact]
    public void Action_falls_back_from_uninstall_to_store_removal_to_startup_to_stop()
    {
        Assert.Equal(ScanActions.RemoveStoreApp, Recommend(Item("bloat", i => { i.HasUninstaller = false; i.HasStoreApp = true; }))!.Action);
        Assert.Equal(ScanActions.DisableStartup, Recommend(Item("bloat", i => i.HasUninstaller = false))!.Action);
        Assert.Equal(ScanActions.Stop, Recommend(Item("bloat", i => { i.HasUninstaller = false; i.StartupEntryKinds.Clear(); }))!.Action);
        Assert.Null(Recommend(Item("bloat", i => { i.HasUninstaller = false; i.StartupEntryKinds.Clear(); i.HasRunning = false; })));
    }
}
