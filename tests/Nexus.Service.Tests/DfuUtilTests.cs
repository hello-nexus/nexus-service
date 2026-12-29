using System;
using System.IO;
using Nexus.Service.Devices.Firmware;
using Xunit;

namespace Nexus.Service.Tests;

public class DfuUtilTests
{
    [Fact]
    public void DownloadArgs_targets_the_app_base_with_leave()
    {
        var args = DfuUtil.DownloadArgs("fw.bin", DfuUtil.AppBaseAddress, leave: true);
        Assert.Equal(new[] { "-d", "3402:0a00", "-a", "0", "-s", "0x800C000:leave", "-D", "fw.bin" }, args);
    }

    [Fact]
    public void DownloadArgs_without_leave_omits_the_suffix()
    {
        var args = DfuUtil.DownloadArgs("flag.bin", DfuUtil.BootFlagAddress, leave: false);
        Assert.Equal(new[] { "-d", "3402:0a00", "-a", "0", "-s", "0x801FFF0", "-D", "flag.bin" }, args);
    }

    [Fact]
    public void UploadArgs_requests_a_fixed_length_readback()
    {
        var args = DfuUtil.UploadArgs("readback.bin", DfuUtil.AppBaseAddress, 54420);
        Assert.Equal(new[] { "-d", "3402:0a00", "-a", "0", "-s", "0x800C000:54420", "-U", "readback.bin" }, args);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("No DFU capable USB device available", 0)]
    [InlineData("Found DFU: [3402:0a00] ver=0100, devnum=5, cfg=1, intf=0, path=\"1-2\", alt=0, name=\"@Internal Flash\"", 1)]
    public void CountDfuDevices_counts_matching_vidpid_lines(string output, int expected)
    {
        Assert.Equal(expected, DfuUtil.CountDfuDevices(output));
    }

    [Fact]
    public void ResolveDefaultPath_uses_the_per_os_location()
    {
        var path = DfuUtil.ResolveDefaultPath();

        if (OperatingSystem.IsWindows())
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "tools", "dfu-util", "dfu-util.exe"), path);
        else if (OperatingSystem.IsLinux())
            Assert.True(
                path == "dfu-util" || path == Path.Combine(AppContext.BaseDirectory, "tools", "dfu-util", "dfu-util"),
                path);
        else
            Assert.Equal("dfu-util", path);
    }

    [NonWindowsFact]
    public void A_bare_name_is_runnable_only_as_an_executable_file_on_path()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var root = Directory.CreateTempSubdirectory("nexus-dfu-path-").FullName;
        try
        {
            var plain = Directory.CreateDirectory(Path.Combine(root, "plain")).FullName;
            var folder = Directory.CreateDirectory(Path.Combine(root, "folder")).FullName;
            var good = Directory.CreateDirectory(Path.Combine(root, "good")).FullName;
            File.WriteAllText(Path.Combine(plain, "dfu-util"), "");
            File.SetUnixFileMode(Path.Combine(plain, "dfu-util"), UnixFileMode.UserRead);
            Directory.CreateDirectory(Path.Combine(folder, "dfu-util"));
            File.WriteAllText(Path.Combine(good, "dfu-util"), "");
            File.SetUnixFileMode(Path.Combine(good, "dfu-util"), UnixFileMode.UserRead | UnixFileMode.UserExecute);

            Assert.False(DfuUtil.IsRunnable("dfu-util", null));
            Assert.False(DfuUtil.IsRunnable("dfu-util", $"{plain}:{folder}:{root}/missing"));
            Assert.True(DfuUtil.IsRunnable("dfu-util", $"{plain}:{folder}:{good}"));
            Assert.False(DfuUtil.IsRunnable(Path.Combine(plain, "dfu-util"), good));
            Assert.True(DfuUtil.IsRunnable(Path.Combine(good, "dfu-util"), null));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
