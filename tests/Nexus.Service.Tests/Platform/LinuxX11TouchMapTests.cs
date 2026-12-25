using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Nexus.Service.DependencyInjection;
using Nexus.Service.Platform.Displays;
using Nexus.Service.Platform.Linux;
using Xunit;

namespace Nexus.Service.Tests.Platform;

/// <summary>
/// Y70 touch mapping on X11, driven through the real TouchMappingGuard over a
/// fake X server. Fixtures are modelled on xinput and xrandr output from a Cinnamon
/// desktop on NVIDIA, where the kernel calls the Y70 DP-1 and X11 calls it DP-0.
/// </summary>
public class LinuxX11TouchMapTests
{
    private const string Y70Id = "RTD1100-DP-1";
    private const string Identity = "1.000000, 0.000000, 0.000000, 0.000000, 1.000000, 0.000000, 0.000000, 0.000000, 1.000000";
    private const string OnY70 = "0.000000, 0.197133, 0.802867, -0.798503, 0.000000, 0.798503, 0.000000, 0.000000, 1.000000";

    private const string Query = """
Screen 0: minimum 8 x 8, current 5580 x 4809, maximum 32767 x 32767
DP-0 connected 1100x3840+4480+0 right (normal left inverted right x axis y axis) 344mm x 99mm
   3840x1100     60.00*+
DP-1 disconnected (normal left inverted right x axis y axis)
DP-2 connected 1920x1080+0+3369 (normal left inverted right x axis y axis) 597mm x 336mm
DP-4 connected primary 2560x1440+1920+3369 (normal left inverted right x axis y axis) 598mm x 336mm
""";

    private static readonly LinuxInputDevices.TouchNode Touch = new("event20", "ILITEK       ILITEK-TOUCH", 0x222A, 0x0001, "/sys/usb/1-9.2");
    private static readonly LinuxInputDevices.TouchNode Mouse = new("event21", "ILITEK       ILITEK-TOUCH Mouse", 0x222A, 0x0001, "/sys/usb/1-9.2");

    internal sealed class FakeX
    {
        public sealed class Device(int id, string name, string node)
        {
            public int Id { get; } = id;
            public string Name { get; } = name;
            public string Node { get; } = node;
            public string Matrix { get; set; } = Identity;
            public bool Floating { get; set; }
        }

        public List<Device> Devices { get; } = [new(6, Touch.Name, "event20"), new(7, Mouse.Name, "event21")];
        public List<LinuxInputDevices.TouchNode> Nodes { get; } = [Touch, Mouse];
        public List<string> Writes { get; } = [];
        public string Xrandr { get; set; } = Query;
        public string DisplayId { get; set; } = Y70Id;
        public bool X11 { get; set; } = true;
        public bool HasXinput { get; set; } = true;
        public int Calls { get; private set; }
        /// <summary>Commands that fail as a non-zero exit or a timeout does, by prefix.</summary>
        public HashSet<string> Failing { get; } = [];
        public Action<string>? BeforeWrite { get; set; }
        public Action? AfterProps { get; set; }

        public LinuxX11TouchMap Map() => new(() => DisplayId, () => Nodes, () => X11, Run);

        private string? Run(string file, string[] args)
        {
            Calls++;
            var command = string.Join(' ', args);
            if (Failing.Any(f => command.StartsWith(f, StringComparison.Ordinal)))
                return null;
            if (file == "xrandr")
                return Xrandr;
            if (!HasXinput)
                return null;
            switch (args[0])
            {
                case "list":
                    return List();
                case "list-props":
                    var d = Find(args[1]);
                    AfterProps?.Invoke();
                    return $"Device '{d.Name}':\n\tDevice Enabled (197):\t1\n\tCoordinate Transformation Matrix (199):\t{d.Matrix}\n"
                        + $"\tlibinput Calibration Matrix (322):\t{Identity}\n\tDevice Node (327):\t\"/dev/input/{d.Node}\"\n";
            }
            BeforeWrite?.Invoke(command);
            Writes.Add(command);
            switch (args[0])
            {
                case "map-to-output": Find(args[1]).Matrix = args[2] == "DP-0" ? OnY70 : Identity; break;
                case "float": Find(args[1]).Floating = true; break;
                case "reattach": Find(args[1]).Floating = false; break;
            }
            return "";
        }

