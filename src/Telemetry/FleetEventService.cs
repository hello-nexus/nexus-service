using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Models.Sensors;
using Nexus.Service.Persistence;
using Nexus.Service.Sensors;
using Nexus.Service.Store;

namespace Nexus.Service.Telemetry;

/// <summary>Builds/delivers fleet events to nexus-api (system of record, persisted retry) and the usage sink (best-effort); <see cref="_gate"/> serializes the route and <see cref="FleetTelemetryWorker"/> call sites.</summary>
internal sealed class FleetEventService
{
    // Opted-out box: an undelivered opt_out this old is abandoned rather than retried forever.
    private static readonly TimeSpan OptOutRetryExpiry = TimeSpan.FromDays(7);

    // A box whose inventory read keeps failing stops reporting the remembered hardware after this long, rather than for ever.
    internal static readonly TimeSpan PersistedInventoryMaxAge = TimeSpan.FromDays(30);

    // OpenRGB controller updates are sent on change, bounded to at most once per day per install.
    internal static readonly TimeSpan OpenRgbMinResend = TimeSpan.FromHours(24);

    private readonly IConfigStore _store;
    private readonly IFleetEventTransport _transport;
    private readonly ITelemetry _telemetry;
    private readonly IReadOnlyList<ITelemetrySink> _sinks;
    private readonly SystemSpecsCollector _specs;
    private readonly IUsbEnumerator _usb;
    private readonly Nexus.Service.Devices.Detection.IUsbDeviceStrings? _usbStrings;
    private readonly Func<bool> _ibuypowerSystem;
    private readonly Func<HardwareInventory> _inventorySource;
    private readonly Func<List<FleetEventOpenRgbController>?>? _openRgbSource;
    private readonly Func<string> _versionProvider;
    private readonly TimeProvider _clock;
    // USB devices can enumerate late on a cold boot; specs snapshot the bus only after this delay.
    internal static readonly TimeSpan UsbSettleDelay = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _gate = new(1, 1);

    // Not persisted: USB set captured once per process after the bus settles; later passes reuse it so hot-plugging never changes the hash.
    private List<UsbDeviceEntry>? _bootUsb;
    private List<FleetEventDevice>? _bootDevices;

    // Not persisted: set when nexus-api answered Bad Request to the device strings; later passes in this process skip them, a restart tries again.
    private bool _deviceStringsRejected;

    // Not persisted: RAM module and drive identity read once per process, so a flaky re-read can never flip the hash.
    private HardwareInventory? _inventory;

    // Not persisted: set when nexus-api answered Bad Request to the inventory keys; later passes in this process skip them, a restart tries again.
    private bool _inventoryRejected;

    // Not persisted: set when nexus-api answered Bad Request to openRgbControllers; later passes in this process skip it, a restart tries again.
    private bool _openRgbRejected;
    private readonly DateTimeOffset _startedAt;
    private readonly TimeSpan _usbSettle;

    // Not persisted: caps the install event's usage-sink leg to one attempt per process lifetime, independent of nexus-api retries.
    private bool _usageInstallAttempted;

    // Not persisted: last consent-transition type the usage sink was attempted for; a retry of the same type skips it, a new type gets its own attempt.
    private string? _usageConsentAttemptedFor;

    public FleetEventService(
        IConfigStore store,
        IFleetEventTransport transport,
        ITelemetry telemetry,
        IEnumerable<ITelemetrySink> sinks,
        SystemSpecsCollector specs,
        IUsbEnumerator usb,
        HardwareAppCatalog hardware,
        Nexus.Service.Lighting.Rgb.RgbBridge? rgbBridge = null,
        Nexus.Service.Devices.Detection.IUsbDeviceStrings? usbStrings = null)
        : this(store, transport, telemetry, sinks, specs, usb,
            () => hardware.IsMatched(HardwareAppCatalog.IbuypowerAppId), TimeProvider.System,
            inventorySource: HardwareInventoryCollector.GetCached,
            openRgbSource: rgbBridge is null
                ? null
                : () => rgbBridge.IsConnected && !rgbBridge.IsRescanning
                    ? FleetOpenRgbCollector.Collect(rgbBridge.Devices)
                    : null,
            usbStrings: usbStrings)
    {
    }

