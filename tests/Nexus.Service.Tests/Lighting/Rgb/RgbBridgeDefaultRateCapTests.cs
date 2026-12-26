using Nexus.Service.Devices.Detection;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Rgb;

namespace Nexus.Service.Tests.Lighting.Rgb;

/// <summary>
/// A device-declared default write cap (RgbDevice.DefaultMaxRateHz) applies to a
/// non-save-only Direct-mode device too, and a user cap wins over it.
/// </summary>
public sealed class RgbBridgeDefaultRateCapTests : IDisposable
{
    private sealed class RecordingController : IRgbController
    {
        private readonly List<int> _pushes = new();
        private readonly object _gate = new();

        public bool IsConnected => true;
        public event Action? DeviceListChanged { add { } remove { } }
        public event Action<bool>? DetectionStateChanged { add { } remove { } }
        public event Action? DetectionProgress { add { } remove { } }
        public event Action<int, uint, uint>? WriteRejected { add { } remove { } }
        public IReadOnlyList<RgbDevice> Devices { get; set; } = Array.Empty<RgbDevice>();

        public int[] Pushes { get { lock (_gate) { return _pushes.ToArray(); } } }
        public void ResetPushes() { lock (_gate) { _pushes.Clear(); } }

        public async Task<IReadOnlyList<int>> GetControllerAddressesAsync(CancellationToken ct = default) =>
            (await GetDevicesAsync(ct)).Select(d => d.Address).ToList();
        public Task<bool> RescanAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> SetSettingsAsync(string key, string valueJson, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> TryConnectAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task<IReadOnlyList<RgbDevice>> GetDevicesAsync(CancellationToken ct = default) => Task.FromResult(Devices);
        public Task SetDirectModeAsync(RgbDevice device, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushFrameAsync(int address, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default)
        {
            lock (_gate) { _pushes.Add(address); }
            return Task.CompletedTask;
        }
        public Task SetOffAsync(int address, int ledCount, CancellationToken ct = default) => Task.CompletedTask;
        public Task PushZoneFrameAsync(int address, int zoneIndex, ReadOnlyMemory<RgbColor> colors, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResizeZoneAsync(int address, int zoneIndex, int newSize, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "default-rate-cap-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly RecordingController _controller = new();
    private readonly LightingEngine _engine = new();
    private readonly RgbBridge _bridge;

    public RgbBridgeDefaultRateCapTests()
    {
        Directory.CreateDirectory(_dir);
        _bridge = new RgbBridge(
            new OpenRgbProcessManager(Path.Combine(_dir, "missing-openrgb")),
            _controller,
            _engine,
            new TestableConfigStore(Path.Combine(_dir, "settings.json")),
            new StubUsbEnumerator());
    }

    public void Dispose()
    {
        _bridge.Dispose();
        _bridge.AwaitShutdown();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static RgbMode DirectMode() => new() { Index = 0, Name = "Direct", ColorMode = 1u, Flags = RgbMode.FlagHasPerLedColor };

    private static RgbDevice Device(int address, string serial, string vendor) => new()
    {
        Index = address,
        Address = address,
        Name = "Dev " + serial,
        Vendor = vendor,
        Serial = serial,
        LedCount = 4,
        Modes = { DirectMode() },
    };

    [Fact]
    public void Dygma_gets_a_default_cap_without_being_save_only_and_other_direct_devices_get_none()
    {
        var raise = Device(0, "RZ", "Dygma");
        var other = Device(1, "SK", "Skydimo");

        _bridge.SyncPhysicalBuffers(new[] { raise, other });

        Assert.False(_bridge.IsSaveOnlyPhysical(0));
        Assert.Equal(RgbBridge.DygmaDefaultCapHz, _bridge.DefaultRatesHz[raise.StableId]);
        Assert.False(_bridge.DefaultRatesHz.ContainsKey(other.StableId));
        Assert.True(DeviceRateCap.IsValid(RgbDevice.DygmaDefaultCapHz));

        var cards = OpenRgbZoneSupport.BuildCards(new[] { raise, other }, new Nexus.Service.Persistence.NexusSettings(), isInit: true).Devices;
        Assert.Equal(RgbDevice.DygmaDefaultCapHz, cards.First(c => c.Id.StartsWith(raise.StableId)).MaxRateHz);
        Assert.Null(cards.First(c => c.Id.StartsWith(other.StableId)).MaxRateHz);
    }

    private static RgbDevice Corsair(int address, string name)
    {
        var device = Device(address, "C" + address, "Corsair");
        device.Name = name;
        device.Location = "HID: \\\\?\\hid#vid_1b1c";
        return device;
    }

    [Fact]
    public void K70_core_se_defaults_to_fifteen_hz_and_a_faster_stored_choice_reports_fifteen()
    {
        var se = Corsair(0, "Corsair K70 Core SE RGB");
        var settings = new Nexus.Service.Persistence.NexusSettings();
        _bridge.SyncPhysicalBuffers(new[] { se });

        Assert.Equal(15, _bridge.DefaultRatesHz[se.StableId]);
        Assert.True(DeviceRateCap.IsValid(RgbDevice.CorsairK70CoreSeDefaultCapHz));
        var card = OpenRgbZoneSupport.BuildCards(new[] { se }, settings, isInit: true).Devices[0];
        Assert.Equal(15, card.MaxRateHz);
        Assert.Equal(15, card.DefaultMaxRateHz);

        var caps = new Dictionary<int, int>();
        var frames = new[] { new DeviceFrame(0, se.StableId, 4, physicalIndex: 0) };
        var ids = new HashSet<string> { se.StableId };
        var phys = new Dictionary<int, string> { [0] = se.StableId };
        RgbBridge.ComputePhysicalCaps(frames, ids, phys, new Dictionary<string, int>(), caps, _bridge.DefaultRatesHz);
        Assert.Equal(15, caps[0]);

        settings.Devices.LightingMaxRates[se.StableId] = 30;
        card = OpenRgbZoneSupport.BuildCards(new[] { se }, settings, isInit: true).Devices[0];
        Assert.Equal((15, 15), (card.MaxRateHz, card.MaxRateCeilingHz));
        settings.Devices.LightingMaxRates[se.StableId] = 5;
        Assert.Equal(5, OpenRgbZoneSupport.BuildCards(new[] { se }, settings, isInit: true).Devices[0].MaxRateHz);
    }

    [Fact]
    public void K70_core_se_is_never_written_faster_than_fifteen_hz()
    {
        var se = Corsair(0, "Corsair K70 Core SE RGB");
        _bridge.SyncPhysicalBuffers(new[] { se });
        var caps = new Dictionary<int, int>();
        var frames = new[] { new DeviceFrame(0, se.StableId, 4, physicalIndex: 0) };
        var ids = new HashSet<string> { se.StableId };
        var phys = new Dictionary<int, string> { [0] = se.StableId };

        RgbBridge.ComputePhysicalCaps(frames, ids, phys, new Dictionary<string, int> { [se.StableId] = 30 }, caps, _bridge.DefaultRatesHz, _bridge.RateCeilingsHz);
        Assert.Equal(15, caps[0]);
        RgbBridge.ComputePhysicalCaps(frames, ids, phys, new Dictionary<string, int> { [se.StableId] = 5 }, caps, _bridge.DefaultRatesHz, _bridge.RateCeilingsHz);
        Assert.Equal(5, caps[0]);
    }

    [Theory]
    [InlineData("Corsair K70 Core RGB")]
    [InlineData("Corsair K70 Core RGB TKL")]
    [InlineData("Corsair K70 RGB PRO")]
    [InlineData("Corsair K70 RGB PRO V2")]
    [InlineData("Corsair K100 RGB Optical")]
    [InlineData("Corsair M55 RGB PRO")]
    public void Other_corsair_devices_keep_no_default_cap(string name)
    {
        Assert.Null(Corsair(0, name).DefaultMaxRateHz);
        Assert.Null(Corsair(0, name).MaxRateCeilingHz);
    }

    [Fact]
    public void I2c_bus_controllers_default_to_thirty_hz_and_usb_and_hid_devices_stay_uncapped()
    {
        var gpu = Device(0, "GPU", "Gigabyte");
        gpu.Location = "I2C: NVIDIA NvAPI I2C on GPU 0, address 0x47";
        var dram = Device(1, "DRAM", "ENE");
        dram.Location = "SMBus I801, address 0x71";
        var board = Device(2, "MB", "ASUS");
        board.Location = "HID: \\\\?\\hid#vid_0b05";
        var strip = Device(3, "SK", "Skydimo");
        strip.Location = "USB: COM3";

        _bridge.SyncPhysicalBuffers(new[] { gpu, dram, board, strip });

        Assert.Equal(30, _bridge.DefaultRatesHz[gpu.StableId]);
        Assert.Equal(30, _bridge.DefaultRatesHz[dram.StableId]);
        Assert.False(_bridge.DefaultRatesHz.ContainsKey(board.StableId));
        Assert.False(_bridge.DefaultRatesHz.ContainsKey(strip.StableId));
        Assert.True(DeviceRateCap.IsValid(RgbDevice.I2cBusDefaultCapHz));
    }

    [Fact]
    public void An_i2c_controller_under_a_sixty_fps_stream_writes_thirty_times_a_second_and_a_user_cap_wins()
    {
        var gpu = Device(0, "GPU", "Gigabyte");
        gpu.Location = "I2C: NVIDIA NvAPI I2C on GPU 0, address 0x47";
        _bridge.SyncPhysicalBuffers(new[] { gpu });
        var caps = new Dictionary<int, int>();
        var frames = new[] { new DeviceFrame(0, "d", 1) };
        var ids = new HashSet<string> { "d" };
        var phys = new Dictionary<int, string> { [0] = gpu.StableId };

        RgbBridge.ComputePhysicalCaps(frames, ids, phys, new Dictionary<string, int>(), caps, _bridge.DefaultRatesHz, _bridge.RateCeilingsHz);
        Assert.Equal(30, caps[0]);

        var buf = new RgbColor[1];
        var passes = 0;
        for (var n = 0; n < 600; n++)
        {
            buf[0] = new RgbColor((byte)n, 0, 0);
            if (_bridge.ShouldPush(0, buf, caps[0], n * 1000L / 60))
            {
                passes++;
            }
        }
        Assert.InRange(passes, 295, 305);

        RgbBridge.ComputePhysicalCaps(frames, ids, phys, new Dictionary<string, int> { [gpu.StableId] = 15 }, caps, _bridge.DefaultRatesHz, _bridge.RateCeilingsHz);
        Assert.Equal(15, caps[0]);
    }

    [Fact]
    public void Dygma_default_cap_limits_a_changing_stream_to_ten_per_second_and_user_cap_wins()
    {
        var raise = Device(0, "RZ", "Dygma");
        _bridge.SyncPhysicalBuffers(new[] { raise });
        var caps = new Dictionary<int, int>();
        var frames = new[] { new DeviceFrame(0, "d", 1) };
        var ids = new HashSet<string> { "d" };
        var phys = new Dictionary<int, string> { [0] = raise.StableId };

        RgbBridge.ComputePhysicalCaps(frames, ids, phys, new Dictionary<string, int>(), caps, _bridge.DefaultRatesHz, _bridge.RateCeilingsHz);
        Assert.Equal(10, caps.GetValueOrDefault(0));

        var buf = new RgbColor[1];
        var passes = 0;
        for (var t = 0; t < 10_000; t += 33)
        {
            buf[0] = new RgbColor((byte)(t / 33), 0, 0);
            if (_bridge.ShouldPush(0, buf, 10, t))
            {
                passes++;
            }
        }
        Assert.InRange(passes, 95, 105);

        RgbBridge.ComputePhysicalCaps(frames, ids, phys, new Dictionary<string, int> { [raise.StableId] = 30 }, caps, _bridge.DefaultRatesHz, _bridge.RateCeilingsHz);
        Assert.Equal(30, caps[0]);
    }

    [Fact]
    public async Task OnFrame_caps_a_non_save_only_device_with_a_default_and_leaves_others_uncapped()
    {
        _controller.Devices = new[] { Device(0, "RZ", "Dygma"), Device(1, "SK", "Skydimo") };
        _bridge.Activate();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && _bridge.PhysicalBufferCount < 2)
        {
            await Task.Delay(20);
        }
        Assert.Equal(2, _bridge.PhysicalBufferCount);
        // Activate starts two refreshes, and each resyncs the physical buffers and their push limiters.
        // Wait until none is in flight, steadily, so none can land inside the frame loop below.
        var quiet = 0;
        while (quiet < 10 && DateTime.UtcNow < deadline)
        {
            quiet = _bridge.RefreshInFlight ? 0 : quiet + 1;
            await Task.Delay(50);
        }
        Assert.Equal(10, quiet);
        Assert.False(_bridge.IsSaveOnlyPhysical(0));
        Assert.Single(_bridge.DefaultRatesHz);

        var dygmaIdx = _engine.Devices.Single(f => f.PhysicalIndex == 0).Index;
        var otherIdx = _engine.Devices.Single(f => f.PhysicalIndex == 1).Index;
        _controller.ResetPushes();

        long clock = 1_000_000;
        _bridge.ClockMs = () => clock;
        const int frames = 20;
        for (var n = 1; n <= frames; n++)
        {
            clock += 33;
            // Two header bytes, the device count, then per device: index, led count (u16), RGB bytes.
            var frame = new List<byte> { 0x02, 0, 2 };
            foreach (var idx in new[] { dygmaIdx, otherIdx })
            {
                frame.Add((byte)idx);
                frame.Add(4);
                frame.Add(0);
                for (var led = 0; led < 4; led++)
                {
                    frame.Add((byte)n);
                    frame.Add(0);
                    frame.Add(0);
                }
            }
            _bridge.OnFrame(frame.ToArray());
        }

        var pushes = _controller.Pushes;
        Assert.Equal(frames, pushes.Count(a => a == 1));
        // The first frame passes, then every third one: the limiter treats a frame up to a tenth of a period early as due.
        const int expectedDygma = 7;
        Assert.Equal(expectedDygma, pushes.Count(a => a == 0));
    }
}
