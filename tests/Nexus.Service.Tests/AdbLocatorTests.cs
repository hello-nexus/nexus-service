using System.IO;
using Nexus.Service.Panel;
using Xunit;

namespace Nexus.Service.Tests;

public class AdbLocatorTests
{
    [Fact]
    public void StartServerStartInfo_TurnsOffMdns()
    {
        var adbPath = Path.Combine(Path.GetTempPath(), "tools", "adb");

        var psi = AdbLocator.StartServerStartInfo(adbPath);

        Assert.Equal("start-server", psi.Arguments);
        Assert.Equal(adbPath, psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.CreateNoWindow);
        Assert.Equal("0", psi.Environment["ADB_MDNS"]);
    }
}
