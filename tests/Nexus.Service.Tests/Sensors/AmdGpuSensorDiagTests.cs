using Nexus.Service.Sensors;

namespace Nexus.Service.Tests.Sensors;

public class AmdGpuSensorDiagTests
{
    private static AmdGpuDiagInput MakeInput(
        string hardwareId = "/gpu-amd/0",
        string name = "AMD Radeon RX 9070 XT",
        string? pnpDeviceId = @"PCI\VEN_1002&DEV_7550&SUBSYS_24221458&REV_C0\6&1234&0&0008",
        uint pciDeviceId = 0x7550,
        long driverUmdVersion = (32L << 48) | (0L << 32) | (31044L << 16) | 16L,
        int overdriveApiLevel = 8,
        bool overdriveApiSupported = true,
        int asicFamilyId = 152,
        bool pmLogStarted = false,
        bool hasTemperatureSensor = false,
        int totalSensorCount = 12,
        string? initDiagnostics = "ADL2_GcnAsicInfo_Get=ADL_OK(family=152,rev=0); ADL2_Overdrive_Caps=ADL_OK(supported=1,enabled=1,version=8); ADL2_New_QueryPMLogData_Get=ADL_ERR_NOT_SUPPORTED") =>
        new(
            HardwareId: hardwareId,
            Name: name,
            PnpDeviceId: pnpDeviceId,
            PciDeviceId: pciDeviceId,
            DriverUmdVersion: driverUmdVersion,
            OverdriveApiLevel: overdriveApiLevel,
            OverdriveApiSupported: overdriveApiSupported,
            AsicFamilyId: asicFamilyId,
            PmLogStarted: pmLogStarted,
            HasTemperatureSensor: hasTemperatureSensor,
            TotalSensorCount: totalSensorCount,
            InitDiagnostics: initDiagnostics);

    [Fact]
    public void Skips_logging_when_temperature_sensor_exists()
    {
        var diag = new AmdGpuSensorDiag();

        var logged = diag.TryFormatOnce(MakeInput(hasTemperatureSensor: true), out var line);

        Assert.False(logged);
        Assert.Equal(string.Empty, line);
    }

    [Fact]
    public void Logs_once_per_gpu_and_never_repeats()
    {
        var diag = new AmdGpuSensorDiag();
        var input = MakeInput();

        Assert.True(diag.TryFormatOnce(input, out var first));
        Assert.False(diag.TryFormatOnce(input, out var second));
        Assert.StartsWith("[amd-sensors] ", first);
        Assert.Equal(string.Empty, second);
    }

    [Fact]
    public void Logs_separately_for_distinct_amd_gpus()
    {
        var diag = new AmdGpuSensorDiag();

        Assert.True(diag.TryFormatOnce(MakeInput(hardwareId: "/gpu-amd/0"), out var first));
        Assert.True(diag.TryFormatOnce(MakeInput(hardwareId: "/gpu-amd/1", pciDeviceId: 0x164E), out var second));
        Assert.Contains("/gpu-amd/0", first);
        Assert.Contains("/gpu-amd/1", second);
        Assert.False(diag.TryFormatOnce(MakeInput(hardwareId: "/gpu-amd/1"), out _));
    }

    [Fact]
    public void Formats_gpu_identity_driver_overdrive_and_adl_calls()
    {
        var diag = new AmdGpuSensorDiag();

        Assert.True(diag.TryFormatOnce(MakeInput(), out var line));

        Assert.StartsWith("[amd-sensors] ", line);
        Assert.Contains("/gpu-amd/0", line);
        Assert.Contains("name=\"AMD Radeon RX 9070 XT\"", line);
        Assert.Contains("pciDevice=0x7550", line);
        Assert.Contains("driver=32.0.31044.16", line);
        Assert.Contains("overdrive=v8(supported=True)", line);
        Assert.Contains("family=152", line);
        Assert.Contains("pmLog=False", line);
        Assert.Contains("sensors=12 tempSensors=0", line);
        Assert.Contains("ADL2_New_QueryPMLogData_Get=ADL_ERR_NOT_SUPPORTED", line);
    }

    [Fact]
    public void Falls_back_to_pnp_device_id_when_dxgi_pci_id_is_zero()
    {
        var diag = new AmdGpuSensorDiag();
        var input = MakeInput(
            pciDeviceId: 0,
            pnpDeviceId: @"PCI\VEN_1002&DEV_7550&SUBSYS_24221458&REV_C0",
            driverUmdVersion: 0,
            initDiagnostics: null);

        Assert.True(diag.TryFormatOnce(input, out var line));

        Assert.Contains("pciDevice=0x7550", line);
        Assert.Contains("driver=unknown", line);
        Assert.Contains("calls=[none]", line);
    }

