using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Fps;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Peripherals.Tryx.Panorama;
using Nexus.Service.Routes;
using Nexus.Service.Sensors;
using Xunit;

namespace Nexus.Service.Tests;

public class TryxPanoramaHubTests
{
    // ── Stubs ──

    private sealed class RecordingTransport : ITryxPanoramaTransport
    {
        public bool IsOpen { get; set; } = true;
        public string Serial => "test-serial";
        public string PortName => "COM1";
        public List<byte[]> Writes { get; } = new();
        public IReadOnlyList<string> AvailableMediaIds { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> AvailableCustomMediaFilenames { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> AvailableMediaFilenames { get; set; } = Array.Empty<string>();
        public IReadOnlyDictionary<string, long> MediaFileSizes { get; set; } = new Dictionary<string, long>();
        public int MediaListVersion { get; set; }
        public string PanelSerial { get; set; } = "";
        public string PanelFirmwareVersion { get; set; } = "";
        // Applied when a get_file_list frame is written, standing in for the panel's reply.
        public IReadOnlyList<string>? NextFileList { get; set; }
        // Serves file pulls from these (unmasked) files in PullChunkSize pieces, masked like the panel.
        public Dictionary<string, byte[]> PanelFiles { get; } = new();
        public int PullChunkSize { get; set; } = 65536;
        public int Pulls { get; private set; }
        public bool SupportsFilePull { get; set; } = true;
        // Answers this many pulls with an error reply first, like a stray reply to another frame.
        public int FailNextPulls { get; set; }
        // Answers this many pulls with a timeout (null), the transient link failure.
        public int TimeoutNextPulls { get; set; }
        public TryxMediaList.FilePullChunk? PullFileChunk(string deviceFileName, long offset, int timeoutMs)
        {
            Pulls++;
            if (TimeoutNextPulls > 0)
            {
                TimeoutNextPulls--;
                return null;
            }
            if (FailNextPulls > 0)
            {
                FailNextPulls--;
                return new TryxMediaList.FilePullChunk(false, 0, 0, 0, []);
            }
            if (!PanelFiles.TryGetValue(deviceFileName, out var file) || offset >= file.Length)
            {
                return new TryxMediaList.FilePullChunk(false, 0, offset, 0, []);
            }
            var data = file.AsSpan((int)offset, (int)Math.Min(PullChunkSize, file.Length - offset)).ToArray();
            TryxRkProtocol.UnmaskPulledData(data, offset);
            return new TryxMediaList.FilePullChunk(true, 0, offset, file.Length, data);
        }
        // Stands in for the panel's decrypt job: accepts it as session 1, then reports this status.
        public (int Job, int Decrypt) DecryptResult { get; set; } = (0, 0);
        // Simulates the panel re-enumerating right after it accepts the decrypt job.
        public bool DropAfterDecryptStart { get; set; }
        // The panel's cooler_config / cooler_status bodies; null leaves the request unanswered.
        public byte[]? CoolerConfigBody { get; set; }
        public byte[]? CoolerStatusBody { get; set; }
        public byte[]? Request(ReadOnlySpan<byte> frame, int replyField, int timeoutMs)
        {
            Writes.Add(frame.ToArray());
            if (replyField == 803 && DropAfterDecryptStart) IsOpen = false;
            return replyField switch
            {
                803 => Reply(803, [0x10, 0x01]),
                804 => Reply(804, [0x08, (byte)DecryptResult.Job, 0x10, 0x64, 0x18, (byte)DecryptResult.Decrypt]),
                506 when CoolerConfigBody is { } config => Reply(506, config),
                507 when CoolerStatusBody is { } status => Reply(507, status),
                _ => null,
            };
        }
        private static byte[] Reply(int field, byte[] body)
        {
            var tag = (field << 3) | 2;
            return [(byte)((tag & 0x7F) | 0x80), (byte)(tag >> 7), (byte)body.Length, .. body];
        }
        // When set, a write signals WriteEntered and then waits for it, the way a panel that has not
        // drained its endpoint yet holds the write - and with it the hub's tx gate.
        public ManualResetEventSlim? WriteGate { get; set; }
        public ManualResetEventSlim WriteEntered { get; } = new(false);
        // Every write throws, like a panel that was unplugged mid-session.
        public bool FailWrites { get; set; }
        // Writes report a refusal without dropping the link, like a handle disposed under the hub.
        public bool RefuseWrites { get; set; }
        // Refuses every write once this many have been taken; negative leaves it off.
        public int RefuseAfterWrites { get; set; } = -1;
        public void Write(ReadOnlySpan<byte> data)
        {
            if (RefuseWrites || (RefuseAfterWrites >= 0 && Writes.Count >= RefuseAfterWrites)) throw new ObjectDisposedException("transport");
            if (FailWrites) throw new System.IO.IOException("unplugged");
            Writes.Add(data.ToArray());
            if (WriteGate is { } gate)
            {
                WriteEntered.Set();
                gate.Wait(TimeSpan.FromSeconds(10));
            }
            if (NextFileList is { } list && data.SequenceEqual(TryxRkProtocol.BuildGetFileList(PanelSerial)))
            {
                AvailableCustomMediaFilenames = list;
                MediaListVersion++;
            }
        }
        public void Dispose() { }
    }

    private sealed class StubDiscovery : ITryxPanoramaPanelDiscovery
    {
        private readonly TryxPanoramaPortInfo _port;
        public StubDiscovery(string portName = "COM1", int productId = 0)
        {
            _port = new TryxPanoramaPortInfo { PortName = portName, Serial = "test-serial", ProductId = productId };
        }
        public IReadOnlyList<TryxPanoramaPortInfo> Discover() => new[] { _port };
    }

    private sealed class EmptyDiscovery : ITryxPanoramaPanelDiscovery
    {
        public IReadOnlyList<TryxPanoramaPortInfo> Discover() => Array.Empty<TryxPanoramaPortInfo>();
    }

    private sealed class StubSensors : ISensorProvider
    {
        public IReadOnlyList<HardwareSensor> CpuSensors { get; init; } = Array.Empty<HardwareSensor>();
        public IReadOnlyList<HardwareSensor> GpuSensors { get; init; } = Array.Empty<HardwareSensor>();
        public IReadOnlyList<HardwareSensor> MemorySensors { get; init; } = Array.Empty<HardwareSensor>();
        public IReadOnlyList<HardwareSensor> MotherboardSensors { get; init; } = Array.Empty<HardwareSensor>();
        public IReadOnlyDictionary<string, StorageComponent> StorageComponents { get; init; } =
            new Dictionary<string, StorageComponent>();
        public List<HardwareComponent> Nics { get; init; } = new();

        public string GetCpuModel() => "TestCPU";
        public IReadOnlyList<HardwareSensor> GetCpuSensors() => CpuSensors;
        public (bool Healthy, float DistanceToTJMax) GetCpuHealth() => (true, 20f);
        public IReadOnlyList<string> GetGpuModels() => Array.Empty<string>();
        public IReadOnlyList<HardwareSensor> GetGpuSensors() => GpuSensors;
        public IReadOnlyList<GpuReadout>? GpuList { get; init; }
        public IReadOnlyList<GpuReadout> GetGpus()
        {
            if (GpuList is not null)
            {
                return GpuList;
            }
            if (GpuSensors.Count == 0)
            {
                return Array.Empty<GpuReadout>();
            }
            return new[]
            {
                new GpuReadout
                {
                    Name = "TestGPU",
                    Integrated = false,
                    Sensors = new List<HardwareSensor>(GpuSensors),
                },
            };
        }
        public IReadOnlyList<HardwareSensor> GetMemorySensors() => MemorySensors;
        public string GetMemoryTotalFormatted() => "32 GB";
        public string GetRamBrandModel() => "";
        public IReadOnlyDictionary<string, StorageComponent> GetStorageComponents(bool includeSmart = true) =>
            includeSmart
                ? StorageComponents
                : StorageComponents
                    .Where(kv => !LhmComponentIdentifiers.IsSmartStorageComponent(kv.Value.Id))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
        public IReadOnlyList<string> GetStoragePartitions() => Array.Empty<string>();
        public IReadOnlyList<StorageDriveInfo> GetStorageInfo() => Array.Empty<StorageDriveInfo>();
        public string GetStorageBrandModel() => "";
        public IReadOnlyList<HardwareSensor> GetMotherboardSensors() => MotherboardSensors;
        public string GetMotherboardModel() => "TestMobo";
        public SensorExtras GetSensorExtras() => new() { Nics = Nics };
        public string GetOsVersion() => "TestOS";
        public void SetPollingRate(int pollingRate) { }
        public Task ReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static HardwareSensor MakeSensor(string name, string type, float value) => new()
    {
        Id = $"test/{name}",
        Name = name,
        Type = type,
        Value = value,
        Units = "",
        Formatted = value.ToString(),
        Parent = new SensorParent { Id = "test", Name = "test" },
    };

    private static HardwareSensor MakeIdSensor(string id, string type, float value) => new()
    {
        Id = id,
        Name = id,
        Type = type,
        Value = value,
        Units = "",
        Formatted = value.ToString(),
        Parent = new SensorParent { Id = "fps", Name = "FPS" },
    };

    // Mirrors the real IFpsProvider demand contract (WindowsFpsProvider.SetDemand):
    // capture is wanted while any named source's demand is true. Windows-only
    // WindowsFpsProvider is excluded from this build (Nexus.Service.csproj), so
    // this fake is what the two-source coordination and the hub's demand call
    // sites are verified against.
    private sealed class FakeFpsProvider : IFpsProvider
    {
        private readonly HashSet<string> _demands = new(StringComparer.Ordinal);
        public List<HardwareSensor> Sensors { get; set; } = new();
        public bool IsCapturing => _demands.Count > 0;

        public void SetDemand(string source, bool wanted)
        {
            if (wanted) _demands.Add(source);
            else _demands.Remove(source);
        }

        public HardwareComponent GetComponent() => new()
        {
            Id = "fps",
            Name = "FPS",
            Sensors = Sensors,
        };

        public bool TryReadCurrentFps(out double fps)
        {
            fps = 0;
            return false;
        }

        public void Dispose() { }
    }

    private sealed class InMemoryConfigStore : IConfigStore
    {
        private NexusSettings _doc = new();
        public string SettingsPath => "";
        public NexusSettings Load() => _doc;
        public void Update(Action<NexusSettings> mutator) { mutator(_doc); OnChanged?.Invoke(); }
        public void FlushNow() { }
        public void Reload() { }
        public event Action? OnChanged;
    }

    private static TryxPanoramaHub BuildHub(
        ITryxPanoramaPanelDiscovery? discovery = null,
        Func<TryxPanoramaPortInfo, ITryxPanoramaTransport>? transportFactory = null,
        ISensorProvider? sensors = null,
        IFpsProvider? fps = null,
        IConfigStore? configStore = null)
    {
        return new TryxPanoramaHub(
            discovery ?? new EmptyDiscovery(),
            transportFactory ?? (_ => new RecordingTransport()),
            sensors ?? new StubSensors(),
            fps ?? new FakeFpsProvider(),
            configStore ?? new InMemoryConfigStore())
        {
            DecryptPollInterval = TimeSpan.Zero,
        };
    }

    // ── Task 1: Persistence ──

    [Fact]
    public void Constructor_loads_overlay_from_config_store()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.OverlayItems = [new TryxOverlaySensorItemSettings { SensorId = "s1", Device = "cpu", Label = "CPU Temp", X = 0.03, Y = 0.10 }];
            s.Tryx.OverlayColor = "#ff0000";
            s.Tryx.OverlayAlign = "right";
            s.Tryx.OverlayOpacity = 75;
            s.Tryx.OverlayDocked = true;
        });

        var hub = BuildHub(configStore: store);

        Assert.Single(hub.Overlay.Items);
        Assert.Equal("s1", hub.Overlay.Items[0].SensorId);
        Assert.Equal("cpu", hub.Overlay.Items[0].Device);
        Assert.Equal("CPU Temp", hub.Overlay.Items[0].Label);
        Assert.Equal(0.03, hub.Overlay.Items[0].X);
        Assert.Equal(0.10, hub.Overlay.Items[0].Y);
        Assert.Equal("#ff0000", hub.Overlay.Color);
        Assert.Equal("right", hub.Overlay.Align);
        Assert.Equal(75, hub.Overlay.Opacity);
        Assert.True(hub.Overlay.Docked);
    }

