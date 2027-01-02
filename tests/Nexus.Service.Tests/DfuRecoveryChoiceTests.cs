using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Devices.Firmware;
using Nexus.Service.Plugins;
using Xunit;

namespace Nexus.Service.Tests;

// The key shared by the NP50 and the Smart Hub (DfuProductKey.AmbiguousProductId): the user chooses, and can flip afterwards.
// DEV_TOOLS builds lift the release gates (listed candidates, latest bundled version only), so those assertions compile without it.
public sealed class DfuRecoveryChoiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"nexus-dfu-choice-{Guid.NewGuid():N}");
    private static readonly BundledFirmwareCatalog Catalog = new(typeof(DfuRecoveryChoiceTests).Assembly);

    public DfuRecoveryChoiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static UsbDeviceEntry Dfu() => new() { VendorId = 0x3402, ProductId = 0x0A00, Name = "DFU Bootloader" };
    private static UsbDeviceEntry Hyte(int pid, string name) => new() { VendorId = 0x3402, ProductId = pid, Name = name };

    private sealed class FakeUsb(List<UsbDeviceEntry> entries) : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Enumerate() => entries;
    }

    private static HardwarePresence Presence(params UsbDeviceEntry[] e) => new(new FakeUsb(e.ToList()));

    private sealed class FakeTarget(string firmwareType, string serial = "S", int boards = 1, bool enters = true) : IDfuFlashTarget
    {
        public string Serial => serial;
        public int BoardsPresent => boards;
        public int EnterCalls;
        public bool IsConnected => true;
        public string FirmwareType => firmwareType;
        public bool CanFlash(string type) => type == firmwareType;
        public bool EnterDfuMode() { EnterCalls++; return enters; }
    }

    // Catalog holding only the named device ids, to prove candidates need a bundled image.
    private sealed class FakeAssembly(params string[] devices) : Assembly
    {
        public override string[] GetManifestResourceNames() => devices.Select(d => $"firmware/{d}/1.0.0.1.hex").ToArray();
        public override Stream? GetManifestResourceStream(string name) => new MemoryStream(":00000001FF\n"u8.ToArray());
    }

    private static byte[] Key(int pid)
    {
        var b = new byte[DfuProductKey.SlotLength];
        Array.Fill(b, (byte)0xFF);
        new byte[] { 0xDD, 0x00, (byte)(pid & 0xFF), (byte)(pid >> 8) }.CopyTo(b, 0);
        return b;
    }

    // Scripted dfu-util (POSIX shells only). Reads return, in order: the key, the
    // read-back (the 4-byte fixture image), then an erased boot flag.
    private string Script(int dfuCount, byte[] firstKey)
    {
        var script = Path.Combine(_dir, "dfu-util");
        File.Delete(Path.Combine(_dir, "n"));
        var found = string.Concat(Enumerable.Repeat("echo 'Found DFU: [3402:0a00] ver=0200, devnum=1'\n", dfuCount));
        File.WriteAllBytes(Path.Combine(_dir, "key.bin"), firstKey);
        File.WriteAllBytes(Path.Combine(_dir, "ff.bin"), Enumerable.Repeat((byte)0xFF, DfuProductKey.SlotLength).ToArray());
        File.WriteAllText(script,
            "#!/bin/sh\n" +
            $"if [ \"$1\" = \"-V\" ]; then echo 'dfu-util 0.11'; echo V >> '{_dir}/versions'; exit 0; fi\n" +
            "if [ \"$1\" = \"-l\" ]; then\n" + found + "exit 0\nfi\n" +
            "out=\"\"\nwhile [ $# -gt 0 ]; do if [ \"$1\" = \"-U\" ]; then out=\"$2\"; fi; shift; done\n" +
            "[ -z \"$out\" ] && exit 0\n" +
            $"n=$(cat '{_dir}/n' 2>/dev/null || echo 0)\nn=$((n+1))\necho $n > '{_dir}/n'\n" +
            $"case $n in 1) cp '{_dir}/key.bin' \"$out\";; 2) printf '\\001\\002\\003\\004' > \"$out\";; *) cp '{_dir}/ff.bin' \"$out\";; esac\n");
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    // A present dfu-util for tests that must be refused before it is ever started.
    private string Stub()
    {
        var path = Path.Combine(_dir, "dfu-util-stub");
        File.WriteAllText(path, "");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private (DfuRecoveryMonitor Monitor, FirmwareFlasher Flasher, FlashGate Gate) Build(
        List<UsbDeviceEntry> usb, string dfuUtil, BundledFirmwareCatalog? catalog = null, params IDfuFlashTarget[] targets)
    {
        catalog ??= Catalog;
        var gate = new FlashGate();
        var dfu = new DfuUtil(dfuUtil);
        var winusb = new WinUsbDriverInstaller();
        var monitor = new DfuRecoveryMonitor(new HardwarePresence(new FakeUsb(usb)), gate, dfu, winusb, catalog);
        return (monitor, new FirmwareFlasher(catalog, targets, winusb, dfu, new PluginProviderRegistry(), gate, monitor), gate);
    }

    private static async Task WaitIdle(FirmwareFlasher flasher)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (flasher.IsFlashing && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.False(flasher.IsFlashing);
    }

    private static StrandedDfuDevice Choice(int pid = 0x0901) => new("S", StrandedDfuState.NeedsChoice, pid, null, "",
        DfuProductKey.ChoiceCandidates(Presence(Dfu()), Catalog));

    // ---- candidates and order ----

    [Fact]
    public void A_lone_bootloader_offers_np50_then_smart_hub_with_latest_versions()
    {
        var c = DfuProductKey.ChoiceCandidates(Presence(Dfu()), Catalog);
        Assert.Equal(new[] { "np50", "smarthub" }, c.Select(x => x.FirmwareType));
        Assert.Equal(new[] { "HYTE NP50", "HYTE SmartHub" }, c.Select(x => x.Name));
        Assert.Equal("2.0.5.1", Catalog.GetLatestVersion(c[0].FirmwareType));
        Assert.Equal("1.0.0.1", Catalog.GetLatestVersion(c[1].FirmwareType));
    }

    [Theory]
    [InlineData(0x0901, "HYTE NP50")]
    [InlineData(0x0777, "HYTE NP50")]
    public void A_visible_np50_without_a_smart_hub_puts_smart_hub_first(int pid, string name)
    {
        var c = DfuProductKey.ChoiceCandidates(Presence(Dfu(), Hyte(pid, name)), Catalog);
        Assert.Equal(new[] { "smarthub", "np50" }, c.Select(x => x.FirmwareType));
    }

    [Theory]
    [InlineData(0x0904, "HYTE Smart Hub")]
    [InlineData(0x0777, "HYTE SmartHub")]
    public void A_visible_smart_hub_keeps_np50_first(int pid, string name)
    {
        Assert.Equal("np50", DfuProductKey.ChoiceCandidates(Presence(Dfu(), Hyte(pid, name)), Catalog)[0].FirmwareType);
    }

    [Fact]
    public void Both_visible_or_unrelated_devices_keep_np50_first()
    {
        var both = Presence(Dfu(), Hyte(0x0901, "HYTE NP50"), Hyte(0x0904, "HYTE Smart Hub"));
        Assert.Equal("np50", DfuProductKey.ChoiceCandidates(both, Catalog)[0].FirmwareType);
        var other = Presence(Dfu(), Hyte(0x201C, "HYTE Y70 Touch"));
        Assert.Equal("np50", DfuProductKey.ChoiceCandidates(other, Catalog)[0].FirmwareType);
    }

    [Fact]
    public void Only_candidates_with_a_bundled_image_are_offered()
    {
        var onlySmartHub = new BundledFirmwareCatalog(new FakeAssembly("smarthub"));
        Assert.Equal(new[] { "smarthub" }, DfuProductKey.ChoiceCandidates(Presence(Dfu()), onlySmartHub).Select(x => x.FirmwareType));
        Assert.Empty(DfuProductKey.ChoiceCandidates(Presence(Dfu()), new BundledFirmwareCatalog(new FakeAssembly("q60"))));
    }

    // ---- identification ----

    [NonWindowsFact]
    public async Task Key_0901_with_one_dfu_device_always_needs_a_choice()
    {
        foreach (var usb in new[] { new List<UsbDeviceEntry> { Dfu() }, new() { Dfu(), Hyte(0x0904, "HYTE Smart Hub") }, new() { Dfu(), Hyte(0x0901, "HYTE NP50") } })
        {
            var (monitor, _, _) = Build(usb, Script(1, Key(0x0901)));
            var d = await monitor.IdentifyAsync("S", CancellationToken.None);
            Assert.Equal(StrandedDfuState.NeedsChoice, d.State);
            Assert.Equal(0x0901, d.ProductId);
            Assert.Null(d.Identity);
            Assert.Equal(2, d.ChoiceList.Count);
        }
    }

    [NonWindowsFact]
    public async Task Key_0901_with_two_dfu_devices_is_unsupported()
    {
        var (monitor, _, _) = Build(new() { Dfu() }, Script(2, Key(0x0901)));
        var d = await monitor.IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, d.State);
        Assert.Contains("2 devices", d.Reason);
    }

    [NonWindowsFact]
    public async Task Other_keys_behave_as_before()
    {
        var (monitor, _, _) = Build(new() { Dfu() }, Script(1, Key(0x0400)));
        var q60 = await monitor.IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(StrandedDfuState.Ready, q60.State);
        Assert.Equal("q60", q60.Identity!.FirmwareType);
        Assert.Empty(q60.ChoiceList);

        File.Delete(Path.Combine(_dir, "n"));
        var (unknownMonitor, _, _) = Build(new() { Dfu() }, Script(1, Key(0x002F)));
        var unknown = await unknownMonitor.IdentifyAsync("S", CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, unknown.State);
        Assert.Equal("unknown or ambiguous product key", unknown.Reason);
    }

    // ---- recover ----

    [NonWindowsTheory]
    [InlineData("np50", "2.0.5.1")]
    [InlineData("smarthub", "1.0.0.1")]
    public async Task Recover_accepts_each_candidate_at_its_latest_version(string type, string version)
    {
        var (monitor, flasher, _) = Build(new() { Dfu() }, Script(1, Key(0x0901)));
        monitor.Adopt(Choice());

        Assert.True(flasher.TryStartRecovery(type, version, out var error, out _), error);
        await WaitIdle(flasher);
        Assert.Equal(type, flasher.Status.DeviceType);
        Assert.True(flasher.Status.Success, flasher.Status.Error);
        Assert.Equal(type, monitor.LastPick!.Chosen);
    }

    [Theory]
#if !DEV_TOOLS
    [InlineData("q60", "2.0.9.1")]
    [InlineData("np50", "2.0.3.1")]
#endif
    [InlineData("", "2.0.5.1")]
    public void Recover_refuses_non_candidates_and_older_versions(string type, string version)
    {
        var (monitor, flasher, gate) = Build(new() { Dfu() }, Stub());
        monitor.Adopt(Choice());
        Assert.False(flasher.TryStartRecovery(type, version, out var error, out _));
        Assert.NotEmpty(error);
        Assert.False(gate.IsFlashing);
    }

    [Fact]
    public void Recover_refuses_while_the_device_is_still_being_identified()
    {
        var (monitor, flasher, _) = Build(new() { Dfu() }, Stub());
        monitor.Adopt(new StrandedDfuDevice("S", StrandedDfuState.Identifying, null, null, ""));
        Assert.False(flasher.TryStartRecovery("np50", "2.0.5.1", out _, out _));
    }

    [NonWindowsFact]
    public async Task Recover_ignores_visible_devices_at_flash_time_for_a_chosen_device()
    {
        // A visible app-mode NP50 does not veto the user's choice.
        var (monitor, flasher, _) = Build(new() { Dfu(), Hyte(0x0901, "HYTE NP50") }, Script(1, Key(0x0901)));
        monitor.Adopt(Choice());
        Assert.True(flasher.TryStartRecovery("np50", "2.0.5.1", out var error, out _), error);
        await WaitIdle(flasher);
        Assert.True(flasher.Status.Success, flasher.Status.Error);
    }

    [NonWindowsFact]
    public async Task Flash_time_refuses_when_a_second_device_is_in_dfu()
    {
        var (monitor, flasher, _) = Build(new() { Dfu() }, Script(2, Key(0x0901)));
        monitor.Adopt(Choice());
        Assert.True(flasher.TryStartRecovery("smarthub", "1.0.0.1", out var error, out _), error);
        await WaitIdle(flasher);
        Assert.False(flasher.Status.Success);
        Assert.Contains("2 devices are in DFU mode", flasher.Status.Error);
        Assert.Null(monitor.LastPick);
    }

    [NonWindowsFact]
    public async Task Flash_time_refuses_when_the_key_changed()
    {
        var (monitor, flasher, _) = Build(new() { Dfu() }, Script(1, Key(0x0400)));
        monitor.Adopt(Choice());
        Assert.True(flasher.TryStartRecovery("np50", "2.0.5.1", out var error, out _), error);
        await WaitIdle(flasher);
        Assert.False(flasher.Status.Success);
        Assert.Contains("changed", flasher.Status.Error);
        Assert.Null(monitor.LastPick);
        Assert.Null(monitor.Current);
    }

    // ---- recover again ----

    [Fact]
    public void Recover_again_refuses_without_a_remembered_pick()
    {
        var (_, flasher, gate) = Build(new() { Dfu() }, Stub(), targets: new FakeTarget("np50"));
        Assert.False(flasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out var error, out _));
        Assert.NotEmpty(error);
        Assert.False(gate.IsFlashing);
    }

    [Fact]
    public void Recover_again_refuses_the_chosen_type_unknown_types_and_older_versions()
    {
        var target = new FakeTarget("np50");
        var (monitor, flasher, _) = Build(new(), Stub(), targets: target);
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.False(flasher.TryStartRecoverAgain("np50", "2.0.5.1", out _, out _));
        Assert.False(flasher.TryStartRecoverAgain("q60", "2.0.9.1", out _, out _));
        Assert.Equal(0, target.EnterCalls);
    }

    [Fact]
    public void Recover_again_refuses_when_the_chosen_device_is_not_in_app_mode()
    {
        var (monitor, flasher, gate) = Build(new(), Stub(), targets: new FakeTarget("q60"));
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.False(flasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out var error, out _));
        Assert.Contains("np50", error);
        Assert.False(gate.IsFlashing);
    }

    [NonWindowsFact]
    public async Task Recover_again_enters_dfu_flashes_the_other_image_and_swaps_the_candidates()
    {
        var target = new FakeTarget("np50");
        var (monitor, flasher, _) = Build(new(), Script(1, Key(0x0901)), targets: target);
        monitor.RememberPick("np50", Choice().ChoiceList, "S");

        Assert.True(flasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out var error, out var reason), error);
        Assert.Equal("", reason);
        await WaitIdle(flasher);

        Assert.Equal(1, target.EnterCalls);
        Assert.Equal("smarthub", flasher.Status.DeviceType);
        Assert.True(flasher.Status.Success, flasher.Status.Error);
        Assert.Equal("smarthub", monitor.LastPick!.Chosen);
        Assert.Equal(new[] { "np50" }, monitor.LastPick.Others.Select(c => c.FirmwareType));
    }

    [NonWindowsFact]
    public async Task Recover_again_stops_when_the_key_after_dfu_entry_is_not_0901()
    {
        var (monitor, flasher, _) = Build(new(), Script(1, Key(0x0400)), targets: new FakeTarget("np50"));
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.True(flasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out _, out _));
        await WaitIdle(flasher);
        Assert.False(flasher.Status.Success);
        Assert.Contains("changed", flasher.Status.Error);
        Assert.Equal("np50", monitor.LastPick!.Chosen);
    }

    [Fact]
    public void Recover_again_refuses_while_a_device_is_in_dfu()
    {
        var (monitor, flasher, _) = Build(new() { Dfu() }, Stub(), targets: new FakeTarget("np50"));
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.False(flasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out var error, out _));
        Assert.Contains("update mode", error);
    }

    private static UsbDeviceEntry App(int pid, string name, string serial) =>
        new() { VendorId = 0x3402, ProductId = pid, Name = name, Serial = serial };

    [Fact]
    public void Recover_again_refuses_a_board_with_a_different_serial()
    {
        var (monitor, flasher, gate) = Build(new(), Stub(), targets: new FakeTarget("np50", "OTHER"));
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.False(flasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out var error, out _));
        Assert.Contains("not the device that was recovered", error);
        Assert.False(gate.IsFlashing);
    }

    [Fact]
    public void Recover_again_refuses_when_a_serial_is_unknown_on_either_side()
    {
        var (monitor, flasher, _) = Build(new(), Stub(), targets: new FakeTarget("np50", ""));
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.False(flasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out var targetError, out _));
        Assert.Contains("serial", targetError);

        var (blankMonitor, blankFlasher, _) = Build(new(), Stub(), targets: new FakeTarget("np50", "S"));
        blankMonitor.RememberPick("np50", Choice().ChoiceList, "");
        Assert.False(blankFlasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out var pickError, out _));
        Assert.Contains("serial", pickError);
    }

    // Safety rests on the serial match; the discovery count only matters when the serials match,
    // as a second guard against a lookalike board that shares the recovered board's serial.
    [Fact]
    public void Recover_again_refuses_when_the_hub_discovery_lists_two_boards_of_the_type()
    {
        var (monitor, flasher, gate) = Build(new(), Stub(), targets: new FakeTarget("np50", "S", boards: 2));
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.False(flasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out var error, out _));
        Assert.Contains("More than one", error);
        Assert.False(gate.IsFlashing);
        Assert.Empty(flasher.RecoverAgainOptions("np50"));
    }

    [Fact]
    public void A_board_listed_twice_by_serial_counts_once()
    {
        var presence = Presence(App(0x0901, "HYTE NP50", "S"), App(0x0901, "HYTE NP50 Port", "S"));
        Assert.Equal(1, DfuProductKey.AppModeBoards(presence, "np50"));
        Assert.Equal(0, DfuProductKey.AppModeBoards(presence, "smarthub"));
    }

    [Fact]
    public void Recover_again_options_sit_only_on_the_matching_boards_row()
    {
        var (monitor, flasher, _) = Build(new() { App(0x0901, "HYTE NP50", "S") }, Stub(),
            targets: new IDfuFlashTarget[] { new FakeTarget("np50", "S"), new FakeTarget("smarthub", "S2") });
        Assert.Empty(flasher.RecoverAgainOptions("np50"));
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.Equal(new[] { "smarthub" }, flasher.RecoverAgainOptions("np50").Select(c => c.FirmwareType));
        Assert.Empty(flasher.RecoverAgainOptions("smarthub"));
        monitor.RememberPick("np50", Choice().ChoiceList, "NOT-THIS-BOARD");
        Assert.Empty(flasher.RecoverAgainOptions("np50"));
    }

    // ---- dfu-util missing ----

    private string MissingTool => Path.Combine(_dir, "no-such-dfu-util");

    [Fact]
    public void Flash_is_refused_before_dfu_entry_when_dfu_util_is_missing()
    {
        var target = new FakeTarget("np50");
        var (_, flasher, gate) = Build(new(), MissingTool, targets: target);
        Assert.False(flasher.TryStart("np50", "2.0.5.1", out var error));
        Assert.Equal(DfuUtil.MissingError, error);
        Assert.Equal(0, target.EnterCalls);
        Assert.False(gate.IsFlashing);
    }

    [Fact]
    public void Recover_and_recover_again_are_refused_when_dfu_util_is_missing()
    {
        var (monitor, flasher, gate) = Build(new() { Dfu() }, MissingTool);
        monitor.Adopt(Choice());
        Assert.False(flasher.TryStartRecovery("np50", "2.0.5.1", out var error, out var reason));
        Assert.Equal(DfuUtil.MissingError, error);
        Assert.Equal(RecoveryRefusal.ToolMissing, reason);
        Assert.False(gate.IsFlashing);

        var target = new FakeTarget("np50");
        var (againMonitor, againFlasher, againGate) = Build(new(), MissingTool, targets: target);
        againMonitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.False(againFlasher.TryStartRecoverAgain("smarthub", "1.0.0.1", out error, out reason));
        Assert.Equal(DfuUtil.MissingError, error);
        Assert.Equal(RecoveryRefusal.ToolMissing, reason);
        Assert.Equal(0, target.EnterCalls);
        Assert.False(againGate.IsFlashing);
    }

    [NonWindowsFact]
    public async Task A_dfu_util_that_vanishes_after_the_start_check_never_reaches_dfu_entry()
    {
        var target = new FakeTarget("np50");
        var tool = Stub();
        var (monitor, flasher, _) = Build(new(), tool, targets: target);
        // Holding the bus parks the flash between the start check and DFU entry.
        await monitor.AcquireBusAsync();
        Assert.True(flasher.TryStart("np50", "2.0.5.1", out var error), error);
        File.Delete(tool);
        monitor.ReleaseBus();
        await WaitIdle(flasher);

        Assert.Equal(0, target.EnterCalls);
        Assert.False(flasher.Status.Success);
        Assert.StartsWith("dfu-util could not run", flasher.Status.Error);
        await monitor.AcquireBusAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [NonWindowsTheory]
    [InlineData("#!/no/such/interpreter\n", "")]
    [InlineData("\u0001\u0002 not a program", "")]
    [InlineData("#!/bin/sh\necho 'libusb-1.0.so.0: cannot open shared object file' >&2\nexit 127\n", "exit code 127 libusb-1.0.so.0: cannot open shared object file")]
    [InlineData("#!/bin/sh\n[ \"$1\" = \"-V\" ] && exit 0\necho 'unable to initialize libusb' >&2\nexit 74\n", "exit code 74 unable to initialize libusb")]
    public async Task A_dfu_util_that_cannot_run_never_reaches_dfu_entry(string content, string reason)
    {
        var target = new FakeTarget("np50");
        var tool = Stub();
        File.WriteAllText(tool, content);
        var (monitor, flasher, gate) = Build(new(), tool, targets: target);
        Assert.True(flasher.TryStart("np50", "2.0.5.1", out var error), error);
        await WaitIdle(flasher);

        Assert.Equal(0, target.EnterCalls);
        Assert.False(flasher.Status.Success);
        const string prefix = "dfu-util could not run, so the update was not started: ";
        Assert.StartsWith(prefix + reason, flasher.Status.Error);
        Assert.True(flasher.Status.Error.Length > prefix.Length);
        Assert.False(gate.IsFlashing);
        await monitor.AcquireBusAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [NonWindowsFact]
    public async Task A_dfu_util_that_runs_is_probed_once_then_dfu_is_entered_once()
    {
        // The target refuses the switch, which ends the flash right after the call under test.
        var target = new FakeTarget("np50", enters: false);
        var (_, flasher, _) = Build(new(), Script(1, Key(0x0901)), targets: target);
        Assert.True(flasher.TryStart("np50", "2.0.5.1", out var error), error);
        await WaitIdle(flasher);

        Assert.Single(File.ReadAllLines(Path.Combine(_dir, "versions")));
        Assert.Equal(1, target.EnterCalls);
        Assert.Equal("Could not switch the device into update mode.", flasher.Status.Error);
    }

    [NonWindowsFact]
    public async Task Monitor_reports_a_missing_dfu_util_and_becomes_ready_once_it_appears()
    {
        var (monitor, _, _) = Build(new() { Dfu() }, Path.Combine(_dir, "dfu-util"));
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await monitor.TickAsync(t, CancellationToken.None);
        Assert.Null(monitor.Current);

        await monitor.TickAsync(t.AddSeconds(10), CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, monitor.Current!.State);
        Assert.Equal("dfu-util was not found", monitor.Current.Reason);

        Script(1, Key(0x0400));
        await monitor.TickAsync(t.AddSeconds(69), CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, monitor.Current!.State);

        await monitor.TickAsync(t.AddSeconds(70), CancellationToken.None);
        Assert.Equal(StrandedDfuState.Ready, monitor.Current!.State);
        Assert.Equal("q60", monitor.Current.Identity!.FirmwareType);
    }

    [NonWindowsFact]
    public async Task Monitor_reports_a_dfu_util_that_cannot_start()
    {
        var tool = Stub();
        File.WriteAllText(tool, "#!/no/such/interpreter\n");
        var (monitor, _, _) = Build(new() { Dfu() }, tool);
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await monitor.TickAsync(t, CancellationToken.None);
        await monitor.TickAsync(t.AddSeconds(10), CancellationToken.None);
        Assert.Equal(StrandedDfuState.Unsupported, monitor.Current!.State);
        Assert.StartsWith("dfu-util could not start", monitor.Current.Reason);
    }

    // ---- machine codes (FlashStartResponse.Reason) ----

    private static string RecoverReason(FirmwareFlasher f, string type, string version)
    {
        Assert.False(f.TryStartRecovery(type, version, out _, out var reason));
        return reason;
    }

    private static string AgainReason(FirmwareFlasher f, string type, string version)
    {
        Assert.False(f.TryStartRecoverAgain(type, version, out _, out var reason));
        return reason;
    }

    [Fact]
    public void Recover_refusals_carry_a_machine_code()
    {
        var (monitor, flasher, gate) = Build(new() { Dfu() }, Stub());
        Assert.Equal(RecoveryRefusal.NotConnected, RecoverReason(flasher, "np50", "2.0.5.1"));
        monitor.Adopt(Choice());
#if !DEV_TOOLS
        Assert.Equal(RecoveryRefusal.NotCandidate, RecoverReason(flasher, "q60", "2.0.9.1"));
#endif
        Assert.Equal(RecoveryRefusal.NotCandidate, RecoverReason(flasher, "", "2.0.5.1"));
        Assert.Equal(RecoveryRefusal.NoImage, RecoverReason(flasher, "np50", "9.9.9.9"));
#if !DEV_TOOLS
        Assert.Equal(RecoveryRefusal.VersionNotLatest, RecoverReason(flasher, "np50", "2.0.3.1"));
#endif
        Assert.True(gate.TryAcquire(out _));
        Assert.Equal(RecoveryRefusal.Busy, RecoverReason(flasher, "np50", "2.0.5.1"));
    }

#if !DEV_TOOLS
    [Fact]
    public void Recover_reports_multiple_devices_in_dfu_and_unsupported_boards()
    {
        var (monitor, flasher, _) = Build(new() { Dfu() }, Stub());
        monitor.Adopt(new StrandedDfuDevice("S", StrandedDfuState.Unsupported, null, null, $"2 {DfuRecoveryMonitor.MultipleDevicesReasonTail}"));
        Assert.Equal(RecoveryRefusal.MultipleInDfu, RecoverReason(flasher, "np50", "2.0.5.1"));
        monitor.Adopt(new StrandedDfuDevice("S", StrandedDfuState.Unsupported, 0x002F, null, "unknown or ambiguous product key"));
        Assert.Equal(RecoveryRefusal.NotCandidate, RecoverReason(flasher, "np50", "2.0.5.1"));
    }
#endif

    [Fact]
    public void Recover_again_refusals_carry_a_machine_code()
    {
        var (monitor, flasher, gate) = Build(new(), Stub(), targets: new FakeTarget("np50", "S"));
        Assert.Equal(RecoveryRefusal.NoPick, AgainReason(flasher, "smarthub", "1.0.0.1"));
        monitor.RememberPick("np50", Choice().ChoiceList, "S");
        Assert.Equal(RecoveryRefusal.NotCandidate, AgainReason(flasher, "np50", "2.0.5.1"));
        Assert.Equal(RecoveryRefusal.NoImage, AgainReason(flasher, "smarthub", "9.9.9.9"));
#if !DEV_TOOLS
        monitor.RememberPick("smarthub", Choice().ChoiceList, "S");
        Assert.Equal(RecoveryRefusal.VersionNotLatest, AgainReason(flasher, "np50", "2.0.3.1"));
#endif
    }

    [Fact]
    public void Recover_again_target_refusals_carry_a_machine_code()
    {
        var pick = Choice().ChoiceList;
        var (m1, f1, _) = Build(new(), Stub(), targets: new FakeTarget("q60"));
        m1.RememberPick("np50", pick, "S");
        Assert.Equal(RecoveryRefusal.NotConnected, AgainReason(f1, "smarthub", "1.0.0.1"));

        var (m2, f2, _) = Build(new(), Stub(), targets: new FakeTarget("np50", "OTHER"));
        m2.RememberPick("np50", pick, "S");
        Assert.Equal(RecoveryRefusal.SerialMismatch, AgainReason(f2, "smarthub", "1.0.0.1"));

        var (m3, f3, _) = Build(new(), Stub(), targets: new FakeTarget("np50", ""));
        m3.RememberPick("np50", pick, "S");
        Assert.Equal(RecoveryRefusal.SerialUnknown, AgainReason(f3, "smarthub", "1.0.0.1"));

        var (m4, f4, _) = Build(new(), Stub(), targets: new FakeTarget("np50", "S", boards: 2));
        m4.RememberPick("np50", pick, "S");
        Assert.Equal(RecoveryRefusal.MultipleBoards, AgainReason(f4, "smarthub", "1.0.0.1"));

        var (m5, f5, _) = Build(new() { Dfu() }, Stub(), targets: new FakeTarget("np50", "S"));
        m5.RememberPick("np50", pick, "S");
        Assert.Equal(RecoveryRefusal.AlreadyInDfu, AgainReason(f5, "smarthub", "1.0.0.1"));

        var (m6, f6, g6) = Build(new(), Stub(), targets: new FakeTarget("np50", "S"));
        m6.RememberPick("np50", pick, "S");
        Assert.True(g6.TryAcquire(out _));
        Assert.Equal(RecoveryRefusal.Busy, AgainReason(f6, "smarthub", "1.0.0.1"));
    }

    private sealed class FakePorts(params string[] serials) : Nexus.Service.Peripherals.Hyte.Np50.INp50PortDiscovery
    {
        public IReadOnlyList<Nexus.Service.Peripherals.Hyte.Np50.Np50PortInfo> Discover() =>
            serials.Select((s, i) => new Nexus.Service.Peripherals.Hyte.Np50.Np50PortInfo { PortName = $"P{i}", Serial = s }).ToList();
    }

    [Fact]
    public void Hubs_count_boards_by_distinct_serial_not_by_port()
    {
        static int Count(IDfuFlashTarget t) => t.BoardsPresent;
        var np50 = (name: "np50", make: new Func<string[], IDfuFlashTarget>(s =>
            new Nexus.Service.Peripherals.Hyte.Np50.Np50Hub(new FakePorts(s), _ => throw new InvalidOperationException())));
        var hub = new Func<string[], IDfuFlashTarget>(s =>
            new Nexus.Service.Peripherals.Hyte.SmartHub.SmartHubHub(new FakePorts(s), _ => throw new InvalidOperationException()));
        foreach (var make in new[] { np50.make, hub })
        {
            Assert.Equal(1, Count(make(new[] { "A", "A" })));
            Assert.Equal(2, Count(make(new[] { "A", "B" })));
            Assert.Equal(0, Count(make(new[] { "" })));
            Assert.Equal(0, Count(make(Array.Empty<string>())));
        }
    }

    [Fact]
    public void The_pick_lists_only_the_other_candidates()
    {
        var pick = new RecoveryPick("smarthub", Choice().ChoiceList, "S");
        Assert.Equal(new[] { "np50" }, pick.Others.Select(c => c.FirmwareType));
    }
}
