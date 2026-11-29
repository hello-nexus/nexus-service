using System.Runtime.InteropServices;
using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public class PawnIoPlatformTests
{
    [Theory]
    [InlineData(true, Architecture.X64, true)]
    [InlineData(true, Architecture.X86, true)]
    [InlineData(true, Architecture.Arm64, false)]
    [InlineData(false, Architecture.X64, false)]
    [InlineData(false, Architecture.Arm64, false)]
    public void IsApplicable_FollowsOsAndArchitecture(bool isWindows, Architecture arch, bool expected)
    {
        Assert.Equal(expected, PawnIoPlatform.IsApplicable(isWindows, arch));
    }

    [Fact]
    public async Task UnsupportedSystem_ReportsOkAndNeverInstalls()
    {
        var sys = new PawnIoGateTests.FakeSystem { IsSupported = PawnIoPlatform.IsApplicable(true, Architecture.Arm64), Open = false };
        var gate = new PawnIoGate(new FakeProvider(), sys);

        Assert.True(await gate.ConfirmAfterBootAsync());
        var status = gate.GetStatus();

        Assert.Equal(PawnIoStates.Ok, status.State);
        Assert.Equal(PawnIoStates.FixNone, status.FixAction);
        Assert.Equal(0, sys.Installs);
        Assert.Equal(0, sys.Starts);
        Assert.False(gate.IsNotOkConfirmed);
    }

    private sealed class FakeProvider : IPawnIoProvider
    {
        public bool IsInstalled => false;
        public bool IsOpen => false;
    }
}
