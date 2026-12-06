using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nexus.Service.Peripherals.Battery;
using Nexus.Service.Peripherals.Hid;

namespace Nexus.Service.Tests.Peripherals.Battery;

/// <summary>A clock that only moves when a fake device waits on it, so reader tests run instantly.</summary>
internal sealed class FakeClock
{
    public long Ms { get; set; } = 1_000;
}

/// <summary>A HID device whose replies a test scripts: each write is handed to <see cref="OnWrite"/>, which queues the reports the device answers with.</summary>
internal sealed class FakeHidDevice : IHidDevice
{
    private readonly FakeClock _clock;
    private readonly Queue<byte[]> _queue = new();

    public FakeHidDevice(FakeClock clock)
    {
        _clock = clock;
    }

    public List<byte[]> Writes { get; } = new();
    public Action<byte[], FakeHidDevice>? OnWrite { get; set; }
    public bool Closed { get; private set; }
    public bool FailReads { get; set; }
    public int VendorId => 0;
    public int ProductId => 0;
    public string Path => "fake";
    public string? Serial => null;
    public int UsagePage => 0;
    public int Usage => 0;

    public void Enqueue(params byte[][] reports)
    {
        foreach (var report in reports)
        {
            _queue.Enqueue(report);
        }
    }

    public bool Write(ReadOnlySpan<byte> report)
    {
        var copy = report.ToArray();
        Writes.Add(copy);
        OnWrite?.Invoke(copy, this);
        return true;
    }

    public int Read(Span<byte> buffer, int timeoutMs)
    {
        if (FailReads)
        {
            return -1;
        }
        if (_queue.Count > 0)
        {
            var report = _queue.Dequeue();
            report.CopyTo(buffer);
            return report.Length;
        }
        _clock.Ms += timeoutMs;
        return 0;
    }

    public bool SetFeature(ReadOnlySpan<byte> report) => false;
    public bool GetFeature(Span<byte> buffer) => false;
    public bool GetInputReport(Span<byte> buffer) => false;
    public bool SetOutputReport(ReadOnlySpan<byte> report) => false;

    public void Dispose()
    {
        Closed = true;
    }
}

internal sealed class FakeHidEnumerator : IHidEnumerator
{
    public List<HidDeviceInfo> Infos { get; } = new();
    public FakeHidDevice? Device { get; set; }
    public List<string> OpenedPaths { get; } = new();
    public List<string?> Markers { get; } = new();

    public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId) =>
        Infos.Where(i => i.VendorId == vendorId && i.ProductId == productId).ToList();

    public IReadOnlyList<HidDeviceInfo> Find(int vendorId, int productId, string pathMarker)
    {
        Markers.Add(pathMarker);
        return Find(vendorId, productId).Where(i => i.Path.Contains(pathMarker, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public IHidDevice? Open(string path, bool forInput = false)
    {
        OpenedPaths.Add(path);
        return Device;
    }
}

internal static class BatteryTestLog
{
    /// <summary>A log writing to a throwaway directory; <paramref name="dir"/> is where to read it back.</summary>
    public static PeripheralBatteryLog Create(out string dir)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-battery-test-" + Guid.NewGuid().ToString("N"));
        dir = path;
        return new PeripheralBatteryLog(() => path, () => new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    }

    public static string Read(string dir)
    {
        var file = System.IO.Path.Combine(dir, PeripheralBatteryLog.FileName);
        return File.Exists(file) ? File.ReadAllText(file) : "";
    }
}