        private Device Find(string id) => Devices.Single(d => d.Id == int.Parse(id, CultureInfo.InvariantCulture));

        private string List()
        {
            var lines = new List<string> { "⎡ Virtual core pointer                    \tid=2\t[master pointer  (3)]" };
            lines.AddRange(Devices.Where(d => !d.Floating).Select(d => $"⎜   ↳ {d.Name,-36}\tid={d.Id}\t[slave  pointer  (2)]"));
            lines.Add("⎣ Virtual core keyboard                   \tid=3\t[master keyboard (2)]");
            lines.Add("    ↳ Power Button                            \tid=22\t[slave  keyboard (3)]");
            lines.AddRange(Devices.Where(d => d.Floating).Select(d => $"∼ {d.Name,-40}\tid={d.Id}\t[floating slave]"));
            return string.Join('\n', lines);
        }
    }

    internal static TouchMappingGuard Guard(LinuxX11TouchMap map) => new(
        map, map, map, verifyTimeout: TimeSpan.FromMilliseconds(200), verifyPollInterval: TimeSpan.FromMilliseconds(5));

    /// <summary>Disposing a kiosk host releases the digitizer; with the real map that is the developer's own touchscreen.</summary>
    internal static LinuxX11TouchMap Inert() => new(() => "", () => [], () => false, (_, _) => null);

    private static Task<TouchMappingPassOutcome> Pass(LinuxX11TouchMap map) => Guard(map).RunPassAsync();

#if LINUX
    /// <summary>Linux used to register the stub source, so the repair always answered "no helper".</summary>
    [Fact]
    public void Linux_RegistersTheX11SourceInsteadOfTheStub()
    {
        var services = new ServiceCollection();
        services.AddNexusPeripherals();
        Assert.DoesNotContain(services, d => d.ImplementationType == typeof(StubTouchMapSnapshotSource));

        services.AddSingleton(TestHandlers.FakeTopology());
        using var provider = services.BuildServiceProvider();
        // One instance behind all three: they share whether the digitizer should float.
        var map = provider.GetRequiredService<LinuxX11TouchMap>();
        Assert.Same(map, provider.GetRequiredService<ITouchMapSnapshotSource>());
        Assert.Same(map, provider.GetRequiredService<IDigimonRegistryWriter>());
        Assert.Same(map, provider.GetRequiredService<ITouchDigitizerDevnodeRestarter>());
    }

    /// <summary>The host's public constructor has no touch map, so a plain registration would silently drop the feature.</summary>
    [Fact]
    public void Linux_GivesTheKioskHostTheTouchMap()
    {
        var store = new InMemoryConfigStore();
        var services = new ServiceCollection();
        services.AddNexusPeripherals();
        services.AddNexusPanel(9400);
        services.AddSingleton(TestHandlers.FakeTopology());
        services.AddSingleton(Inert());
        services.AddSingleton<Nexus.Service.Persistence.IConfigStore>(store);
        services.AddSingleton(new Nexus.Service.Auth.TokenService(store));
        services.AddSingleton(new Nexus.Service.Panel.PanelDeviceRegistry(store));
        services.AddSingleton(new Nexus.Service.Platform.Linux.DBus.DBusConnection());
        var host = services.Last(d => d.ServiceType == typeof(LinuxPanelKioskHost));
        using var provider = services.BuildServiceProvider();
        using var built = (LinuxPanelKioskHost)host.ImplementationFactory!(provider);
        Assert.True(built.HasX11Touch);
    }
#endif