    [Fact]
    public void Constructor_loads_font_and_size_from_config_store()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.OverlayFont = "roboto-bold";
            s.Tryx.OverlaySize = 120;
        });

        var hub = BuildHub(configStore: store);

        Assert.Equal("roboto-bold", hub.Overlay.Font);
        Assert.Equal(120, hub.Overlay.Size);
    }

    [Fact]
    public void Constructor_defaults_items_font_size_align_and_docked_on_a_settings_file_that_predates_them()
    {
        // An empty InMemoryConfigStore mirrors a settings.json written before this
        // feature: no overlayItems/overlayFont/overlaySize/overlayDocked keys, only
        // their C# defaults apply.
        var hub = BuildHub(configStore: new InMemoryConfigStore());

        Assert.Empty(hub.Overlay.Items);
        Assert.Equal("roboto-regular", hub.Overlay.Font);
        Assert.Equal(100, hub.Overlay.Size);
        Assert.Equal("left", hub.Overlay.Align);
        Assert.False(hub.Overlay.Docked);
    }

    [Fact]
    public void Constructor_loads_current_media_from_config_store()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.CurrentMedia = "myclip.mp4";
            s.Tryx.CurrentMediaIsCustom = true;
            s.Tryx.Brightness = 60;
        });

        var hub = BuildHub(configStore: store);

        Assert.Equal("myclip.mp4", hub.State.CurrentMedia);
        Assert.True(hub.State.CurrentMediaIsCustom);
        Assert.Equal(60, hub.State.Brightness);
    }

    [Fact]
    public void SetOverlay_persists_and_writes_an_rk_overlay_frame()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(
            discovery: new StubDiscovery(),
            transportFactory: _ => recording,
            configStore: store);
        hub.EnsureConnected();
        recording.Writes.Clear();
        var overlay = new TryxOverlayConfig
        {
            Items =
            [
                new TryxOverlaySensorItem { SensorId = "s1", Device = "cpu", Label = "CPU Temp", X = 0.03, Y = 0.10 },
                new TryxOverlaySensorItem { SensorId = "s2", Device = "gpu", Label = "GPU Temp", X = 0.50, Y = 0.60 },
            ],
            Color = "#00ff00",
            Align = "center",
            Filter = "blur",
            Opacity = 80,
            Font = "roboto-bold",
            Size = 120,
            Docked = true,
        };

        var ok = hub.SetOverlay(overlay);

        Assert.True(ok);
        Assert.Equal("#00ff00", store.Load().Tryx.OverlayColor);
        Assert.Equal("center", store.Load().Tryx.OverlayAlign);
        Assert.Equal("roboto-bold", store.Load().Tryx.OverlayFont);
        Assert.Equal(120, store.Load().Tryx.OverlaySize);
        Assert.True(store.Load().Tryx.OverlayDocked);
        Assert.Equal(2, store.Load().Tryx.OverlayItems.Count);
        Assert.Equal("s1", store.Load().Tryx.OverlayItems[0].SensorId);
        Assert.Equal("cpu", store.Load().Tryx.OverlayItems[0].Device);
        Assert.Equal("CPU Temp", store.Load().Tryx.OverlayItems[0].Label);
        Assert.Equal(0.03, store.Load().Tryx.OverlayItems[0].X);
        Assert.Equal(0.10, store.Load().Tryx.OverlayItems[0].Y);
        Assert.Single(recording.Writes);
    }

    [Fact]
    public void SetOverlay_writes_an_rk_frame_using_the_configured_position_font_size_and_align()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var sensors = new StubSensors { CpuSensors = [MakeSensor("Package", "Temperature", 0f)] };
        var hub = BuildHub(
            discovery: new StubDiscovery(),
            transportFactory: _ => recording,
            sensors: sensors,
            configStore: store);
        hub.EnsureConnected();
        recording.Writes.Clear();
        var overlay = new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Package", Device = "cpu", Label = "CPU Temp", X = 0.03, Y = 0.10 }],
            Color = "#ffffff",
            Align = "right",
            Font = "monospace",
            Size = 50,
        };

        hub.SetOverlay(overlay);

        var expected = TryxRkProtocol.BuildOverlay(
            new[] { new TryxOverlayLine("CPU Temp", "0.0°C") },
            new[] { (0.03, 0.10) }, colorRgb: 0xFFFFFF, fontName: "monospace", sizePercent: 50, align: "right");

        Assert.Equal(expected, Assert.Single(recording.Writes));
    }

    [Theory]
    [InlineData("Temperature", 45f, "45.0°C")]
    [InlineData("Load", 18f, "18.0%")]
    [InlineData("Clock", 4713f, "4713MHz")]
    [InlineData("Frequency", 2400f, "2400.0MHz")]
    [InlineData("Power", 65f, "65.0W")]
    [InlineData("Fan", 1200f, "1200RPM")]
    [InlineData("Framerate", 60f, "60fps")]
    [InlineData("FrameTime", 16.7f, "16.7ms")]
    public void SetOverlay_formats_the_resolved_sensor_by_its_type(string type, float value, string expectedValueText)
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var sensors = new StubSensors { CpuSensors = [MakeSensor("Package", type, value)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors, configStore: store);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Package", Device = "cpu", Label = "Stat" }],
        });

        var expected = TryxRkProtocol.BuildOverlay(
            new[] { new TryxOverlayLine("Stat", expectedValueText) },
            new[] { (0.0, 0.0) }, colorRgb: 0, fontName: "roboto-regular", sizePercent: 100, align: "left");
        Assert.Equal(expected, Assert.Single(recording.Writes));
    }

    [Fact]
    public void SetOverlay_formats_voltage_to_three_decimals()
    {
        var recording = new RecordingTransport();
        var sensors = new StubSensors { CpuSensors = [MakeSensor("VCore", "Voltage", 1.2f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/VCore", Device = "cpu", Label = "Stat" }],
        });

        Assert.Contains("1.200V", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    [Fact]
    public void SetOverlay_formats_data_to_one_decimal_gb()
    {
        var recording = new RecordingTransport();
        var sensors = new StubSensors { MemorySensors = [MakeSensor("Used", "Data", 12.34f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Used", Device = "memory", Label = "Stat" }],
        });

        Assert.Contains("12.3GB", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    [Fact]
    public void SetOverlay_formats_smalldata_as_whole_megabytes_not_gigabytes()
    {
        // SmallData is LHM's type for GPU VRAM (used/total/free), reported in MB;
        // formatting it as GB would render an 8192 MB card as "8192.0GB".
        var recording = new RecordingTransport();
        var sensors = new StubSensors { GpuSensors = [MakeSensor("GPU Memory Total", "SmallData", 8192f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/GPU Memory Total", Device = "gpu", Label = "Stat" }],
        });

        var text = Encoding.UTF8.GetString(Assert.Single(recording.Writes));
        Assert.Contains("8192MB", text);
        Assert.DoesNotContain("GB", text);
    }

    [Fact]
    public void SetOverlay_scales_throughput_bytes_per_sec_to_a_readable_unit()
    {
        var recording = new RecordingTransport();
        // LHM Throughput sensors report bytes/sec; ~12 MB/s (12_000_000 B/s) must render as
        // "11.4MB/s", not the raw "12000000.0MB/s" the overlay showed before.
        var nics = new List<HardwareComponent> { new() { Sensors = [MakeSensor("Download Speed", "Throughput", 12_000_000f)] } };
        var sensors = new StubSensors { Nics = nics };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "network-in", Device = "network", Label = "Stat" }],
        });

        var text = Encoding.UTF8.GetString(Assert.Single(recording.Writes));
        Assert.Contains("11.4MB/s", text);
        Assert.DoesNotContain("12000000", text);
    }

    private static string OverlayText(StubSensors sensors, IFpsProvider? fps, string device, string sensorId)
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors, fps: fps);
        hub.EnsureConnected();
        recording.Writes.Clear();
        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = sensorId, Device = device, Label = "Stat" }],
        });
        return Encoding.UTF8.GetString(Assert.Single(recording.Writes));
    }

    // Two NICs: the aggregate sums them, mirroring the editor preview's NIC aggregate.
    [Theory]
    [InlineData("network-total", "11.4MB/s")]
    [InlineData("network-in", "9.5MB/s")]
    [InlineData("network-out", "1.9MB/s")]
    [InlineData("network-out-missing", "--")]
    public void SetOverlay_resolves_the_network_aggregate_ids_with_rate_formatting(string sensorId, string expected)
    {
        var nics = new List<HardwareComponent>
        {
            new() { Sensors = [MakeSensor("Download Speed", "Throughput", 5_000_000f), MakeSensor("Upload Speed", "Throughput", 1_000_000f)] },
            new() { Sensors = [MakeSensor("Download Speed", "Throughput", 5_000_000f), MakeSensor("Upload Speed", "Throughput", 1_000_000f)] },
        };

        var text = OverlayText(new StubSensors { Nics = nics }, null, "network", sensorId);

        Assert.Contains(expected, text);
    }

    [Theory]
    [InlineData(512f, "512B/s")]
    [InlineData(2048f, "2.0KB/s")]
    public void SetOverlay_formats_aggregate_rates_below_a_megabyte(float bytesPerSec, string expected)
    {
        var nics = new List<HardwareComponent> { new() { Sensors = [MakeSensor("Download Speed", "Throughput", bytesPerSec)] } };

        Assert.Contains(expected, OverlayText(new StubSensors { Nics = nics }, null, "network", "network-total"));
    }

    [Fact]
    public void SetOverlay_resolves_a_quick_summary_sensor()
    {
        var sensors = new StubSensors { CpuSensors = [MakeSensor("CPU Total", "Load", 37f)] };

        Assert.Contains("37.0%", OverlayText(sensors, null, "quick", "summary/cpu-usage"));
    }

    [Fact]
    public void SetOverlay_resolves_a_motherboard_sensor()
    {
        var sensors = new StubSensors { MotherboardSensors = [MakeSensor("Fan #1", "Fan", 1450f)] };

        Assert.Contains("1450RPM", OverlayText(sensors, null, "motherboard", "test/Fan #1"));
    }

    [Theory]
    [InlineData("fps/current", "Framerate", 144f, "144fps")]
    [InlineData("fps/frame-time", "FrameTime", 6.9f, "6.9ms")]
    public void SetOverlay_resolves_fps_sensors(string id, string type, float value, string expected)
    {
        var fps = new FakeFpsProvider { Sensors = [MakeIdSensor(id, type, value)] };

        Assert.Contains(expected, OverlayText(new StubSensors(), fps, "fps", id));
    }

    [Fact]
    public void SetOverlay_resolves_a_storage_sensor_from_storage_components()
    {
        var recording = new RecordingTransport();
        var components = new Dictionary<string, StorageComponent>
        {
            ["C"] = new() { Sensors = [MakeSensor("Temp", "Temperature", 40f)] },
        };
        var sensors = new StubSensors { StorageComponents = components };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Temp", Device = "storage", Label = "Stat" }],
        });

        Assert.Contains("40.0°C", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    [Fact]
    public void SetOverlay_storage_device_excludes_lhm_smart_components()
    {
        // GetStorageComponents(includeSmart: false) drops LHM SMART rows before
        // they're built (LhmComponentIdentifiers.IsSmartStorageComponent); the
        // hub calls it with includeSmart: false so the overlay only ever
        // resolves the DriveInfo logical-volume subset.
        var recording = new RecordingTransport();
        var components = new Dictionary<string, StorageComponent>
        {
            ["C"] = new() { Id = "C", Sensors = [MakeSensor("Temp", "Temperature", 40f)] },
            ["smart/nvme/0"] = new() { Id = "smart/nvme/0", Sensors = [MakeSensor("Composite Temperature", "Temperature", 55f)] },
        };
        var sensors = new StubSensors { StorageComponents = components };

        Assert.DoesNotContain(sensors.GetStorageComponents(includeSmart: false).Keys, id => id.StartsWith("smart/"));

        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Composite Temperature", Device = "storage", Label = "Stat" }],
        });

        Assert.Contains("--", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    [Fact]
    public void SetOverlay_falls_back_to_dashes_when_the_sensor_id_is_not_found()
    {
        var recording = new RecordingTransport();
        var sensors = new StubSensors { CpuSensors = [MakeSensor("Package", "Temperature", 45f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "does-not-exist", Device = "cpu", Label = "Stat" }],
        });

        Assert.Contains("--", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    [Fact]
    public void SetOverlay_falls_back_to_dashes_for_an_unknown_device()
    {
        var recording = new RecordingTransport();
        var sensors = new StubSensors { CpuSensors = [MakeSensor("Package", "Temperature", 45f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Package", Device = "battery", Label = "Stat" }],
        });

        Assert.Contains("--", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    [Fact]
    public void SetOverlay_resolves_gpu_from_the_primary_discrete_gpu()
    {
        var recording = new RecordingTransport();
        var sensors = new StubSensors { GpuSensors = [MakeSensor("Core", "Temperature", 70f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Core", Device = "gpu", Label = "Stat" }],
        });

        Assert.Contains("70.0°C", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    // ── Task 4: fps overlay sensor + demand coordination ──

    [Fact]
    public void SetOverlay_resolves_an_fps_sensor_from_the_fps_provider()
    {
        var recording = new RecordingTransport();
        var fps = new FakeFpsProvider { Sensors = [MakeIdSensor("fps/current", "Framerate", 60f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, fps: fps);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "fps/current", Device = "fps", Label = "FPS" }],
        });

        Assert.Contains("60fps", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    [Fact]
    public void SetOverlay_resolves_an_fps_frame_time_sensor()
    {
        var recording = new RecordingTransport();
        var fps = new FakeFpsProvider { Sensors = [MakeIdSensor("fps/frame-time", "FrameTime", 16.7f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, fps: fps);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "fps/frame-time", Device = "fps", Label = "Frame Time" }],
        });

        Assert.Contains("16.7ms", Encoding.UTF8.GetString(Assert.Single(recording.Writes)));
    }

    [Fact]
    public void SetOverlay_asserts_fps_demand_when_an_item_uses_the_fps_device()
    {
        var fps = new FakeFpsProvider();
        var hub = BuildHub(discovery: new StubDiscovery(), fps: fps);
        hub.EnsureConnected();

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "fps/current", Device = "fps", Label = "FPS" }],
        });

        Assert.True(fps.IsCapturing);
    }

    [Fact]
    public void SetOverlay_does_not_assert_fps_demand_while_disconnected()
    {
        // Configuring an fps overlay item with no panel attached must not start ETW
        // capture nothing consumes; the heartbeat asserts it once a panel connects.
        var fps = new FakeFpsProvider();
        var hub = BuildHub(discovery: new StubDiscovery(), fps: fps);

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "fps/current", Device = "fps", Label = "FPS" }],
        });

        Assert.False(fps.IsCapturing);
    }

    [Fact]
    public void SetOverlay_clears_fps_demand_when_no_item_uses_the_fps_device()
    {
        var fps = new FakeFpsProvider();
        fps.SetDemand("tryx-overlay", true);
        var hub = BuildHub(fps: fps);

        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Package", Device = "cpu", Label = "CPU" }],
        });

        Assert.False(fps.IsCapturing);
    }

    [Fact]
    public void SendHeartbeatTick_asserts_fps_demand_from_the_current_overlay_every_tick()
    {
        var fps = new FakeFpsProvider();
        var hub = BuildHub(discovery: new StubDiscovery(), fps: fps);
        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "fps/current", Device = "fps", Label = "FPS" }],
        });
        // Simulate the demand having been dropped by another owner between ticks
        // (e.g. MonitoringBroadcaster.StopAsync); the heartbeat must re-assert it.
        fps.SetDemand("tryx-overlay", false);

        hub.SendHeartbeatTick();

        Assert.True(fps.IsCapturing);
    }

    [Fact]
    public void Disconnect_clears_the_tryx_fps_demand()
    {
        var fps = new FakeFpsProvider();
        var hub = BuildHub(discovery: new StubDiscovery(), fps: fps);
        hub.EnsureConnected();
        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "fps/current", Device = "fps", Label = "FPS" }],
        });
        Assert.True(fps.IsCapturing);

        hub.Disconnect();

        Assert.False(fps.IsCapturing);
    }

    [Fact]
    public void FpsProvider_demand_keeps_capture_on_while_any_source_wants_it()
    {
        // The coordination contract IFpsProvider.SetDemand must honor: capture runs
        // while any named source's demand is true, so the monitoring broadcaster
        // and the Tryx overlay never fight over one shared on/off flag.
        var fps = new FakeFpsProvider();

        fps.SetDemand("monitoring", false);
        fps.SetDemand("tryx-overlay", true);
        Assert.True(fps.IsCapturing);

        fps.SetDemand("tryx-overlay", false);
        Assert.False(fps.IsCapturing);
    }

    [Fact]
    public void SetPreset_writes_the_wallpaper_config_and_persists()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(
            discovery: new StubDiscovery(),
            transportFactory: _ => recording,
            configStore: store);
        hub.EnsureConnected();
        recording.Writes.Clear();

        var media = TryxRkProtocol.PresetMediaFile(3);
        var ok = hub.SetPreset(media);

        Assert.True(ok);
        Assert.Single(recording.Writes);
        Assert.Contains(media, Encoding.UTF8.GetString(recording.Writes[0]));
        Assert.Equal(media, store.Load().Tryx.CurrentMedia);
        Assert.False(store.Load().Tryx.CurrentMediaIsCustom);
    }

    [Fact]
    public async Task Deck_screen_toggle_turns_a_connected_panel_off_and_back_on()
    {
        var store = new InMemoryConfigStore();
        var (hub, panel) = ConnectedDeckHub("a.mp4");
        var port = new Nexus.Service.Mcp.DeviceSettings.TryxHubSettingsPort(hub, store, EnabledGate(store));
        var service = new Nexus.Service.Mcp.DeviceSettings.DeviceSettingsService(
            new[] { new Nexus.Service.Mcp.DeviceSettings.TryxPanoramaSettingsAdapter(port) }, null);
        var press = new Nexus.Service.Deck.DeckNexusAction { Op = "deviceSetting", DeviceId = "tryx", SettingId = "screen", Mode = "toggle" };

        Assert.Null(await Nexus.Service.Deck.DeckDeviceSetting.RunAsync(service, press, System.Threading.CancellationToken.None));
        Assert.False(hub.State.ScreenEnabled);
        panel.Writes.Clear();
        hub.SendHeartbeatTick();
        Assert.False(hub.State.ScreenEnabled);

        Assert.Null(await Nexus.Service.Deck.DeckDeviceSetting.RunAsync(service, press, System.Threading.CancellationToken.None));
        Assert.True(hub.State.ScreenEnabled);
    }

    [Fact]
    public async Task Deck_screen_toggle_reopens_a_panel_that_dropped_its_link_while_off()
    {
        // The panel re-enumerates on its own, and a write reopens it (EnsureConnected). The settings adapter has to do the
        // same: reading a snapshot of "connected" made the second press find no device and write nothing.
        var transports = new List<RecordingTransport>();
        var store = new InMemoryConfigStore();
        var hub = BuildHub(
            discovery: new StubDiscovery(),
            transportFactory: _ => { var t = new RecordingTransport(); transports.Add(t); return t; },
            configStore: store);
        hub.EnsureConnected();
        var port = new Nexus.Service.Mcp.DeviceSettings.TryxHubSettingsPort(hub, store, EnabledGate(store));
        var service = new Nexus.Service.Mcp.DeviceSettings.DeviceSettingsService(
            new[] { new Nexus.Service.Mcp.DeviceSettings.TryxPanoramaSettingsAdapter(port) }, null);
        var press = new Nexus.Service.Deck.DeckNexusAction { Op = "deviceSetting", DeviceId = "tryx", SettingId = "screen", Mode = "toggle" };

        Assert.Null(await Nexus.Service.Deck.DeckDeviceSetting.RunAsync(service, press, System.Threading.CancellationToken.None));
        Assert.False(hub.State.ScreenEnabled);

        transports[0].IsOpen = false;
        Assert.False(hub.IsConnected);

        Assert.Null(await Nexus.Service.Deck.DeckDeviceSetting.RunAsync(service, press, System.Threading.CancellationToken.None));
        Assert.True(hub.State.ScreenEnabled);
    }

    [Fact]
    public void Turning_the_screen_back_on_reselects_the_clip_that_was_showing()
    {
        // The screen-on config alone leaves the panel black: it drops its wallpaper while off.
        var (hub, panel) = ConnectedDeckHub("a.mp4", "b.mp4");
        hub.SelectCustomMedia("b.mp4");
        Assert.True(hub.SetEnabled(false));
        panel.Writes.Clear();

        Assert.True(hub.SetEnabled(true));

        Assert.Contains(panel.Writes, w => w.AsSpan().SequenceEqual(TryxRkProtocol.BuildPreset("b.mp4", true, hub.State.Brightness)));
        Assert.Equal("b.mp4", hub.State.CurrentMedia);
    }

    [Fact]
    public void Turning_the_screen_back_on_reselects_the_preset_that_was_showing()
    {
        var (hub, panel) = ConnectedDeckHub("a.mp4");
        hub.SetPreset(TryxRkProtocol.PresetMediaFile("default_02"));
        hub.SetEnabled(false);
        panel.Writes.Clear();

        hub.SetEnabled(true);

        Assert.Contains(panel.Writes, w => w.AsSpan().SequenceEqual(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile("default_02"), true, hub.State.Brightness)));
    }

    [Fact]
    public void Turning_the_screen_off_sends_only_the_config_and_with_nothing_selected_on_sends_only_the_config()
    {
        var (hub, panel) = ConnectedDeckHub("a.mp4");
        hub.SetEnabled(false);
        Assert.Single(panel.Writes);
        panel.Writes.Clear();
        hub.SetEnabled(true);
        Assert.Single(panel.Writes);
    }

    private static (TryxPanoramaHub Hub, RecordingTransport Panel) ConnectedDeckHub(params string[] clips)
    {
        var recording = new RecordingTransport
        {
            MediaListVersion = 1,
            AvailableCustomMediaFilenames = clips,
            AvailableMediaIds = new[] { "default_01", "default_02", "default_03" },
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        // A duration pull run on a worker holds the send gate, so ticks the tests drive would be skipped while it runs.
        hub.TestOnQueueDuration = _ => { };
        hub.EnsureConnected();
        recording.Writes.Clear();
        return (hub, recording);
    }

    [Fact]
    public void ApplyDeckSource_does_nothing_without_a_connected_panel()
    {
        var hub = BuildHub();
        Assert.False(hub.ApplyDeckSource("gallery", null));
        Assert.False(hub.ApplyDeckSource("presets", null));
    }

    [Fact]
    public void ApplyDeckSource_gallery_returns_to_the_last_clip_then_falls_back_to_the_first()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4", "b.mp4");
        Assert.True(hub.ApplyDeckSource("gallery", null));
        Assert.Equal("a.mp4", hub.State.CurrentMedia);

        hub.SelectCustomMedia("b.mp4");
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(2));
        Assert.True(hub.ApplyDeckSource("gallery", null));
        Assert.Equal("b.mp4", hub.State.CurrentMedia);
        Assert.True(hub.State.CurrentMediaIsCustom);

        Assert.True(hub.ApplyDeckSource("gallery", "a.mp4"));
        Assert.Equal("a.mp4", hub.State.CurrentMedia);
    }

    [Fact]
    public void ApplyDeckSource_presets_returns_to_the_last_preset_then_falls_back_to_the_first()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4");
        Assert.True(hub.ApplyDeckSource("presets", null));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_01"), hub.State.CurrentMedia);

        hub.SetPreset(TryxRkProtocol.PresetMediaFile("default_03"));
        hub.SelectCustomMedia("a.mp4");
        Assert.True(hub.ApplyDeckSource("presets", null));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_03"), hub.State.CurrentMedia);
        Assert.False(hub.State.CurrentMediaIsCustom);

        Assert.True(hub.ApplyDeckSource("presets", "default_02"));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_02"), hub.State.CurrentMedia);
    }

    [Fact]
    public void ApplyDeckSource_presets_with_an_unknown_id_falls_back_to_the_one_on_screen_then_the_first()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4");
        hub.SetPreset(TryxRkProtocol.PresetMediaFile("default_03"));
        Assert.True(hub.ApplyDeckSource("presets", "default_99"));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_03"), hub.State.CurrentMedia);

        hub.SelectCustomMedia("a.mp4");
        Assert.True(hub.ApplyDeckSource("presets", "../escape"));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_03"), hub.State.CurrentMedia);
    }

    [Fact]
    public void ApplyDeckSource_toggle_uses_the_picked_preset_for_its_presets_side_and_the_picked_clip_for_its_gallery_side()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4", "b.mp4");
        hub.SelectCustomMedia("a.mp4");
        Assert.True(hub.ApplyDeckSource("toggle", "default_03"));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_03"), hub.State.CurrentMedia);
        Assert.True(hub.ApplyDeckSource("toggle", "b.mp4"));
        Assert.Equal("b.mp4", hub.State.CurrentMedia);
    }

    [Fact]
    public void ApplyDeckSource_picks_the_exact_preset_id_the_presets_list_offers()
    {
        // The editor stores the id GET /tryx/presets returns; it must be the string the hub matches on.
        var (hub, _) = ConnectedDeckHub("a.mp4");
        foreach (var item in TryxRoutes.ResolveAvailablePresets(hub.AvailableMediaIds))
        {
            Assert.True(hub.ApplyDeckSource("presets", item.Id));
            Assert.Equal(TryxRkProtocol.PresetMediaFile(item.Id), hub.State.CurrentMedia);
        }
    }

    [Fact]
    public void Last_used_preset_and_clip_survive_a_restart_and_follow_every_path()
    {
        var store = new InMemoryConfigStore();
        var first = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"], AvailableMediaIds = new[] { "default_01", "default_02", "default_03" } };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => first, configStore: store);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile("default_03"));
        hub.SelectCustomMedia("b.mp4");
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_03"), store.Load().Tryx.LastPresetMedia);
        Assert.Equal("b.mp4", store.Load().Tryx.LastCustomMedia);

        var second = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"], AvailableMediaIds = new[] { "default_01", "default_02", "default_03" } };
        var restarted = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => second, configStore: store);
        restarted.EnsureConnected();
        Assert.True(restarted.ApplyDeckSource("toggle", null));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_03"), restarted.State.CurrentMedia);
        Assert.True(restarted.ApplyDeckSource("toggle", null));
        Assert.Equal("b.mp4", restarted.State.CurrentMedia);
    }

    [Fact]
    public void A_preset_saved_as_current_before_the_first_press_is_the_last_used_one()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => { s.Tryx.CurrentMedia = TryxRkProtocol.PresetMediaFile("default_02"); s.Tryx.CurrentMediaIsCustom = false; });
        var panel = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4"], AvailableMediaIds = new[] { "default_01", "default_02" } };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => panel, configStore: store);
        hub.EnsureConnected();
        hub.SelectCustomMedia("a.mp4");
        Assert.True(hub.ApplyDeckSource("presets", null));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_02"), hub.State.CurrentMedia);
    }

    private static Nexus.Service.Devices.DeviceControlGate EnabledGate(IConfigStore store)
    {
        var gate = new Nexus.Service.Devices.DeviceControlGate(store);
        gate.SetEnabled("tryx", true);
        return gate;
    }

    private static RecordingTransport PanelWithFiles(params string[] files) => new()
    {
        MediaListVersion = 1,
        AvailableCustomMediaFilenames = ["a.mp4"],
        AvailableMediaIds = new[] { "default_01", "default_02" },
        AvailableMediaFilenames = files,
    };

    [Fact]
    public void ApplyDeckSource_presets_can_name_a_cloud_theme_the_panel_holds_by_its_real_file_and_remembers_it()
    {
        var gif = "download_12.gif.h264_2240x1080";
        var panel = PanelWithFiles("default_01.mp4.h264_2240x1080", gif);
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => panel);
        hub.EnsureConnected();

        Assert.True(hub.ApplyDeckSource("presets", "download_12"));
        Assert.Equal(gif, hub.State.CurrentMedia);

        hub.SelectCustomMedia("a.mp4");
        Assert.True(hub.ApplyDeckSource("presets", null));
        Assert.Equal(gif, hub.State.CurrentMedia);

        Assert.True(hub.ApplyDeckSource("presets", "download_99"));
        Assert.Equal(gif, hub.State.CurrentMedia);
    }

    [Fact]
    public void A_cloud_theme_only_in_the_saved_record_is_not_pinned_once_the_panel_has_reported_its_files()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Tryx.InstalledCloudIds = [12]);
        var panel = PanelWithFiles("default_01.mp4.h264_2240x1080");
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => panel, configStore: store);
        hub.EnsureConnected();

        Assert.False(hub.IsCloudInstalled(12));
        Assert.True(hub.ApplyDeckSource("presets", "download_12"));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_01"), hub.State.CurrentMedia);
        Assert.NotEqual(TryxRkProtocol.PresetMediaFile("download_12"), store.Load().Tryx.LastPresetMedia);

        hub.SendHeartbeatTick();
        Assert.Empty(store.Load().Tryx.InstalledCloudIds);
    }

    [Fact]
    public void A_theme_installed_this_run_counts_as_present_until_a_file_report_names_it()
    {
        var panel = PanelWithFiles("default_01.mp4.h264_2240x1080");
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => panel);
        hub.EnsureConnected();
        hub.RecordInstalledThisRun(12, "download_12.gif.h264_2240x1080");

        Assert.True(hub.IsCloudInstalled(12));
        Assert.True(hub.ApplyDeckSource("presets", "download_12"));
        Assert.Equal("download_12.gif.h264_2240x1080", hub.State.CurrentMedia);

        panel.AvailableMediaFilenames = ["download_12.gif.h264_2240x1080"];
        Assert.True(hub.IsCloudInstalled(12));
        panel.AvailableMediaFilenames = [];
        panel.MediaListVersion = 2;
        Assert.False(hub.IsCloudInstalled(12));
    }

    [Fact]
    public void A_theme_installed_this_run_is_dropped_once_a_newer_report_lacks_it()
    {
        var panel = PanelWithFiles("default_01.mp4.h264_2240x1080");
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => panel);
        hub.EnsureConnected();
        hub.RecordInstalledThisRun(12, "download_12.mp4.h264_2240x1080");

        panel.MediaListVersion = 1;
        Assert.True(hub.IsCloudInstalled(12));

        panel.MediaListVersion = 2;
        Assert.False(hub.IsCloudInstalled(12));
        Assert.True(hub.ApplyDeckSource("presets", "download_12"));
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_01"), hub.State.CurrentMedia);
    }

    [Fact]
    public void After_a_reconnect_a_report_that_lacks_a_theme_installed_earlier_drops_it_and_the_wait_keeps_it()
    {
        var store = new InMemoryConfigStore();
        var first = PanelWithFiles("default_01.mp4.h264_2240x1080");
        first.MediaListVersion = 5;
        var second = new RecordingTransport { AvailableMediaIds = new[] { "default_01" } };
        var next = new Queue<RecordingTransport>([first, second]);
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => next.Dequeue(), configStore: store);
        hub.EnsureConnected();
        store.Update(s => s.Tryx.InstalledCloudIds = [12]);
        hub.RecordInstalledThisRun(12, "download_12.mp4.h264_2240x1080");
        Assert.True(hub.IsCloudInstalled(12));

        hub.Disconnect();
        hub.EnsureConnected();

        // Waiting on the new connection's first report: the saved record still holds the theme, and the prune leaves it.
        Assert.True(hub.IsCloudInstalled(12));
        hub.SendHeartbeatTick();
        Assert.Equal([12], store.Load().Tryx.InstalledCloudIds);

        second.AvailableMediaFilenames = ["default_01.mp4.h264_2240x1080"];
        second.MediaListVersion = 1;
        Assert.False(hub.IsCloudInstalled(12));
        hub.SendHeartbeatTick();
        Assert.Empty(store.Load().Tryx.InstalledCloudIds);
    }

    [Fact]
    public void Before_any_file_report_the_saved_record_names_the_theme_with_the_usual_file()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Tryx.InstalledCloudIds = [12]);
        var panel = new RecordingTransport { AvailableMediaIds = new[] { "default_01" } };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => panel, configStore: store);
        hub.EnsureConnected();

        Assert.True(hub.ApplyDeckSource("presets", "download_12"));
        Assert.Equal("download_12.mp4.h264_2240x1080", hub.State.CurrentMedia);
        hub.SendHeartbeatTick();
        Assert.Equal([12], store.Load().Tryx.InstalledCloudIds);
    }

    [Fact]
    public void Turning_the_screen_on_while_it_is_already_on_does_not_reselect_and_a_failed_select_is_reported()
    {
        var (hub, panel) = ConnectedDeckHub("a.mp4");
        hub.SelectCustomMedia("a.mp4");
        panel.Writes.Clear();
        Assert.True(hub.SetEnabled(true));
        Assert.Single(panel.Writes);

        hub.SetEnabled(false);
        panel.Writes.Clear();
        panel.RefuseAfterWrites = 1;
        Assert.True(hub.SetEnabled(true));
        Assert.True(hub.State.ScreenEnabled);
    }

    [Fact]
    public void Turning_the_screen_on_before_any_file_report_still_selects_the_custom_clip()
    {
        var panel = new RecordingTransport { AvailableMediaIds = new[] { "default_01" } };
        var store = new InMemoryConfigStore();
        store.Update(s => { s.Tryx.CurrentMedia = "a.mp4"; s.Tryx.CurrentMediaIsCustom = true; });
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => panel, configStore: store);
        hub.EnsureConnected();
        hub.SetEnabled(false);
        panel.Writes.Clear();

        Assert.True(hub.SetEnabled(true));

        Assert.Contains(panel.Writes, w => w.AsSpan().SequenceEqual(TryxRkProtocol.BuildPreset("a.mp4", true, hub.State.Brightness)));
    }

    [Fact]
    public void Turning_the_screen_on_does_not_select_a_clip_the_panel_no_longer_holds()
    {
        var (hub, panel) = ConnectedDeckHub("a.mp4");
        hub.SelectCustomMedia("a.mp4");
        hub.SetEnabled(false);
        panel.AvailableCustomMediaFilenames = Array.Empty<string>();
        panel.Writes.Clear();
        Assert.True(hub.SetEnabled(true));
        Assert.Single(panel.Writes);
    }

    [Fact]
    public async Task Listing_settings_never_reconnects_and_a_switched_off_panel_is_not_listed_during_a_drop()
    {
        var transports = new List<RecordingTransport>();
        var store = new InMemoryConfigStore();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => { var t = new RecordingTransport(); transports.Add(t); return t; }, configStore: store);
        hub.EnsureConnected();
        var gate = EnabledGate(store);
        var adapter = new Nexus.Service.Mcp.DeviceSettings.TryxPanoramaSettingsAdapter(
            new Nexus.Service.Mcp.DeviceSettings.TryxHubSettingsPort(hub, store, gate));

        transports[0].IsOpen = false;
        Assert.Single(adapter.Describe());
        Assert.Single(transports);

        gate.SetEnabled("tryx", false);
        Assert.Empty(adapter.Describe());
        await Task.CompletedTask;
    }

    [Fact]
    public void ApplyDeckSource_toggle_flips_between_gallery_and_presets()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4");
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(1));
        Assert.True(hub.ApplyDeckSource("toggle", null));
        Assert.True(hub.State.CurrentMediaIsCustom);
        Assert.True(hub.ApplyDeckSource("toggle", null));
        Assert.False(hub.State.CurrentMediaIsCustom);
    }

    [Fact]
    public void ApplyDeckSource_gallery_keeps_an_enabled_slideshow_running()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4", "b.mp4");
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });
        hub.ApplyDeckSource("gallery", "b.mp4");
        Assert.True(hub.Slideshow.Enabled);
    }

    [Fact]
    public void ApplyDeckSource_gallery_with_an_empty_library_is_a_no_op()
    {
        var (hub, panel) = ConnectedDeckHub();
        Assert.False(hub.ApplyDeckSource("gallery", null));
        Assert.Empty(panel.Writes);
    }

    [Fact]
    public void ReloadFromSettings_rereads_content_and_repushes_to_the_connected_panel()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(2));
        recording.Writes.Clear();

        var next = TryxRkProtocol.PresetMediaFile(4);
        store.Update(s =>
        {
            s.Tryx.CurrentMedia = next;
            s.Tryx.CurrentMediaIsCustom = false;
            s.Tryx.OverlayColor = "#00ff00";
        });
        hub.ReloadFromSettings();

        Assert.Equal(next, hub.State.CurrentMedia);
        Assert.Equal("#00ff00", hub.Overlay.Color);
        Assert.Contains(recording.Writes, w => Encoding.UTF8.GetString(w).Contains(next));
        Assert.Equal(2, recording.Writes.Count);
    }

    [Fact]
    public void Constructor_loads_slideshow_from_config_store()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.SlideshowEnabled = true;
            s.Tryx.SlideshowIntervalSec = 60;
            s.Tryx.SlideshowShuffle = true;
            s.Tryx.SlideshowFinishVideos = false;
        });

        var hub = BuildHub(configStore: store);

        Assert.True(hub.Slideshow.Enabled);
        Assert.Equal(60, hub.Slideshow.IntervalSec);
        Assert.True(hub.Slideshow.Shuffle);
        Assert.False(hub.Slideshow.FinishVideos);
    }

    [Fact]
    public void Slideshow_defaults_off_on_a_settings_file_that_predates_it()
    {
        var hub = BuildHub(configStore: new InMemoryConfigStore());

        Assert.False(hub.Slideshow.Enabled);
        Assert.Equal(TryxSlideshowConfig.DefaultIntervalSec, hub.Slideshow.IntervalSec);
        Assert.False(hub.Slideshow.Shuffle);
        Assert.True(hub.Slideshow.FinishVideos);
    }

    [Fact]
    public void SetSlideshow_persists_the_clamped_settings()
    {
        var store = new InMemoryConfigStore();
        var hub = BuildHub(configStore: store);

        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 1, Shuffle = true, FinishVideos = false });

        Assert.True(store.Load().Tryx.SlideshowEnabled);
        Assert.Equal(TryxSlideshowConfig.MinIntervalSec, store.Load().Tryx.SlideshowIntervalSec);
        Assert.True(store.Load().Tryx.SlideshowShuffle);
        Assert.False(store.Load().Tryx.SlideshowFinishVideos);
        Assert.Equal(TryxSlideshowConfig.MinIntervalSec, hub.Slideshow.IntervalSec);
    }

    [Fact]
    public void SendHeartbeatTick_starts_the_slideshow_on_the_first_custom_clip_when_enabled_over_a_preset()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(1));
        recording.Writes.Clear();

        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });
        hub.SendHeartbeatTick();

        Assert.Equal("a.mp4", hub.State.CurrentMedia);
        Assert.True(hub.State.CurrentMediaIsCustom);
        Assert.Equal("a.mp4", store.Load().Tryx.CurrentMedia);
        Assert.Contains(recording.Writes, w => w.AsSpan().SequenceEqual(TryxRkProtocol.BuildPreset("a.mp4", true, hub.State.Brightness)));
    }

    private static void TickFor(TryxPanoramaHub hub, ref long now, int seconds)
    {
        for (var s = 0; s < seconds; s++)
        {
            now += 1000;
            hub.SendHeartbeatTick();
        }
    }

    [Fact]
    public void A_preset_holds_the_slideshow_across_many_ticks_and_a_gallery_pick_resumes_it()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4", "b.mp4");
        long now = 1_000_000;
        hub.TestNowMs = () => now;
        hub.SelectCustomMedia("a.mp4");
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });

        hub.ApplyDeckSource("presets", "default_02");
        TickFor(hub, ref now, 120);
        Assert.Equal(TryxRkProtocol.PresetMediaFile("default_02"), hub.State.CurrentMedia);
        Assert.False(hub.State.CurrentMediaIsCustom);
        Assert.True(hub.Slideshow.Enabled);

        hub.ApplyDeckSource("gallery", null);
        Assert.Equal("a.mp4", hub.State.CurrentMedia);
        TickFor(hub, ref now, 11);
        Assert.Equal("b.mp4", hub.State.CurrentMedia);
    }

    [Fact]
    public void A_preset_picked_from_the_device_page_route_holds_the_slideshow_too()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4", "b.mp4");
        long now = 1_000_000;
        hub.TestNowMs = () => now;
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(3));
        TickFor(hub, ref now, 120);
        Assert.Equal(TryxRkProtocol.PresetMediaFile(3), hub.State.CurrentMedia);
    }

    [Fact]
    public void Turning_the_slideshow_on_over_a_preset_starts_the_cycle_and_a_later_preset_pick_holds_again()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4", "b.mp4");
        long now = 1_000_000;
        hub.TestNowMs = () => now;
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(1));
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });
        TickFor(hub, ref now, 3);
        Assert.Equal("a.mp4", hub.State.CurrentMedia);

        hub.SetPreset(TryxRkProtocol.PresetMediaFile(2));
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = false, IntervalSec = 10 });
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });
        TickFor(hub, ref now, 3);
        Assert.True(hub.State.CurrentMediaIsCustom);

        hub.SetPreset(TryxRkProtocol.PresetMediaFile(2));
        TickFor(hub, ref now, 60);
        Assert.False(hub.State.CurrentMediaIsCustom);
    }

    [Fact]
    public void Changing_the_interval_over_a_preset_does_not_count_as_turning_the_slideshow_on()
    {
        var (hub, _) = ConnectedDeckHub("a.mp4", "b.mp4");
        long now = 1_000_000;
        hub.TestNowMs = () => now;
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(1));
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 20 });
        TickFor(hub, ref now, 120);
        Assert.False(hub.State.CurrentMediaIsCustom);
    }

    [Fact]
    public void A_restart_on_a_preset_does_not_jump_to_the_gallery()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.CurrentMedia = TryxRkProtocol.PresetMediaFile(4);
            s.Tryx.CurrentMediaIsCustom = false;
            s.Tryx.SlideshowEnabled = true;
            s.Tryx.SlideshowIntervalSec = 10;
        });
        var recording = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        long now = 1_000_000;
        hub.TestNowMs = () => now;
        hub.EnsureConnected();
        TickFor(hub, ref now, 120);
        Assert.Equal(TryxRkProtocol.PresetMediaFile(4), hub.State.CurrentMedia);
        Assert.False(hub.State.CurrentMediaIsCustom);
    }

    [Fact]
    public void A_restart_on_a_clip_keeps_cycling()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.CurrentMedia = "a.mp4";
            s.Tryx.CurrentMediaIsCustom = true;
            s.Tryx.SlideshowEnabled = true;
            s.Tryx.SlideshowIntervalSec = 10;
        });
        var recording = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        long now = 1_000_000;
        hub.TestNowMs = () => now;
        // The connect queues a duration pull for the clip; run on a worker it holds the send gate the ticks need.
        string? durationQueued = null;
        hub.TestOnQueueDuration = name => durationQueued = name;
        hub.EnsureConnected();
        Assert.Equal("a.mp4", durationQueued);
        TickFor(hub, ref now, 30);
        Assert.Equal("b.mp4", hub.State.CurrentMedia);
    }

    [Fact]
    public void SendHeartbeatTick_holds_a_custom_clip_for_the_interval_before_advancing()
    {
        var recording = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SelectCustomMedia("a.mp4");
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 3600 });
        recording.Writes.Clear();

        hub.SendHeartbeatTick();

        Assert.Equal("a.mp4", hub.State.CurrentMedia);
        Assert.DoesNotContain(recording.Writes, w => w.AsSpan().SequenceEqual(TryxRkProtocol.BuildPreset("b.mp4", true, hub.State.Brightness)));
    }

    [Fact]
    public void SendHeartbeatTick_does_not_advance_the_slideshow_while_the_screen_is_off()
    {
        var recording = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(1));
        hub.SetEnabled(false);
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });
        recording.Writes.Clear();

        hub.SendHeartbeatTick();

        Assert.False(hub.State.ScreenEnabled);
        Assert.False(hub.State.CurrentMediaIsCustom);
        Assert.DoesNotContain(recording.Writes, w => Encoding.UTF8.GetString(w).Contains("a.mp4"));
    }

    [Fact]
    public async Task A_cloud_install_holds_the_installed_theme_for_a_full_interval()
    {
        var recording = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        // Nothing in the library is on screen, so enabling leaves the slideshow due at once.
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 3600 });

        var path = WriteTempFile(100);
        try
        {
            Assert.True(await hub.InstallEncryptedPresetAsync(path, "download_7", "key", CancellationToken.None));
            recording.Writes.Clear();

            hub.SendHeartbeatTick();

            Assert.Equal("download_7", hub.State.CurrentMedia);
            Assert.DoesNotContain(recording.Writes, w => Encoding.UTF8.GetString(w).Contains("a.mp4"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SendHeartbeatTick_leaves_the_panel_alone_while_the_slideshow_is_off()
    {
        var recording = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(1));
        recording.Writes.Clear();

        hub.SendHeartbeatTick();

        Assert.False(hub.State.CurrentMediaIsCustom);
        Assert.DoesNotContain(recording.Writes, w => Encoding.UTF8.GetString(w).Contains("a.mp4"));
    }

    [Fact]
    public void SetBrightness_persists_brightness()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(
            discovery: new StubDiscovery(),
            transportFactory: _ => recording,
            configStore: store);
        hub.EnsureConnected();

        hub.SetBrightness(55);

        Assert.Equal(55, store.Load().Tryx.Brightness);
    }

    [Fact]
    public void SetRotation_persists_and_resends_the_overlay_in_the_rotated_frame()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var sensors = new StubSensors { CpuSensors = [MakeSensor("Package", "Temperature", 0f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors, configStore: store);
        hub.EnsureConnected();
        hub.SetOverlay(new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "test/Package", Device = "cpu", Label = "CPU Temp", X = 0.25, Y = 0.5 }],
            Color = "#ffffff",
        });
        recording.Writes.Clear();

        hub.SetRotation(90);

        Assert.Equal(90, store.Load().Tryx.ScreenRotation);
        Assert.Equal(90, hub.State.Rotation);
        var expected = TryxRkProtocol.BuildOverlay(
            new[] { new TryxOverlayLine("CPU Temp", "0.0°C") }, new[] { (0.25, 0.5) },
            colorRgb: 0xFFFFFF, fontName: "roboto-regular", sizePercent: 100, align: "left", rotation: 90);
        Assert.Equal(expected, Assert.Single(recording.Writes));
    }

    [Fact]
    public void SetRotation_succeeds_and_persists_even_when_the_overlay_push_fails()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Tryx.OverlayItems = [new TryxOverlaySensorItemSettings { SensorId = "test/Package", Device = "cpu", Label = "CPU Temp", X = 0.25, Y = 0.5 }]);
        var recording = new RecordingTransport();
        var sensors = new StubSensors { CpuSensors = [MakeSensor("Package", "Temperature", 0f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors, configStore: store);
        hub.EnsureConnected();
        recording.FailWrites = true;
        recording.Writes.Clear();

        var ok = hub.SetRotation(180);

        Assert.Empty(recording.Writes);
        Assert.True(ok);
        Assert.Equal(180, store.Load().Tryx.ScreenRotation);
        Assert.Equal(180, hub.State.Rotation);
    }

    [Fact]
    public void EnsureConnected_sends_the_overlay_in_the_persisted_rotation()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.ScreenRotation = 270;
            s.Tryx.OverlayItems = [new TryxOverlaySensorItemSettings { SensorId = "test/Package", Device = "cpu", Label = "CPU Temp", X = 0.25, Y = 0.5 }];
        });
        var recording = new RecordingTransport();
        var sensors = new StubSensors { CpuSensors = [MakeSensor("Package", "Temperature", 0f)] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, sensors: sensors, configStore: store);

        hub.EnsureConnected();

        var expected = TryxRkProtocol.BuildOverlay(
            new[] { new TryxOverlayLine("CPU Temp", "0.0°C") }, new[] { (0.25, 0.5) },
            colorRgb: 0xFFFFFF, fontName: "roboto-regular", sizePercent: 100, align: "left", rotation: 270);
        Assert.Contains(recording.Writes, w => w.AsSpan().SequenceEqual(expected));
    }

    [Fact]
    public void Rotation_is_loaded_from_settings_and_normalized()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Tryx.ScreenRotation = 450);
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => new RecordingTransport(), configStore: store);

        Assert.Equal(90, hub.State.Rotation);
    }

    [Theory]
    [InlineData(0, "scale=2240:1080:flags=lanczos+accurate_rnd+full_chroma_inp:out_range=pc,format=yuv420p,fps=60")]
    [InlineData(90, "scale=1080:2240:flags=lanczos+accurate_rnd+full_chroma_inp:out_range=pc,transpose=1,format=yuv420p,fps=60")]
    [InlineData(180, "scale=2240:1080:flags=lanczos+accurate_rnd+full_chroma_inp:out_range=pc,hflip,vflip,format=yuv420p,fps=60")]
    [InlineData(270, "scale=1080:2240:flags=lanczos+accurate_rnd+full_chroma_inp:out_range=pc,transpose=2,format=yuv420p,fps=60")]
    public void BuildTranscodeFilter_turns_the_scaled_frame_after_the_crop(int rotation, string expectedScale)
    {
        Assert.Equal(expectedScale, TryxPanoramaHub.BuildTranscodeFilter(null, rotation));
        var cropped = TryxPanoramaHub.BuildTranscodeFilter(new TryxVideoCrop(0.1, 0.2, 0.5, 0.5), rotation);
        Assert.EndsWith("," + expectedScale, cropped);
        Assert.Contains("crop=in_w*0.5:in_h*0.5:in_w*0.1:in_h*0.2", cropped);
    }

    [Fact]
    public void SetBrightness_writes_rk_brightness_frame()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(
            discovery: new StubDiscovery(),
            transportFactory: _ => recording,
            configStore: store);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetBrightness(42);

        Assert.Equal(TryxRkProtocol.BuildConfig(true, 42), Assert.Single(recording.Writes));
    }

    [Fact]
    public void EnsureConnected_sends_persisted_brightness_as_rk_frame()
    {
        var store = new InMemoryConfigStore();
        // Empty overlay items keep ApplyInitialConfig's write to just the brightness
        // frame; the overlay-frame write on connect is covered separately below.
        store.Update(s => { s.Tryx.Brightness = 80; s.Tryx.OverlayItems = []; });

        var recording = new RecordingTransport();
        var hub = BuildHub(
            discovery: new StubDiscovery(),
            transportFactory: _ => recording,
            configStore: store);

        hub.EnsureConnected();

        // ApplyInitialConfig writes the brightness config, then requests device_info to learn
        // the panel serial (the media list is fetched from the heartbeat once the serial lands).
        Assert.Equal(2, recording.Writes.Count);
        Assert.Equal(TryxRkProtocol.BuildConfig(true, 80), recording.Writes[0]);
        Assert.Equal(TryxRkProtocol.BuildGetDeviceInfo(), recording.Writes[1]);
    }

    [Fact]
    public void TryxHandler_reports_the_firmware_version_of_the_connected_panel()
    {
        var recording = new RecordingTransport { PanelFirmwareVersion = "1.2.3" };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        var handler = new TryxHandler(hub);
        Assert.Equal("", handler.GetFirmwareVersion());

        hub.EnsureConnected();
        Assert.Equal("1.2.3", handler.GetFirmwareVersion());

        recording.IsOpen = false;
        Assert.Equal("", handler.GetFirmwareVersion());
    }

    [Fact]
    public void EnsureConnected_also_sends_the_overlay_frame_when_items_are_configured()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Tryx.OverlayItems = [new TryxOverlaySensorItemSettings { SensorId = "s1", Device = "cpu", Label = "CPU Temp" }]);

        var recording = new RecordingTransport();
        var hub = BuildHub(
            discovery: new StubDiscovery(),
            transportFactory: _ => recording,
            configStore: store);

        hub.EnsureConnected();

        // config + device_info request + overlay frame (the media-list fetch is sent later, from
        // the heartbeat, once the serial reply lands - not during this connect).
        Assert.Equal(3, recording.Writes.Count);
    }

    // ── Preset availability ──

    [Fact]
    public void AvailableMediaIds_reflects_the_connected_transport()
    {
        var recording = new RecordingTransport { AvailableMediaIds = new[] { "default_01", "default_02" } };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        var presets = TryxRoutes.ResolveAvailablePresets(hub.AvailableMediaIds);

        Assert.Equal(2, presets.Count);
        Assert.Equal("default_01", presets[0].Id);
        Assert.Equal("default_02", presets[1].Id);
    }

    [Fact]
    public void AvailableMediaIds_falls_back_to_the_first_six_before_the_panel_reports_any()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        var presets = TryxRoutes.ResolveAvailablePresets(hub.AvailableMediaIds);

        Assert.Equal(6, presets.Count);
    }

    [Fact]
    public void AvailableMediaIds_is_empty_when_disconnected()
    {
        var hub = BuildHub();

        Assert.Empty(hub.AvailableMediaIds);
    }

    // ── Task 2: tryx.status overlay ──

    [Fact]
    public void Overlay_getter_reflects_the_setter()
    {
        var hub = BuildHub();
        var ov = new TryxOverlayConfig
        {
            Items = [new TryxOverlaySensorItem { SensorId = "s1", Device = "cpu", Label = "CPU Temp" }],
            Color = "#aabbcc",
            Align = "center",
        };

        hub.SetOverlay(ov);

        Assert.Equal("#aabbcc", hub.Overlay.Color);
        Assert.Equal("center", hub.Overlay.Align);
        Assert.Single(hub.Overlay.Items);
        Assert.Equal("CPU Temp", hub.Overlay.Items[0].Label);
    }

    [Fact]
    public void Hub_overlay_reflects_persisted_settings()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.OverlayItems =
            [
                new TryxOverlaySensorItemSettings { SensorId = "s1", Device = "gpu", Label = "GPU Temp" },
                new TryxOverlaySensorItemSettings { SensorId = "s2", Device = "cpu", Label = "CPU Usage" },
            ];
            s.Tryx.OverlayColor = "#112233";
            s.Tryx.OverlayAlign = "right";
        });
        var hub = BuildHub(configStore: store);

        Assert.Equal("#112233", hub.Overlay.Color);
        Assert.Equal("right", hub.Overlay.Align);
        Assert.Equal(2, hub.Overlay.Items.Count);
        Assert.Equal("GPU Temp", hub.Overlay.Items[0].Label);
        Assert.Equal("CPU Usage", hub.Overlay.Items[1].Label);
    }

    // ── Task 3: Sensor mapping ──

    [Fact]
    public void BuildLiveSensorJson_uses_gpu_temp_fallback_when_no_core_sensor()
    {
        // GPU with a temperature sensor NOT named "Core" - should still be read.
        var gpuSensors = new List<HardwareSensor>
        {
            MakeSensor("GPU Package", "Temperature", 72f),
            MakeSensor("GPU Core", "Load", 55f),
        };
        var sensors = new StubSensors { GpuSensors = gpuSensors };
        var hub = BuildHub(sensors: sensors);

        var json = hub.BuildLiveSensorJsonForTest();
        var doc = JsonDocument.Parse(json);
        Assert.Equal(72, doc.RootElement.GetProperty("gpu").GetProperty("temperature").GetInt32());
    }

    [Fact]
    public void BuildLiveSensorJson_prefers_gpu_core_temp_over_fallback()
    {
        // When "GPU Core" exists it should be preferred over any other Temperature sensor.
        var gpuSensors = new List<HardwareSensor>
        {
            MakeSensor("GPU Package", "Temperature", 80f),
            MakeSensor("GPU Core", "Temperature", 65f),
        };
        var sensors = new StubSensors { GpuSensors = gpuSensors };
        var hub = BuildHub(sensors: sensors);

        var json = hub.BuildLiveSensorJsonForTest();
        var doc = JsonDocument.Parse(json);
        Assert.Equal(65, doc.RootElement.GetProperty("gpu").GetProperty("temperature").GetInt32());
    }

    [Fact]
    public void BuildLiveSensorJson_reads_amd_tctl_temp_when_there_is_no_package_sensor()
    {
        var cpuSensors = new List<HardwareSensor>
        {
            MakeSensor("Core (Tctl/Tdie)", "Temperature", 54f),
            MakeSensor("CCD1 (Tdie)", "Temperature", 49f),
        };
        var hub = BuildHub(sensors: new StubSensors { CpuSensors = cpuSensors });

        var doc = JsonDocument.Parse(hub.BuildLiveSensorJsonForTest());
        Assert.Equal(54, doc.RootElement.GetProperty("cpu").GetProperty("temperature").GetInt32());
    }

    [Fact]
    public void BuildLiveSensorJson_prefers_package_temp_when_present()
    {
        var cpuSensors = new List<HardwareSensor>
        {
            MakeSensor("Core #1", "Temperature", 40f),
            MakeSensor("CPU Package", "Temperature", 61f),
        };
        var hub = BuildHub(sensors: new StubSensors { CpuSensors = cpuSensors });

        var doc = JsonDocument.Parse(hub.BuildLiveSensorJsonForTest());
        Assert.Equal(61, doc.RootElement.GetProperty("cpu").GetProperty("temperature").GetInt32());
    }

    [Fact]
    public void BuildLiveSensorJson_uses_cpu_memory_clock_for_memory_speed()
    {
        // AMD-style: memory clock lives in CPU Clock sensors named "Memory".
        var cpuSensors = new List<HardwareSensor>
        {
            MakeSensor("Memory", "Clock", 3600f),
            MakeSensor("CPU Total", "Load", 30f),
        };
        var sensors = new StubSensors { CpuSensors = cpuSensors };
        var hub = BuildHub(sensors: sensors);

        var json = hub.BuildLiveSensorJsonForTest();
        var doc = JsonDocument.Parse(json);
        Assert.Equal(3600, doc.RootElement.GetProperty("memory").GetProperty("speed").GetInt32());
    }

    [Fact]
    public void BuildLiveSensorJson_uses_mobo_memory_clock_when_cpu_has_none()
    {
        var moboSensors = new List<HardwareSensor>
        {
            MakeSensor("Memory Clock", "Clock", 2400f),
        };
        var sensors = new StubSensors { MotherboardSensors = moboSensors };
        var hub = BuildHub(sensors: sensors);

        var json = hub.BuildLiveSensorJsonForTest();
        var doc = JsonDocument.Parse(json);
        Assert.Equal(2400, doc.RootElement.GetProperty("memory").GetProperty("speed").GetInt32());
    }

    [Fact]
    public void BuildLiveSensorJson_memory_speed_is_zero_when_no_clock_sensor()
    {
        var hub = BuildHub(sensors: new StubSensors());

        var json = hub.BuildLiveSensorJsonForTest();
        var doc = JsonDocument.Parse(json);
        Assert.Equal(0, doc.RootElement.GetProperty("memory").GetProperty("speed").GetInt32());
    }

    // ── Panel file list + thumbnails ──

    [Fact]
    public void ListCustomMedia_is_the_panel_list_once_it_has_answered()
    {
        var recording = new RecordingTransport
        {
            MediaListVersion = 1,
            AvailableCustomMediaFilenames = ["2026-07-05_08-46-40-161.mp4.h264_2240x1080", "download_44.mp4.h264_2240x1080"],
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        Assert.Equal(["2026-07-05_08-46-40-161.mp4.h264_2240x1080"], hub.ListCustomMedia());
    }

    [Fact]
    public void RefreshMediaList_picks_up_a_file_another_app_added_while_connected()
    {
        var recording = new RecordingTransport
        {
            PanelSerial = "BYZL24112900109364",
            MediaListVersion = 1,
            AvailableCustomMediaFilenames = ["a.mp4.h264_2240x1080"],
            NextFileList = ["a.mp4.h264_2240x1080", "2026-09-25_11-00-00-000.mp4.h264_2240x1080"],
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        hub.RefreshMediaList();

        Assert.Equal(["a.mp4.h264_2240x1080", "2026-09-25_11-00-00-000.mp4.h264_2240x1080"], hub.ListCustomMedia());
    }

    [Fact]
    public void PullMediaHead_reads_chunks_until_the_first_keyframe_is_complete()
    {
        byte[] es =
        [
            0, 0, 0, 1, 0x67, 0x4D, 0x40, 0x32, 0xAA,
            0, 0, 0, 1, 0x68, 0xEB, 0xCC,
            0, 0, 0, 1, 0x65, 0x88, .. new byte[40],  0x11,
            0, 0, 0, 1, 0x41, 0x9A, 0x44,
            .. new byte[200],
        ];
        var file = TryxRkProtocol.WrapMediaContainer(es, fps: 30, width: 2240, height: 1080, frameCount: 300, magic: 1);
        var recording = new RecordingTransport { PullChunkSize = 16 };
        recording.PanelFiles["clip.mp4.h264_2240x1080"] = file;
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        var head = hub.PullMediaHead("clip.mp4.h264_2240x1080", out _);

        Assert.NotNull(head);
        Assert.Equal(10, head.DurationSec);
        Assert.Equal(43, head.Keyframe.Slices[0].Length);
        Assert.True(recording.Pulls * 16 < file.Length, "stops pulling once the keyframe is complete");
    }

    [Fact]
    public void FillDuration_stores_the_duration_of_a_clip_the_panel_holds_without_a_sidecar()
    {
        byte[] es =
        [
            0, 0, 0, 1, 0x67, 0x4D, 0x40, 0x32, 0xAA,
            0, 0, 0, 1, 0x68, 0xEB, 0xCC,
            0, 0, 0, 1, 0x65, 0x88, .. new byte[40],  0x11,
            0, 0, 0, 1, 0x41, 0x9A, 0x44,
            .. new byte[200],
        ];
        var name = $"kanali-dur-{Guid.NewGuid():N}.mp4.h264_2240x1080";
        var recording = new RecordingTransport { PullChunkSize = 16 };
        recording.PanelFiles[name] = TryxRkProtocol.WrapMediaContainer(es, fps: 30, width: 2240, height: 1080, frameCount: 600, magic: 1);
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        try
        {
            Assert.Equal(0, TryxThumbnailCache.ReadDuration(name));

            hub.FillDuration(name, "dur|" + name);

            Assert.Equal(20, TryxThumbnailCache.ReadDuration(name));
        }
        finally
        {
            try { File.Delete(System.IO.Path.Combine(TryxThumbnailCache.CacheDir, name + ".dur")); } catch { }
        }
    }

    private static byte[] HeaderOnlyFile(int frames)
    {
        var full = TryxRkProtocol.WrapMediaContainer([0, 0, 0, 1, 0x67, 0x4D, 0x40, 0x32], fps: 30, width: 2240, height: 1080, frameCount: frames, magic: 1);
        var headerLen = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(full);
        return full[..(4 + headerLen)];
    }

    private (TryxPanoramaHub Hub, RecordingTransport Transport, string Name) HubWithClip(byte[] file)
    {
        var name = $"kanali-dur-{Guid.NewGuid():N}.mp4.h264_2240x1080";
        var recording = new RecordingTransport { PullChunkSize = 4096 };
        recording.PanelFiles[name] = file;
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        return (hub, recording, name);
    }

    private static void DeleteDur(string name)
    {
        try { File.Delete(System.IO.Path.Combine(TryxThumbnailCache.CacheDir, name + ".dur")); } catch { }
    }

    [Fact]
    public void FillDuration_reads_a_header_only_file_without_needing_a_keyframe()
    {
        var (hub, _, name) = HubWithClip(HeaderOnlyFile(frames: 450));
        try
        {
            hub.FillDuration(name, "dur|" + name);

            Assert.Equal(15, TryxThumbnailCache.ReadDuration(name));
        }
        finally { DeleteDur(name); }
    }

    private static byte[] BareAnnexB() => [0, 0, 0, 1, 0x67, 0x4D, 0x40, 0x32, 0, 0, 0, 1, 0x68, 0xEB, 0xCC, .. new byte[64]];

    [Fact]
    public void FillDuration_uses_the_probed_kanali_original_when_the_panel_head_has_no_duration()
    {
        var (hub, _, name) = HubWithClip(BareAnnexB());
        hub.KanaliOriginalPath = _ => "original.mp4";
        hub.ProbeOriginalDuration = _ => 12.5;
        try
        {
            hub.FillDuration(name, "dur|" + name);

            Assert.Equal(12.5, TryxThumbnailCache.ReadDuration(name));
        }
        finally { DeleteDur(name); }
    }

    [Fact]
    public void FillDuration_stays_zero_when_the_head_has_no_duration_and_no_original_exists()
    {
        var (hub, _, name) = HubWithClip(BareAnnexB());
        hub.KanaliOriginalPath = _ => null;
        hub.ProbeOriginalDuration = _ => throw new InvalidOperationException("must not probe");
        try
        {
            hub.FillDuration(name, "dur|" + name);

            Assert.Equal(0, TryxThumbnailCache.ReadDuration(name));
        }
        finally { DeleteDur(name); }
    }

    [Fact]
    public void FillDuration_skips_the_pull_when_a_duration_is_already_stored()
    {
        var (hub, transport, name) = HubWithClip(HeaderOnlyFile(frames: 450));
        try
        {
            TryxThumbnailCache.WriteDuration(name, 7);

            hub.FillDuration(name, "dur|" + name);

            Assert.Equal(0, transport.Pulls);
            Assert.Equal(7, TryxThumbnailCache.ReadDuration(name));
        }
        finally { DeleteDur(name); }
    }

    [Fact]
    public void TryEnqueueDuration_dedupes_a_clip_already_attempted()
    {
        var (hub, _, name) = HubWithClip(HeaderOnlyFile(frames: 450));

        Assert.True(hub.TryEnqueueDuration(name, out _));
        Assert.False(hub.TryEnqueueDuration(name, out _));
    }

    [Fact]
    public void FillDuration_link_failures_are_retried_until_the_cap_then_left()
    {
        var (hub, transport, name) = HubWithClip(HeaderOnlyFile(frames: 450));
        transport.TimeoutNextPulls = 100;
        Assert.True(hub.TryEnqueueDuration(name, out var key));

        hub.FillDuration(name, key);
        Assert.True(hub.TryEnqueueDuration(name, out key));
        hub.FillDuration(name, key);
        Assert.True(hub.TryEnqueueDuration(name, out key));
        hub.FillDuration(name, key);

        Assert.False(hub.TryEnqueueDuration(name, out _));
        Assert.Equal(0, TryxThumbnailCache.ReadDuration(name));
    }

    [Fact]
    public void TryEnqueueDuration_is_skipped_when_the_transport_cannot_pull_files()
    {
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => new RecordingTransport { SupportsFilePull = false });
        hub.EnsureConnected();

        Assert.False(hub.TryEnqueueDuration("clip.mp4.h264_2240x1080", out _));
    }

    [Fact]
    public void PullMediaHead_returns_null_when_the_panel_refuses_the_pull()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        Assert.Null(hub.PullMediaHead("missing.mp4.h264_2240x1080", out var transient));
        Assert.False(transient);
    }

    [Fact]
    public void PullMediaHead_retries_a_chunk_once_after_an_error_reply()
    {
        byte[] es = [0, 0, 0, 1, 0x67, 0x4D, 0x40, 0x32, 0, 0, 0, 1, 0x68, 0xEB, 0, 0, 0, 1, 0x65, 0x88, 0x11, 0, 0, 0, 1, 0x41, 0x9A];
        var recording = new RecordingTransport { FailNextPulls = 1 };
        recording.PanelFiles["clip.mp4.h264_2240x1080"] = es;
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        Assert.NotNull(hub.PullMediaHead("clip.mp4.h264_2240x1080", out _));
    }

    // ── Session-accurate used-bytes + capacity ──

    [Fact]
    public void MediaUsedBytes_syncs_from_the_transport_after_a_version_bump()
    {
        var recording = new RecordingTransport
        {
            MediaFileSizes = new Dictionary<string, long> { ["a.mp4"] = 100, ["b.mp4"] = 200 },
            MediaListVersion = 1,
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);

        hub.EnsureConnected();

        Assert.Equal(300, hub.MediaUsedBytes);
    }

    [Fact]
    public void MediaUsedBytes_does_not_resync_until_the_version_bumps_again()
    {
        var recording = new RecordingTransport
        {
            MediaFileSizes = new Dictionary<string, long> { ["a.mp4"] = 100 },
            MediaListVersion = 1,
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        Assert.Equal(100, hub.MediaUsedBytes);

        // A later mutation of the transport's map with no version bump (no fresh panel
        // push) must not be picked up - only RecordMediaDeleted/an upload changes the total.
        recording.MediaFileSizes = new Dictionary<string, long> { ["a.mp4"] = 100, ["b.mp4"] = 900 };

        Assert.Equal(100, hub.MediaUsedBytes);
    }

    [Fact]
    public async Task MediaUsedBytes_reflects_a_session_upload_before_the_panel_repushes()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        Assert.Equal(0, hub.MediaUsedBytes);

        var path = WriteTempFile(500);
        try
        {
            var ok = await hub.InstallEncryptedPresetAsync(path, "custom.mp4.h264_2240x1080", "key", CancellationToken.None);

            Assert.True(ok);
            Assert.Equal(500, hub.MediaUsedBytes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MediaUsedBytes_reflects_a_session_delete()
    {
        var recording = new RecordingTransport
        {
            MediaFileSizes = new Dictionary<string, long> { ["a.mp4"] = 1000 },
            MediaListVersion = 1,
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        Assert.Equal(1000, hub.MediaUsedBytes);

        hub.RecordMediaDeleted("a.mp4");

        Assert.Equal(0, hub.MediaUsedBytes);
    }

    [Fact]
    public async Task InstallEncryptedPresetAsync_rejects_a_transfer_that_would_exceed_capacity_with_padding()
    {
        var baseline = TryxPanoramaHub.MediaCapacityBytes - TryxPanoramaHub.MediaCapacityPaddingBytes - 100;
        var recording = new RecordingTransport
        {
            MediaFileSizes = new Dictionary<string, long> { ["bulk.mp4"] = baseline },
            MediaListVersion = 1,
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        var path = WriteTempFile(200);
        try
        {
            var ok = await hub.InstallEncryptedPresetAsync(path, "new.mp4.h264_2240x1080", "key", CancellationToken.None);

            Assert.False(ok);
            Assert.Equal(baseline, hub.MediaUsedBytes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task InstallEncryptedPresetAsync_accepts_a_transfer_that_fits_within_capacity_with_padding()
    {
        var baseline = TryxPanoramaHub.MediaCapacityBytes - TryxPanoramaHub.MediaCapacityPaddingBytes - 100;
        var recording = new RecordingTransport
        {
            MediaFileSizes = new Dictionary<string, long> { ["bulk.mp4"] = baseline },
            MediaListVersion = 1,
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        var path = WriteTempFile(50);
        try
        {
            var ok = await hub.InstallEncryptedPresetAsync(path, "new.mp4.h264_2240x1080", "key", CancellationToken.None);

            Assert.True(ok);
            Assert.Equal(baseline + 50, hub.MediaUsedBytes);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task InstallEncryptedPresetAsync_sends_a_tmp_file_then_runs_the_panels_decrypt_job()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        var path = WriteTempFile(100);
        try
        {
            Assert.True(await hub.InstallEncryptedPresetAsync(path, "download_86.mp4.h264_2240x1080", "S0VZ", CancellationToken.None));

            var commit = recording.Writes.FindIndex(w => TryxMediaList.HasLenField(w.AsSpan(8), 402) && Encoding.ASCII.GetString(w).EndsWith("tmp"));
            var start = recording.Writes.FindIndex(w => TryxMediaList.HasLenField(w.AsSpan(8), 404));
            var query = recording.Writes.FindIndex(w => TryxMediaList.HasLenField(w.AsSpan(8), 405));
            Assert.True(commit >= 0 && commit < start && start < query);
            Assert.Equal("download_86.mp4.h264_2240x1080", hub.State.CurrentMedia);
            Assert.False(hub.State.CurrentMediaIsCustom);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task InstallEncryptedPresetAsync_fails_when_the_panel_cannot_decrypt()
    {
        var recording = new RecordingTransport { DecryptResult = (0, 3) };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        var path = WriteTempFile(100);
        try
        {
            Assert.False(await hub.InstallEncryptedPresetAsync(path, "download_86.mp4.h264_2240x1080", "S0VZ", CancellationToken.None));
            Assert.NotEqual("download_86.mp4.h264_2240x1080", hub.State.CurrentMedia);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task InstallEncryptedPresetAsync_fails_when_the_panel_drops_mid_job()
    {
        var recording = new RecordingTransport { DropAfterDecryptStart = true };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        var path = WriteTempFile(100);
        try
        {
            Assert.False(await hub.InstallEncryptedPresetAsync(path, "download_86.mp4.h264_2240x1080", "S0VZ", CancellationToken.None));
            Assert.DoesNotContain(recording.Writes, w => TryxMediaList.HasLenField(w.AsSpan(8), 405));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ── Cooler (VRM fan) ──

    // cooler_status { fans_speed = 1450, pump_speed = 2800 } and cooler_config { fan_config { FixMode, 40 } }.
    private static readonly byte[] PanelCoolerStatus = Convert.FromHexString("08aa0b10f015");
    private static readonly byte[] PanelCoolerConfig = Convert.FromHexString("0a0408011828");
    private static readonly byte[] PanelFanConfig = Convert.FromHexString("08011828");

    private static (TryxPanoramaHub Hub, RecordingTransport Transport) BuildCoolerHub(
        int productId = TryxPanoramaProtocol.ProductIdPanoramaRk)
    {
        var transport = new RecordingTransport
        {
            PanelSerial = "BYZL1",
            CoolerConfigBody = PanelCoolerConfig,
            CoolerStatusBody = PanelCoolerStatus,
        };
        var hub = BuildHub(discovery: new StubDiscovery(productId: productId), transportFactory: _ => transport);
        hub.CoolerPollInterval = TimeSpan.Zero;
        Assert.True(hub.EnsureConnected());
        return (hub, transport);
    }

    private static int CountFrames(RecordingTransport transport, byte[] frame)
        => transport.Writes.Count(w => w.AsSpan().SequenceEqual(frame));

    [Fact]
    public void SendHeartbeatTick_reads_the_cooler_speeds_and_the_panels_own_fixed_power()
    {
        var (hub, _) = BuildCoolerHub();

        hub.SendHeartbeatTick();

        Assert.Equal(1450, hub.State.CoolerFanRpm);
        Assert.Equal(2800, hub.State.CoolerPumpRpm);
        Assert.Equal(40, hub.State.CoolerFanPower);
    }

    [Fact]
    public void SendHeartbeatTick_leaves_the_cooler_alone_on_a_model_without_the_fan()
    {
        var (hub, transport) = BuildCoolerHub(TryxPanoramaProtocol.ProductIdPanoramaRkSe);
        hub.SetCoolerFanTarget(55);

        hub.SendHeartbeatTick();

        Assert.Equal(0, CountFrames(transport, TryxRkProtocol.BuildGetCoolerStatus("BYZL1")));
        Assert.Equal(0, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(55)));
        Assert.Null(hub.State.CoolerFanRpm);
    }

    [Fact]
    public void SendHeartbeatTick_sends_no_cooler_frame_before_the_panel_serial_is_known()
    {
        var (hub, transport) = BuildCoolerHub();
        transport.PanelSerial = "";
        hub.SetCoolerFanTarget(55);

        hub.SendHeartbeatTick();

        Assert.Equal(0, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(55)));
        Assert.Equal(0, CountFrames(transport, TryxRkProtocol.BuildGetCoolerConfig("")));
    }

    [Fact]
    public void SendHeartbeatTick_reads_the_panels_cooler_config_before_the_first_write()
    {
        var (hub, transport) = BuildCoolerHub();
        hub.SetCoolerFanTarget(55);

        hub.SendHeartbeatTick();

        var configRead = transport.Writes.FindIndex(w => w.AsSpan().SequenceEqual(TryxRkProtocol.BuildGetCoolerConfig("BYZL1")));
        var write = transport.Writes.FindIndex(w => w.AsSpan().SequenceEqual(TryxRkProtocol.BuildCoolerFixedPower(55)));
        Assert.InRange(configRead, 0, write - 1);
    }

    [Fact]
    public void SendHeartbeatTick_sends_one_cooler_power_frame_per_change()
    {
        var (hub, transport) = BuildCoolerHub();

        hub.SetCoolerFanTarget(55);
        hub.SendHeartbeatTick();
        hub.SendHeartbeatTick();
        hub.SetCoolerFanTarget(70);
        hub.SendHeartbeatTick();

        Assert.Equal(1, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(55)));
        Assert.Equal(1, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(70)));
        Assert.Equal(70, hub.State.CoolerFanPower);
    }

    [Fact]
    public void SendHeartbeatTick_resends_the_cooler_target_after_a_reconnect_without_rereading_the_config()
    {
        var (hub, transport) = BuildCoolerHub();
        hub.SetCoolerFanTarget(55);
        hub.SendHeartbeatTick();

        hub.Disconnect();
        Assert.True(hub.EnsureConnected());
        hub.SendHeartbeatTick();

        Assert.Equal(2, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(55)));
        // A second read would capture the power Nexus set as the panel's own.
        Assert.Equal(1, CountFrames(transport, TryxRkProtocol.BuildGetCoolerConfig("BYZL1")));
    }

    [Fact]
    public void ReleaseCoolerFan_writes_back_the_config_the_panel_had_before()
    {
        var (hub, transport) = BuildCoolerHub();
        hub.SetCoolerFanTarget(90);
        hub.SendHeartbeatTick();

        hub.ReleaseCoolerFan();

        Assert.Equal(TryxRkProtocol.BuildCoolerConfig(PanelFanConfig), transport.Writes[^1]);
        Assert.Null(hub.CoolerFanTarget);
        Assert.Equal(40, hub.State.CoolerFanPower);
    }

    [Fact]
    public void ReleaseCoolerFan_sends_nothing_when_nexus_never_drove_the_fan()
    {
        var (hub, transport) = BuildCoolerHub();
        hub.SendHeartbeatTick();

        hub.ReleaseCoolerFan();
        hub.SendHeartbeatTick();

        Assert.Equal(0, CountFrames(transport, TryxRkProtocol.BuildCoolerConfig(PanelFanConfig)));
    }

    [Fact]
    public void Stop_hand_back_writes_back_the_panels_own_config_when_it_was_read()
    {
        var (hub, transport) = BuildCoolerHub();
        hub.SetCoolerFanTarget(90);
        hub.SendHeartbeatTick();

        hub.ReleaseCoolerFanForShutdown(TimeSpan.FromSeconds(1), Nexus.Service.Cooling.ShutdownHandBack.SafeFanDuty);

        Assert.Equal(TryxRkProtocol.BuildCoolerConfig(PanelFanConfig), transport.Writes[^1]);
    }

    [Fact]
    public void Stop_hand_back_writes_the_safe_power_when_the_panels_config_was_never_read()
    {
        var (hub, transport) = BuildCoolerHub();
        transport.CoolerConfigBody = null;
        hub.SetCoolerFanTarget(20);
        for (var i = 0; i < 4; i++) hub.SendHeartbeatTick();
        Assert.Equal(1, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(20)));

        hub.ReleaseCoolerFanForShutdown(TimeSpan.FromSeconds(1), Nexus.Service.Cooling.ShutdownHandBack.SafeFanDuty);

        Assert.Equal(TryxRkProtocol.BuildCoolerFixedPower(Nexus.Service.Cooling.ShutdownHandBack.SafeFanDuty), transport.Writes[^1]);
    }

    [Fact]
    public void Stop_hand_back_sends_nothing_when_nexus_never_drove_the_fan()
    {
        var (hub, transport) = BuildCoolerHub();
        hub.SendHeartbeatTick();
        var before = transport.Writes.Count;

        hub.ReleaseCoolerFanForShutdown(TimeSpan.FromSeconds(1), Nexus.Service.Cooling.ShutdownHandBack.SafeFanDuty);

        Assert.Equal(before, transport.Writes.Count);
    }

    [Fact]
    public void SendHeartbeatTick_retries_an_unanswered_cooler_config_read_before_the_first_write()
    {
        var (hub, transport) = BuildCoolerHub();
        transport.CoolerConfigBody = null;
        hub.SetCoolerFanTarget(55);

        hub.SendHeartbeatTick();
        Assert.Equal(0, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(55)));

        transport.CoolerConfigBody = PanelCoolerConfig;
        hub.SendHeartbeatTick();
        hub.ReleaseCoolerFan();

        Assert.Equal(2, CountFrames(transport, TryxRkProtocol.BuildGetCoolerConfig("BYZL1")));
        Assert.Equal(1, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(55)));
        Assert.Equal(TryxRkProtocol.BuildCoolerConfig(PanelFanConfig), transport.Writes[^1]);
    }

    [Fact]
    public void SendHeartbeatTick_drives_the_cooler_fan_without_a_config_after_unanswered_reads()
    {
        var (hub, transport) = BuildCoolerHub();
        transport.CoolerConfigBody = null;
        hub.SetCoolerFanTarget(55);

        for (var i = 0; i < 4; i++) hub.SendHeartbeatTick();

        Assert.Equal(3, CountFrames(transport, TryxRkProtocol.BuildGetCoolerConfig("BYZL1")));
        Assert.Equal(1, CountFrames(transport, TryxRkProtocol.BuildCoolerFixedPower(55)));
    }

    [Fact]
    public async Task ReleaseCoolerFan_waits_for_a_write_in_flight_instead_of_skipping_the_hand_back()
    {
        var (hub, transport) = BuildCoolerHub();
        hub.SetCoolerFanTarget(90);
        hub.SendHeartbeatTick();
        using var gate = new ManualResetEventSlim(false);
        transport.WriteGate = gate;

        // A brightness write holds the tx gate while the panel has not taken the frame yet.
        var busy = Task.Run(() => hub.SetBrightness(60));
        Assert.True(transport.WriteEntered.Wait(TimeSpan.FromSeconds(5)));
        var release = Task.Run(hub.ReleaseCoolerFan);
        await Task.Delay(200);
        Assert.False(release.IsCompleted);

        gate.Set();
        await Task.WhenAll(busy, release);

        Assert.Equal(1, CountFrames(transport, TryxRkProtocol.BuildCoolerConfig(PanelFanConfig)));
    }

    [Fact]
    public void SendHeartbeatTick_stops_cooler_polling_after_unanswered_status_requests()
    {
        var (hub, transport) = BuildCoolerHub();
        transport.CoolerStatusBody = null;

        for (var i = 0; i < 5; i++) hub.SendHeartbeatTick();

        Assert.Equal(3, CountFrames(transport, TryxRkProtocol.BuildGetCoolerStatus("BYZL1")));
        Assert.Null(hub.State.CoolerFanRpm);
    }

    [Fact]
    public void SendHeartbeatTick_keeps_the_previous_cooler_fan_reading_over_a_glitch()
    {
        var (hub, transport) = BuildCoolerHub();
        hub.SendHeartbeatTick();
        // fans_speed = 5064, above the 3700 rpm Kanali treats as a glitch.
        transport.CoolerStatusBody = Convert.FromHexString("08c82710f015");

        hub.SendHeartbeatTick();

        Assert.Equal(1450, hub.State.CoolerFanRpm);
    }

    [Fact]
    public void TryxCoolingProvider_lists_no_channels_until_the_panel_reports_speeds()
    {
        var (hub, _) = BuildCoolerHub();
        var provider = new Nexus.Service.Cooling.TryxCoolingProvider(hub);

        Assert.Empty(provider.GetFanChannels());
        hub.SendHeartbeatTick();

        // The pump runs off a motherboard header, so it is not a channel here; its tach goes
        // out as PumpRpm for the composite to label that header.
        var fan = Assert.Single(provider.GetFanChannels());
        Assert.Equal("tryx:fan", fan.Id);
        Assert.Equal(1450, fan.Rpm);
        Assert.Equal(40, fan.DutyPercent);
        Assert.Equal(Nexus.Service.Models.Cooling.FanModes.Auto, fan.Mode);
        Assert.False(fan.ReadOnly);
        Assert.True(fan.IsAio);
        Assert.Equal(2800, provider.PumpRpm);
    }

    [Fact]
    public void TryxCoolingProvider_reports_no_pump_rpm_on_a_model_without_the_fan()
    {
        var (hub, _) = BuildCoolerHub(TryxPanoramaProtocol.ProductIdPanoramaRkSe);
        var provider = new Nexus.Service.Cooling.TryxCoolingProvider(hub);

        hub.SendHeartbeatTick();

        Assert.Null(provider.PumpRpm);
        Assert.Empty(provider.GetFanChannels());
    }

    [Fact]
    public async Task HeartbeatWorker_hands_the_cooler_fan_back_before_it_disconnects_on_stop()
    {
        // The curve engine's shutdown release runs after this worker has stopped, so the
        // worker itself must write the panel's own config back while it is still connected.
        var (hub, transport) = BuildCoolerHub();
        hub.SetCoolerFanTarget(90);
        hub.SendHeartbeatTick();
        var worker = new TryxPanoramaHeartbeatWorker(hub, new Nexus.Service.Devices.DeviceControlGate(new InMemoryConfigStore()));

        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, CountFrames(transport, TryxRkProtocol.BuildCoolerConfig(PanelFanConfig)));
        Assert.False(hub.IsConnected);
        Assert.Null(hub.CoolerFanTarget);
    }

    [Fact]
    public void TryxCoolingProvider_drives_only_the_vrm_fan()
    {
        var (hub, _) = BuildCoolerHub();
        var provider = new Nexus.Service.Cooling.TryxCoolingProvider(hub);
        hub.SendHeartbeatTick();

        Assert.Equal(100, provider.SetFanSpeed("tryx:fan", 150));
        provider.DriveFanSpeed("tryx:pump", 50);

        var fan = Assert.Single(provider.GetFanChannels(), c => c.Id == "tryx:fan");
        Assert.Equal(Nexus.Service.Models.Cooling.FanModes.Manual, fan.Mode);
        Assert.Equal(100, fan.DutyPercent);
        Assert.Equal(100, hub.CoolerFanTarget);

        provider.ReleaseFan("tryx:fan");
        Assert.Null(hub.CoolerFanTarget);
    }

    [Fact]
    public void TryxCoolingProvider_owns_only_its_prefixed_ids()
    {
        Assert.True(Nexus.Service.Cooling.TryxCoolingProvider.IsTryxId("tryx:fan"));
        Assert.False(Nexus.Service.Cooling.TryxCoolingProvider.IsTryxId("tryx"));
        Assert.False(Nexus.Service.Cooling.TryxCoolingProvider.IsTryxId("tryx-kanali:fan"));
        Assert.False(Nexus.Service.Cooling.TryxCoolingProvider.IsTryxId(""));
    }

    private static string WriteTempFile(int lengthBytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"tryx-hub-test-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, new byte[lengthBytes]);
        return path;
    }

    // ---- Sleep when locked -------------------------------------------------

    private sealed class FadeTime
    {
        public long Now = 1_000_000;
    }

    private static (TryxPanoramaHub Hub, RecordingTransport Transport, Nexus.Service.Lighting.LcdLockState Lock, InMemoryConfigStore Store, FadeTime Time) LockRig(bool connect = true)
    {
        var store = new InMemoryConfigStore();
        store.Update(s => { s.Tryx.Brightness = 70; s.Tryx.OverlayItems = []; });
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        var time = new FadeTime();
        hub.FadeClock = () => time.Now;
        hub.FadeRunner.AutoRun = false;
        var state = new Nexus.Service.Lighting.LcdLockState();
        hub.BindLockSleep(state);
        if (connect)
        {
            hub.EnsureConnected();
            recording.Writes.Clear();
        }
        return (hub, recording, state, store, time);
    }

    private static void Step(TryxPanoramaHub hub, FadeTime time, int ms)
    {
        time.Now += ms;
        hub.StepFade();
    }

    // Samples the way the runner loop does, once per sample interval.
    private static void Run(TryxPanoramaHub hub, FadeTime time, int totalMs)
    {
        for (var elapsed = 0; elapsed <= totalMs; elapsed += 40)
        {
            hub.StepFade();
            time.Now += 40;
        }
    }

    // One entry per config frame: the brightness of an on frame, or -1 for the screen-off frame.
    private static List<int> ConfigFrames(RecordingTransport recording)
    {
        var frames = new List<int>();
        foreach (var write in recording.Writes)
        {
            if (write.AsSpan().SequenceEqual(TryxRkProtocol.BuildConfig(false, 70)))
            {
                frames.Add(-1);
                continue;
            }
            for (var level = 0; level <= 100; level++)
            {
                if (write.AsSpan().SequenceEqual(TryxRkProtocol.BuildConfig(true, level)))
                {
                    frames.Add(level);
                    break;
                }
            }
        }
        return frames;
    }

    [Fact]
    public void Lock_steps_the_brightness_down_and_sends_screen_off_at_the_end_of_the_ramp()
    {
        var (hub, recording, state, store, time) = LockRig();

        state.Set(true);
        Run(hub, time, 1700);

        var frames = ConfigFrames(recording);
        Assert.Equal(-1, frames[^1]);
        var steps = frames.Take(frames.Count - 1).ToList();
        Assert.InRange(steps.Count, 4, TryxPanoramaHub.FadeSteps + 1);
        Assert.Equal(steps.OrderByDescending(l => l), steps);
        Assert.Equal(0, steps.Count(l => l == -1));
        Assert.True(hub.State.ScreenEnabled);
        Assert.Equal(70, store.Load().Tryx.Brightness);
    }

    [Fact]
    public void Unlock_turns_the_screen_on_at_zero_then_steps_up_to_exactly_the_stored_brightness()
    {
        var (hub, recording, state, store, time) = LockRig();
        state.Set(true);
        Run(hub, time, 1700);
        recording.Writes.Clear();

        state.Set(false);
        Run(hub, time, 1100);

        var frames = ConfigFrames(recording);
        Assert.Equal(0, frames[0]);
        Assert.Equal(70, frames[^1]);
        Assert.Equal(frames.OrderBy(l => l), frames);
        Assert.DoesNotContain(-1, frames);
        Assert.Equal(70, store.Load().Tryx.Brightness);
        Assert.Equal(70, hub.State.Brightness);
    }

    [Fact]
    public void An_unlock_mid_fade_down_reverses_to_the_stored_brightness_not_the_step_it_caught()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Run(hub, time, 750);
        var caught = ConfigFrames(recording)[^1];
        Assert.InRange(caught, 1, 69);
        recording.Writes.Clear();

        state.Set(false);
        Run(hub, time, 1100);

        var frames = ConfigFrames(recording);
        Assert.Equal(70, frames[^1]);
        Assert.DoesNotContain(-1, frames);
    }

    [Fact]
    public void A_lock_mid_fade_up_reverses_down_and_the_next_unlock_still_returns_to_the_stored_brightness()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Run(hub, time, 1700);
        state.Set(false);
        Run(hub, time, 450);
        recording.Writes.Clear();

        state.Set(true);
        Run(hub, time, 1700);
        Assert.Equal(-1, ConfigFrames(recording)[^1]);
        recording.Writes.Clear();

        state.Set(false);
        Run(hub, time, 1100);
        Assert.Equal(70, ConfigFrames(recording)[^1]);
    }

    [Fact]
    public void A_stalled_sample_sends_one_frame_for_the_level_it_lands_on_and_never_a_backlog()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        hub.StepFade();
        recording.Writes.Clear();

        time.Now += 700;
        hub.StepFade();

        Assert.Single(recording.Writes);
    }

    [Fact]
    public void Lock_turns_the_screen_off_and_unlock_restores_it_at_the_stored_brightness()
    {
        var (hub, recording, state, store, time) = LockRig();

        state.Set(true);
        Step(hub, time, 5000);
        Assert.Equal(TryxRkProtocol.BuildConfig(false, 70), recording.Writes[^1]);
        Assert.True(hub.State.ScreenEnabled);
        Assert.Equal(70, store.Load().Tryx.Brightness);

        recording.Writes.Clear();
        state.Set(false);
        hub.StepFade();
        Step(hub, time, 5000);
        Assert.Equal(TryxRkProtocol.BuildConfig(true, 70), recording.Writes[^1]);
    }

    [Fact]
    public void A_screen_the_user_turned_off_is_not_woken_by_unlock()
    {
        var (hub, recording, state, _, time) = LockRig();
        Assert.True(hub.SetEnabled(false));
        recording.Writes.Clear();

        state.Set(true);
        Step(hub, time, 5000);
        state.Set(false);
        Step(hub, time, 5000);

        Assert.Empty(recording.Writes);
        Assert.False(hub.State.ScreenEnabled);
    }

    [Fact]
    public void The_setting_off_leaves_the_screen_alone()
    {
        var (_, recording, state, store, _) = LockRig();
        store.Update(s => s.Tryx.SleepWhenLocked = false);

        state.Set(true);

        Assert.Empty(recording.Writes);
    }

    [Fact]
    public void Unlock_wakes_even_when_the_setting_was_turned_off_mid_lock()
    {
        var (hub, recording, state, store, time) = LockRig();
        state.Set(true);
        Step(hub, time, 5000);
        store.Update(s => s.Tryx.SleepWhenLocked = false);
        recording.Writes.Clear();

        state.Set(false);
        hub.StepFade();
        Step(hub, time, 5000);

        Assert.Equal(TryxRkProtocol.BuildConfig(true, 70), recording.Writes[^1]);
    }

    [Fact]
    public void A_reconnect_while_locked_does_not_resend_the_remembered_enabled_state_and_drops_the_ramp()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        hub.Disconnect();
        recording.Writes.Clear();

        hub.EnsureConnected();
        Step(hub, time, 5000);

        Assert.Equal(TryxRkProtocol.BuildConfig(false, 70), recording.Writes[0]);
        Assert.DoesNotContain(recording.Writes, w => w.AsSpan().SequenceEqual(TryxRkProtocol.BuildConfig(true, 70)));
    }

    [Fact]
    public void A_panel_that_connects_while_locked_goes_dark_at_once_and_wakes_on_unlock()
    {
        var (hub, recording, state, _, time) = LockRig(connect: false);
        state.Set(true);

        hub.EnsureConnected();
        Assert.Equal(TryxRkProtocol.BuildConfig(false, 70), recording.Writes[0]);

        recording.Writes.Clear();
        state.Set(false);
        hub.StepFade();
        Assert.Equal(0, ConfigFrames(recording)[0]);
        Step(hub, time, 5000);
        Assert.Equal(TryxRkProtocol.BuildConfig(true, 70), recording.Writes[^1]);
    }

    [Fact]
    public void A_preset_chosen_while_locked_keeps_the_screen_off_on_the_wire_and_on_in_state()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Step(hub, time, 5000);
        recording.Writes.Clear();

        hub.SetPreset("default_01.mp4");

        Assert.All(recording.Writes, w => Assert.False(w.AsSpan().SequenceEqual(TryxRkProtocol.BuildPreset("default_01.mp4", true, 70))));
        Assert.True(hub.State.ScreenEnabled);
    }

    [Fact]
    public void An_unlock_that_runs_between_the_lock_decision_and_its_fade_leaves_the_screen_lit()
    {
        var (hub, recording, state, _, time) = LockRig();
        hub.TestHookAfterLockDecision = () =>
        {
            hub.TestHookAfterLockDecision = null;
            state.Set(false);
        };

        state.Set(true);
        Step(hub, time, 5000);

        Assert.False(hub.LockDimmed);
        Assert.DoesNotContain(-1, ConfigFrames(recording));
        Assert.Equal(70, ConfigFrames(recording)[^1]);
    }

    [Fact]
    public async System.Threading.Tasks.Task Reconnects_racing_lock_and_unlock_end_with_the_screen_on_the_wire()
    {
        var (hub, recording, state, _, time) = LockRig();
        using var barrier = new System.Threading.Barrier(2);
        var toggles = System.Threading.Tasks.Task.Run(() =>
        {
            barrier.SignalAndWait();
            for (var i = 0; i < 400; i++)
            {
                state.Set(true);
                state.Set(false);
            }
        });
        var reconnects = System.Threading.Tasks.Task.Run(() =>
        {
            barrier.SignalAndWait();
            for (var i = 0; i < 400; i++)
            {
                hub.Disconnect();
                hub.EnsureConnected();
            }
        });

        await System.Threading.Tasks.Task.WhenAll(toggles, reconnects).WaitAsync(TimeSpan.FromSeconds(60));
        Step(hub, time, 5000);
        hub.StepFade();
        Step(hub, time, 5000);

        Assert.False(state.IsLocked);
        Assert.False(hub.LockDimmed);
        var frames = ConfigFrames(recording);
        Assert.NotEmpty(frames);
        Assert.Equal(70, frames[^1]);
    }

    [Fact]
    public void A_screen_switched_off_during_the_unlock_ramp_is_not_relit_by_it()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Step(hub, time, 5000);
        state.Set(false);
        Run(hub, time, 450);

        Assert.True(hub.SetEnabled(false));
        recording.Writes.Clear();
        Run(hub, time, 1500);

        Assert.Empty(recording.Writes);
        Assert.False(hub.State.ScreenEnabled);
    }

    [Fact]
    public void A_step_that_lands_after_a_reconnect_does_not_leave_the_screen_lit_while_locked()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        hub.TestHookBeforeStepSend = () =>
        {
            hub.TestHookBeforeStepSend = null;
            // The reconnect settles the screen off, then the stale step goes out.
            hub.Disconnect();
            hub.EnsureConnected();
        };

        hub.StepFade();

        Assert.True(hub.LockDimmed);
        Assert.Equal(-1, ConfigFrames(recording)[^1]);
    }

    [Fact]
    public void Status_brightness_stays_the_users_setting_through_the_lock_fade_screen_off_and_a_reconnect()
    {
        var (hub, _, state, store, time) = LockRig();
        Assert.Equal(70, hub.State.Brightness);

        state.Set(true);
        Step(hub, time, 2500);
        Assert.Equal(70, hub.State.Brightness);
        Step(hub, time, 5000);
        Assert.True(hub.LockDimmed);
        Assert.Equal(70, hub.State.Brightness);

        state.Set(false);
        Step(hub, time, 2500);
        Assert.Equal(70, hub.State.Brightness);
        Step(hub, time, 5000);

        hub.SetEnabled(false);
        Assert.Equal(70, hub.State.Brightness);
        hub.Disconnect();
        hub.EnsureConnected();

        Assert.Equal(70, hub.State.Brightness);
        Assert.Equal(70, store.Load().Tryx.Brightness);
    }

    [Fact]
    public void The_slideshow_holds_still_through_the_unlock_ramp()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => { s.Tryx.Brightness = 70; s.Tryx.OverlayItems = []; });
        var recording = new RecordingTransport { MediaListVersion = 1, AvailableCustomMediaFilenames = ["a.mp4", "b.mp4"] };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        var time = new FadeTime();
        hub.FadeClock = () => time.Now;
        hub.FadeRunner.AutoRun = false;
        var state = new Nexus.Service.Lighting.LcdLockState();
        hub.BindLockSleep(state);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(1));
        hub.SetSlideshow(new TryxSlideshowConfig { Enabled = true, IntervalSec = 10 });
        state.Set(true);
        Step(hub, time, 5000);
        state.Set(false);
        recording.Writes.Clear();

        // The heartbeat lands inside the ramp; a due slideshow must not select a clip at full brightness.
        hub.SendHeartbeatTick();

        Assert.DoesNotContain(recording.Writes, w => w.AsSpan().SequenceEqual(TryxRkProtocol.BuildPreset("a.mp4", true, 70)));
        Assert.True(hub.FadeActive);
    }

    [Fact]
    public async System.Threading.Tasks.Task An_unlock_that_lands_inside_the_initial_config_decision_is_not_undone_by_it()
    {
        var (hub, _, state, _, _) = LockRig(connect: false);
        state.Set(true);
        System.Threading.Tasks.Task? unlock = null;
        using var entered = new ManualResetEventSlim();
        using var cleared = new ManualResetEventSlim();
        hub.TestHookUnlockHandlerEntered = entered.Set;
        hub.TestHookUnlockHandlerCleared = cleared.Set;
        hub.TestHookInInitialConfigDecision = () =>
        {
            hub.TestHookInInitialConfigDecision = null;
            // The unlock arrives between the decision and the flag it sets. Once its handler has
            // started it either finishes (no gate: it clears the flag before this returns) or waits
            // behind the gate (it clears the flag after).
            unlock = System.Threading.Tasks.Task.Run(() => state.Set(false));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            cleared.Wait(TimeSpan.FromMilliseconds(500));
        };

        hub.EnsureConnected();
        await unlock!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(hub.LockDimmed);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_heartbeat_running_beside_the_done_branch_never_deadlocks_on_the_fade_gate()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Step(hub, time, 5000);
        // The unlock ramp is due to land; the heartbeat only asks the fade gate while the screen is lit.
        state.Set(false);
        time.Now += 5000;
        // A reconnect cancels the ramp while its last frame is being decided.
        hub.TestHookBeforeStepSend = () =>
        {
            hub.TestHookBeforeStepSend = null;
            hub.Disconnect();
            hub.EnsureConnected();
        };
        System.Threading.Tasks.Task? heartbeat = null;
        hub.TestHookInFadeDoneGate = () =>
        {
            hub.TestHookInFadeDoneGate = null;
            var baseline = recording.Writes.Count;
            // The heartbeat takes the send gate, writes, then asks the fade gate whether a ramp is
            // in flight: it must be able to, so the done branch cannot be sending under that gate.
            heartbeat = System.Threading.Tasks.Task.Run(() => hub.SendHeartbeatTick());
            var until = Environment.TickCount64 + 10_000;
            while (Environment.TickCount64 < until)
            {
                int count;
                try { count = recording.Writes.Count; }
                catch (InvalidOperationException) { continue; }
                if (count > baseline) { break; }
                Thread.SpinWait(100);
            }
        };

        var step = System.Threading.Tasks.Task.Run(() => hub.StepFade());
        var both = System.Threading.Tasks.Task.WhenAll(step, heartbeat ?? System.Threading.Tasks.Task.CompletedTask);
        // The heartbeat task exists only once the hook has run, so wait for the step first.
        var finished = await System.Threading.Tasks.Task.WhenAny(step, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(20))) == step;
        if (finished && heartbeat is not null)
        {
            finished = await System.Threading.Tasks.Task.WhenAny(heartbeat, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(20))) == heartbeat;
        }

        Assert.True(finished, "the done branch and the heartbeat deadlocked on the fade and send gates");
    }

    [Fact]
    public void A_reversal_while_a_step_is_in_flight_does_not_resend_the_state_it_replaced()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Run(hub, time, 750);
        recording.Writes.Clear();
        hub.TestHookBeforeStepSend = () =>
        {
            hub.TestHookBeforeStepSend = null;
            // The unlock reverses the ramp while a down step is about to go out.
            state.Set(false);
        };
        time.Now += 40;

        hub.StepFade();

        // The full user level would be the flash a stale resend of the old state causes.
        Assert.DoesNotContain(70, ConfigFrames(recording));
    }

    [Fact]
    public void A_failed_step_settles_the_screen_instead_of_leaving_it_on_a_half_step()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Run(hub, time, 750);
        Assert.InRange(ConfigFrames(recording)[^1], 1, 69);

        hub.FaultFade();

        Assert.False(hub.FadeActive);
        Assert.Equal(-1, ConfigFrames(recording)[^1]);
    }

    [Fact]
    public async System.Threading.Tasks.Task A_screen_switched_off_while_a_resend_is_built_is_not_relit_by_it()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Step(hub, time, 5000);
        state.Set(false);
        Run(hub, time, 450);
        System.Threading.Tasks.Task<bool>? off = null;
        hub.TestHookInResend = () =>
        {
            hub.TestHookInResend = null;
            // The user turns the screen off after the resend frame was built from the lit state. With
            // the send gate it waits behind the resend and its OFF is the last word; without, it
            // completes here and the stale ON then lands on top of it.
            off = System.Threading.Tasks.Task.Run(() => hub.SetEnabled(false));
            off.Wait(500);
        };
        recording.Writes.Clear();

        hub.FaultFade();
        Assert.True(await off!.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.False(hub.State.ScreenEnabled);
        Assert.Equal(-1, ConfigFrames(recording)[^1]);
    }

    [Fact]
    public void A_faulted_fade_down_still_fades_the_unlock_in_instead_of_popping_on()
    {
        var (hub, recording, state, _, time) = LockRig();
        state.Set(true);
        Run(hub, time, 750);
        hub.FaultFade();
        Assert.Equal(-1, ConfigFrames(recording)[^1]);
        recording.Writes.Clear();

        state.Set(false);
        Run(hub, time, 1100);

        var frames = ConfigFrames(recording);
        Assert.Equal(0, frames[0]);
        Assert.True(frames.Count >= 4, "a ramp, not a single frame: " + string.Join(",", frames));
        Assert.Equal(70, frames[^1]);
    }

    // ── Screen Splitting ──

    private const string SplitLeftClip = "2026-12-01_12-22-19-873.gif.h264_1120x1080";
    private const string SplitRightClip = "2026-12-01_12-39-40-355.png.h264_1120x1080";

    private static readonly TryxSplitAreaOverlay NoSplitOverlay = TryxSplitAreaOverlay.Empty;

    // An area overlay with one live item per given sensor id, stacked down the left.
    private static TryxSplitAreaSettings SplitArea(params string[] sensorIds) => new()
    {
        Overlay = new TryxSplitOverlaySettings
        {
            Items = sensorIds.Select((id, i) => new TryxOverlaySensorItemSettings
            {
                Device = "cpu", SensorId = id, Label = id, X = 0.1, Y = 0.1 + 0.2 * i,
            }).ToList(),
        },
    };

    [Fact]
    public void Split_choices_made_off_split_are_stored_and_nothing_is_sent()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        hub.EnsureConnected();
        recording.Writes.Clear();

        Assert.True(hub.SetSplitMedia(1, SplitLeftClip));
        Assert.True(hub.SetSplitMedia(2, SplitRightClip));

        Assert.Empty(recording.Writes);
        Assert.Equal(SplitLeftClip, store.Load().Tryx.Split.LeftMedia);
        Assert.Equal(SplitRightClip, store.Load().Tryx.Split.RightMedia);
        Assert.False(store.Load().Tryx.Split.Enabled);
    }

    [Fact]
    public void Switching_to_split_sends_the_select_and_the_overlay_together()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetSplitMedia(1, SplitLeftClip);
        hub.SetSplitMedia(2, SplitRightClip);
        recording.Writes.Clear();

        Assert.True(hub.SetSplitEnabled(true));

        Assert.Equal(2, recording.Writes.Count);
        // No full-screen clip chosen yet: the first built-in wallpaper stands in for f3.
        Assert.Equal(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(1), true, SplitLeftClip, SplitRightClip, true, hub.State.Brightness),
            recording.Writes[0]);
        Assert.Equal(TryxRkProtocol.BuildSplitOverlay(NoSplitOverlay, NoSplitOverlay), recording.Writes[1]);
    }

    [Fact]
    public void Leaving_split_drops_the_flag_keeps_the_areas_and_resends_the_full_screen_overlay()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(2));
        hub.SetSplitMedia(1, SplitLeftClip);
        hub.SetSplitMedia(2, SplitRightClip);
        hub.SetSplitEnabled(true);
        recording.Writes.Clear();

        Assert.True(hub.SetSplitEnabled(false));

        Assert.Equal(2, recording.Writes.Count);
        Assert.Equal(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(2), false, SplitLeftClip, SplitRightClip, true, hub.State.Brightness),
            recording.Writes[0]);
        Assert.Equal(Convert.FromHexString("54525958050000000a00ca0c00"), recording.Writes[1]);
    }

    private static byte[] SplitBadgeWrite(StubSensors sensors, string badgeSize = "normal")
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(sensors: sensors, discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetSplitMedia(1, SplitLeftClip);
        hub.SetSplitMedia(2, SplitRightClip);
        hub.SetSplitOverlay(1, new TryxSplitAreaSettings { GpuBadge = true, BadgeSize = badgeSize });
        recording.Writes.Clear();
        Assert.True(hub.SetSplitEnabled(true));
        return recording.Writes[1];
    }

    [Fact]
    public void Split_gpu_badge_names_the_discrete_card_when_the_igpu_is_listed_first()
    {
        var sensors = new StubSensors
        {
            GpuList =
            [
                new GpuReadout { Name = "AMD Radeon(TM) Graphics", Integrated = true },
                new GpuReadout { Name = "NVIDIA GeForce RTX 4080", Integrated = false },
            ],
        };

        var left = NoSplitOverlay with { GpuBadge = "NVIDIA GeForce RTX 4080" };
        Assert.Equal(TryxRkProtocol.BuildSplitOverlay(left, NoSplitOverlay), SplitBadgeWrite(sensors));
    }

    [Fact]
    public void Split_gpu_badge_never_falls_back_to_the_igpu_name_when_the_discrete_card_has_no_name()
    {
        var sensors = new StubSensors
        {
            GpuList =
            [
                new GpuReadout { Name = "AMD Radeon(TM) Graphics", Integrated = true },
                new GpuReadout { Name = "", Integrated = false },
            ],
        };

        var left = NoSplitOverlay with { GpuBadge = "" };
        Assert.Equal(TryxRkProtocol.BuildSplitOverlay(left, NoSplitOverlay), SplitBadgeWrite(sensors));
    }

    [Fact]
    public void Swap_exchanges_the_clips_and_leaves_each_areas_overlay_in_place()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        hub.EnsureConnected();
        hub.SetSplitMedia(1, SplitLeftClip);
        hub.SetSplitMedia(2, SplitRightClip);
        hub.SetSplitOverlay(1, SplitArea("cpu-temp"));
        hub.SetSplitEnabled(true);
        recording.Writes.Clear();

        Assert.True(hub.SwapSplitMedia());

        var saved = store.Load().Tryx.Split;
        Assert.Equal(SplitRightClip, saved.LeftMedia);
        Assert.Equal(SplitLeftClip, saved.RightMedia);
        Assert.Equal(["cpu-temp"], saved.Left.Overlay.Items.Select(i => i.SensorId));
        Assert.Empty(saved.Right.Overlay.Items);
        Assert.Equal(2, recording.Writes.Count);
    }

    [Fact]
    public void Split_overlay_is_cleaned_like_the_full_screen_one_and_capped_at_four_items()
    {
        var store = new InMemoryConfigStore();
        var hub = BuildHub(configStore: store);
        var area = SplitArea("a", "b", "c", "d", "e");
        area.Overlay.Items.Add(new TryxOverlaySensorItemSettings { SensorId = " " });
        area.Overlay.Items[0].X = 4.0;
        area.Overlay.Items[0].Y = -1.0;
        area.Overlay.Align = "sideways";
        area.Overlay.Font = "comic";
        area.Overlay.Size = 900;
        area.Overlay.Color = "";
        area.CpuBadge = true;

        hub.SetSplitOverlay(2, area);

        var right = store.Load().Tryx.Split.Right;
        Assert.Equal(["a", "b", "c", "d"], right.Overlay.Items.Select(i => i.SensorId));
        Assert.Equal(1.0, right.Overlay.Items[0].X);
        Assert.Equal(0.0, right.Overlay.Items[0].Y);
        Assert.Equal("left", right.Overlay.Align);
        Assert.Equal("roboto-regular", right.Overlay.Font);
        Assert.Equal(150, right.Overlay.Size);
        Assert.Equal("#ffffff", right.Overlay.Color);
        Assert.True(right.CpuBadge);
    }

    [Fact]
    public void Split_area_items_read_live_sensors_and_draw_in_their_own_half_with_the_chosen_color()
    {
        var sensors = new StubSensors { CpuSensors = [MakeSensor("Package", "Temperature", 61f), MakeSensor("Core", "Load", 23f)] };
        var recording = new RecordingTransport();
        var hub = BuildHub(sensors: sensors, discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetSplitMedia(1, SplitLeftClip);
        hub.SetSplitMedia(2, SplitRightClip);
        var left = SplitArea("test/Package");
        left.Overlay.Color = "#336699";
        var right = SplitArea("test/Core");
        right.Overlay.Items[0].X = 0.2;
        hub.SetSplitOverlay(1, left);
        hub.SetSplitOverlay(2, right);
        recording.Writes.Clear();

        Assert.True(hub.SetSplitEnabled(true));

        var frame = recording.Writes[1];
        Assert.True(frame.AsSpan().IndexOf("61"u8) >= 0);
        Assert.True(frame.AsSpan().IndexOf("23"u8) >= 0);
        // The color 0x336699 as the f10 varint.
        Assert.True(frame.AsSpan().IndexOf(new byte[] { 0x50, 0x99, 0xCD, 0xCD, 0x01 }) >= 0);
    }

    [Fact]
    public void An_fps_item_in_an_active_split_area_asks_for_fps_capture()
    {
        var fps = new FakeFpsProvider();
        var recording = new RecordingTransport();
        var hub = BuildHub(fps: fps, discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetSplitMedia(1, SplitLeftClip);
        hub.SetSplitMedia(2, SplitRightClip);
        var area = SplitArea("fps/current");
        area.Overlay.Items[0].Device = "fps";
        hub.SetSplitOverlay(2, area);
        Assert.False(fps.IsCapturing);

        hub.SetSplitEnabled(true);
        Assert.True(fps.IsCapturing);

        hub.SetSplitEnabled(false);
        Assert.False(fps.IsCapturing);
    }

    [Fact]
    public void A_reconnect_with_split_active_resends_the_split_select_even_with_a_custom_full_screen_clip()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.State.CurrentMedia = "custom.mp4.h264_2240x1080";
        rig.Hub.State.CurrentMediaIsCustom = true;
        rig.Hub.Disconnect();
        rig.Recording.Writes.Clear();

        rig.Hub.EnsureConnected();

        var expected = TryxRkProtocol.BuildPreset("custom.mp4.h264_2240x1080", true, SplitClipA, SplitClipB, true, rig.Hub.State.Brightness);
        Assert.Contains(rig.Recording.Writes, w => w.AsSpan().SequenceEqual(expected));
    }

    [Fact]
    public void A_play_mode_the_panel_took_is_kept_when_only_the_overlay_resend_fails()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        hub.EnsureConnected();
        recording.RefuseAfterWrites = recording.Writes.Count + 1;

        Assert.True(hub.SetPlayMode("loop"));

        Assert.Equal("loop", hub.PlayMode);
        Assert.Equal("loop", store.Load().Tryx.PlayMode);
    }

    [Fact]
    public void A_split_area_whose_section_holds_only_the_other_areas_clip_stays_put()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipA);
        rig.Hub.AssignUploadedSplitClip(2, SplitClipB);
        rig.Hub.AssignUploadedSplitClip(2, SplitClipC);
        rig.Hub.SetSplitMedia(1, SplitClipB);
        rig.Hub.SetSplitMedia(2, SplitClipA);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Recording.Writes.Clear();

        rig.TickAt(5000);

        // The left section is only A, which the right area shows, so there is nothing to move to.
        Assert.Equal(SplitClipB, rig.Hub.Split.LeftMedia);
        Assert.Equal(0, rig.PresetWrites(SplitClipA, SplitClipA));
    }

    [Fact]
    public void Stored_large_badge_size_reaches_the_written_split_overlay_frame()
    {
        var sensors = new StubSensors
        {
            GpuList = [new GpuReadout { Name = "NVIDIA GeForce RTX 4080", Integrated = false }],
        };

        var frame = SplitBadgeWrite(sensors, "large");

        var left = NoSplitOverlay with { GpuBadge = "NVIDIA GeForce RTX 4080", LargeBadge = true };
        Assert.Equal(TryxRkProtocol.BuildSplitOverlay(left, NoSplitOverlay), frame);
        Assert.True(frame.AsSpan().IndexOf(new byte[] { 0x48, 45 }) >= 0);
        Assert.True(frame.AsSpan().IndexOf(new byte[] { 0x20, 30 }) >= 0);
        Assert.NotEqual(SplitBadgeWrite(sensors), frame);
    }

    // ── Split slideshow ──

    private const string SplitClipA = "2026-12-01_10-00-00-001.gif.h264_1120x1080";
    private const string SplitClipB = "2026-12-01_10-00-00-002.gif.h264_1120x1080";
    private const string SplitClipC = "2026-12-01_10-00-00-003.gif.h264_1120x1080";

    private sealed class SplitShowRig
    {
        public RecordingTransport Recording { get; } = new()
        {
            MediaListVersion = 1,
            AvailableCustomMediaFilenames = [SplitClipA, SplitClipB, SplitClipC],
        };
        public InMemoryConfigStore Store { get; } = new();
        public long Now { get; set; } = 1000;
        public TryxPanoramaHub Hub { get; }
        public Nexus.Service.Lighting.LcdLockState Lock { get; } = new();
        // Duration reads are recorded instead of run, so no test touches the thumbnail cache or its worker.
        public List<string> Queued { get; } = new();

        public SplitShowRig(string left, string right)
        {
            Hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => Recording, configStore: Store);
            Hub.TestNowMs = () => Now;
            Hub.TestOnQueueDuration = Queued.Add;
            Hub.FadeClock = () => Now;
            Hub.FadeRunner.AutoRun = false;
            Hub.BindLockSleep(Lock);
            Hub.EnsureConnected();
            Hub.SetSplitMedia(1, left);
            Hub.SetSplitMedia(2, right);
            Hub.SetSplitEnabled(true);
        }

        public byte[] Preset(string left, string right)
            => TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(1), true, left, right, true, Hub.State.Brightness);

        public int PresetWrites(string left, string right)
        {
            var frame = Preset(left, right);
            return Recording.Writes.Count(w => w.AsSpan().SequenceEqual(frame));
        }

        public void TickAt(long deltaMs)
        {
            Now += deltaMs;
            Hub.SendHeartbeatTick();
        }
    }

    private static TryxSlideshowConfig Show(bool shuffle = false) => new() { Enabled = true, IntervalSec = 5, Shuffle = shuffle, FinishVideos = false };

    [Fact]
    public void Split_slideshow_steps_one_area_through_the_gallery_on_its_interval()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Recording.Writes.Clear();

        rig.TickAt(4000);
        Assert.Equal(0, rig.PresetWrites(SplitClipB, SplitClipC));

        rig.TickAt(1000);
        Assert.Equal(1, rig.PresetWrites(SplitClipB, SplitClipC));
        Assert.Equal(SplitClipB, rig.Store.Load().Tryx.Split.LeftMedia);
        Assert.Equal(SplitClipC, rig.Store.Load().Tryx.Split.RightMedia);
    }

    [Fact]
    public void Split_slideshow_ticks_of_both_areas_in_one_moment_go_out_as_one_select()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Hub.SetSplitSlideshow(2, Show());
        rig.Recording.Writes.Clear();

        rig.TickAt(5000);

        Assert.Equal(1, rig.PresetWrites(SplitClipB, SplitClipA));
        Assert.Equal(0, rig.PresetWrites(SplitClipB, SplitClipC));
        Assert.Equal(0, rig.PresetWrites(SplitClipA, SplitClipA));
    }

    [Fact]
    public void Split_manual_pick_restarts_that_areas_hold_and_the_cycle_continues_from_it()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.TickAt(4000);
        rig.Hub.SetSplitMedia(1, SplitClipC);
        rig.Recording.Writes.Clear();

        rig.TickAt(4000);
        Assert.Equal(0, rig.PresetWrites(SplitClipA, SplitClipB));

        rig.TickAt(1000);
        Assert.Equal(1, rig.PresetWrites(SplitClipA, SplitClipB));
    }

    [Fact]
    public void Split_swap_keeps_each_areas_slideshow_settings_and_restarts_the_holds()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.TickAt(3000);
        Assert.True(rig.Hub.SwapSplitMedia());
        rig.Recording.Writes.Clear();

        var saved = rig.Store.Load().Tryx.Split;
        Assert.Equal(SplitClipB, saved.LeftMedia);
        Assert.Equal(SplitClipA, saved.RightMedia);
        Assert.True(saved.Left.SlideshowEnabled);
        Assert.False(saved.Right.SlideshowEnabled);

        rig.TickAt(4000);
        Assert.Equal(0, rig.PresetWrites(SplitClipC, SplitClipA));
        rig.TickAt(1000);
        Assert.Equal(1, rig.PresetWrites(SplitClipC, SplitClipA));
    }

    [Fact]
    public void Split_slideshow_off_sends_nothing_extra()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Recording.Writes.Clear();
        rig.TickAt(1000);
        var baseline = rig.Recording.Writes.Count;
        rig.Recording.Writes.Clear();

        rig.TickAt(600_000);

        Assert.Equal(baseline, rig.Recording.Writes.Count);
        Assert.Equal(SplitClipA, rig.Store.Load().Tryx.Split.LeftMedia);
        Assert.Equal(SplitClipB, rig.Store.Load().Tryx.Split.RightMedia);
    }

    [Fact]
    public void Split_slideshow_waits_while_the_screen_is_off()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Hub.SetEnabled(false);
        rig.Recording.Writes.Clear();

        rig.TickAt(60_000);

        Assert.Equal(SplitClipA, rig.Store.Load().Tryx.Split.LeftMedia);
    }

    [Fact]
    public void Split_upload_tags_the_clip_to_its_area_and_untagged_clips_belong_to_both()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        Assert.True(rig.Hub.AssignUploadedSplitClip(1, SplitClipC));

        var tags = rig.Store.Load().Tryx.Split.MediaAreas;
        Assert.Equal("left", tags[SplitClipC]);
        Assert.Equal([SplitClipA, SplitClipB, SplitClipC], rig.Hub.ListSplitMediaFor(1));
        Assert.Equal([SplitClipA, SplitClipB], rig.Hub.ListSplitMediaFor(2));
    }

    [Fact]
    public void Split_slideshow_cycles_only_its_own_areas_clips()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.AssignUploadedSplitClip(2, SplitClipC);
        rig.Hub.SetSplitMedia(1, SplitClipA);

        // The left section is A and B; C is tagged right, so the left cycle skips it.
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Recording.Writes.Clear();
        rig.TickAt(5000);
        Assert.Equal(1, rig.PresetWrites(SplitClipB, SplitClipC));
        rig.TickAt(5000);
        Assert.Equal(1, rig.PresetWrites(SplitClipA, SplitClipC));
        Assert.Equal(0, rig.PresetWrites(SplitClipC, SplitClipC));
    }

    [Fact]
    public void Split_swap_exchanges_the_membership_tags_with_the_clips()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.AssignUploadedSplitClip(1, SplitClipC);
        rig.Hub.SetSplitMedia(1, SplitClipA);

        Assert.True(rig.Hub.SwapSplitMedia());

        Assert.Equal("right", rig.Store.Load().Tryx.Split.MediaAreas[SplitClipC]);
        Assert.Contains(SplitClipC, rig.Hub.ListSplitMediaFor(2));
        Assert.DoesNotContain(SplitClipC, rig.Hub.ListSplitMediaFor(1));
    }

    [Fact]
    public void Split_delete_drops_the_tag_without_sending_to_the_panel()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.AssignUploadedSplitClip(1, SplitClipC);
        rig.Hub.SetSplitMedia(1, SplitClipA);
        rig.Recording.Writes.Clear();

        rig.Hub.ForgetSplitMedia(SplitClipC);

        Assert.False(rig.Store.Load().Tryx.Split.MediaAreas.ContainsKey(SplitClipC));
        Assert.Empty(rig.Recording.Writes);
    }

    private static TryxSlideshowConfig LongShow() => new() { Enabled = true, IntervalSec = 60, FinishVideos = false };

    [Fact]
    public void Split_hold_restarts_when_the_screen_comes_back_on()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.TickAt(4000);
        rig.Hub.SetEnabled(false);
        rig.Hub.SetEnabled(true);
        rig.Recording.Writes.Clear();

        rig.TickAt(4000);
        Assert.Equal(0, rig.PresetWrites(SplitClipB, SplitClipC));
        rig.TickAt(1000);
        Assert.Equal(1, rig.PresetWrites(SplitClipB, SplitClipC));
    }

    [Fact]
    public void Split_hold_restarts_when_the_unlock_ramp_begins()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Hub.SetSplitSlideshow(1, LongShow());
        rig.Lock.Set(true);
        rig.Now += 5000;
        rig.Hub.StepFade();
        rig.Now += 60_000;
        rig.Lock.Set(false);
        rig.Now += 5000;
        rig.Hub.StepFade();
        rig.Now += 5000;
        rig.Hub.StepFade();
        rig.Recording.Writes.Clear();

        rig.Hub.SendHeartbeatTick();

        Assert.Equal(SplitClipA, rig.Hub.Split.LeftMedia);
        Assert.Equal(0, rig.PresetWrites(SplitClipB, SplitClipC));
    }

    [Fact]
    public void Split_hold_restarts_on_reconnect()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.TickAt(4000);
        rig.Hub.Disconnect();
        rig.Now += 10_000;
        rig.Hub.EnsureConnected();
        rig.Recording.Writes.Clear();

        rig.Hub.SendHeartbeatTick();
        Assert.Equal(0, rig.PresetWrites(SplitClipB, SplitClipC));
        rig.TickAt(5000);
        Assert.Equal(1, rig.PresetWrites(SplitClipB, SplitClipC));
    }

    [Fact]
    public void Split_tick_with_a_failed_send_keeps_the_old_state_and_retries_later()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Recording.FailWrites = true;

        rig.TickAt(5000);
        Assert.Equal(SplitClipA, rig.Hub.Split.LeftMedia);
        Assert.Equal(SplitClipA, rig.Store.Load().Tryx.Split.LeftMedia);

        // The failed write dropped the link; once the panel is back the same pick comes round again.
        rig.Recording.FailWrites = false;
        rig.Hub.EnsureConnected();
        rig.Recording.Writes.Clear();
        rig.TickAt(5000);
        Assert.Equal(1, rig.PresetWrites(SplitClipB, SplitClipC));
        Assert.Equal(SplitClipB, rig.Store.Load().Tryx.Split.LeftMedia);
    }

    [Fact]
    public void Split_tick_never_picks_a_clip_deleted_until_a_list_without_it_arrives()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Recording.PanelSerial = "sn";
        rig.Hub.SetSplitSlideshow(1, Show());
        Assert.True(rig.Hub.RemoveDeviceMedia(SplitClipB));
        Assert.DoesNotContain(SplitClipB, rig.Hub.ListSplitMedia());
        rig.Recording.Writes.Clear();

        // A late reply to a request sent before the remove still lists the clip.
        rig.Recording.MediaListVersion++;
        Assert.DoesNotContain(SplitClipB, rig.Hub.ListSplitMedia());
        rig.TickAt(5000);
        Assert.Equal(0, rig.PresetWrites(SplitClipB, SplitClipC));
        Assert.Equal(SplitClipA, rig.Hub.Split.LeftMedia);

        // The list that no longer holds it lifts the exclusion for good, even if it came back later.
        rig.Recording.AvailableCustomMediaFilenames = [SplitClipA, SplitClipC];
        rig.Recording.MediaListVersion++;
        Assert.DoesNotContain(SplitClipB, rig.Hub.ListSplitMedia());
        rig.Recording.AvailableCustomMediaFilenames = [SplitClipA, SplitClipB, SplitClipC];
        rig.Recording.MediaListVersion++;
        Assert.Contains(SplitClipB, rig.Hub.ListSplitMedia());
    }

    [Fact]
    public void Split_tick_with_a_refused_send_and_the_link_up_keeps_the_old_state()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Queued.Clear();
        rig.Recording.RefuseWrites = true;

        rig.TickAt(5000);

        Assert.Equal(SplitClipA, rig.Hub.Split.LeftMedia);
        Assert.Equal(SplitClipA, rig.Store.Load().Tryx.Split.LeftMedia);
        Assert.Empty(rig.Queued);

        rig.Recording.RefuseWrites = false;
        rig.TickAt(5000);
        Assert.Equal(SplitClipB, rig.Hub.Split.LeftMedia);
    }

    [Fact]
    public void Split_shuffle_with_both_areas_on_keeps_every_clip_in_each_lap_and_never_doubles_up()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.SetSplitSlideshow(1, Show(shuffle: true));
        rig.Hub.SetSplitSlideshow(2, Show(shuffle: true));
        var left = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            rig.TickAt(5000);
            var split = rig.Hub.Split;
            Assert.NotEqual(split.LeftMedia, split.RightMedia);
            left.Add(split.LeftMedia);
        }

        // With three clips and the other area standing on one of them, the left area still reaches all three.
        Assert.Contains(SplitClipA, left);
        Assert.Contains(SplitClipB, left);
        Assert.Contains(SplitClipC, left);
    }

    [Fact]
    public void Split_areas_never_land_on_the_same_clip_when_there_is_another_choice()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Recording.Writes.Clear();

        rig.TickAt(5000);

        Assert.Equal(1, rig.PresetWrites(SplitClipC, SplitClipB));
        Assert.Equal(0, rig.PresetWrites(SplitClipB, SplitClipB));
    }

    [Fact]
    public void Split_area_showing_a_clip_outside_its_section_moves_to_the_sections_first_clip()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Hub.AssignUploadedSplitClip(2, SplitClipB);
        rig.Hub.AssignUploadedSplitClip(2, SplitClipC);
        // A manual pick from the right section; the left section holds only A.
        rig.Hub.SetSplitMedia(1, SplitClipB);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Recording.Writes.Clear();

        rig.TickAt(5000);

        Assert.Equal(1, rig.PresetWrites(SplitClipA, SplitClipC));
    }

    [Fact]
    public void Split_tick_queues_the_selected_clips_duration_read()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Queued.Clear();

        rig.TickAt(5000);

        Assert.Equal(SplitClipB, rig.Hub.Split.LeftMedia);
        Assert.Equal([SplitClipB], rig.Queued);
    }

    // Heartbeats once a second; returns, per second, whether the pair of clips changed and which area moved.
    private static List<(long AtMs, bool Left, bool Right)> RunSelects(SplitShowRig rig, int seconds)
    {
        var changes = new List<(long, bool, bool)>();
        var before = (rig.Hub.Split.LeftMedia, rig.Hub.Split.RightMedia);
        var start = rig.Now;
        for (var i = 0; i < seconds; i++)
        {
            rig.TickAt(1000);
            var after = (rig.Hub.Split.LeftMedia, rig.Hub.Split.RightMedia);
            if (after != before)
            {
                changes.Add((rig.Now - start, after.LeftMedia != before.LeftMedia, after.RightMedia != before.RightMedia));
            }
            before = after;
        }
        return changes;
    }

    [Fact]
    public void Split_equal_intervals_switch_together_one_select_per_period()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Now = 10_000;
        rig.Hub.SetSplitSlideshow(1, Show());
        rig.Now += 2000;
        rig.Hub.SetSplitSlideshow(2, Show());

        var changes = RunSelects(rig, 60);

        // Independent pacing from a 2 s offset would be 24 selects; aligned it is one per 5 s period.
        Assert.Equal(12, changes.Count);
        Assert.All(changes, c => Assert.True(c.Left && c.Right));
    }

    [Fact]
    public void Split_ten_and_fifteen_second_slideshows_make_fewer_selects_than_independent_pacing()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipB);
        rig.Now = 60_000;
        rig.Hub.SetSplitSlideshow(1, new TryxSlideshowConfig { Enabled = true, IntervalSec = 10, FinishVideos = false });
        rig.Hub.SetSplitSlideshow(2, new TryxSlideshowConfig { Enabled = true, IntervalSec = 15, FinishVideos = false });

        var changes = RunSelects(rig, 60);

        // Independent pacing falls due at 10, 15, 20, 30, 40, 45, 50 and 60 s: 8 selects in a minute.
        Assert.True(changes.Count < 8, $"selects: {changes.Count}");
        Assert.Equal(6, changes.Count);
    }

    [Fact]
    public void Split_single_slideshow_keeps_its_plain_hold_from_any_start()
    {
        var rig = new SplitShowRig(SplitClipA, SplitClipC);
        rig.Now = 1000;
        rig.Hub.SetSplitSlideshow(1, Show());

        var changes = RunSelects(rig, 20);

        Assert.Equal([5000L, 10_000L, 15_000L, 20_000L], changes.Select(c => c.AtMs).ToList());
        Assert.All(changes, c => Assert.False(c.Right));
    }

    [Fact]
    public void Split_overlay_edit_keeps_the_slideshow_and_the_settings_survive_a_restart()
    {
        var store = new InMemoryConfigStore();
        var hub = BuildHub(configStore: store);
        hub.SetSplitSlideshow(2, new TryxSlideshowConfig { Enabled = true, IntervalSec = 1, Shuffle = true, FinishVideos = false });

        hub.SetSplitOverlay(2, new TryxSplitAreaSettings { CpuBadge = true });

        var again = BuildHub(configStore: store);
        var right = again.Split.Right;
        Assert.True(right.SlideshowEnabled);
        Assert.Equal(TryxSlideshowConfig.MinIntervalSec, right.SlideshowIntervalSec);
        Assert.True(right.SlideshowShuffle);
        Assert.False(right.SlideshowFinishVideos);
        Assert.True(right.CpuBadge);
        var dto = TryxSplitRoutes.BuildSnapshot(again.Split).Right.Slideshow;
        Assert.True(dto.Enabled);
        Assert.True(dto.Paused);
    }

    [Theory]
    [InlineData("large", "large")]
    [InlineData("normal", "normal")]
    [InlineData("huge", "normal")]
    [InlineData(null, "normal")]
    public void Split_badge_size_is_stored_and_unknown_values_fall_back_to_normal(string? sent, string stored)
    {
        var store = new InMemoryConfigStore();
        var hub = BuildHub(configStore: store);

        hub.SetSplitOverlay(1, new TryxSplitAreaSettings { CpuBadge = true, BadgeSize = sent! });

        Assert.Equal(stored, store.Load().Tryx.Split.Left.BadgeSize);
    }

    [Fact]
    public void Split_area_dto_carries_the_badge_size_both_ways()
    {
        var dto = new TryxSplitOverlayRequest { BadgeSize = "large" };
        Assert.Equal("large", TryxSplitRoutes.FromRequest(dto).BadgeSize);
        Assert.Equal("normal", TryxSplitRoutes.FromRequest(new TryxSplitOverlayRequest()).BadgeSize);
    }

    [Fact]
    public void Split_state_survives_a_restart()
    {
        var store = new InMemoryConfigStore();
        var first = BuildHub(configStore: store);
        first.SetSplitMedia(1, SplitLeftClip);
        var area = SplitArea("cpu-power");
        area.Overlay.Align = "right";
        area.GpuBadge = true;
        first.SetSplitOverlay(1, area);
        first.SetSplitEnabled(true);

        var second = BuildHub(configStore: store);

        Assert.True(second.Split.Enabled);
        Assert.Equal(SplitLeftClip, second.Split.LeftMedia);
        Assert.Equal(["cpu-power"], second.Split.Left.Overlay.Items.Select(i => i.SensorId));
        Assert.Equal("right", second.Split.Left.Overlay.Align);
        Assert.True(second.Split.Left.GpuBadge);
    }

    [Fact]
    public void One_to_one_clips_stay_out_of_the_full_screen_library()
    {
        var recording = new RecordingTransport
        {
            AvailableCustomMediaFilenames = ["a.mp4.h264_2240x1080", SplitLeftClip, SplitRightClip],
            MediaListVersion = 1,
        };
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();

        Assert.Equal(["a.mp4.h264_2240x1080"], hub.ListCustomMedia());
        Assert.Equal([SplitLeftClip, SplitRightClip], hub.ListSplitMedia());
    }

    [Fact]
    public void Split_mode_heartbeat_resends_the_area_overlay_only_when_there_is_one()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetSplitMedia(1, SplitLeftClip);
        hub.SetSplitMedia(2, SplitRightClip);
        hub.SetSplitEnabled(true);
        recording.Writes.Clear();

        hub.SendStateAll();
        Assert.Empty(recording.Writes);

        hub.SetSplitOverlay(1, SplitArea("cpu-usage"));
        recording.Writes.Clear();
        hub.SendStateAll();
        Assert.Single(recording.Writes);
    }

    [Fact]
    public void Split_stays_on_the_full_screen_frame_until_both_areas_hold_a_clip()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        recording.Writes.Clear();

        hub.SetSplitEnabled(true);
        Assert.Equal(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(1), true, hub.State.Brightness),
            recording.Writes[0]);

        recording.Writes.Clear();
        hub.SetSplitMedia(1, SplitLeftClip);
        Assert.Equal(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(1), split: false, SplitLeftClip, "", true, hub.State.Brightness),
            recording.Writes[0]);

        hub.SetSplitMedia(2, SplitRightClip);
        recording.Writes.Clear();
        hub.SetSplitMedia(2, "");
        Assert.Equal(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(1), split: false, SplitLeftClip, "", true, hub.State.Brightness),
            recording.Writes[0]);
        Assert.True(hub.Split.Enabled);
    }

    [Fact]
    public void Concurrent_split_edits_do_not_lose_each_other()
    {
        for (var round = 0; round < 40; round++)
        {
            var hub = BuildHub();
            Parallel.Invoke(
                () => hub.SetSplitMedia(1, SplitLeftClip),
                () => hub.SetSplitOverlay(2, SplitArea("cpu-temp")),
                () => hub.SetSplitMedia(2, SplitRightClip));
            Assert.Equal(SplitLeftClip, hub.Split.LeftMedia);
            Assert.Equal(SplitRightClip, hub.Split.RightMedia);
            Assert.Equal(["cpu-temp"], hub.Split.Right.Overlay.Items.Select(i => i.SensorId));
        }
    }

    [Fact]
    public void Turning_split_off_through_a_profile_reload_sends_a_full_screen_select_with_no_media_chosen()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Tryx.Split.Enabled = true;
            s.Tryx.Split.LeftMedia = SplitLeftClip;
            s.Tryx.Split.RightMedia = SplitRightClip;
        });
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        hub.EnsureConnected();
        store.Update(s => s.Tryx.Split.Enabled = false);
        recording.Writes.Clear();

        hub.ReloadFromSettings();

        Assert.Equal(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(1), false, SplitLeftClip, SplitRightClip, true, hub.State.Brightness),
            recording.Writes[0]);
    }

    [Fact]
    public void A_180_degree_mount_swaps_the_areas_on_the_wire()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetRotation(180);
        hub.SetSplitMedia(1, SplitLeftClip);
        hub.SetSplitMedia(2, SplitRightClip);
        recording.Writes.Clear();

        hub.SetSplitEnabled(true);

        Assert.Equal(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(1), true, SplitRightClip, SplitLeftClip, true, hub.State.Brightness),
            recording.Writes[0]);
        Assert.Equal(SplitLeftClip, hub.Split.LeftMedia);
    }

    [Fact]
    public void Play_mode_rides_the_full_screen_select_persists_and_pauses_the_host_slideshow()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(2));
        recording.Writes.Clear();

        Assert.True(hub.SetPlayMode("shuffle"));
        Assert.False(hub.SetPlayMode("sideways"));

        Assert.Equal(2, recording.Writes.Count);
        Assert.Equal(
            TryxRkProtocol.BuildPreset(TryxRkProtocol.PresetMediaFile(2), false, "", "", true, hub.State.Brightness, TryxRkProtocol.PlayModeShuffle),
            recording.Writes[0]);
        Assert.Equal("shuffle", store.Load().Tryx.PlayMode);
        Assert.Equal("shuffle", BuildHub(configStore: store).PlayMode);
    }

    [Fact]
    public void Brightness_and_screen_changes_in_a_panel_play_mode_never_resend_the_wallpaper()
    {
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording);
        hub.EnsureConnected();
        hub.SetPreset(TryxRkProtocol.PresetMediaFile(2));
        hub.SetPlayMode("loop");
        recording.Writes.Clear();

        hub.SetBrightness(55);
        hub.SetEnabled(false);

        Assert.Equal(
            [TryxRkProtocol.BuildConfig(true, 55), TryxRkProtocol.BuildConfig(false, 55)],
            recording.Writes);
    }

    [Fact]
    public void A_failed_play_mode_send_leaves_the_previous_mode_and_stores_nothing()
    {
        var store = new InMemoryConfigStore();
        var recording = new RecordingTransport();
        var hub = BuildHub(discovery: new StubDiscovery(), transportFactory: _ => recording, configStore: store);
        hub.EnsureConnected();
        hub.SetPlayMode("loop");
        recording.FailWrites = true;

        Assert.False(hub.SetPlayMode("shuffle"));

        Assert.Equal("loop", hub.PlayMode);
        Assert.Equal("loop", store.Load().Tryx.PlayMode);
    }
}
