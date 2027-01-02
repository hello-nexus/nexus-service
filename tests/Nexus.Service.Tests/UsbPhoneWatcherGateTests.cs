using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AdvancedSharpAdbClient.Models;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// The gate every UsbPhoneWatcher tick passes before any adb call: a PC with no
/// paired Android phone must never list devices or start adb-server, whatever is on USB.
/// </summary>
public class UsbPhoneWatcherGateTests
{
    private const int OnePlusVid = 0x22D9;
    private const int AsusVid = 0x0B05;

    // What the Android app stores: the phone's own name and OkHttp's default UA.
    private static PanelPhoneSessionToken AndroidAppSession() => Session("Pixel 8", "okhttp/4.12.0");
    private static PanelPhoneSessionToken AndroidBrowserSession() =>
        Session("Android phone", "Mozilla/5.0 (Linux; Android 14; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Mobile Safari/537.36");
    private static PanelPhoneSessionToken IosAppSession() => Session("iPhone", "Nexus/412 CFNetwork/1568.300.101 Darwin/24.2.0");
    private static PanelPhoneSessionToken MacBrowserSession() =>
        Session("Mac", "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.2 Safari/605.1.15");

    private static PanelPhoneSessionToken Session(string deviceType, string userAgent) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = deviceType,
        DeviceType = deviceType,
        UserAgent = userAgent,
        CreatedAt = 1,
        LastSeenAt = 1,
    };

    private sealed class FixedUsb : IUsbEnumerator
    {
        private readonly List<UsbDeviceEntry> _entries = new();
        public FixedUsb(params int[] vids)
        {
            foreach (var vid in vids)
                _entries.Add(new UsbDeviceEntry { VendorId = vid, ProductId = 0x2769 });
        }
        public List<UsbDeviceEntry> Enumerate() => new(_entries);
    }

    private sealed class InMemoryConfigStore : IConfigStore
    {
        private readonly NexusSettings _settings = new();

        public string SettingsPath => ":memory:";
        public NexusSettings Load() => _settings;
        public void Update(Action<NexusSettings> mutator) { mutator(_settings); OnChanged?.Invoke(); }
        public void Reload() { }
        public void FlushNow() { }
        public event Action? OnChanged;
    }

    private sealed class AdbCounter
    {
        public int ListCalls;
        public int StartCalls;
        public bool ListThrows;

        public Task<IEnumerable<DeviceData>> List(CancellationToken ct)
        {
            ListCalls++;
            if (ListThrows) throw new SocketException((int)SocketError.ConnectionRefused);
            return Task.FromResult<IEnumerable<DeviceData>>(Array.Empty<DeviceData>());
        }

        public bool Start()
        {
            StartCalls++;
            return true;
        }
    }

    private static InMemoryConfigStore Store(params PanelPhoneSessionToken[] sessions)
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Auth!.PanelPhoneSessions.AddRange(sessions));
        return store;
    }

    private static UsbPhoneWatcher Watcher(InMemoryConfigStore store, int[] vids, AdbCounter? adb = null)
    {
        adb ??= new AdbCounter();
        return new UsbPhoneWatcher(
            new PhoneTunnelPorts(null, null),
            new HardwarePresence(new FixedUsb(vids)),
            store,
            adb.List,
            adb.Start);
    }

    [Fact]
    public void NoPairedPhone_AndroidPhonePresent_NoAdb()
        => Assert.False(Watcher(Store(), new[] { OnePlusVid }).ShouldEngageAdb());

    [Fact]
    public void NoPairedPhone_AsusDevicePresent_NoAdb()
        => Assert.False(Watcher(Store(), new[] { AsusVid }).ShouldEngageAdb());

    [Fact]
    public void NoPairedPhone_EmptyEnumeration_NoAdb()
        => Assert.False(Watcher(Store(), Array.Empty<int>()).ShouldEngageAdb());

    [Fact]
    public void NoAuthSection_NoAdb()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Auth = null);
        Assert.False(Watcher(store, new[] { OnePlusVid }).ShouldEngageAdb());
    }

    [Fact]
    public void AndroidAppSession_AndroidPhonePresent_Engages()
        => Assert.True(Watcher(Store(AndroidAppSession()), new[] { OnePlusVid }).ShouldEngageAdb());

    [Fact]
    public void AndroidBrowserSession_AndroidPhonePresent_Engages()
        => Assert.True(Watcher(Store(AndroidBrowserSession()), new[] { OnePlusVid }).ShouldEngageAdb());

    [Fact]
    public void AndroidSession_OnlyAsusDevicePresent_NoAdb()
        => Assert.False(Watcher(Store(AndroidAppSession()), new[] { AsusVid }).ShouldEngageAdb());

    [Fact]
    public void AndroidSession_EmptyEnumeration_Engages()
        => Assert.True(Watcher(Store(AndroidAppSession()), Array.Empty<int>()).ShouldEngageAdb());

    [Fact]
    public void AppleAndDesktopSessionsOnly_AndroidPhonePresent_NoAdb()
        => Assert.False(Watcher(Store(IosAppSession(), MacBrowserSession()), new[] { OnePlusVid }).ShouldEngageAdb());

    [Fact]
    public void RemoteControlOff_AndroidSession_NoAdb()
    {
        var store = Store(AndroidAppSession());
        store.Update(s => s.Auth!.RemoteControlEnabled = false);
        Assert.False(Watcher(store, new[] { OnePlusVid }).ShouldEngageAdb());
    }

    [Fact]
    public async Task Tick_NoPairedPhone_AndroidPhonePresent_MakesNoAdbCalls()
    {
        var adb = new AdbCounter();
        await Watcher(Store(), new[] { OnePlusVid }, adb).TickAsync(CancellationToken.None);
        Assert.Equal(0, adb.ListCalls);
        Assert.Equal(0, adb.StartCalls);
    }

    [Fact]
    public async Task Tick_IphoneOnlySession_AndroidPhonePresent_MakesNoAdbCalls()
    {
        var adb = new AdbCounter { ListThrows = true };
        await Watcher(Store(IosAppSession()), new[] { OnePlusVid }, adb).TickAsync(CancellationToken.None);
        Assert.Equal(0, adb.ListCalls);
        Assert.Equal(0, adb.StartCalls);
    }

    [Fact]
    public async Task Tick_AndroidSession_AndroidPhonePresent_ListsDevices()
    {
        var adb = new AdbCounter();
        await Watcher(Store(AndroidAppSession()), new[] { OnePlusVid }, adb).TickAsync(CancellationToken.None);
        Assert.Equal(1, adb.ListCalls);
        Assert.Equal(0, adb.StartCalls);
    }

    [Fact]
    public async Task Tick_AndroidSession_ServerDown_StartsServer()
    {
        var adb = new AdbCounter { ListThrows = true };
        await Watcher(Store(AndroidAppSession()), new[] { OnePlusVid }, adb).TickAsync(CancellationToken.None);
        Assert.Equal(1, adb.StartCalls);
    }

    [Fact]
    public async Task ReverseFailure_LogsOncePerPort_UntilItSucceeds()
    {
        var serial = "REVFAIL-" + Guid.NewGuid().ToString("N");
        var fail = true;
        var attempts = 0;
        var watcher = new UsbPhoneWatcher(
            new PhoneTunnelPorts(19400, null),
            new HardwarePresence(new FixedUsb(OnePlusVid)),
            Store(AndroidAppSession()),
            new AdbCounter().List,
            new AdbCounter().Start,
            (_, _, _, _) =>
            {
                attempts++;
                return fail ? throw new InvalidOperationException("cannot bind listener: Address already in use") : Task.CompletedTask;
            });
        var device = new DeviceData { Serial = serial, State = DeviceState.Online };
        // Skips the first-sighting pre-refresh, which goes to the real adb client.
        watcher._reverseRefreshedThisRun.Add(serial);

        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Note(string line) { if (line.Contains(serial, StringComparison.Ordinal)) lines.Enqueue(line); }
        ServiceLog.LineWritten += Note;
        try
        {
            for (var i = 0; i < 5; i++)
                await watcher.EnsureReverseAsync(device, CancellationToken.None);
            Assert.Equal(5, attempts);
            Assert.Single(lines, l => l.Contains("reverse apply failed", StringComparison.Ordinal));

            fail = false;
            await watcher.EnsureReverseAsync(device, CancellationToken.None);
            fail = true;
            await watcher.EnsureReverseAsync(device, CancellationToken.None);
            Assert.Equal(2, lines.Count(l => l.Contains("reverse apply failed", StringComparison.Ordinal)));
        }
        finally
        {
            ServiceLog.LineWritten -= Note;
        }
    }

    [Fact]
    public async Task Tick_GateClosed_ForgetsPhones()
    {
        var watcher = Watcher(Store(), new[] { OnePlusVid });
        watcher._reverseAppliedBySerial["S1"] = true;
        watcher._reverseRefreshedThisRun.Add("S1");
        watcher._launchedThisRun.Add("S1");
        watcher._panelAppConfirmedBySerial.Add("S1");
        watcher._reverseFailLogged.Add(("S1", "tcp:9400"));

        await watcher.TickAsync(CancellationToken.None);

        Assert.Empty(watcher._reverseAppliedBySerial);
        Assert.Empty(watcher._reverseRefreshedThisRun);
        Assert.Empty(watcher._launchedThisRun);
        Assert.Empty(watcher._panelAppConfirmedBySerial);
        Assert.Empty(watcher._reverseFailLogged);
    }
}