    [Fact]
    public async Task Repair_MapsAndFloatsTheDigitizerForAChromiumKiosk()
    {
        var x = new FakeX();
        var map = x.Map();
        map.KioskStarting(chromium: true);

        Assert.Equal(TouchMappingPassResult.Repaired, (await Pass(map)).Result);

        Assert.Equal(["map-to-output 6 DP-0", "float 6", "map-to-output 7 DP-0", "float 7"], x.Writes);
        Assert.Equal(TouchMappingPassResult.AlreadyCorrect, (await Pass(map)).Result);
        Assert.Equal(4, x.Writes.Count);
    }

    [Fact]
    public async Task Repair_FloatsADigitizerThatIsMappedButStillAttached()
    {
        var x = new FakeX();
        x.Devices.ForEach(d => d.Matrix = OnY70);
        var map = x.Map();
        map.KioskStarting(chromium: true);

        Assert.Equal(TouchMappingPassResult.Repaired, (await Pass(map)).Result);
        Assert.All(x.Devices, d => Assert.True(d.Floating));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repair_NeverFloatsWithoutAChromiumKiosk(bool firefoxKiosk)
    {
        var x = new FakeX();
        var map = x.Map();
        if (firefoxKiosk)
            map.KioskStarting(chromium: false);

        Assert.Equal(TouchMappingPassResult.Repaired, (await Pass(map)).Result);
        Assert.Equal(["map-to-output 6 DP-0", "map-to-output 7 DP-0"], x.Writes);
    }

    [Fact]
    public async Task KioskStopped_ReattachesOnce()
    {
        var x = new FakeX();
        var map = x.Map();
        map.KioskStarting(chromium: true);
        await Pass(map);
        x.Writes.Clear();

        map.KioskStopped();
        map.KioskStopped();

        Assert.Equal(["reattach 6 Virtual core pointer", "reattach 7 Virtual core pointer"], x.Writes);
        Assert.All(x.Devices, d => Assert.False(d.Floating));
    }

    [Fact]
    public async Task ARepairFinishingAfterTheKioskClosedDoesNotFloat()
    {
        var x = new FakeX();
        var map = x.Map();
        map.KioskStarting(chromium: true);
        var path = (await map.GetSnapshotAsync())!.Digitizers[0].InterfacePath;
        map.KioskStopped();

        map.Write(path, Y70Id);

        Assert.DoesNotContain(x.Writes, w => w.StartsWith("float", StringComparison.Ordinal));
    }

    /// <summary>A killed service leaves the digitizer floating: mapped, but dead for the desktop.</summary>
    [Fact]
    public async Task Repair_ReattachesADigitizerLeftFloatingWithoutAKiosk()
    {
        var x = Floated();
        var map = x.Map();

        Assert.Equal(TouchMappingPassResult.Repaired, (await Pass(map)).Result);

        Assert.All(x.Devices, d => Assert.False(d.Floating));
        Assert.Equal(TouchMappingPassResult.AlreadyCorrect, (await Pass(map)).Result);
    }

    [Fact]
    public async Task AFirefoxKioskAfterAChromiumOneGetsAnAttachedDigitizer()
    {
        var x = new FakeX();
        var map = x.Map();
        map.KioskStarting(chromium: true);
        await Pass(map);
        map.KioskStarting(chromium: false);

        Assert.Equal(TouchMappingPassResult.Repaired, (await Pass(map)).Result);
        Assert.All(x.Devices, d => Assert.False(d.Floating));
    }

    [Theory]
    [InlineData("list --short")]
    [InlineData("list-props 6")]
    [InlineData("reattach 7")]
    public async Task KioskStopped_RetriesAFailedReattach(string failing)
    {
        var x = new FakeX();
        var map = x.Map();
        map.KioskStarting(chromium: true);
        await Pass(map);

        x.Failing.Add(failing);
        map.KioskStopped();
        Assert.Contains(x.Devices, d => d.Floating);

        x.Failing.Clear();
        map.KioskStopped();
        Assert.All(x.Devices, d => Assert.False(d.Floating));
    }

    [Fact]
    public async Task KioskStopped_ReleasesEveryKioskNotOnlyTheFirst()
    {
        var x = new FakeX();
        var map = x.Map();
        for (var i = 0; i < 2; i++)
        {
            map.KioskStarting(chromium: true);
            await Pass(map);
            Assert.All(x.Devices, d => Assert.True(d.Floating));
            map.KioskStopped();
            Assert.All(x.Devices, d => Assert.False(d.Floating));
        }
    }

    [Fact]
    public void KioskStopped_LeavesAnAttachedDigitizerAlone()
    {
        // It may sit on a pointer the user made for it.
        var x = new FakeX();
        x.Map().KioskStopped();
        Assert.Empty(x.Writes);
    }

    [Fact]
    public void KioskStopped_RunsNoToolWithoutAY70()
    {
        var x = new FakeX { HasXinput = false };
        x.Nodes.Clear();
        x.Map().KioskStopped();
        Assert.Equal(0, x.Calls);
    }

    /// <summary>The overlay supervisor reconciles every few seconds while another panel is wanted.</summary>
    [Fact]
    public void KioskStopped_ThrottlesOnlyBackgroundRetries()
    {
        var x = Floated();
        x.Failing.Add("list --short");
        var map = x.Map();
        map.KioskStopped(background: true);
        var calls = x.Calls;
        Assert.NotEqual(0, calls);
        map.KioskStopped(background: true);
        Assert.Equal(calls, x.Calls);

        x.Failing.Clear();
        map.KioskStopped();
        Assert.All(x.Devices, d => Assert.False(d.Floating));
    }

    [Fact]
    public async Task KioskStopped_LeavesTheDigitizerToAReplacementKiosk()
    {
        var x = new FakeX();
        var map = x.Map();
        map.KioskStarting(chromium: true);
        await Pass(map);

        map.KioskStopped(replaced: () => true);

        Assert.All(x.Devices, d => Assert.True(d.Floating));
        Assert.Equal(TouchMappingPassResult.AlreadyCorrect, (await Pass(map)).Result);
    }

    [Fact]
    public async Task KioskStopped_WaitsForARepairInFlight()
    {
        var x = new FakeX();
        var map = x.Map();
        map.KioskStarting(chromium: true);
        var path = (await map.GetSnapshotAsync())!.Digitizers[0].InterfacePath;
        using var floating = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        x.BeforeWrite = command =>
        {
            if (!command.StartsWith("float", StringComparison.Ordinal))
                return;
            floating.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var write = Task.Run(() => map.Write(path, Y70Id));
        Assert.True(floating.Wait(TimeSpan.FromSeconds(10)));
        var stop = Task.Run(() => map.KioskStopped());
        // Without the lock the stop would finish here, before the float lands.
        Assert.NotSame(stop, await Task.WhenAny(stop, Task.Delay(100)));
        release.Set();
        await Task.WhenAll(write, stop);

        Assert.All(x.Devices, d => Assert.False(d.Floating));
    }

    [Theory]
    [InlineData("map-to-output")]
    [InlineData("float")]
    public async Task AFailedWriteIsNotReportedAsRepaired(string failing)
    {
        var x = new FakeX();
        x.Failing.Add(failing);
        var map = x.Map();
        map.KioskStarting(chromium: true);

        Assert.Equal(TouchMappingPassResult.Failed, (await Pass(map)).Result);
        Assert.All(x.Devices, d => Assert.False(d.Floating));
    }

    /// <summary>The guard takes a digitizer missing from the next snapshot for a repaired one.</summary>
    [Fact]
    public async Task APanelThatVanishesDuringTheRepairIsNotReportedAsRepaired()
    {
        var x = new FakeX();
        x.AfterProps = () => x.Xrandr = Query.Replace("DP-0 connected 1100x3840+4480+0 right", "DP-0 disconnected", StringComparison.Ordinal);
        Assert.Equal(TouchMappingPassResult.Failed, (await Pass(x.Map())).Result);
    }

    [Fact]
    public async Task AnUnreadableDigitizerIsNotReportedAsAbsent()
    {
        var x = new FakeX();
        x.Failing.Add("list-props 7");
        Assert.Null(await x.Map().GetSnapshotAsync());
    }

    private static FakeX Floated()
    {
        var x = new FakeX();
        x.Devices.ForEach(d => { d.Matrix = OnY70; d.Floating = true; });
        return x;
    }

    [Fact]
    public async Task Wayland_ReportsNoHelperWithoutRunningATool()
    {
        var x = new FakeX { X11 = false };
        Assert.Equal(TouchMappingPassResult.NoHelper, (await Pass(x.Map())).Result);
        Assert.Equal(0, x.Calls);
    }

    [Fact]
    public async Task MissingXinput_ReportsNoHelper()
        => Assert.Equal(TouchMappingPassResult.NoHelper, (await Pass(new FakeX { HasXinput = false }.Map())).Result);

    [Fact]
    public async Task NoY70_ReportsNoPanelAndTouchesNothing()
    {
        var x = new FakeX { DisplayId = "" };
        Assert.Equal(TouchMappingPassResult.NoPanel, (await Pass(x.Map())).Result);
        Assert.Empty(x.Writes);
    }

    [Fact]
    public async Task NoDigitizerNode_LeavesASameNamedDeviceAlone()
    {
        // Same name on another event node: a different touchscreen.
        var x = new FakeX();
        x.Nodes.Clear();
        x.Nodes.Add(Touch with { EventName = "event99" });
        Assert.Equal(TouchMappingPassResult.NoDigitizer, (await Pass(x.Map())).Result);
        Assert.Empty(x.Writes);
    }

    [Fact]
    public async Task TwoPhysicalDigitizers_AreAmbiguous()
    {
        var x = new FakeX();
        x.Nodes.Clear();
        x.Nodes.AddRange([Touch, Mouse with { UsbDevice = "/sys/usb/2-1" }]);
        Assert.Equal(TouchMappingPassResult.Ambiguous, (await Pass(x.Map())).Result);
        Assert.Empty(x.Writes);
    }

    [Fact]
    public void FindPanel_PrefersTheStripOverAMonitorCarryingTheKernelName()
        => Assert.Equal("DP-0", LinuxX11TouchMap.FindPanel(Query, "RTD1100-DP-2")?.Name);

    [Fact]
    public void FindPanel_NeverPicksAnOrdinaryMonitorByName()
    {
        var landscape = Query.Replace("1100x3840+4480+0 right", "3840x1100+4480+0", StringComparison.Ordinal);
        Assert.Equal("DP-0", LinuxX11TouchMap.FindPanel(landscape, "RTD1100-DP-0")?.Name);
        Assert.Equal("DP-0", LinuxX11TouchMap.FindPanel(landscape, "RTD1100-DP-2")?.Name);
        Assert.Null(LinuxX11TouchMap.FindPanel(landscape.Replace("DP-0 connected 3840x1100+4480+0", "DP-0 connected", StringComparison.Ordinal), "RTD1100-DP-2"));
    }

    /// <summary>A 32:9 monitor is as elongated as the Y70, and on NVIDIA it can carry the Y70's kernel name.</summary>
    [Fact]
    public void FindPanel_NeverPicksAnUltrawide()
    {
        var landscape = Query.Replace("1100x3840+4480+0 right", "3840x1100+4480+0", StringComparison.Ordinal)
            .Replace("2560x1440+1920+3369", "5120x1440+1920+3369", StringComparison.Ordinal);
        Assert.Equal("DP-0", LinuxX11TouchMap.FindPanel(landscape, "RTD1100-DP-4")?.Name);
        Assert.Null(LinuxX11TouchMap.FindPanel(landscape.Replace("DP-0 connected 3840x1100+4480+0", "DP-0 connected", StringComparison.Ordinal), "RTD1100-DP-4"));
    }

    [Fact]
    public void FindPanel_IgnoresAPortraitXeneonEdge()
    {
        var edgeFirst = Query.Replace("DP-0 connected", "DP-9 connected 720x2560+0+0 left (normal)\nDP-0 connected", StringComparison.Ordinal);
        Assert.Equal("DP-0", LinuxX11TouchMap.FindPanel(edgeFirst, Y70Id)?.Name);
    }

    [Fact]
    public void FindPanel_SettlesSeveralStripsByNameOrNotAtAll()
    {
        var two = Query.Replace("DP-0 connected", "DP-9 connected 1100x3840+0+0 left (normal)\nDP-0 connected", StringComparison.Ordinal);
        Assert.Equal("DP-0", LinuxX11TouchMap.FindPanel(two, "RTD1100-DP-0")?.Name);
        Assert.Null(LinuxX11TouchMap.FindPanel(two, Y70Id));
    }

    // Each set maps the panel's four native corners; "right" is what xinput map-to-output wrote on the real panel.
    [Theory]
    [InlineData("", "0.197133, 0, 0.802867, 0, 0.798503, 0, 0, 0, 1")]
    [InlineData(" left", "0, -0.197133, 1, 0.798503, 0, 0, 0, 0, 1")]
    [InlineData(" right", "0, 0.197133, 0.802867, -0.798503, 0, 0.798503, 0, 0, 1")]
    [InlineData(" inverted", "-0.197133, 0, 1, 0, -0.798503, 0.798503, 0, 0, 1")]
    public void ExpectedMatrix_FollowsTheOutputRotation(string rotation, string expected)
    {
        var query = Query.Replace("+4480+0 right", "+4480+0" + rotation, StringComparison.Ordinal);
        var actual = LinuxX11TouchMap.ExpectedMatrix(query, LinuxX11TouchMap.FindPanel(query, Y70Id)!.Value)!;
        var want = expected.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        for (var i = 0; i < 9; i++)
            Assert.Equal(want[i], actual[i], 5);
    }

    [Fact]
    public void ParseDevices_ReadsAttachedAndFloatingPointersOnly()
    {
        var devices = LinuxX11TouchMap.ParseDevices(
            "⎡ Virtual core pointer                    \tid=2\t[master pointer  (3)]\n"
            + "⎜   ↳ ILITEK       ILITEK-TOUCH               \tid=6\t[slave  pointer  (2)]\n"
            + "    ↳ Power Button                            \tid=22\t[slave  keyboard (3)]\n"
            + "∼ ILITEK       ILITEK-TOUCH Mouse         \tid=7\t[floating slave]\n");
        Assert.Equal([new(6, "ILITEK       ILITEK-TOUCH", false), new(7, "ILITEK       ILITEK-TOUCH Mouse", true)], devices);
    }

    [Fact]
    public void ReadY70TouchNodes_ReportsTheUsbDeviceBehindEachNode()
    {
        if (OperatingSystem.IsWindows())
            return;
        var root = Directory.CreateTempSubdirectory("nexus-x11touch").FullName;
        try
        {
            var usb = Path.Combine(root, "devices", "1-9", "1-9.2");
            var input = Path.Combine(usb, "1-9.2:1.0", "input23");
            Directory.CreateDirectory(Path.Combine(input, "id"));
            File.WriteAllText(Path.Combine(usb, "idVendor"), "222a\n");
            File.WriteAllText(Path.Combine(input, "id", "vendor"), "222a\n");
            File.WriteAllText(Path.Combine(input, "id", "product"), "0001\n");
            File.WriteAllText(Path.Combine(input, "name"), Touch.Name + "\n");
            var evt = Path.Combine(root, "class", "input", "event20");
            Directory.CreateDirectory(evt);
            Directory.CreateSymbolicLink(Path.Combine(evt, "device"), input);

            var node = Assert.Single(LinuxInputDevices.ReadY70TouchNodes(root));
            Assert.Equal(("event20", Touch.Name, 0x222A, 1, usb), (node.EventName, node.Name, node.VendorId, node.ProductId, node.UsbDevice));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
