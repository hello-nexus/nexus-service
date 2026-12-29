using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Nexus.Service.Telemetry;
using Nexus.Service.Tests.Cloud;
using Xunit;

namespace Nexus.Service.Tests.Telemetry;

public class FleetEventServiceTests
{
    private sealed class FakeFleetEventTransport : IFleetEventTransport
    {
        public List<FleetEventPayload> Sent { get; } = new();
        public Func<FleetEventPayload, bool> Respond { get; set; } = _ => true;

        public Task<bool> SendAsync(FleetEventPayload payload, CancellationToken ct)
        {
            Sent.Add(payload);
            return Task.FromResult(Respond(payload));
        }
    }

    /// <summary>An older nexus-api: answers 400 to any specs body that carries the inventory keys.</summary>
    private sealed class OldApiTransport : IFleetEventTransport
    {
        public List<FleetEventPayload> Sent { get; } = new();

        /// <summary>Whether each specs body carried inventory keys when it was posted (the payload object is reused across the retry).</summary>
        public List<bool> SpecsHadInventory { get; } = new();
        public Task<bool> SendAsync(FleetEventPayload payload, CancellationToken ct) =>
            Task.FromResult(PostAsyncCore(payload) == FleetSendResult.Delivered);
        public Task<FleetSendResult> PostAsync(FleetEventPayload payload, CancellationToken ct) =>
            Task.FromResult(PostAsyncCore(payload));
        private FleetSendResult PostAsyncCore(FleetEventPayload payload)
        {
            Sent.Add(payload);
            var s = payload.Specs;
            var had = s is { RamModules: not null } or { StorageDrives: not null } or { RamModuleCount: not null } or { GpuCards: not null };
            if (payload.Type == TelemetryEvents.Specs)
                SpecsHadInventory.Add(had);
            return had ? FleetSendResult.Rejected : FleetSendResult.Delivered;
        }
    }

    private sealed class FakeTelemetrySink : ITelemetrySink
    {
        public bool Enabled { get; set; } = true;
        public List<TelemetryEvent> Received { get; } = new();

        public Task SendAsync(string distinctId, IReadOnlyList<TelemetryEvent> batch, CancellationToken ct)
        {
            Received.AddRange(batch);
            return Task.CompletedTask;
        }
    }

    /// <summary>Minimal ISensorProvider double; every non-configured member returns an empty placeholder.</summary>
    private sealed class StubSensors : ISensorProvider
    {
        public string Cpu { get; init; } = "";
        public IReadOnlyList<string> GpuModels { get; init; } = Array.Empty<string>();
        public IReadOnlyList<GpuBoard> Boards { get; init; } = Array.Empty<GpuBoard>();
        public string MemoryFormatted { get; init; } = "";
        public string Motherboard { get; init; } = "";

        public string GetCpuModel() => Cpu;
        public IReadOnlyList<HardwareSensor> GetCpuSensors() => Array.Empty<HardwareSensor>();
        public (bool Healthy, float DistanceToTJMax) GetCpuHealth() => (true, 0f);
        public IReadOnlyList<string> GetGpuModels() => GpuModels;
        public IReadOnlyList<HardwareSensor> GetGpuSensors() => Array.Empty<HardwareSensor>();
        public IReadOnlyList<GpuReadout> GetGpus() => Array.Empty<GpuReadout>();
        public IReadOnlyList<GpuBoard> GetGpuBoards() => Boards;
        public IReadOnlyList<HardwareSensor> GetMemorySensors() => Array.Empty<HardwareSensor>();
        public string GetMemoryTotalFormatted() => MemoryFormatted;
        public string GetRamBrandModel() => "";
        public IReadOnlyDictionary<string, StorageComponent> GetStorageComponents(bool includeSmart = true) => new Dictionary<string, StorageComponent>();
        public IReadOnlyList<string> GetStoragePartitions() => Array.Empty<string>();
        public IReadOnlyList<StorageDriveInfo> GetStorageInfo() => Array.Empty<StorageDriveInfo>();
        public string GetStorageBrandModel() => "";
        public IReadOnlyList<HardwareSensor> GetMotherboardSensors() => Array.Empty<HardwareSensor>();
        public string GetMotherboardModel() => Motherboard;
        public SensorExtras GetSensorExtras() => new();
        public string GetOsVersion() => "TestOS";
        public void SetPollingRate(int pollingRate) { }
        public Task ReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static FleetEventService MakeService(
        IConfigStore store,
        IFleetEventTransport transport,
        ITelemetry? telemetry = null,
        IEnumerable<ITelemetrySink>? sinks = null,
        StubSensors? sensors = null,
        TimeProvider? clock = null,
        IUsbEnumerator? usb = null,
        bool ibuypowerSystem = false,
        TimeSpan? usbSettle = null,
        HardwareInventory? inventory = null,
        Func<List<FleetEventOpenRgbController>?>? openRgbSource = null,
        Func<string>? versionProvider = null,
        Nexus.Service.Devices.Detection.IUsbDeviceStrings? usbStrings = null) =>
        new(store, transport, telemetry ?? new TelemetryClient(store),
            sinks ?? Array.Empty<ITelemetrySink>(), new SystemSpecsCollector(sensors ?? new StubSensors()),
            usb ?? new StubUsbEnumerator(), () => ibuypowerSystem,
            clock ?? TimeProvider.System, usbSettle ?? TimeSpan.Zero,
            inventory is null ? null : () => inventory,
            openRgbSource, versionProvider, usbStrings);

    private sealed class StubUsbEnumerator : IUsbEnumerator
    {
        public List<UsbDeviceEntry> Entries { get; init; } = new();
        public List<UsbDeviceEntry> Enumerate() => Entries;
    }

