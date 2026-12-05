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
    [InlineData("400|{w1}", 100, "1")]
    [InlineData("900|{w1}", 100, "0")]
    [InlineData("400|{w1}", null, "0")]
    [InlineData("abc|{w1}", 100, "0")]
    [InlineData("-5|{w1}", 100, "0")]
    [InlineData("400", 100, "0")]
    [InlineData("400|", 100, "0")]
    [InlineData("", 100, "0")]
    public void ClaimReply_MapsTheScriptsClaimToTheWireVerdict(string claim, int? kiosk, string wire)
        => Assert.Equal(wire, KioskPidOwnership.Wire(LinuxKWinPanelPlacement.ClaimVerdict(claim, Started(), kiosk, ParentOf)));

    private static KioskWindowLatch Started(int kiosk = 100)
    {
        var latch = new KioskWindowLatch();
        latch.Begin(kiosk);
        return latch;
    }

    [Fact]
    public void Latch_OnlyTheFirstWindowOfASpawnIsClaimed()
    {
        var latch = Started();
        Assert.Equal(KioskPidOwnership.Verdict.Ours, latch.Claim("app", 400, 100, ParentOf));
        // A link the page opened in a new window, and a browser xdg-open started under the kiosk.
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("popup", 400, 100, ParentOf));
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("other", 500, 100, ParentOf));
    }

    [Fact]
    public void Latch_TheOwnedWindowKeepsItsClaimAcrossAskAndScriptReload()
    {
        var latch = Started();
        latch.Claim("app", 400, 100, ParentOf);
        Assert.Equal(KioskPidOwnership.Verdict.Ours, latch.Claim("app", 400, 100, ParentOf));
    }

    // Deterministic and conservative: the latch is never handed on, so a surviving popup cannot cover the panel.
    [Fact]
    public void Latch_IsNeverHandedOnAfterTheOwnerGoes()
    {
        var latch = Started();
        latch.Claim("app", 400, 100, ParentOf);
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("popup", 500, 100, ParentOf));
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("popup", 500, 100, ParentOf));
    }

    [Fact]
    public void Latch_ASpawnStartsOverEvenWithTheSamePid()
    {
        var latch = Started();
        latch.Claim("app", 400, 100, ParentOf);
        latch.Begin(100);
        Assert.Equal(KioskPidOwnership.Verdict.Ours, latch.Claim("app2", 400, 100, ParentOf));
    }

    [Fact]
    public void Latch_AClassMatchedWindowTakesTheLatchBeforeAnyDescendant()
    {
        var latch = Started();
        latch.Adopt("app", 400, 100, ParentOf);
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("popup", 500, 100, ParentOf));
        Assert.Equal(KioskPidOwnership.Verdict.Ours, latch.Claim("app", 400, 100, ParentOf));
    }

    [Fact]
    public void Latch_AdoptNeverReplacesAHeldLatch()
    {
        var latch = Started();
        latch.Claim("app", 400, 100, ParentOf);
        latch.Adopt("other", 500, 100, ParentOf);
        Assert.Equal(KioskPidOwnership.Verdict.Ours, latch.Claim("app", 400, 100, ParentOf));
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("other", 500, 100, ParentOf));
        // The same window adopting again is fine.
        latch.Adopt("app", 400, 100, ParentOf);
        Assert.Equal(KioskPidOwnership.Verdict.Ours, latch.Claim("app", 400, 100, ParentOf));
    }

    [Fact]
    public void Latch_AdoptNeedsAPidOfTheCurrentSpawn()
    {
        var latch = Started();
        latch.Adopt("user", 900, 100, ParentOf);
        latch.Adopt("stale", 400, 300, ParentOf);
        latch.Adopt("none", 400, null, ParentOf);
        Assert.Equal(KioskPidOwnership.Verdict.Ours, latch.Claim("app", 400, 100, ParentOf));
    }

    [Fact]
    public void Latch_NeverClaimsForeignWindowsStaleKiosksOrNoKiosk()
    {
        var latch = Started();
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("user", 900, 100, ParentOf));
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("app", 400, null, ParentOf));
        // A claim against a kiosk that is not the current spawn.
        Assert.Equal(KioskPidOwnership.Verdict.NotOurs, latch.Claim("app", 400, 300, ParentOf));
        // Refused windows must not hold the latch.
        Assert.Equal(KioskPidOwnership.Verdict.Ours, latch.Claim("app", 400, 100, ParentOf));
    }

    [Fact]
    public void ClaimBeforeAnySpawnIsRefused()
        => Assert.Equal(KioskPidOwnership.Verdict.NotOurs, new KioskWindowLatch().Claim("app", 400, 100, ParentOf));

    [Theory]
    [InlineData("400|{abc-1}", 400, "{abc-1}")]
    [InlineData("12|x|y", 12, "x|y")]
    public void ParseClaim_SplitsPidAndWindow(string text, int pid, string window)
        => Assert.Equal((pid, window), KioskPidOwnership.ParseClaim(text));

    // The retry and error-recovery rules live in the script: no state waits on a callback
    // (callDBus skips it on an error reply) and asks per window are bounded.
    [Fact]
    public void Script_HoldsNoStateOnTheCallbackAndBoundsAsks()
    {
        var script = LinuxKWinPanelPlacement.Script("DP-1");
        Assert.Contains("\"Claim\"", script);
        Assert.Contains("\"Adopt\"", script);
        Assert.DoesNotContain("Release", script);
        Assert.Contains("const MAX_ASKS = 3;", script);
        Assert.Contains("state.asks >= MAX_ASKS", script);
        Assert.DoesNotContain("pending", script);
        Assert.Contains("[\"frameGeometryChanged\", false]", script);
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
