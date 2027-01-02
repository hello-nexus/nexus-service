using System;
using System.IO;
using Nexus.Service.Peripherals.Tryx.Panorama;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// Linux Tryx discovery over a fake /dev + /sys/class/tty tree: <c>adb devices</c>
/// runs only once a Panorama serial node matched.
/// </summary>
public sealed class LinuxTryxPanoramaPortDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tryx-disc-" + Guid.NewGuid().ToString("N"));
    private readonly string _dev;
    private readonly string _tty;
    private int _adbCalls;

    public LinuxTryxPanoramaPortDiscoveryTests()
    {
        _dev = Directory.CreateDirectory(Path.Combine(_root, "dev")).FullName;
        _tty = Directory.CreateDirectory(Path.Combine(_root, "sys", "class", "tty")).FullName;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void AddSerialNode(string name, string vid, string pid)
    {
        File.WriteAllText(Path.Combine(_dev, name), "");
        var usbDir = Directory.CreateDirectory(Path.Combine(_root, "sys", "devices", name)).FullName;
        File.WriteAllText(Path.Combine(usbDir, "idVendor"), vid);
        File.WriteAllText(Path.Combine(usbDir, "idProduct"), pid);
        File.WriteAllText(Path.Combine(usbDir, "serial"), "SN1");
        var ttyDir = Directory.CreateDirectory(Path.Combine(_tty, name)).FullName;
        Directory.CreateSymbolicLink(Path.Combine(ttyDir, "device"), usbDir);
    }

    private string CountingAdb()
    {
        _adbCalls++;
        return "adb-serial";
    }

    [Fact]
    public void NoPanoramaNode_NoAdbDevices()
    {
        AddSerialNode("ttyACM0", "22d9", "2769");

        var found = LinuxTryxPanoramaPortDiscovery.Discover(_dev, _tty, CountingAdb);

        Assert.Empty(found);
        Assert.Equal(0, _adbCalls);
    }

    [Fact]
    public void NoSerialNodes_NoAdbDevices()
    {
        var found = LinuxTryxPanoramaPortDiscovery.Discover(_dev, _tty, CountingAdb);

        Assert.Empty(found);
        Assert.Equal(0, _adbCalls);
    }

    [Fact]
    public void PanoramaNode_RunsAdbDevicesOnce()
    {
        AddSerialNode("ttyACM0", "18d1", "2d03");
        AddSerialNode("ttyACM1", "18d1", "2d03");

        var found = LinuxTryxPanoramaPortDiscovery.Discover(_dev, _tty, CountingAdb);

        Assert.Equal(2, found.Count);
        Assert.All(found, p => Assert.Equal("adb-serial", p.AdbSerial));
        Assert.Equal(1, _adbCalls);
    }
}