    private static InMemoryConfigStore OptedInStore(bool installDelivered = true)
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = true;
            s.Telemetry.FleetInstallDelivered = installDelivered;
        });
        return store;
    }

    [Fact]
    public async Task Install_event_delivered_once_and_not_resent()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Telemetry.CollectAnonymousData = true);
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport);

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.True(store.Load().Telemetry.FleetInstallDelivered);
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Install);

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Install); // not resent
    }

    [Fact]
    public async Task Install_event_stays_pending_until_transport_succeeds()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Telemetry.CollectAnonymousData = true);
        var transport = new FakeFleetEventTransport { Respond = _ => false };
        var svc = MakeService(store, transport);

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.False(store.Load().Telemetry.FleetInstallDelivered);
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Install);

        transport.Respond = _ => true; // the server recovers
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.True(store.Load().Telemetry.FleetInstallDelivered);

        var attemptsAfterDelivered = transport.Sent.Count(p => p.Type == TelemetryEvents.Install);
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(attemptsAfterDelivered, transport.Sent.Count(p => p.Type == TelemetryEvents.Install));
    }

    [Fact]
    public async Task Specs_event_skipped_when_hardware_inventory_not_ready()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport, sensors: new StubSensors());

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        Assert.DoesNotContain(transport.Sent, p => p.Type == TelemetryEvents.Specs);
        Assert.Equal("", store.Load().Telemetry.FleetSpecsHash);
    }

    [Fact]
    public async Task Specs_event_sent_once_then_skipped_until_the_hash_changes()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var cpuA = new StubSensors { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };

        var clock = new ManualClock();
        var svc1 = MakeService(store, transport, sensors: cpuA, clock: clock);
        await svc1.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs);
        var hash1 = store.Load().Telemetry.FleetSpecsHash;
        Assert.NotEqual("", hash1);

        // Same service, same snapshot again - unchanged hash, no resend.
        await svc1.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs);

        // Next boot with different hardware - hash differs, resend.
        var cpuB = new StubSensors { Cpu = "CPU B", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };
        var svc2 = MakeService(store, transport, sensors: cpuB, clock: clock);
        await svc2.RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
        Assert.NotEqual(hash1, store.Load().Telemetry.FleetSpecsHash);

        var specsPayload = transport.Sent.Last(p => p.Type == TelemetryEvents.Specs).Specs;
        Assert.NotNull(specsPayload);
        Assert.Equal("CPU B", specsPayload!.Cpu);
        Assert.Equal(32L * 1024 * 1024 * 1024, specsPayload.RamBytes);
        Assert.Equal("Board A", specsPayload.Motherboard);
    }

    private static StubSensors Sensors(string gpu = "GPU A", string mem = "32 GB") =>
        new() { Cpu = "CPU A", GpuModels = gpu.Length == 0 ? Array.Empty<string>() : gpu.Split('+'), MemoryFormatted = mem, Motherboard = "Board A" };

    [Fact]
    public async Task Specs_wait_for_the_usb_bus_to_settle_then_snapshot_once()
    {
        var store = OptedInStore(installDelivered: false);
        var transport = new FakeFleetEventTransport();
        var clock = new ManualClock();
        var usb = new StubUsbEnumerator();
        var svc = MakeService(store, transport, sensors: Sensors(), clock: clock, usb: usb, usbSettle: TimeSpan.FromMinutes(2));

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(0, SpecsSent(transport)); // too early: devices may still be enumerating
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Install);

        usb.Entries.Add(new UsbDeviceEntry { VendorId = 0x045e, ProductId = 0x028e, Name = "Controller" });
        clock.Advance(TimeSpan.FromMinutes(3));
        await svc.RunPendingRetriesAsync(CancellationToken.None);

        var specs = transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Single(specs.Devices);
    }

    [Fact]
    public async Task Opt_out_reaches_the_usage_sink_through_the_sink_list()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = false;
            s.Telemetry.InstallId = "install-1";
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptOut;
        });
        var usage = new UsageTelemetrySink(true);
        var svc = MakeService(store, new FakeFleetEventTransport(), new TelemetryClient(store), new ITelemetrySink[] { usage });

        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptOut, CancellationToken.None);

        Assert.Equal(new[] { "opt_out" }, usage.Take(10).Select(e => e.Name));
    }

    [Fact]
    public async Task Hourly_passes_reuse_the_boot_usb_snapshot_so_hot_plugging_does_not_resend()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var usb = new StubUsbEnumerator();
        var svc = MakeService(store, transport, sensors: Sensors(), usb: usb);

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs);

        usb.Entries.Add(new UsbDeviceEntry { VendorId = 0x045e, ProductId = 0x028e, Name = "Controller" });
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        usb.Entries.Clear();
        await svc.RunPendingRetriesAsync(CancellationToken.None);

        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs);
    }

    [Fact]
    public async Task A_new_process_reads_a_fresh_usb_snapshot_at_its_boot_pass()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var usb = new StubUsbEnumerator();
        await MakeService(store, transport, sensors: Sensors(), usb: usb).RunPendingRetriesAsync(CancellationToken.None);

        usb.Entries.Add(new UsbDeviceEntry { VendorId = 0x045e, ProductId = 0x028e, Name = "Controller" });
        await MakeService(store, transport, sensors: Sensors(), usb: usb).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
    }

    [Fact]
    public async Task Y70_flip_resends_with_the_boot_snapshot_devices_not_a_live_scan()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var usb = new StubUsbEnumerator();
        var svc = MakeService(store, transport, sensors: Sensors(), usb: usb);
        await svc.RunPendingRetriesAsync(CancellationToken.None);

        usb.Entries.Add(new UsbDeviceEntry { VendorId = 0x045e, ProductId = 0x028e, Name = "Controller" });
        store.Update(s => s.Telemetry.FleetY70Seen = true);
        await svc.RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
        var last = transport.Sent.Last(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.True(last.Y70Seen);
        Assert.Empty(last.Devices);
    }

    [Fact]
    public async Task Gpu_order_does_not_change_the_hash()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: Sensors("GPU A+GPU B")).RunPendingRetriesAsync(CancellationToken.None);
        await MakeService(store, transport, sensors: Sensors("GPU B+GPU A")).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs);
    }

    private static int SpecsSent(FakeFleetEventTransport t) => t.Sent.Count(p => p.Type == TelemetryEvents.Specs);

    [Fact]
    public async Task Transient_empty_gpu_read_reuses_the_persisted_list_without_a_resend()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: Sensors("GPU A+GPU B")).RunPendingRetriesAsync(CancellationToken.None);
        await MakeService(store, transport, sensors: Sensors(gpu: "")).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(1, SpecsSent(transport));
        Assert.Equal("GPU A + GPU B", store.Load().Telemetry.FleetGpu);
    }

    [Fact]
    public async Task Install_that_never_reports_a_gpu_still_sends_an_empty_list()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: Sensors(gpu: "")).RunPendingRetriesAsync(CancellationToken.None);

        var specs = transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Empty(specs.Gpu);
    }

    [Fact]
    public async Task Real_gpu_change_sends_once_and_updates_the_persisted_list()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: Sensors("GPU A")).RunPendingRetriesAsync(CancellationToken.None);
        await MakeService(store, transport, sensors: Sensors("GPU B")).RunPendingRetriesAsync(CancellationToken.None);
        await MakeService(store, transport, sensors: Sensors("GPU B")).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(2, SpecsSent(transport));
        Assert.Equal("GPU B", store.Load().Telemetry.FleetGpu);
    }

    [NonWindowsFact]
    public async Task Zero_ram_with_nothing_persisted_sends_nothing_and_stores_nothing()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: Sensors(mem: "")).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(0, SpecsSent(transport));
        Assert.Equal(0, store.Load().Telemetry.FleetRamBytes);
    }

    [Fact]
    public async Task Zero_ram_read_never_overwrites_the_persisted_total_and_does_not_resend()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: Sensors()).RunPendingRetriesAsync(CancellationToken.None);
        var persisted = store.Load().Telemetry.FleetRamBytes;
        Assert.True(persisted > 0);

        await MakeService(store, transport, sensors: Sensors(mem: "")).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(1, SpecsSent(transport));
        Assert.Equal(persisted, store.Load().Telemetry.FleetRamBytes);
    }

    [NonWindowsFact]
    public async Task Real_ram_change_sends_once()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: Sensors(mem: "32 GB")).RunPendingRetriesAsync(CancellationToken.None);
        await MakeService(store, transport, sensors: Sensors(mem: "64 GB")).RunPendingRetriesAsync(CancellationToken.None);
        await MakeService(store, transport, sensors: Sensors(mem: "64 GB")).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(2, SpecsSent(transport));
        Assert.Equal(64L * 1024 * 1024 * 1024, store.Load().Telemetry.FleetRamBytes);
    }

    [Theory]
    [InlineData("32 GB DDR5-6000 (2 × 16 GB)", true, 0, 32)]
    [InlineData("31.4 GB", true, 0, 31)]
    [InlineData("31.4 GB", true, 32, 32)]
    [InlineData("32 GB DDR5-6000 (2 × 16 GB)", true, 16, 32)]
    [InlineData("", true, 32, 32)]
    [InlineData("0 GB", false, 0, 0)]
    [InlineData("", false, 0, 0)]
    public void Ram_resolves_to_dimm_then_persisted_then_usable(string memory, bool requireDimm, int persistedGb, int expectedGb) =>
        Assert.Equal(
            (long)expectedGb * 1024 * 1024 * 1024,
            FleetEventService.ResolveRam(memory, requireDimm, (long)persistedGb * 1024 * 1024 * 1024));

    [Fact]
    public async Task Specs_delivery_that_fails_at_boot_retries_on_a_later_pass_then_stops()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport
        {
            Respond = p => p.Type != TelemetryEvents.Specs,
        };
        var sensors = new StubSensors { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };
        var svc = MakeService(store, transport, sensors: sensors);

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs);
        Assert.Equal("", store.Load().Telemetry.FleetSpecsHash);

        // Undelivered, so the hourly pass tries again even though boot is over.
        transport.Respond = _ => true;
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
        Assert.NotEqual("", store.Load().Telemetry.FleetSpecsHash);

        // Delivered and unchanged, so later passes do not resend.
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
    }

    [Fact]
    public async Task Y70_latched_mid_session_resends_specs_on_a_later_pass()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var sensors = new StubSensors { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };
        var clock = new ManualClock();
        var svc = MakeService(store, transport, sensors: sensors, clock: clock);

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.False(transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!.Y70Seen);

        store.Update(s => s.Telemetry.FleetY70Seen = true);
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
        Assert.True(transport.Sent.Last(p => p.Type == TelemetryEvents.Specs).Specs!.Y70Seen);

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
    }

    private static HardwareInventory SampleInventory(string part = "CMK32GX5M2B6000C36") => new(
        new[]
        {
            new FleetEventRamModule { Manufacturer = "Corsair", PartNumber = part, CapacityBytes = 17179869184, ConfiguredSpeedMts = 6000, RatedSpeedMts = 6000, Generation = "DDR5" },
            new FleetEventRamModule { Manufacturer = "Corsair", PartNumber = part, CapacityBytes = 17179869184, ConfiguredSpeedMts = 6000, RatedSpeedMts = 6000, Generation = "DDR5" },
        },
        new[] { new FleetEventDrive { Model = "Samsung SSD 990 PRO 2TB", CapacityBytes = 2000398934016, Bus = "nvme", Media = "ssd" } });

    [Fact]
    public async Task Specs_event_carries_ram_modules_and_physical_drives()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var sensors = new StubSensors { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };
        var svc = MakeService(store, transport, sensors: sensors, inventory: SampleInventory());

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        var specs = transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Equal(2, specs.RamModuleCount);
        Assert.Equal("CMK32GX5M2B6000C36", specs.RamModules![0].PartNumber);
        Assert.Equal("Samsung SSD 990 PRO 2TB", specs.StorageDrives!.Single().Model);
        Assert.Equal(34359738368, specs.RamBytes);
    }

    private static StubSensors DefaultSensors() =>
        new() { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };

    [Fact]
    public async Task An_empty_inventory_read_reuses_the_last_good_one_instead_of_erasing_it()
    {
        var store = OptedInStore();
        var first = new FakeFleetEventTransport();
        await MakeService(store, first, sensors: DefaultSensors(), inventory: SampleInventory()).RunPendingRetriesAsync(CancellationToken.None);

        // New process, platform read fails, and an unrelated field changed so specs go out again.
        var second = new FakeFleetEventTransport();
        var changed = new StubSensors { Cpu = "CPU A", GpuModels = new[] { "GPU B" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };
        await MakeService(store, second, sensors: changed, inventory: HardwareInventory.Empty).RunPendingRetriesAsync(CancellationToken.None);

        var specs = second.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Equal(2, specs.RamModuleCount);
        Assert.Equal(2, specs.RamModules!.Count);
        Assert.Equal("Samsung SSD 990 PRO 2TB", specs.StorageDrives!.Single().Model);
    }

    [Theory]
    [InlineData(29, true)]
    [InlineData(31, false)]
    public async Task The_remembered_inventory_stops_being_reused_after_the_expiry(int daysSinceLastGoodRead, bool expectReused)
    {
        var store = OptedInStore();
        var clock = new ManualClock();
        var stamp = clock.GetUtcNow() - TimeSpan.FromDays(daysSinceLastGoodRead);
        store.Update(s =>
        {
            s.Telemetry.FleetRamModules = SampleInventory().RamModules.ToList();
            s.Telemetry.FleetRamModuleTotal = 2;
            s.Telemetry.FleetDrives = SampleInventory().Drives.ToList();
            s.Telemetry.FleetRamReadAt = stamp.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            s.Telemetry.FleetDrivesReadAt = stamp.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        });
        var transport = new FakeFleetEventTransport();

        await MakeService(store, transport, sensors: DefaultSensors(), clock: clock, inventory: HardwareInventory.Empty)
            .RunPendingRetriesAsync(CancellationToken.None);

        var specs = transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Equal(expectReused, specs.RamModules is not null);
        Assert.Equal(expectReused, specs.StorageDrives is not null);
    }

    [Fact]
    public async Task Ram_and_drives_expire_independently()
    {
        var store = OptedInStore();
        var clock = new ManualClock();
        var fresh = (clock.GetUtcNow() - TimeSpan.FromDays(1)).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var stale = (clock.GetUtcNow() - TimeSpan.FromDays(40)).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        store.Update(s =>
        {
            s.Telemetry.FleetRamModules = SampleInventory().RamModules.ToList();
            s.Telemetry.FleetRamModuleTotal = 2;
            s.Telemetry.FleetDrives = SampleInventory().Drives.ToList();
            s.Telemetry.FleetRamReadAt = fresh;
            s.Telemetry.FleetDrivesReadAt = stale;
        });
        var transport = new FakeFleetEventTransport();

        await MakeService(store, transport, sensors: DefaultSensors(), clock: clock, inventory: HardwareInventory.Empty)
            .RunPendingRetriesAsync(CancellationToken.None);

        var specs = transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.NotNull(specs.RamModules);
        Assert.Null(specs.StorageDrives);
    }

    [Fact]
    public async Task A_good_read_refreshes_the_expiry_stamp()
    {
        var store = OptedInStore();
        var clock = new ManualClock();

        await MakeService(store, new FakeFleetEventTransport(), sensors: DefaultSensors(), clock: clock, inventory: SampleInventory())
            .RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(clock.GetUtcNow(), DateTimeOffset.Parse(store.Load().Telemetry.FleetRamReadAt, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(clock.GetUtcNow(), DateTimeOffset.Parse(store.Load().Telemetry.FleetDrivesReadAt, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task An_empty_read_with_nothing_remembered_is_not_hashed_as_a_change()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: DefaultSensors(), inventory: HardwareInventory.Empty).RunPendingRetriesAsync(CancellationToken.None);
        var before = store.Load().Telemetry.FleetSpecsHash;

        await MakeService(store, transport, sensors: DefaultSensors()).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(before, store.Load().Telemetry.FleetSpecsHash);
        Assert.Equal(1, SpecsSent(transport));
    }

    [Fact]
    public async Task Persisted_inventory_survives_a_settings_round_trip()
    {
        var store = OptedInStore();
        await MakeService(store, new FakeFleetEventTransport(), sensors: DefaultSensors(), inventory: SampleInventory()).RunPendingRetriesAsync(CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.Serialize(store.Load(), Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        var back = System.Text.Json.JsonSerializer.Deserialize(json, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;

        Assert.Equal(2, back.Telemetry.FleetRamModules.Count);
        Assert.Equal(2, back.Telemetry.FleetRamModuleTotal);
        Assert.Equal("nvme", back.Telemetry.FleetDrives.Single().Bus);
    }

    [Fact]
    public async Task Ram_module_count_is_the_populated_count_not_the_capped_list_length()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var capped = new HardwareInventory(SampleInventory().RamModules, SampleInventory().Drives, RamModuleTotal: 20);

        await MakeService(store, transport, sensors: DefaultSensors(), inventory: capped).RunPendingRetriesAsync(CancellationToken.None);

        var specs = transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Equal(20, specs.RamModuleCount);
        Assert.Equal(2, specs.RamModules!.Count);
    }

    [Fact]
    public async Task A_400_on_the_inventory_keys_resends_without_them_so_cpu_and_gpu_still_update()
    {
        var store = OptedInStore();
        var transport = new OldApiTransport();
        var direct = new FleetEventService(store, transport, new TelemetryClient(store), Array.Empty<ITelemetrySink>(),
            new SystemSpecsCollector(DefaultSensors()), new StubUsbEnumerator(), () => false, TimeProvider.System, TimeSpan.Zero,
            () => SampleInventory());

        await direct.RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(new[] { true, false }, transport.SpecsHadInventory);
        var last = transport.Sent.Last(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Null(last.RamModules);
        Assert.Null(last.StorageDrives);
        Assert.Null(last.RamModuleCount);
        Assert.Equal("CPU A", last.Cpu);
        Assert.NotEqual("", store.Load().Telemetry.FleetSpecsHash);

        // Later passes in the same process do not retry the rejected keys or resend an unchanged summary.
        await direct.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
    }

    [Fact]
    public async Task Specs_event_omits_ram_and_storage_when_the_platform_reports_none()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var sensors = new StubSensors { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };
        var svc = MakeService(store, transport, sensors: sensors);

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        var specs = transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Null(specs.RamModuleCount);
        Assert.Null(specs.RamModules);
        Assert.Null(specs.StorageDrives);
    }

    private static StubSensors BoardSensors(params GpuBoard[] boards) => new()
    {
        Cpu = "CPU A",
        GpuModels = new[] { "AMD Radeon(TM) Graphics", "NVIDIA GeForce RTX 3090" },
        Boards = boards,
        MemoryFormatted = "32 GB",
        Motherboard = "Board A",
    };

    [Fact]
    public async Task Specs_event_keeps_the_bare_chip_in_gpu_and_adds_the_board_in_gpu_cards()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var sensors = BoardSensors(new GpuBoard("NVIDIA GeForce RTX 3090", 0x1462, 0x3881));

        await MakeService(store, transport, sensors: sensors).RunPendingRetriesAsync(CancellationToken.None);

        var specs = transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Equal(new[] { "AMD Radeon(TM) Graphics", "NVIDIA GeForce RTX 3090" }, specs.Gpu);
        var card = specs.GpuCards!.Single();
        Assert.Equal(("NVIDIA GeForce RTX 3090", "MSI", "1462", "3881"), (card.Chip, card.Maker, card.SubsystemVendorId, card.SubsystemDeviceId));
        Assert.Equal("AMD Radeon(TM) Graphics + MSI NVIDIA GeForce RTX 3090", await new SystemSpecsCollector(sensors).GetAsync(CancellationToken.None) is { } r ? r.GraphicsCard : "");
    }

    [Fact]
    public async Task Specs_event_omits_gpu_cards_when_no_board_could_be_read()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();

        await MakeService(store, transport, sensors: BoardSensors()).RunPendingRetriesAsync(CancellationToken.None);

        Assert.Null(transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!.GpuCards);
    }

    [Fact]
    public async Task A_400_on_the_gpu_cards_resends_without_them_so_the_rest_still_updates()
    {
        var store = OptedInStore();
        var transport = new OldApiTransport();
        var direct = new FleetEventService(store, transport, new TelemetryClient(store), Array.Empty<ITelemetrySink>(),
            new SystemSpecsCollector(BoardSensors(new GpuBoard("NVIDIA GeForce RTX 3090", 0x1462, 0x3881))), new StubUsbEnumerator(),
            () => false, TimeProvider.System, TimeSpan.Zero, () => HardwareInventory.Empty);

        await direct.RunPendingRetriesAsync(CancellationToken.None);

        var last = transport.Sent.Last(p => p.Type == TelemetryEvents.Specs).Specs!;
        Assert.Null(last.GpuCards);
        Assert.Equal(2, last.Gpu.Length);
        Assert.NotEqual("", store.Load().Telemetry.FleetSpecsHash);
    }

    [Fact]
    public async Task A_read_with_no_gpus_reuses_the_remembered_boards_but_a_read_with_gpus_and_no_boards_does_not()
    {
        var store = OptedInStore();
        var board = new GpuBoard("NVIDIA GeForce RTX 3090", 0x3842, 0x3973);
        await MakeService(store, new FakeFleetEventTransport(), sensors: BoardSensors(board)).RunPendingRetriesAsync(CancellationToken.None);

        var noGpus = new FakeFleetEventTransport();
        var cold = new StubSensors { Cpu = "CPU B", MemoryFormatted = "32 GB", Motherboard = "Board A" };
        await MakeService(store, noGpus, sensors: cold).RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal("EVGA", noGpus.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!.GpuCards!.Single().Maker);

        var swapped = new FakeFleetEventTransport();
        await MakeService(store, swapped, sensors: BoardSensors()).RunPendingRetriesAsync(CancellationToken.None);
        Assert.Null(swapped.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!.GpuCards);
    }

    [Fact]
    public async Task Persisted_gpu_cards_survive_a_settings_round_trip()
    {
        var store = OptedInStore();
        await MakeService(store, new FakeFleetEventTransport(), sensors: BoardSensors(new GpuBoard("NVIDIA GeForce RTX 3090", 0x1462, 0x3881)))
            .RunPendingRetriesAsync(CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.Serialize(store.Load(), Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        var back = System.Text.Json.JsonSerializer.Deserialize(json, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;

        var card = back.Telemetry.FleetGpuCards.Single();
        Assert.Equal(("MSI", "1462", "3881"), (card.Maker, card.SubsystemVendorId, card.SubsystemDeviceId));
    }

    [Fact]
    public void Specs_hash_is_unchanged_without_boards_and_changes_with_them_or_their_maker()
    {
        var gpu = new[] { "GPU A" };
        var baseline = FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board");
        var msi = new[] { new FleetEventGpuCard { Chip = "GPU A", Maker = "MSI", SubsystemVendorId = "1462", SubsystemDeviceId = "3881" } };
        var evga = new[] { new FleetEventGpuCard { Chip = "GPU A", Maker = "EVGA", SubsystemVendorId = "3842", SubsystemDeviceId = "3973" } };

        Assert.Equal(baseline, FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", gpuCards: Array.Empty<FleetEventGpuCard>()));
        Assert.NotEqual(baseline, FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", gpuCards: msi));
        Assert.NotEqual(
            FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", gpuCards: msi),
            FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", gpuCards: evga));
    }

    [Fact]
    public void Gpu_cards_are_capped_sorted_and_limited_to_boards_with_a_readable_vendor()
    {
        var read = Enumerable.Range(0, 12).Select(i => new GpuCard($"GPU {i:00}", "MSI", 0x1462, 0x3881 + i)).ToList();
        read.Add(new GpuCard("Integrated"));
        read.Reverse();

        var cards = FleetEventService.ResolveGpuCards(read, false, Array.Empty<FleetEventGpuCard>());

        Assert.Equal(8, cards.Count);
        Assert.Equal("GPU 00", cards[0].Chip);
        Assert.DoesNotContain(cards, c => c.Chip == "Integrated");
    }

    [Fact]
    public void Specs_hash_changes_when_a_module_or_drive_changes_and_ignores_order()
    {
        var gpu = new[] { "GPU A" };
        var baseline = FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board");
        var a = SampleInventory();
        var withInventory = FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", inventory: a);
        var otherPart = FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", inventory: SampleInventory("OTHER"));
        var reversed = new HardwareInventory(a.RamModules.Reverse().ToArray(), a.Drives);

        Assert.NotEqual(baseline, withInventory);
        Assert.NotEqual(withInventory, otherPart);
        Assert.Equal(withInventory, FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", inventory: reversed));
        Assert.Equal(baseline, FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", inventory: HardwareInventory.Empty));
    }

    [Fact]
    public async Task Specs_event_carries_the_ibuypower_system_flag()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var sensors = new StubSensors { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };
        var svc = MakeService(store, transport, sensors: sensors, ibuypowerSystem: true);

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        Assert.True(transport.Sent.Single(p => p.Type == TelemetryEvents.Specs).Specs!.IbuypowerSystem);
    }

    [Fact]
    public async Task DeliverConsentTransitionAsync_opt_out_bypasses_capture_and_hits_the_sink_directly()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = false; // already flipped by the route before this call
            s.Telemetry.InstallId = "install-1";
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptOut;
        });
        var telemetry = new TelemetryClient(store); // _enabled=false: Capture() would no-op
        var sink = new FakeTelemetrySink();
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport, telemetry, new ITelemetrySink[] { sink });

        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptOut, CancellationToken.None);

        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.OptOut && p.InstallId == "install-1");
        Assert.Single(sink.Received, e => e.Name == TelemetryEvents.OptOut);
        Assert.Equal("", store.Load().Telemetry.FleetPendingConsentEvent); // cleared on success
    }

    [Fact]
    public async Task DeliverConsentTransitionAsync_opt_in_uses_the_normal_capture_pipeline()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = true; // already flipped by the route before this call
            s.Telemetry.InstallId = "install-1";
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptIn;
        });
        var telemetry = new TelemetryClient(store);
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport, telemetry);

        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptIn, CancellationToken.None);

        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.OptIn);
        Assert.Contains(telemetry.DrainBatch(10), e => e.Name == TelemetryEvents.OptIn);
        Assert.Equal("", store.Load().Telemetry.FleetPendingConsentEvent);
    }

    [Fact]
    public async Task DeliverConsentTransitionAsync_opt_out_does_not_resend_to_sinks_on_a_retry()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = false;
            s.Telemetry.InstallId = "install-1";
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptOut;
        });
        var sink = new FakeTelemetrySink();
        var transport = new FakeFleetEventTransport { Respond = _ => false }; // nexus-api unreachable
        var svc = MakeService(store, transport, sinks: new ITelemetrySink[] { sink });

        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptOut, CancellationToken.None);
        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptOut, CancellationToken.None);

        Assert.Equal(2, transport.Sent.Count); // nexus-api retried both times
        Assert.Single(sink.Received); // sinks attempted only once for this pending type
        Assert.Equal(TelemetryEvents.OptOut, store.Load().Telemetry.FleetPendingConsentEvent); // still pending
    }

    [Fact]
    public async Task DeliverConsentTransitionAsync_does_not_clear_a_marker_a_newer_toggle_already_overwrote()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = true;
            s.Telemetry.InstallId = "install-1";
            // A newer opt_in toggle already overwrote the marker while a stale opt_out attempt (below) was in flight.
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptIn;
        });
        var transport = new FakeFleetEventTransport { Respond = _ => true };
        var svc = MakeService(store, transport);

        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptOut, CancellationToken.None);

        // The stale call delivered, but the marker no longer names "opt_out" - clearing it would drop the newer retry.
        Assert.Equal(TelemetryEvents.OptIn, store.Load().Telemetry.FleetPendingConsentEvent);
    }

    [Fact]
    public async Task Opt_out_pending_event_expires_after_seven_days_and_goes_fully_silent()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = false;
            s.Telemetry.InstallId = "install-1";
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptOut;
            s.Telemetry.FleetPendingConsentSince = clock.GetUtcNow().ToString("o");
        });
        var transport = new FakeFleetEventTransport { Respond = _ => false }; // nexus-api never reachable
        var svc = MakeService(store, transport, clock: clock);

        clock.Advance(TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptOut, CancellationToken.None);

        Assert.Empty(transport.Sent); // gave up before attempting delivery at all
        Assert.Equal("", store.Load().Telemetry.FleetPendingConsentEvent);
        Assert.Equal("", store.Load().Telemetry.FleetPendingConsentSince);
    }

    [Fact]
    public async Task Opt_out_delivery_success_inside_the_expiry_window_still_clears_normally()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = false;
            s.Telemetry.InstallId = "install-1";
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptOut;
            s.Telemetry.FleetPendingConsentSince = clock.GetUtcNow().ToString("o");
        });
        var transport = new FakeFleetEventTransport { Respond = _ => true };
        var svc = MakeService(store, transport, clock: clock);

        clock.Advance(TimeSpan.FromDays(6)); // within the 7-day bound
        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptOut, CancellationToken.None);

        Assert.Single(transport.Sent);
        Assert.Equal("", store.Load().Telemetry.FleetPendingConsentEvent);
        Assert.Equal("", store.Load().Telemetry.FleetPendingConsentSince);
    }

    [Fact]
    public async Task Opt_in_pending_event_never_expires()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = true;
            s.Telemetry.InstallId = "install-1";
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptIn;
            s.Telemetry.FleetPendingConsentSince = clock.GetUtcNow().ToString("o");
        });
        var transport = new FakeFleetEventTransport { Respond = _ => false }; // never delivered
        var svc = MakeService(store, transport, clock: clock);

        clock.Advance(TimeSpan.FromDays(30)); // far past the opt_out-only bound
        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptIn, CancellationToken.None);

        Assert.Single(transport.Sent); // opt_in keeps retrying unbounded
        Assert.Equal(TelemetryEvents.OptIn, store.Load().Telemetry.FleetPendingConsentEvent);
    }

    [Fact]
    public async Task FleetPendingConsentSince_survives_a_settings_reload_and_the_expiry_still_applies()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-test-fleetexp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            var armedAt = DateTimeOffset.UtcNow.AddDays(-8); // already past the bound
            using (var store = new JsonConfigStore(path))
            {
                store.Update(s =>
                {
                    s.Telemetry.CollectAnonymousData = false;
                    s.Telemetry.InstallId = "install-1";
                    s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptOut;
                    s.Telemetry.FleetPendingConsentSince = armedAt.ToString("o");
                });
                store.FlushNow();
            }

            // Reopen from disk - simulates a process restart.
            using var reopened = new JsonConfigStore(path);
            var transport = new FakeFleetEventTransport();
            var svc = MakeService(reopened, transport);

            await svc.RunPendingRetriesAsync(CancellationToken.None);

            Assert.Empty(transport.Sent);
            Assert.Equal("", reopened.Load().Telemetry.FleetPendingConsentEvent);
            Assert.Equal("", reopened.Load().Telemetry.FleetPendingConsentSince);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DeliverConsentTransitionAsync_with_no_install_id_clears_the_marker_without_sending()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptOut);
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport);

        await svc.DeliverConsentTransitionAsync(TelemetryEvents.OptOut, CancellationToken.None);

        Assert.Empty(transport.Sent);
        Assert.Equal("", store.Load().Telemetry.FleetPendingConsentEvent);
    }

    [Fact]
    public async Task RunPendingRetriesAsync_retries_a_pending_opt_out_while_opted_out_but_nothing_else()
    {
        var store = new InMemoryConfigStore();
        store.Update(s =>
        {
            s.Telemetry.CollectAnonymousData = false;
            s.Telemetry.InstallId = "install-1";
            s.Telemetry.FleetPendingConsentEvent = TelemetryEvents.OptOut;
        });
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport);

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        Assert.Single(transport.Sent); // only the opt_out retry - no install/specs traffic while opted out.
        Assert.Equal(TelemetryEvents.OptOut, transport.Sent[0].Type);
        Assert.Equal("", store.Load().Telemetry.FleetPendingConsentEvent);
        Assert.False(store.Load().Telemetry.FleetInstallDelivered);
    }

    [Fact]
    public async Task OpenRgb_controllers_respect_opt_out_and_never_query_source()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Telemetry.CollectAnonymousData = false);
        var transport = new FakeFleetEventTransport();
        var queried = false;
        var sensors = new StubSensors { Cpu = "AMD Ryzen 9 7950X", MemoryFormatted = "32 GB (2x16 GB)" };
        var svc = MakeService(store, transport, sensors: sensors, openRgbSource: () =>
        {
            queried = true;
            return new List<FleetEventOpenRgbController> { new() { Detector = "ASUS Aura Motherboard", Type = 0, Zones = 1, Leds = 10 } };
        });

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        Assert.False(queried);
        Assert.Empty(transport.Sent);
    }

    [Fact]
    public async Task OpenRgb_controllers_send_on_change_at_most_once_per_day_and_on_release_change()
    {
        var store = OptedInStore();
        var clock = new ManualClock();
        var transport = new FakeFleetEventTransport();
        var sensors = new StubSensors { Cpu = "AMD Ryzen 9 7950X", MemoryFormatted = "32 GB (2x16 GB)" };

        var currentVersion = "1.10.0";
        List<FleetEventOpenRgbController>? currentControllers = new()
        {
            new() { Detector = "ASUS Aura Motherboard", Type = 0, Zones = 2, Leds = 12 },
            new() { Detector = "Razer", Type = 6, VidPid = "1532:0099", Zones = 2, Leds = 11 },
        };

        var svc = MakeService(store, transport, sensors: sensors, clock: clock,
            openRgbSource: () => currentControllers,
            versionProvider: () => currentVersion);

        // First pass: delivers specs + OpenRGB controllers.
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Single(transport.Sent);
        Assert.Equal("1.10.0", transport.Sent[0].Version);
        Assert.Equal(2, transport.Sent[0].Specs!.OpenRgbControllers!.Count);

        // Second pass (unchanged, even after 2 days): zero traffic.
        clock.Advance(TimeSpan.FromDays(2));
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Single(transport.Sent);

        // Controller list changes (one controller dropped) -> 2 days have elapsed so sends immediately.
        currentControllers = new()
        {
            new() { Detector = "ASUS Aura Motherboard", Type = 0, Zones = 2, Leds = 12 },
        };
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Sent.Count);
        Assert.Single(transport.Sent[1].Specs!.OpenRgbControllers!);

        // Another change 6 hours later -> rate-limited (at most once per 24h per install).
        clock.Advance(TimeSpan.FromHours(6));
        currentControllers = new();
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Sent.Count);

        // 18 more hours pass (total 24h since last send) -> now allowed and delivers the empty list [].
        clock.Advance(TimeSpan.FromHours(18));
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(3, transport.Sent.Count);
        Assert.NotNull(transport.Sent[2].Specs!.OpenRgbControllers);
        Assert.Empty(transport.Sent[2].Specs!.OpenRgbControllers!);

        // Upgrade to new release 1.11.0 after 24h -> re-sends once for the new release even with same controllers.
        clock.Advance(TimeSpan.FromHours(24));
        currentVersion = "1.11.0";
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(4, transport.Sent.Count);
        Assert.Equal("1.11.0", transport.Sent[3].Version);
        Assert.NotNull(transport.Sent[3].Specs!.OpenRgbControllers);
    }

    [Fact]
    public async Task OpenRgb_not_ready_omits_field_without_consuming_daily_rate_limit()
    {
        var store = OptedInStore();
        var clock = new ManualClock();
        var transport = new FakeFleetEventTransport();
        var sensors = new StubSensors { Cpu = "AMD Ryzen 9 7950X", MemoryFormatted = "32 GB (2x16 GB)" };

        List<FleetEventOpenRgbController>? currentControllers = null; // disconnected / still detecting
        var svc = MakeService(store, transport, sensors: sensors, clock: clock,
            openRgbSource: () => currentControllers);

        // Pass 1: specs sends without openRgbControllers.
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Single(transport.Sent);
        Assert.Null(transport.Sent[0].Specs!.OpenRgbControllers);
        Assert.Equal("", store.Load().Telemetry.FleetOpenRgbSentAt);

        // Pass 2 (5 min later): OpenRGB finishes detecting -> sends immediately because rate limit wasn't consumed.
        clock.Advance(TimeSpan.FromMinutes(5));
        currentControllers = new() { new() { Detector = "Corsair Vengeance RGB", Type = 1, Zones = 1, Leds = 10 } };
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Sent.Count);
        Assert.Single(transport.Sent[1].Specs!.OpenRgbControllers!);
    }

    [Fact]
    public async Task Older_api_rejecting_openrgb_controllers_falls_back_to_plain_specs()
    {
        var store = OptedInStore();
        var sensors = new StubSensors { Cpu = "AMD Ryzen 9 7950X", MemoryFormatted = "32 GB (2x16 GB)" };
        var attempts = new List<bool>();
        var transport = new RejectOpenRgbTransport(attempts);
        var svc = MakeService(store, transport, sensors: sensors,
            openRgbSource: () => new() { new() { Detector = "ASUS Aura Motherboard", Type = 0, Zones = 1, Leds = 10 } });

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(new[] { true, false }, attempts);
        Assert.NotEqual("", store.Load().Telemetry.FleetSpecsHash);
        Assert.Equal("", store.Load().Telemetry.FleetOpenRgbHash);
    }

    private sealed class RejectOpenRgbTransport : IFleetEventTransport
    {
        private readonly List<bool> _hadOpenRgb;
        public RejectOpenRgbTransport(List<bool> hadOpenRgb) => _hadOpenRgb = hadOpenRgb;
        public Task<bool> SendAsync(FleetEventPayload payload, CancellationToken ct) =>
            Task.FromResult(PostAsync(payload, ct).Result == FleetSendResult.Delivered);
        public Task<FleetSendResult> PostAsync(FleetEventPayload payload, CancellationToken ct)
        {
            var has = payload.Specs?.OpenRgbControllers is not null;
            _hadOpenRgb.Add(has);
            return Task.FromResult(has ? FleetSendResult.Rejected : FleetSendResult.Delivered);
        }
    }

    [Fact]
    public void Specs_hash_covers_device_strings_only_when_a_device_reports_one()
    {
        var gpu = new[] { "GPU" };
        static FleetEventDevice Device(int pid, string? maker = null, string? product = null) =>
            new() { Vid = 1, Pid = pid, DeviceManufacturer = maker, DeviceProduct = product };
        string Hash(params FleetEventDevice[] devices) => FleetEventService.ComputeSpecsHash("CPU", gpu, 1, "Board", devices);
        // The hash an install delivered before device strings existed: ids only.
        var delivered = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join((char)0x1F, "CPU", "GPU", "1", "Board", "0001:0001,0001:0002", "", ""))));

        Assert.Equal(delivered, Hash(Device(1), Device(2)));
        var withStrings = Hash(Device(1, "Maker", "Product"), Device(2));
        Assert.NotEqual(delivered, withStrings);
        Assert.Equal(withStrings, Hash(Device(1, "Maker", "Product"), Device(2)));
        Assert.NotEqual(withStrings, Hash(Device(1, product: "Product"), Device(2)));
    }

    [Fact]
    public async Task Upgraded_install_resends_specs_once_for_its_device_strings()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var sensors = new StubSensors { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB", Motherboard = "Board A" };
        StubUsbEnumerator Bus(string product) => new()
        {
            Entries = { new UsbDeviceEntry { VendorId = 0x3402, ProductId = 0x0C07, Name = "Panel", ProductString = product } },
        };

        async Task Boot(string product)
        {
            var svc = MakeService(store, transport, sensors: sensors, usb: Bus(product));
            await svc.RunPendingRetriesAsync(CancellationToken.None);
            await svc.RunPendingRetriesAsync(CancellationToken.None);
        }

        await Boot("");
        await Boot("Panel");
        await Boot("Panel");

        Assert.Equal(2, transport.Sent.Count(p => p.Type == TelemetryEvents.Specs));
    }

    /// <summary>An older nexus-api: answers 400 to device strings, and optionally to the inventory keys too.</summary>
    private sealed class NoDeviceStringsApiTransport : IFleetEventTransport
    {
        private readonly bool _refusesInventory;
        public NoDeviceStringsApiTransport(bool refusesInventory) => _refusesInventory = refusesInventory;

        /// <summary>What each specs body carried when posted (the payload object is reused across retries).</summary>
        public List<(bool Strings, bool Inventory, bool OpenRgb)> Posts { get; } = new();

        public Task<bool> SendAsync(FleetEventPayload payload, CancellationToken ct) =>
            Task.FromResult(PostAsync(payload, ct).Result == FleetSendResult.Delivered);

        public Task<FleetSendResult> PostAsync(FleetEventPayload payload, CancellationToken ct)
        {
            var specs = payload.Specs!;
            var strings = specs.Devices.Any(d => d.DeviceManufacturer is not null || d.DeviceProduct is not null);
            var inventory = specs.RamModules is not null || specs.StorageDrives is not null;
            Posts.Add((strings, inventory, specs.OpenRgbControllers is not null));
            return Task.FromResult(strings || (_refusesInventory && inventory) ? FleetSendResult.Rejected : FleetSendResult.Delivered);
        }
    }

    private static StubSensors ReadySensors() =>
        new() { Cpu = "CPU A", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB (2x16)", Motherboard = "Board A" };

    private static StubUsbEnumerator OneDevice(string product = "", string instanceId = "") => new()
    {
        Entries = { new UsbDeviceEntry { VendorId = 0x3402, ProductId = 0x0C07, Name = "Panel", ProductString = product, DeviceInstanceId = instanceId } },
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Api_without_device_strings_still_receives_specs(bool hasInventory, bool refusesInventory)
    {
        var inventory = hasInventory ? SampleInventory("PART") : null;
        Func<List<FleetEventOpenRgbController>?> openRgb = () => new List<FleetEventOpenRgbController>();
        var store = OptedInStore();
        var transport = new NoDeviceStringsApiTransport(refusesInventory);
        var svc = MakeService(store, transport, sensors: ReadySensors(), usb: OneDevice("Panel"),
            inventory: inventory, openRgbSource: openRgb);

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        // What an install with the same hardware and no device strings stores against the same API.
        var reference = OptedInStore();
        await MakeService(reference, new NoDeviceStringsApiTransport(refusesInventory), sensors: ReadySensors(), usb: OneDevice(),
            inventory: inventory, openRgbSource: openRgb).RunPendingRetriesAsync(CancellationToken.None);

        (bool, bool, bool)[] expected = refusesInventory
            ? new[] { (true, true, true), (false, true, true), (false, true, false), (false, false, false) }
            : new[] { (true, hasInventory, true), (false, hasInventory, true) };
        Assert.Equal(expected, transport.Posts.ToArray());
        Assert.NotEqual("", store.Load().Telemetry.FleetSpecsHash);
        Assert.Equal(reference.Load().Telemetry.FleetSpecsHash, store.Load().Telemetry.FleetSpecsHash);

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(expected.Length, transport.Posts.Count);
    }

    /// <summary>A real string cache over a scripted hub read, counting how often the service asks.</summary>
    private sealed class ScriptedStrings : Nexus.Service.Devices.Detection.IUsbDeviceStrings
    {
        private readonly Nexus.Service.Devices.Detection.UsbDeviceStringCache _cache;
        public string? Answer;
        public long NowMs;
        public int Asked;
        public int HubReads;

        /// <summary>Hub answers for particular units; any other unit gets <see cref="Answer"/>.</summary>
        public Dictionary<string, string?> ByInstance { get; } = new();

        public ScriptedStrings(string? answer = null)
        {
            Answer = answer;
            _cache = new((id, _, _) =>
            {
                HubReads++;
                return new Nexus.Service.Devices.Detection.UsbHubRead(ByInstance.TryGetValue(id, out var own) ? own : Answer, false);
            }, _ => 1, () => NowMs);
        }

        public Nexus.Service.Devices.Detection.UsbDeviceLabels Read(UsbDeviceEntry entry)
        {
            Asked++;
            return _cache.Read(entry);
        }

        public async Task RunPasses(FleetEventService svc, int passes)
        {
            for (var i = 0; i < passes; i++)
            {
                await svc.RunPendingRetriesAsync(CancellationToken.None);
                NowMs += Nexus.Service.Devices.Detection.UsbDeviceStringCache.RetryAfterMs;
            }
        }
    }

    [Fact]
    public async Task Restart_against_an_old_api_posts_once_and_resends_nothing()
    {
        var store = OptedInStore();
        var transport = new NoDeviceStringsApiTransport(refusesInventory: false);
        await MakeService(store, transport, sensors: ReadySensors(), usb: OneDevice("Panel")).RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(2, transport.Posts.Count);

        var restarted = MakeService(store, transport, sensors: ReadySensors(), usb: OneDevice("Panel"));
        await restarted.RunPendingRetriesAsync(CancellationToken.None);
        await restarted.RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(3, transport.Posts.Count);
        Assert.True(transport.Posts[2].Strings);
        Assert.Empty(store.Load().Telemetry.FleetUsbStrings);
    }

    [Fact]
    public async Task Rereads_stop_when_the_cache_has_no_attempts_left()
    {
        var strings = new ScriptedStrings();
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport, sensors: ReadySensors(), usb: OneDevice(instanceId: "X"), usbStrings: strings);

        await strings.RunPasses(svc, 8);

        Assert.Equal(Nexus.Service.Devices.Detection.UsbDeviceStringCache.MaxAttempts, strings.HubReads);
        Assert.Equal(Nexus.Service.Devices.Detection.UsbDeviceStringCache.MaxAttempts, strings.Asked);
        Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs);
    }

    [Fact]
    public async Task Rejected_device_strings_are_not_reread()
    {
        var strings = new ScriptedStrings();
        var svc = MakeService(OptedInStore(), new NoDeviceStringsApiTransport(refusesInventory: false), sensors: ReadySensors(),
            usb: OneDevice("Panel", instanceId: "X"), usbStrings: strings);

        await strings.RunPasses(svc, 4);

        Assert.Equal(1, strings.Asked);
    }

    [Fact]
    public async Task Failed_manufacturer_read_still_sends_the_product()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport, sensors: ReadySensors(), usb: OneDevice("Panel", instanceId: "X"), usbStrings: new ScriptedStrings());

        await svc.RunPendingRetriesAsync(CancellationToken.None);

        var device = Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs).Specs!.Devices.Single();
        Assert.Equal(((string?)null, "Panel"), (device.DeviceManufacturer, device.DeviceProduct));
        var saved = Assert.Single(store.Load().Telemetry.FleetUsbStrings);
        Assert.Equal((0x3402, 0x0C07, (string?)null, "Panel"), (saved.Vid, saved.Pid, saved.Manufacturer, saved.Product));
    }

    [Fact]
    public async Task Failed_read_reuses_the_delivered_manufacturer_of_a_device_without_a_product()
    {
        var store = OptedInStore();
        await BootAndReadDelivered(store, "", new ScriptedStrings("Maker"));
        var hash = store.Load().Telemetry.FleetSpecsHash;
        var transport = new FakeFleetEventTransport();

        await MakeService(store, transport, sensors: ReadySensors(), usb: OneDevice(instanceId: "X"), usbStrings: new ScriptedStrings())
            .RunPendingRetriesAsync(CancellationToken.None);

        Assert.DoesNotContain(transport.Sent, p => p.Type == TelemetryEvents.Specs);
        Assert.Equal(hash, store.Load().Telemetry.FleetSpecsHash);
    }

    [Fact]
    public async Task Failed_read_on_a_later_boot_reuses_the_delivered_strings()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        List<FleetEventPayload> Specs() => transport.Sent.Where(p => p.Type == TelemetryEvents.Specs).ToList();
        Task Boot(string? answer, StubSensors sensors) =>
            MakeService(store, transport, sensors: sensors, usb: OneDevice("Panel", instanceId: "X"),
                usbStrings: new ScriptedStrings(answer)).RunPendingRetriesAsync(CancellationToken.None);

        await Boot("Maker", ReadySensors());
        var hash = store.Load().Telemetry.FleetSpecsHash;
        await Boot(null, ReadySensors());

        Assert.Single(Specs());
        Assert.Equal(hash, store.Load().Telemetry.FleetSpecsHash);

        await Boot(null, new StubSensors { Cpu = "CPU B", GpuModels = new[] { "GPU A" }, MemoryFormatted = "32 GB (2x16)", Motherboard = "Board A" });

        Assert.Equal(2, Specs().Count);
        var resent = Specs()[1].Specs!.Devices.Single();
        Assert.Equal(("Maker", "Panel"), (resent.DeviceManufacturer, resent.DeviceProduct));
        var json = System.Text.Json.JsonSerializer.Serialize(store.Load(), Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings);
        var back = System.Text.Json.JsonSerializer.Deserialize(json, Nexus.Service.Serialization.PersistenceJsonContext.Default.NexusSettings)!;
        Assert.Equal("Maker", back.Telemetry.FleetUsbStrings.Single().Manufacturer);
    }

    private static async Task<FleetEventDevice> BootAndReadDelivered(IConfigStore store, string product, ScriptedStrings strings, StubUsbEnumerator? usb = null)
    {
        var transport = new FakeFleetEventTransport();
        await MakeService(store, transport, sensors: ReadySensors(), usb: usb ?? OneDevice(product, instanceId: "X"), usbStrings: strings)
            .RunPendingRetriesAsync(CancellationToken.None);
        return Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs).Specs!.Devices.Single();
    }

    [Fact]
    public async Task Changed_strings_replace_the_remembered_ones()
    {
        var store = OptedInStore();
        await BootAndReadDelivered(store, "Panel", new ScriptedStrings("Old"));

        var device = await BootAndReadDelivered(store, "Panel", new ScriptedStrings("New"));

        Assert.Equal(("New", "Panel"), (device.DeviceManufacturer, device.DeviceProduct));
        Assert.Equal("New", store.Load().Telemetry.FleetUsbStrings.Single().Manufacturer);
    }

    [Fact]
    public async Task A_string_read_from_one_unit_wins_over_the_remembered_pair_when_another_unit_fails()
    {
        var store = OptedInStore();
        await BootAndReadDelivered(store, "Panel", new ScriptedStrings("Old"));
        var strings = new ScriptedStrings("New");
        strings.ByInstance["Y"] = null;
        var twoUnits = OneDevice("Panel", instanceId: "X");
        twoUnits.Entries.AddRange(OneDevice("Panel", instanceId: "Y").Entries);

        var device = await BootAndReadDelivered(store, "Panel", strings, twoUnits);

        Assert.Equal(("New", "Panel"), (device.DeviceManufacturer, device.DeviceProduct));
    }

    [Fact]
    public async Task A_changed_product_drops_the_remembered_manufacturer_when_its_read_fails()
    {
        var store = OptedInStore();
        await BootAndReadDelivered(store, "Panel", new ScriptedStrings("Maker"));

        var device = await BootAndReadDelivered(store, "Panel 2", new ScriptedStrings());

        Assert.Equal(((string?)null, "Panel 2"), (device.DeviceManufacturer, device.DeviceProduct));
        var saved = store.Load().Telemetry.FleetUsbStrings.Single();
        Assert.Equal(((string?)null, "Panel 2"), (saved.Manufacturer, saved.Product));
    }

    private static StubUsbEnumerator TwoUnits(string productX, string productY)
    {
        var units = OneDevice(productX, instanceId: "X");
        units.Entries.AddRange(OneDevice(productY, instanceId: "Y").Entries);
        return units;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_unit_that_was_read_supplies_the_pair_even_when_a_failed_unit_sorts_first(bool failedListedFirst)
    {
        var store = OptedInStore();
        await BootAndReadDelivered(store, "Alpha", new ScriptedStrings("Old"));
        var strings = new ScriptedStrings("New");
        strings.ByInstance["Y"] = null;

        var units = TwoUnits("Zulu", "Alpha");
        if (failedListedFirst)
            units.Entries.Reverse();

        var device = await BootAndReadDelivered(store, "", strings, units);

        Assert.Equal(("New", "Zulu"), (device.DeviceManufacturer, device.DeviceProduct));
    }

    [Fact]
    public async Task A_read_unit_without_a_manufacturer_is_not_given_the_remembered_one()
    {
        var store = OptedInStore();
        await BootAndReadDelivered(store, "Panel", new ScriptedStrings("Old"));
        var strings = new ScriptedStrings("");
        strings.ByInstance["Y"] = null;

        var device = await BootAndReadDelivered(store, "", strings, TwoUnits("Panel", "Panel"));

        Assert.Equal(((string?)null, "Panel"), (device.DeviceManufacturer, device.DeviceProduct));
    }

    [Theory]
    [InlineData("Zulu")]
    [InlineData("")]
    public async Task Boots_that_read_no_unit_keep_the_unit_delivered_before(string readProduct)
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        Task Boot(bool xReads)
        {
            var strings = new ScriptedStrings(xReads ? "Maker" : null);
            strings.ByInstance["Y"] = null;
            return MakeService(store, transport, sensors: ReadySensors(), usb: TwoUnits(readProduct, "Alpha"), usbStrings: strings)
                .RunPendingRetriesAsync(CancellationToken.None);
        }

        await Boot(xReads: true);
        await Boot(xReads: false);
        await Boot(xReads: true);

        var device = Assert.Single(transport.Sent, p => p.Type == TelemetryEvents.Specs).Specs!.Devices.Single();
        Assert.Equal("Maker", device.DeviceManufacturer);
        Assert.Equal(readProduct.Length == 0 ? null : readProduct, device.DeviceProduct);
    }

    [Fact]
    public async Task The_first_unit_read_on_a_later_pass_replaces_the_unread_model()
    {
        var strings = new ScriptedStrings();
        strings.ByInstance["Y"] = null;
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(OptedInStore(), transport, sensors: ReadySensors(), usb: TwoUnits("Panel", "Panel"), usbStrings: strings);

        await strings.RunPasses(svc, 1);
        strings.Answer = "Maker";
        await strings.RunPasses(svc, 4);

        var sent = transport.Sent.Where(p => p.Type == TelemetryEvents.Specs).Select(p => p.Specs!.Devices.Single().DeviceManufacturer).ToArray();
        Assert.Equal(new[] { null, "Maker" }, sent);
        // Y uses every attempt; X fails once and then reads.
        Assert.Equal(Nexus.Service.Devices.Detection.UsbDeviceStringCache.MaxAttempts + 2, strings.HubReads);
        var asked = strings.Asked;
        await strings.RunPasses(svc, 2);
        Assert.Equal(asked, strings.Asked);
    }

    [Fact]
    public async Task Delivered_strings_are_remembered_only_after_delivery()
    {
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport { Respond = _ => false };
        var svc = MakeService(store, transport, sensors: ReadySensors(), usb: OneDevice("Panel"));

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Empty(store.Load().Telemetry.FleetUsbStrings);

        transport.Respond = _ => true;
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal("Panel", store.Load().Telemetry.FleetUsbStrings.Single().Product);
    }

    [Fact]
    public async Task Failed_string_read_is_omitted_then_sent_once_when_a_later_pass_reads_it()
    {
        long nowMs = 0;
        string? answer = null;
        var cache = new Nexus.Service.Devices.Detection.UsbDeviceStringCache(
            (_, _, _) => new Nexus.Service.Devices.Detection.UsbHubRead(answer, false), _ => 1, () => nowMs);
        var store = OptedInStore();
        var transport = new FakeFleetEventTransport();
        var svc = MakeService(store, transport, sensors: ReadySensors(), usb: OneDevice(instanceId: "X"), usbStrings: cache);
        List<FleetEventPayload> Specs() => transport.Sent.Where(p => p.Type == TelemetryEvents.Specs).ToList();

        await svc.RunPendingRetriesAsync(CancellationToken.None);
        Assert.Null(Assert.Single(Specs()).Specs!.Devices[0].DeviceManufacturer);
        var reference = OptedInStore();
        await MakeService(reference, new FakeFleetEventTransport(), sensors: ReadySensors(), usb: OneDevice())
            .RunPendingRetriesAsync(CancellationToken.None);
        Assert.Equal(reference.Load().Telemetry.FleetSpecsHash, store.Load().Telemetry.FleetSpecsHash);

        answer = "Maker";
        nowMs = Nexus.Service.Devices.Detection.UsbDeviceStringCache.RetryAfterMs;
        await svc.RunPendingRetriesAsync(CancellationToken.None);
        await svc.RunPendingRetriesAsync(CancellationToken.None);

        Assert.Equal(2, Specs().Count);
        Assert.Equal("Maker", Specs()[1].Specs!.Devices[0].DeviceManufacturer);
    }
}
