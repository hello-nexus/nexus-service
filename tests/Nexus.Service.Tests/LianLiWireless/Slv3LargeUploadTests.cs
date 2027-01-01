using System.Text.RegularExpressions;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Platform;

namespace Nexus.Service.Tests.LianLiWireless;

/// <summary>One 132 LED cable whose windows take 45 packets, at the timing a hardware run measured (see <see cref="Slv3RollingRig"/>).</summary>
public class Slv3LargeUploadTests
{
    private const string Cable = "112233445560";

    [Fact]
    public void The_health_line_reports_lighting_and_control_payloads_written_per_second_beside_the_booked_count()
    {
        using var rig = new Slv3RollingRig(strimer: true);
        rig.Run(30_000);
        var lines = new List<string>();
        var thread = Environment.CurrentManagedThreadId;
        void Collect(string line)
        {
            if (Environment.CurrentManagedThreadId == thread && line.Contains("] health ")) lines.Add(line);
        }
        ServiceLog.LineWritten += Collect;
        try
        {
            rig.Run(65_000);
        }
        finally
        {
            ServiceLog.LineWritten -= Collect;
        }

        var line = Assert.Single(lines);
        int Field(string name) => int.Parse(Regex.Match(line, $@"\b{name}=(\d+)").Groups[1].Value);
        Assert.Equal(rig.LightingPeakPerSecond(), Field("airLightingMax"));
        Assert.InRange(Field("airLightingMax"), 110, 160);
        Assert.InRange(Field("airControlMax"), 1, 20);
        // Late passes booked at once while the first ones still count, and renders that wait out their deadline.
        Assert.Equal(Slv3TxBudget.PayloadsPerSecond, Field("airBookedMax"));
        Assert.InRange(Field("ok"), 28, 32);
        Assert.InRange(Field("airTimeouts"), 1, 12);
    }

    [Fact]
    public void A_lost_upload_that_waited_for_its_late_passes_is_not_rescued()
    {
        using var rig = new Slv3RollingRig(strimer: true);
        rig.Run(30_000);
        var uploads = 0;
        rig.Lose = (_, window, _) => window && ++uploads % 6 == 0;

        rig.Run(60_000);

        Assert.NotEmpty(rig.Reverts);
        Assert.Equal(0, rig.Hub.DeviceWatch.TakeRescueStats(Cable).Rescues);
    }
}