    internal FleetEventService(
        IConfigStore store,
        IFleetEventTransport transport,
        ITelemetry telemetry,
        IEnumerable<ITelemetrySink> sinks,
        SystemSpecsCollector specs,
        IUsbEnumerator usb,
        Func<bool> ibuypowerSystem,
        TimeProvider clock,
        TimeSpan? usbSettle = null,
        Func<HardwareInventory>? inventorySource = null,
        Func<List<FleetEventOpenRgbController>?>? openRgbSource = null,
        Func<string>? versionProvider = null,
        Nexus.Service.Devices.Detection.IUsbDeviceStrings? usbStrings = null)
    {
        _usbStrings = usbStrings;
        _inventorySource = inventorySource ?? (() => HardwareInventory.Empty);
        _openRgbSource = openRgbSource;
        _versionProvider = versionProvider ?? (() => BuildInfo.Version);
        _startedAt = clock.GetUtcNow();
        _usbSettle = usbSettle ?? UsbSettleDelay;
        _store = store;
        _transport = transport;
        _telemetry = telemetry;
        _sinks = sinks.Where(s => s.Enabled).ToArray();
        _specs = specs;
        _usb = usb;
        _ibuypowerSystem = ibuypowerSystem;
        _clock = clock;
    }

    /// <summary>One retry pass: consent event first regardless of consent state (the opt-out exception), then install and specs only while opted in.</summary>
    public async Task RunPendingRetriesAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pending = _store.Load().Telemetry.FleetPendingConsentEvent;
            if (!string.IsNullOrEmpty(pending))
                await DeliverConsentTransitionCoreAsync(pending, ct).ConfigureAwait(false);

            if (!_store.Load().Telemetry.CollectAnonymousData)
                return;

            if (!_store.Load().Telemetry.FleetInstallDelivered)
                await DeliverInstallAsync(ct).ConfigureAwait(false);

