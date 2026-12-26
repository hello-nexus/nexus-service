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
    // No kiosk pid: refused before it opens the X display.
    [Fact]
    public void X11_taskbar_flag_runs_the_one_shot_instead_of_starting_the_service()
    {
        Assert.Equal(1, CommandLineEntry.TryEarlyExit([Nexus.Service.Platform.Linux.LinuxX11PanelTaskbar.Flag]));
    }
#endif
}