    [Fact]
    public void Formats_umd_version_from_packed_64bit_value()
    {
        long packed = (32L << 48) | (0L << 32) | (31044L << 16) | 16L;

        Assert.Equal("32.0.31044.16", AmdGpuSensorDiag.FormatUmdVersion(packed));
        Assert.Equal("unknown", AmdGpuSensorDiag.FormatUmdVersion(0));
    }

    [Fact]
    public void Matches_dxgi_adapter_by_pnp_device_id_before_name()
    {
        var adapters = new[]
        {
            new GpuAdapterLuids.Adapter("0:1", "AMD Radeon(TM) Graphics", 0x1002, 512, DeviceId: 0x164E, UmdVersion: 1),
            new GpuAdapterLuids.Adapter("0:2", "AMD Radeon RX 9070 XT", 0x1002, 16384, DeviceId: 0x7550, UmdVersion: 2),
        };

        var matched = AmdGpuSensorDiag.MatchDxgiAdapter(
            adapters,
            "AMD Radeon RX 9070 XT",
            @"PCI\VEN_1002&DEV_7550&SUBSYS_24221458");

        Assert.NotNull(matched);
        Assert.Equal(0x7550u, matched.Value.DeviceId);
        Assert.Equal(2L, matched.Value.UmdVersion);
    }

    [Fact]
    public void Matches_dxgi_adapter_by_name_when_pnp_is_missing()
    {
        var adapters = new[]
        {
            new GpuAdapterLuids.Adapter("0:1", "NVIDIA GeForce RTX 4090", 0x10DE, 24576, DeviceId: 0x2684, UmdVersion: 10),
            new GpuAdapterLuids.Adapter("0:2", "AMD Radeon RX 9070 XT", 0x1002, 16384, DeviceId: 0x7550, UmdVersion: 20),
        };

        var matched = AmdGpuSensorDiag.MatchDxgiAdapter(adapters, "AMD Radeon RX 9070 XT", null);

        Assert.NotNull(matched);
        Assert.Equal(0x7550u, matched.Value.DeviceId);
        Assert.Equal(20L, matched.Value.UmdVersion);
    }

    [Fact]
    public void Does_not_misattribute_pci_id_when_multiple_amd_adapters_do_not_match()
    {
        var adapters = new[]
        {
            new GpuAdapterLuids.Adapter("0:1", "AMD Radeon(TM) Graphics", 0x1002, 512, DeviceId: 0x164E, UmdVersion: 1),
            new GpuAdapterLuids.Adapter("0:2", "AMD Radeon RX 9070 XT", 0x1002, 16384, DeviceId: 0x7550, UmdVersion: 2),
        };

        var matched = AmdGpuSensorDiag.MatchDxgiAdapter(adapters, "Unrecognized AMD Adapter", null);

        Assert.Null(matched);
    }

    [Fact]
    public void Logs_adapter_list_once_with_prefix_and_never_repeats()
    {
        var diag = new AmdGpuSensorDiag();
        const string summary = "count=2 chosen=[3-0:idx=1(fallback-active)] adapters=[#0 idx=0 bdf=3:0.0 active=ADL_OK(0) udid=True present=1 id=0x0 family=152 pmLog=ADL_OK/ADL_ERR_INVALID_ADL_IDX(sensors=0)]";

        Assert.True(diag.TryFormatAdapterListOnce(summary, out var first));
        Assert.False(diag.TryFormatAdapterListOnce(summary, out var second));
        Assert.Equal($"[amd-adapters] {summary}", first);
        Assert.Equal(string.Empty, second);
    }

    [Fact]
    public void Skips_adapter_list_when_empty_or_whitespace()
    {
        var diag = new AmdGpuSensorDiag();

        Assert.False(diag.TryFormatAdapterListOnce(null, out var first));
        Assert.False(diag.TryFormatAdapterListOnce("   ", out var second));
        Assert.Equal(string.Empty, first);
        Assert.Equal(string.Empty, second);
        Assert.True(diag.TryFormatAdapterListOnce("count=1 chosen=[3-0:idx=0(pmlog)] adapters=[]", out var third));
        Assert.StartsWith("[amd-adapters] ", third);
    }

    [Fact]
    public void Adapter_list_logging_does_not_suppress_missing_temp_logging()
    {
        var diag = new AmdGpuSensorDiag();

        Assert.True(diag.TryFormatAdapterListOnce("count=1 chosen=[3-0:idx=0(fallback-legacy)] adapters=[]", out var adapterLine));
        Assert.True(diag.TryFormatOnce(MakeInput(hasTemperatureSensor: false), out var sensorLine));
        Assert.StartsWith("[amd-adapters] ", adapterLine);
        Assert.StartsWith("[amd-sensors] ", sensorLine);
    }
}
