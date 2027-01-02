using System;
using Nexus.Service.Panel;
using Xunit;

namespace Nexus.Service.Tests;

public class AdbLocatorTests
{
    [Fact]
    public void DisableMdnsForChildProcesses_SetsProcessEnvironment()
    {
        var prior = Environment.GetEnvironmentVariable(AdbLocator.MdnsEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(AdbLocator.MdnsEnvVar, null);

            AdbLocator.DisableMdnsForChildProcesses();

            Assert.Equal("0", Environment.GetEnvironmentVariable(AdbLocator.MdnsEnvVar));
            Assert.Equal("0", new System.Diagnostics.ProcessStartInfo("adb").Environment[AdbLocator.MdnsEnvVar]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AdbLocator.MdnsEnvVar, prior);
        }
    }
}
