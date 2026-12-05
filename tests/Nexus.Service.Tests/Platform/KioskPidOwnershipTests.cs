using System.Collections.Generic;
using Nexus.Service.Platform.Linux;
using Xunit;

namespace Nexus.Service.Tests.Platform;

public class KioskPidOwnershipTests
{
    // flatpak run (100) -> bwrap (200) -> sandbox init (300) -> browser (400) -> helper (500); 900 is the user's own browser.
    private static readonly Dictionary<int, int> Parents = new()
    {
        [200] = 100, [300] = 200, [400] = 300, [500] = 400, [100] = 50, [900] = 800, [800] = 1,
    };

    private static int? ParentOf(int pid) => Parents.TryGetValue(pid, out var p) ? p : null;

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(400)]
    [InlineData(500)]
    public void Decide_KioskAndItsDescendantsAreOurs(int pid)
        => Assert.Equal(KioskPidOwnership.Verdict.Ours, KioskPidOwnership.Decide(pid, 100, ParentOf));

    [Theory]
    [InlineData(900)]
    [InlineData(800)]
    [InlineData(50)]
    [InlineData(12345)]
    public void Decide_AnyOtherPidIsNeverOurs(int pid)
        => Assert.Equal(KioskPidOwnership.Verdict.NotOurs, KioskPidOwnership.Decide(pid, 100, ParentOf));

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    [InlineData(1)]
    public void Decide_InvalidWindowPidIsNeverOurs(int pid)
        => Assert.Equal(KioskPidOwnership.Verdict.NotOurs, KioskPidOwnership.Decide(pid, 100, ParentOf));

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    public void Decide_NoKioskYetIsUnknownNotOurs(int? kiosk)
        => Assert.Equal(KioskPidOwnership.Verdict.Unknown, KioskPidOwnership.Decide(400, kiosk, ParentOf));

    [Fact]
    public void Decide_CyclicParentChainTerminatesAsNotOurs()
    {
        var cycle = new Dictionary<int, int> { [10] = 11, [11] = 12, [12] = 10 };
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs,
            KioskPidOwnership.Decide(10, 100, p => cycle.TryGetValue(p, out var q) ? q : null));
    }

    [Fact]
    public void Decide_UnreadableParentIsNotOurs()
        => Assert.Equal(KioskPidOwnership.Verdict.NotOurs, KioskPidOwnership.Decide(400, 100, _ => null));

    [Theory]
    [InlineData("400 (chrome) S 300 400 400 0 -1 4194560", 300)]
    [InlineData("400 (Web Content (x) y) S 77 400 400 0", 77)]
    [InlineData("400 (a b) R 5", 5)]
    public void ParseParentPid_ReadsTheFieldAfterTheLastParenthesis(string stat, int expected)
        => Assert.Equal(expected, KioskPidOwnership.ParseParentPid(stat));

    [Theory]
    [InlineData("")]
    [InlineData("400 chrome S 300")]
    [InlineData("400 (chrome)")]
    [InlineData("400 (chrome) S x 1")]
    public void ParseParentPid_MalformedIsNull(string stat)
        => Assert.Null(KioskPidOwnership.ParseParentPid(stat));

    [Theory]
    [InlineData("400", 100, "1")]
    [InlineData("900", 100, "0")]
    [InlineData("400", null, "2")]
    [InlineData("abc", 100, "0")]
    [InlineData("-5", 100, "0")]
    [InlineData("", 100, "0")]
    public void ClaimReply_MapsTheScriptsPidToTheWireVerdict(string pidText, int? kiosk, string wire)
        => Assert.Equal(wire, KioskPidOwnership.Wire(LinuxKWinPanelPlacement.ClaimVerdict(pidText, kiosk, ParentOf)));

    [Fact]
    public void Script_AsksTheServiceBeforeMovingAWindowItDoesNotMatchByClass()
    {
        var script = LinuxKWinPanelPlacement.Script("DP-1");
        Assert.Contains("\"Claim\"", script);
        Assert.Contains("state.owned", script);
    }

    [Fact]
    public void Hyprland_PlansOnlyAnOwnedWindowWhenTheClassIsTheBrowsersOwn()
    {
        var kiosk = new HyprlandIpc.Client("0x1", "org.chromium.Chromium", "org.chromium.Chromium", 0, true, 0, 0, 400);
        var user = new HyprlandIpc.Client("0x2", "org.chromium.Chromium", "org.chromium.Chromium", 0, true, 0, 0, 900);
        var monitors = new[] { new HyprlandIpc.Monitor(1, "DP-1", 480, 1920, 0, 1, "1") };
        bool Owns(int pid) => KioskPidOwnership.Decide(pid, 100, ParentOf) == KioskPidOwnership.Verdict.Ours;

        var step = LinuxHyprlandPanelPlacement.Plan([user, kiosk], monitors, "DP-1", ownsPid: Owns);
        Assert.Equal("0x1", step.Window.Address);
        Assert.Equal(LinuxHyprlandPanelPlacement.StepKind.NoWindow,
            LinuxHyprlandPanelPlacement.Plan([user], monitors, "DP-1", ownsPid: Owns).Kind);
        Assert.Equal(LinuxHyprlandPanelPlacement.StepKind.NoWindow,
            LinuxHyprlandPanelPlacement.Plan([kiosk], monitors, "DP-1").Kind);
    }

    [Fact]
    public void ParseClients_ReadsThePid()
    {
        var json = """[{"address":"0x1","mapped":true,"class":"c","initialClass":"c","monitor":0,"fullscreen":0,"fullscreenClient":0,"pid":4242}]""";
        Assert.Equal(4242, HyprlandIpc.ParseClients(json)[0].Pid);
    }
}
