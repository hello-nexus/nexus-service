using Nexus.Service.Lifecycle;
using Xunit;

namespace Nexus.Service.Tests.Lifecycle;

public class CommandLineEntryTests
{
    [Fact]
    public void Install_pawnio_flag_exits_one_off_windows_instead_of_starting_the_service()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(1, CommandLineEntry.TryEarlyExit(["--install-pawnio"]));
    }

    [Fact]
    public void Ota_swap_finalize_flag_exits_one_off_macos_instead_of_starting_the_service()
    {
        if (OperatingSystem.IsMacOS())
        {
            return;
        }

        Assert.Equal(1, CommandLineEntry.TryEarlyExit([Nexus.Service.Update.UnixUpdateApplier.MacSwapFlag]));
    }

#if LINUX
    /// <summary>Falling through would start a second service as the session user on every kiosk open.</summary>
    [Fact]
    public void X11_panel_focus_flag_runs_the_one_shot_instead_of_starting_the_service()
    {
        var real = Nexus.Service.Platform.Linux.LinuxX11KioskFocus.OneShot;
        Nexus.Service.Platform.Linux.LinuxX11KioskFocus.OneShot = () => 42;
        try
        {
            Assert.Equal(42, CommandLineEntry.TryEarlyExit([Nexus.Service.Platform.Linux.LinuxX11KioskFocus.Flag]));
        }
        finally
        {
            Nexus.Service.Platform.Linux.LinuxX11KioskFocus.OneShot = real;
        }
    }
#endif
}
