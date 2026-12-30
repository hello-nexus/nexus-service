using Nexus.Service.Profiles;

namespace Nexus.Service.Tests.Profiles;

public sealed class PresetListRulesTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void StartsFresh_OnlyWithAPresetActive(bool requested, bool hasActive, bool expected) =>
        Assert.Equal(expected, PresetListRules.StartsFresh(requested, hasActive));

    [Theory]
    [InlineData(9, true, true)]
    [InlineData(10, true, false)]
    [InlineData(8, false, true)]
    [InlineData(9, false, false)]
    public void Fits_CountsTheLiveSaveWhenNoPresetIsActive(int count, bool hasActive, bool expected) =>
        Assert.Equal(expected, PresetListRules.Fits(count, hasActive, cap: 10));

    [Fact]
    public void LiveName_UsesTheNextFreePresetNumber()
    {
        Assert.Equal("Preset 1", PresetListRules.LiveName(null, new List<string>()));
        Assert.Equal("Preset 3", PresetListRules.LiveName("", new List<string> { "Gaming", "preset 2" }));
        Assert.Equal("Preset 4", PresetListRules.LiveName("  ", new List<string> { "Preset 3", "B", "C" }));
    }

    [Fact]
    public void LiveName_KeepsTheRequestedName_MadeUnique()
    {
        Assert.Equal("Mine", PresetListRules.LiveName("Mine", new List<string> { "Other" }));
        Assert.NotEqual("Mine", PresetListRules.LiveName("Mine", new List<string> { "mine" }));
    }

    [Fact]
    public void SaveLiveIfNone_SavesOnlyWithNoPresetActive()
    {
        var saved = new List<string>();
        Assert.Null(PresetListRules.SaveLiveIfNone(true, "X", new List<string>(), saved.Add));
        Assert.Empty(saved);

        Assert.Equal("Preset 2", PresetListRules.SaveLiveIfNone(false, null, new List<string> { "A" }, saved.Add));
        Assert.Equal(new[] { "Preset 2" }, saved);
    }

    [Theory]
    [InlineData(1, 2, 1)]
    [InlineData(2, 2, 1)]
    [InlineData(0, 2, 0)]
    [InlineData(0, 0, -1)]
    public void NextAfterDelete_PicksTheNextThenThePrevious(int removedIndex, int remaining, int expected) =>
        Assert.Equal(expected, PresetListRules.NextAfterDelete(removedIndex, remaining));
}