            // Every pass, not just boot: SystemProfileService can latch FleetY70Seen mid-session.
            await MaybeDeliverSpecsAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Delivers the opt_out/opt_in event; the caller already persisted the pending marker before flipping CollectAnonymousData.</summary>
    public async Task DeliverConsentTransitionAsync(string type, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DeliverConsentTransitionCoreAsync(type, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DeliverConsentTransitionCoreAsync(string type, CancellationToken ct)
    {
        var installId = InstallIdentity.ResolveStored(_store);
        if (installId is null)
        {
            // No install id was ever minted (opted out before anything else ran) - nothing to attribute this to.
            ClearPendingConsentEvent();
            return;
        }

        // Bounded only for opt_out: an opted-in box still heartbeats, so opt_in retries unbounded.
        if (type == TelemetryEvents.OptOut && HasOptOutExpired())
        {
            Console.Error.WriteLine("[fleet-event] opt_out undelivered after 7 days, giving up");
            ClearPendingConsentEvent();
            return;
        }

        var payload = BuildEnvelope(type, installId);
        var delivered = await _transport.SendAsync(payload, ct).ConfigureAwait(false);

        if (_usageConsentAttemptedFor != type)
        {
            _usageConsentAttemptedFor = type;
            if (type == TelemetryEvents.OptOut)
            {
                // Both consent gates are closed here (flag already false) - send directly to each sink, bypassing Capture.
                var ev = new TelemetryEvent
                {
                    Name = TelemetryEvents.OptOut,
                    Timestamp = DateTimeOffset.UtcNow,
                    Properties = new[] { new KeyValuePair<string, object?>("version", payload.Version) },
                };
                foreach (var sink in _sinks)
                {
                    try { await sink.SendAsync(installId, new[] { ev }, ct).ConfigureAwait(false); }
                    catch (Exception ex) { Console.Error.WriteLine($"[fleet-event] opt_out sink failed: {ex.Message}"); }
                }
            }
            else
            {
                // opt_in: CollectAnonymousData is already true, so the normal Capture pipeline is open.
                _telemetry.Capture(type, ("version", payload.Version));
            }
        }

        if (delivered)
        {
            // Compare-and-clear: only drop the marker if it still names this delivered type - a newer toggle may have overwritten it mid-flight.
            _store.Update(s =>
            {
                if (s.Telemetry.FleetPendingConsentEvent == type)
                {
                    s.Telemetry.FleetPendingConsentEvent = "";
                    s.Telemetry.FleetPendingConsentSince = "";
                }
            });
        }
    }

    private bool HasOptOutExpired()
    {
        var since = _store.Load().Telemetry.FleetPendingConsentSince;
        return DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var armedAt)
            && _clock.GetUtcNow() - armedAt >= OptOutRetryExpiry;
    }

    private void ClearPendingConsentEvent() => _store.Update(s =>
    {
        s.Telemetry.FleetPendingConsentEvent = "";
        s.Telemetry.FleetPendingConsentSince = "";
    });

    private async Task DeliverInstallAsync(CancellationToken ct)
    {
        var installId = InstallIdentity.Resolve(_store);
        if (installId is null)
            return;

        var payload = BuildEnvelope(TelemetryEvents.Install, installId);
        var delivered = await _transport.SendAsync(payload, ct).ConfigureAwait(false);

        if (!_usageInstallAttempted)
        {
            _usageInstallAttempted = true;
            _telemetry.Capture(TelemetryEvents.Install, ("version", payload.Version), ("os", payload.Os));
        }

        if (delivered)
            _store.Update(s => s.Telemetry.FleetInstallDelivered = true);
    }

    private async Task MaybeDeliverSpecsAsync(CancellationToken ct)
    {
        var installId = InstallIdentity.Resolve(_store);
        if (installId is null)
            return;

        var specs = await _specs.GetAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(specs.Processor) && string.IsNullOrWhiteSpace(specs.GraphicsCard))
            return; // not ready yet (cold boot) - retry next pass.

        // Devices enumerate late on a cold boot; wait for the bus before taking the one snapshot.
        if (_bootDevices is null && _clock.GetUtcNow() - _startedAt < _usbSettle)
            return;

        // Chips, never the maker-prefixed display string, so the fleet gpu key does not move when a board becomes readable.
        var gpu = (specs.GpuCards.Count > 0
                ? specs.GpuCards.Select(c => c.Chip)
                : specs.GraphicsCard.Split(" + ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .OrderBy(g => g, StringComparer.Ordinal)
            .ToArray();
        var persisted = _store.Load().Telemetry;
        var gpuReadEmpty = gpu.Length == 0;
        var gpuList = ResolveGpu(gpu, persisted.FleetGpu);
        gpu = gpuList;
        var gpuCards = ResolveGpuCards(specs.GpuCards, gpuReadEmpty, persisted.FleetGpuCards);
        PersistGpuCards(gpuCards, persisted);
        var ramBytes = ResolveRam(specs.Memory, OperatingSystem.IsWindows(), persisted.FleetRamBytes);
        if (ramBytes == 0)
            return; // no RAM figure of any kind yet; never send or hash 0.
        var gpuJoined = string.Join(" + ", gpu);
        if (ramBytes != persisted.FleetRamBytes || gpuJoined != persisted.FleetGpu)
        {
            // Persist only DIMM-detail RAM and a non-empty GPU list.
            var keepGpu = gpu.Length > 0 ? gpuJoined : persisted.FleetGpu;
            var dimm = HasDimmDetail(specs.Memory, OperatingSystem.IsWindows());
            _store.Update(s =>
            {
                if (gpu.Length > 0) s.Telemetry.FleetGpu = keepGpu;
                if (dimm) s.Telemetry.FleetRamBytes = ramBytes;
            });
        }

        var boot = BootDevices(persisted.FleetUsbStrings);
        var devices = _deviceStringsRejected
            ? WithoutDeviceStrings(boot)
            : WithLastDeliveredStrings(boot, persisted.FleetUsbStrings);
        var y70Seen = _store.Load().Telemetry.FleetY70Seen;
        var ibuypowerSystem = _ibuypowerSystem();
        // The platform read happens once per process; an empty one falls back to the last good inventory instead of erasing it server-side.
        if (_inventory is null)
        {
            var read = _inventorySource();
            var now = _clock.GetUtcNow();
            _inventory = ResolveInventory(read, persisted, now);
            PersistInventory(_inventory, persisted, read.RamModules.Count > 0 ? now : null, read.Drives.Count > 0 ? now : null);
        }
        var inventory = _inventory;
        // After a Bad Request the specs go without the inventory keys, and the hash must not claim they were delivered.
        var hashedInventory = _inventoryRejected ? HardwareInventory.Empty : inventory;
        var hashedGpuCards = _inventoryRejected ? null : gpuCards;
        var hash = ComputeSpecsHash(specs.Processor, gpu, ramBytes, specs.Motherboard, devices, y70Seen, ibuypowerSystem, hashedInventory, hashedGpuCards);
        var currentTelemetry = _store.Load().Telemetry;
        var specsChanged = hash != currentTelemetry.FleetSpecsHash;

        var nowUtc = _clock.GetUtcNow();
        var version = _versionProvider();
        var openRgb = _openRgbRejected ? null : _openRgbSource?.Invoke();
        var openRgbHash = openRgb is null ? null : ComputeOpenRgbHash(version, openRgb);
        var attachOpenRgb = openRgbHash is not null
            && openRgbHash != currentTelemetry.FleetOpenRgbHash
            && IsOpenRgbRateAllowed(currentTelemetry.FleetOpenRgbSentAt, nowUtc);

        if (!specsChanged && !attachOpenRgb)
            return; // unchanged since the last successful send (or OpenRGB change rate-limited).

        var payload = BuildEnvelope(TelemetryEvents.Specs, installId);
        payload.Specs = new FleetEventSpecs
        {
            Cpu = specs.Processor,
            Gpu = gpu,
            RamBytes = ramBytes,
            Motherboard = specs.Motherboard,
            Devices = devices,
            Y70Seen = y70Seen,
            IbuypowerSystem = ibuypowerSystem,
            OpenRgbControllers = attachOpenRgb ? openRgb : null,
        };
        if (!_inventoryRejected)
        {
            AttachInventory(payload.Specs, inventory);
            payload.Specs.GpuCards = gpuCards.Count > 0 ? gpuCards.Select(c => c.ForUpload()).ToList() : null;
        }

        var result = await _transport.PostAsync(payload, ct).ConfigureAwait(false);
        if (result == FleetSendResult.Rejected && !_deviceStringsRejected && devices.Any(HasDeviceStrings))
        {
            // The newest keys go first, so an older nexus-api refusing them never marks OpenRGB or inventory as rejected.
            _deviceStringsRejected = true;
            devices = WithoutDeviceStrings(devices);
            payload.Specs.Devices = devices;
            hash = ComputeSpecsHash(specs.Processor, gpu, ramBytes, specs.Motherboard, devices, y70Seen, ibuypowerSystem, hashedInventory, hashedGpuCards);
            specsChanged = hash != currentTelemetry.FleetSpecsHash;
            if (!specsChanged && !attachOpenRgb)
                return;
            result = await _transport.PostAsync(payload, ct).ConfigureAwait(false);
        }
        if (result == FleetSendResult.Rejected && attachOpenRgb && !_openRgbRejected)
        {
            // An older nexus-api refuses openRgbControllers with Bad Request; strip it so specs still update when changed.
            _openRgbRejected = true;
            attachOpenRgb = false;
            payload.Specs.OpenRgbControllers = null;
            if (!specsChanged)
                return;
            result = await _transport.PostAsync(payload, ct).ConfigureAwait(false);
        }
        if (result == FleetSendResult.Rejected && !_inventoryRejected && inventory.PopulatedModules + inventory.Drives.Count + gpuCards.Count > 0)
        {
            // An older nexus-api refuses the unknown keys with Bad Request; resend once without them so cpu, gpu and devices still update.
            _inventoryRejected = true;
            AttachInventory(payload.Specs, HardwareInventory.Empty);
            payload.Specs.GpuCards = null;
            hash = ComputeSpecsHash(specs.Processor, gpu, ramBytes, specs.Motherboard, devices, y70Seen, ibuypowerSystem, HardwareInventory.Empty);
            result = await _transport.PostAsync(payload, ct).ConfigureAwait(false);
        }
        if (result != FleetSendResult.Delivered)
            return;

        _store.Update(s =>
        {
            s.Telemetry.FleetSpecsHash = hash;
            // A refused run delivered no strings, so the remembered ones stand.
            if (!_deviceStringsRejected)
            {
                s.Telemetry.FleetUsbStrings = devices.Where(HasDeviceStrings)
                    .Select(d => new FleetUsbModelStrings { Vid = d.Vid, Pid = d.Pid, Manufacturer = d.DeviceManufacturer, Product = d.DeviceProduct })
                    .ToList();
            }
            if (attachOpenRgb && openRgbHash is not null)
            {
                s.Telemetry.FleetOpenRgbHash = openRgbHash;
                s.Telemetry.FleetOpenRgbSentAt = nowUtc.ToString("O", CultureInfo.InvariantCulture);
            }
        });
        if (specsChanged)
        {
            _telemetry.Capture(TelemetryEvents.Specs,
                ("cpu", specs.Processor), ("gpu", gpu), ("ram_bytes", ramBytes), ("motherboard", specs.Motherboard));
        }
    }

    /// <summary>The boot snapshot; a model whose string read failed is collected again from the same entries while the read can still be repeated.</summary>
    private List<FleetEventDevice> BootDevices(IReadOnlyList<FleetUsbModelStrings> lastDelivered)
    {
        _bootUsb ??= _usb.Enumerate();
        if (_bootDevices is null)
            return _bootDevices = FleetDeviceCollector.Collect(_bootUsb, _usbStrings, lastDelivered);
        if (_deviceStringsRejected || !_bootDevices.Any(d => d.DeviceReadRetryable))
            return _bootDevices;

        var reread = FleetDeviceCollector.Collect(_bootUsb, _usbStrings, lastDelivered).ToDictionary(d => (d.Vid, d.Pid));
        // Replaced by a complete read, or by the first read of any unit, so a string already read is never taken back.
        return _bootDevices = _bootDevices
            .Select(d =>
            {
                if (!d.DeviceReadRetryable || !reread.TryGetValue((d.Vid, d.Pid), out var fresh))
                    return d;
                if (!fresh.DeviceReadFailed || (d.DeviceUnread && !fresh.DeviceUnread))
                    return fresh;
                d.DeviceReadRetryable = fresh.DeviceReadRetryable;
                return d;
            })
            .ToList();
    }

    /// <summary>A model no unit of which was read takes its manufacturer from the last delivery, only for the same product (or none both times); strings read this run always win.</summary>
    private static List<FleetEventDevice> WithLastDeliveredStrings(List<FleetEventDevice> devices, IReadOnlyList<FleetUsbModelStrings> delivered) =>
        devices.Select(d => d.DeviceUnread
            && delivered.FirstOrDefault(m => m.Vid == d.Vid && m.Pid == d.Pid) is { } last
            && last.Product == d.DeviceProduct
            ? new FleetEventDevice
            {
                Vid = d.Vid,
                Pid = d.Pid,
                Name = d.Name,
                Manufacturer = d.Manufacturer,
                DeviceManufacturer = last.Manufacturer,
                DeviceProduct = d.DeviceProduct,
            }
            : d).ToList();

    private static bool HasDeviceStrings(FleetEventDevice device) =>
        device.DeviceManufacturer is not null || device.DeviceProduct is not null;

    private static List<FleetEventDevice> WithoutDeviceStrings(IEnumerable<FleetEventDevice> devices) =>
        devices.Select(d => new FleetEventDevice { Vid = d.Vid, Pid = d.Pid, Name = d.Name, Manufacturer = d.Manufacturer }).ToList();

    /// <summary>Discrete cards with a readable subsystem vendor, sorted and capped; a read with no GPUs at all reuses the remembered list, a read with GPUs but no boards sends none.</summary>
    internal static IReadOnlyList<FleetEventGpuCard> ResolveGpuCards(IReadOnlyList<GpuCard> read, bool gpuReadEmpty, IReadOnlyList<FleetEventGpuCard> persisted)
    {
        if (gpuReadEmpty)
            return persisted;
        return read
            .Where(c => GpuBoardPartners.IsPlausibleVendorId(c.SubsystemVendorId))
            .OrderBy(c => c.Chip, StringComparer.Ordinal)
            .ThenBy(c => c.SubsystemVendorId)
            .ThenBy(c => c.SubsystemDeviceId)
            .Take(FleetEventGpuCard.MaxCards)
            .Select(FleetEventGpuCard.From)
            .ToList();
    }

    private void PersistGpuCards(IReadOnlyList<FleetEventGpuCard> cards, TelemetrySettings persisted)
    {
        if (cards.Count == 0 || GpuCardSignature(cards) == GpuCardSignature(persisted.FleetGpuCards))
            return;
        _store.Update(s => s.Telemetry.FleetGpuCards = cards.ToList());
    }

    private static string GpuCardSignature(IEnumerable<FleetEventGpuCard> cards) =>
        string.Join(';', cards.Select(c => string.Join('|', c.Chip, c.Maker, c.SubsystemVendorId, c.SubsystemDeviceId)));

    private static void AttachInventory(FleetEventSpecs specs, HardwareInventory inventory)
    {
        specs.RamModuleCount = inventory.PopulatedModules > 0 ? inventory.PopulatedModules : null;
        specs.RamModules = inventory.RamModules.Count > 0 ? inventory.RamModules.Select(m => m.ForUpload()).ToList() : null;
        specs.StorageDrives = inventory.Drives.Count > 0 ? inventory.Drives.Select(d => d.ForUpload()).ToList() : null;
    }

    /// <summary>
    /// A non-empty read wins; an empty list reuses the last persisted one, list by list, until that list is older than
    /// <see cref="PersistedInventoryMaxAge"/> since the last read that returned it.
    /// </summary>
    internal static HardwareInventory ResolveInventory(HardwareInventory current, TelemetrySettings persisted, DateTimeOffset now)
    {
        var ramUsable = Fresh(persisted.FleetRamReadAt, now);
        var drivesUsable = Fresh(persisted.FleetDrivesReadAt, now);
        var ram = current.RamModules.Count > 0 ? current.RamModules : ramUsable ? persisted.FleetRamModules : current.RamModules;
        var total = current.RamModules.Count > 0 ? current.PopulatedModules : ramUsable ? persisted.FleetRamModuleTotal : 0;
        var drives = current.Drives.Count > 0 ? current.Drives : drivesUsable ? persisted.FleetDrives : current.Drives;
        return new HardwareInventory(ram, drives, total);
    }

    private static bool Fresh(string stamp, DateTimeOffset now) =>
        DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var readAt) && now - readAt < PersistedInventoryMaxAge;

    private void PersistInventory(HardwareInventory inventory, TelemetrySettings persisted, DateTimeOffset? ramReadAt, DateTimeOffset? drivesReadAt)
    {
        var none = Array.Empty<FleetEventDrive>();
        var noModules = Array.Empty<FleetEventRamModule>();
        var ramChanged = inventory.RamModules.Count > 0
            && InventorySignature(new HardwareInventory(inventory.RamModules, none, inventory.PopulatedModules))
                != InventorySignature(new HardwareInventory(persisted.FleetRamModules, none, persisted.FleetRamModuleTotal));
        var drivesChanged = inventory.Drives.Count > 0
            && InventorySignature(new HardwareInventory(noModules, inventory.Drives)) != InventorySignature(new HardwareInventory(noModules, persisted.FleetDrives));
        if (!ramChanged && !drivesChanged && ramReadAt is null && drivesReadAt is null)
            return;
        _store.Update(s =>
        {
            if (ramReadAt is not null)
                s.Telemetry.FleetRamReadAt = ramReadAt.Value.ToString("O", CultureInfo.InvariantCulture);
            if (drivesReadAt is not null)
                s.Telemetry.FleetDrivesReadAt = drivesReadAt.Value.ToString("O", CultureInfo.InvariantCulture);
            if (ramChanged)
            {
                s.Telemetry.FleetRamModules = inventory.RamModules.ToList();
                s.Telemetry.FleetRamModuleTotal = inventory.PopulatedModules;
            }
            if (drivesChanged)
                s.Telemetry.FleetDrives = inventory.Drives.ToList();
        });
    }

    private static string InventorySignature(HardwareInventory inventory) =>
        string.Join('~', inventory.PopulatedModules,
            string.Join(';', inventory.RamModules.Select(m => string.Join('|', m.Manufacturer, m.ManufacturerId, m.PartNumber, m.CapacityBytes, m.ConfiguredSpeedMts, m.RatedSpeedMts, m.Generation)).OrderBy(x => x, StringComparer.Ordinal)),
            string.Join(';', inventory.Drives.Select(d => string.Join('|', d.Model, d.Vendor, d.CapacityBytes, d.Bus, d.Media)).OrderBy(x => x, StringComparer.Ordinal)));

    // On Windows the DIMM query appends a parenthesized stick layout; without it the string is the OS-usable total from the sensor fallback. Other platforms accept any figure.
    internal static bool HasDimmDetail(string memory, bool requireDimmDetail) =>
        !requireDimmDetail || memory.Contains('(');

    internal static long ParseRamBytes(string memory) =>
        SystemProfileService.ParseRamGb(memory) is int gb and > 0 ? (long)gb * 1024 * 1024 * 1024 : 0;

    /// <summary>
    /// The RAM figure to send. A DIMM total wins and is remembered; a read without DIMM detail reuses the remembered
    /// total so it cannot alternate with the OS-usable figure; with nothing remembered the usable figure is used as-is.
    /// 0 means no figure at all.
    /// </summary>
    internal static long ResolveRam(string memory, bool requireDimmDetail, long persistedDimmBytes)
    {
        var current = ParseRamBytes(memory);
        if (current > 0 && HasDimmDetail(memory, requireDimmDetail))
            return current;
        return persistedDimmBytes > 0 ? persistedDimmBytes : current;
    }

    /// <summary>A non-empty read wins; an empty one reuses the remembered list, else stays empty.</summary>
    internal static string[] ResolveGpu(string[] current, string persisted) =>
        current.Length > 0
            ? current
            : persisted.Split(" + ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private FleetEventPayload BuildEnvelope(string type, string installId) => new()
    {
        InstallId = installId,
        Type = type,
        DeviceType = "desktop",
        Version = _versionProvider(),
        Os = TelemetryPlatform.OsTag(),
        OsVersion = RuntimeInformation.OSDescription,
        Arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
    };

    internal static bool IsOpenRgbRateAllowed(string sentAt, DateTimeOffset now) =>
        !DateTimeOffset.TryParse(sentAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last)
        || now - last >= OpenRgbMinResend;

    internal static string ComputeOpenRgbHash(string version, IReadOnlyList<FleetEventOpenRgbController> controllers)
    {
        var input = string.Join((char)0x1F, version, FleetOpenRgbCollector.Signature(controllers));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes);
    }

    // Unit-separator delimiter stops a field containing it from colliding two summaries into one hash.
    internal static string ComputeSpecsHash(string cpu, IReadOnlyList<string> gpu, long ramBytes, string motherboard,
        IReadOnlyList<FleetEventDevice>? devices = null, bool y70Seen = false, bool ibuypowerSystem = false,
        HardwareInventory? inventory = null, IReadOnlyList<FleetEventGpuCard>? gpuCards = null)
    {
        var deviceIds = devices is null
            ? ""
            : string.Join(',', devices.Select(d => $"{d.Vid:x4}:{d.Pid:x4}"));
        var input = string.Join((char)0x1F, cpu, string.Join((char)0x1F, gpu), ramBytes.ToString(), motherboard, deviceIds,
            y70Seen ? "y70" : "", ibuypowerSystem ? "ibp" : "");
        // Appended only when present so an install without inventory keeps the hash it already delivered and is not re-sent.
        if (inventory is not null && (inventory.PopulatedModules > 0 || inventory.Drives.Count > 0))
        {
            var ram = inventory.RamModules.Select(m => string.Join('|', m.Manufacturer, m.ManufacturerId, m.PartNumber,
                m.CapacityBytes, m.ConfiguredSpeedMts, m.RatedSpeedMts, m.Generation)).OrderBy(x => x, StringComparer.Ordinal);
            var drives = inventory.Drives.Select(d => string.Join('|', d.Model, d.Vendor, d.CapacityBytes, d.Bus, d.Media))
                .OrderBy(x => x, StringComparer.Ordinal);
            input = string.Join((char)0x1F, input, "ram:" + inventory.PopulatedModules + string.Join(';', ram), "drv:" + string.Join(';', drives));
        }
        // Same rule as the inventory: absent changes nothing, so an install without readable boards keeps its delivered hash.
        if (gpuCards is { Count: > 0 })
            input = string.Join((char)0x1F, input, "gpc:" + GpuCardSignature(gpuCards));
        // Same rule again: only an install whose devices report descriptor strings is re-sent for them.
        var deviceStrings = devices?
            .Where(HasDeviceStrings)
            .Select(d => string.Join('|', $"{d.Vid:x4}:{d.Pid:x4}", d.DeviceManufacturer, d.DeviceProduct))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        if (deviceStrings is { Length: > 0 })
            input = string.Join((char)0x1F, input, "usb:" + string.Join(';', deviceStrings));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes);
    }
}
