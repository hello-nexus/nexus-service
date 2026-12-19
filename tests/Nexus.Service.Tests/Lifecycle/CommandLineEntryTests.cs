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
}
