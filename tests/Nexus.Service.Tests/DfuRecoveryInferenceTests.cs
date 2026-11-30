using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Firmware;
using Xunit;

namespace Nexus.Service.Tests;

public sealed class DfuRecoveryInferenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"nexus-dfu-infer-{Guid.NewGuid():N}");

    public DfuRecoveryInferenceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static UsbDeviceEntry Q60Display(int pid = 0x201C) =>
        new() { VendorId = 0x0E8D, ProductId = pid, Name = "HYTE Q60 Display" };
    private static UsbDeviceEntry Q80Display() =>
        new() { VendorId = 0x0E8D, ProductId = 0x201C, Name = "HYTE Q80 Display" };
    private static UsbDeviceEntry Cooler(int pid) =>
        new() { VendorId = 0x3402, ProductId = pid, Name = "HYTE THICC Q60" };

    private sealed class FakeUsb(List<UsbDeviceEntry> entries) : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Enumerate() => entries;
    }

    [Fact]
    public void Infers_q60_when_only_a_q60_display_is_present()
    {
        var basis = DfuProductKey.InferQ60FromPresence(new HardwarePresence(new FakeUsb(new() { Q60Display() })));
        Assert.NotNull(basis);
        Assert.Contains("0E8D:201C", basis);
    }

    [Fact]
    public void Infers_q60_for_the_resume_display_pid()
    {
        Assert.NotNull(DfuProductKey.InferQ60FromPresence(new HardwarePresence(new FakeUsb(new() { Q60Display(0x201D) }))));
    }

    [Theory]
    [InlineData(0x0400)]
    [InlineData(0x0403)]
    public void Refuses_when_an_app_mode_cooler_is_enumerated(int coolerPid)
    {
        var usb = new FakeUsb(new() { Q60Display(), Cooler(coolerPid) });
        Assert.Null(DfuProductKey.InferQ60FromPresence(new HardwarePresence(usb)));
    }

    [Theory]
    [InlineData(0x0600)]
    [InlineData(0x0603)]
    public void Refuses_when_a_legacy_cooler_pid_is_enumerated(int pid)
    {
        var usb = new FakeUsb(new() { Q60Display(), new UsbDeviceEntry { VendorId = 0x3402, ProductId = pid, Name = "HYTE Device" } });
        Assert.Null(DfuProductKey.InferQ60FromPresence(new HardwarePresence(usb)));
    }

    [Theory]
    [InlineData("HYTE THICC Q60")]
    [InlineData("HYTE Q80 Cooler")]
    public void Refuses_when_a_hyte_entry_with_another_pid_is_named_q_series(string name)
    {
        var usb = new FakeUsb(new() { Q60Display(), new UsbDeviceEntry { VendorId = 0x3402, ProductId = 0x0777, Name = name } });
        Assert.Null(DfuProductKey.InferQ60FromPresence(new HardwarePresence(usb)));
    }

    [Fact]
    public void The_bootloader_entry_itself_does_not_block_inference()
    {
        var dfu = new UsbDeviceEntry { VendorId = 0x3402, ProductId = 0x0A00, Name = "DFU Bootloader" };
        Assert.NotNull(DfuProductKey.InferQ60FromPresence(new HardwarePresence(new FakeUsb(new() { Q60Display(), dfu }))));
    }

    [Theory]
    [InlineData(0x2F00, false)]
    [InlineData(null, false)]
    [InlineData(0x0901, true)]
    [InlineData(0x0400, true)]
    public void Only_unknown_or_missing_keys_are_retried(int? pid, bool final)
    {
        var d = new StrandedDfuDevice("S", StrandedDfuState.Unsupported, pid, null, "r");
        Assert.Equal(final, DfuRecoveryMonitor.IsFinalUnsupported(d));
    }

    [Fact]
    public void Refuses_without_a_q_series_display()
    {
        Assert.Null(DfuProductKey.InferQ60FromPresence(new HardwarePresence(new FakeUsb(new()))));
    }

    [Fact]
    public void Refuses_for_a_non_q60_mediatek_device()
    {
        var phone = new UsbDeviceEntry { VendorId = 0x0E8D, ProductId = 0x201C, Name = "Some Phone" };
        Assert.Null(DfuProductKey.InferQ60FromPresence(new HardwarePresence(new FakeUsb(new() { phone }))));
    }

    [Fact]
    public void Refuses_when_a_q80_display_is_present()
    {
        var usb = new FakeUsb(new() { Q60Display(), Q80Display() });
        Assert.Null(DfuProductKey.InferQ60FromPresence(new HardwarePresence(usb)));
    }

    // End to end through IdentifyAsync with a scripted dfu-util (POSIX shells only).
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private DfuRecoveryMonitor Monitor(List<UsbDeviceEntry> usb, int dfuCount, byte[] slot)
    {
        var script = Path.Combine(_dir, "dfu-util");
        var found = string.Concat(Enumerable.Repeat("echo 'Found DFU: [3402:0a00] ver=0200, devnum=1'\n", dfuCount));
        var slotFile = Path.Combine(_dir, "slot.bin");
        File.WriteAllBytes(slotFile, slot);
        File.WriteAllText(script,
            "#!/bin/sh\n" +
            "if [ \"$1\" = \"-l\" ]; then\n" + found + "exit 0\nfi\n" +
            "while [ $# -gt 0 ]; do if [ \"$1\" = \"-U\" ]; then out=\"$2\"; fi; shift; done\n" +
            $"cp '{slotFile}' \"$out\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new DfuRecoveryMonitor(new HardwarePresence(new FakeUsb(usb)), new FlashGate(),
            new DfuUtil(script), new WinUsbDriverInstaller(), new BundledFirmwareCatalog());
    }

    private static byte[] Slot(params byte[] head)
    {
        var b = new byte[DfuProductKey.SlotLength];
        Array.Fill(b, (byte)0xFF);
        head.CopyTo(b, 0);
        return b;
    }

    // The bundled q60 image may be absent from a dev build; reaching that check proves the identity was inferred.
    private static void AssertInferredQ60(StrandedDfuDevice d)
    {
        if (d.State == StrandedDfuState.Ready)
        {
            Assert.Equal("q60", d.Identity!.FirmwareType);
        }
        else
        {
            Assert.Equal("no bundled image for q60", d.Reason);
        }
    }

    [Fact]
    public async Task Unknown_key_with_a_lone_q60_display_is_inferred_as_q60()
    {
        if (OperatingSystem.IsWindows()) return;
        var d = await Monitor(new() { Q60Display() }, 1, Slot(0xDD, 0x00, 0x00, 0x2F)).IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(0x2F00, d.ProductId);
        AssertInferredQ60(d);
    }

    [Fact]
    public async Task Erased_slot_is_never_inferred()
    {
        if (OperatingSystem.IsWindows()) return;
        var d = await Monitor(new() { Q60Display() }, 1, Slot()).IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, d.State);
        Assert.Null(d.ProductId);
        Assert.StartsWith("no product key", d.Reason);
    }

    [Fact]
    public async Task Unknown_key_is_refused_when_a_cooler_is_in_app_mode()
    {
        if (OperatingSystem.IsWindows()) return;
        var d = await Monitor(new() { Q60Display(), Cooler(0x0400) }, 1, Slot(0xDD, 0x00, 0x00, 0x2F)).IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, d.State);
        Assert.Equal("unknown or ambiguous product key", d.Reason);
    }

    [Fact]
    public async Task Unknown_key_is_refused_without_a_q60_display()
    {
        if (OperatingSystem.IsWindows()) return;
        var d = await Monitor(new(), 1, Slot(0xDD, 0x00, 0x00, 0x2F)).IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, d.State);
    }

    [Fact]
    public async Task Two_dfu_devices_are_refused_even_with_a_q60_display()
    {
        if (OperatingSystem.IsWindows()) return;
        var d = await Monitor(new() { Q60Display() }, 2, Slot(0xDD, 0x00, 0x00, 0x2F)).IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, d.State);
        Assert.Contains("2 devices", d.Reason);
    }

    [Fact]
    public async Task Ambiguous_0901_key_is_never_inferred()
    {
        if (OperatingSystem.IsWindows()) return;
        var d = await Monitor(new() { Q60Display() }, 1, Slot(0xDD, 0x00, 0x01, 0x09)).IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, d.State);
        Assert.Equal(0x0901, d.ProductId);
        Assert.Equal("unknown or ambiguous product key", d.Reason);
    }

    [Fact]
    public async Task Known_q80_key_wins_over_a_q60_display()
    {
        if (OperatingSystem.IsWindows()) return;
        var d = await Monitor(new() { Q60Display() }, 1, Slot(0xDD, 0x00, 0x03, 0x04)).IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(0x0403, d.ProductId);
        if (d.State == StrandedDfuState.Ready) Assert.Equal("q80", d.Identity!.FirmwareType);
        else Assert.Equal("no bundled image for q80", d.Reason);
    }
}
