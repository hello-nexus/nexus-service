using System;
using System.IO;

namespace Nexus.Service.Tests.Platform;

/// <summary>A throwaway /sys tree with the hidraw and hwmon device links the hwmon helpers follow.</summary>
internal sealed class FakeSysfs : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "nexus-sysfs-" + Guid.NewGuid().ToString("N"));

    public void Hidraw(string node, string hidDevice)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Root, "class", "hidraw", node)).FullName;
        Directory.CreateSymbolicLink(Path.Combine(dir, "device"), Device(hidDevice));
    }

    public void Hwmon(string node, string chip, string hidDevice, bool fans)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Root, "class", "hwmon", node)).FullName;
        File.WriteAllText(Path.Combine(dir, "name"), chip + "\n");
        Directory.CreateSymbolicLink(Path.Combine(dir, "device"), Device(hidDevice));
        if (fans) File.WriteAllText(Path.Combine(dir, "fan1_input"), "1200\n");
    }

    private string Device(string hidDevice) =>
        Directory.CreateDirectory(Path.Combine(Root, "devices", hidDevice)).FullName;

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { }
    }
}
