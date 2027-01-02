using System;
using System.Collections.Generic;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Detection;
using Nexus.Service.Panel;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests;

/// <summary>
/// The gate every UsbPhoneWatcher tick passes before any adb call: a PC with no
/// paired phone must never list devices or start adb-server, whatever is on USB.
/// </summary>
public class UsbPhoneWatcherGateTests
{
    private const int OnePlusVid = 0x22D9;
    private const int AsusVid = 0x0B05;

    private sealed class FixedUsb : IUsbEnumerator
    {
        private readonly List<UsbDeviceEntry> _entries;
        public FixedUsb(params int[] vids)
        {
            _entries = new List<UsbDeviceEntry>();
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

    private static UsbPhoneWatcher Watcher(bool paired, params int[] vids)
    {
        var store = new InMemoryConfigStore();
        if (paired)
        {
            store.Update(s => s.Auth!.PanelPhoneSessions.Add(new PanelPhoneSessionToken
            {
                Id = "s1",
                Name = "Android phone",
                CreatedAt = 1,
                LastSeenAt = 1,
            }));
        }
        return new UsbPhoneWatcher(new PhoneTunnelPorts(null, null), new HardwarePresence(new FixedUsb(vids)), store);
    }

    [Fact]
    public void NoPairedPhone_AndroidPhonePresent_NoAdb()
        => Assert.False(Watcher(paired: false, OnePlusVid).ShouldEngageAdb());

    [Fact]
    public void NoPairedPhone_AsusDevicePresent_NoAdb()
        => Assert.False(Watcher(paired: false, AsusVid).ShouldEngageAdb());

    [Fact]
    public void NoPairedPhone_EmptyEnumeration_NoAdb()
        => Assert.False(Watcher(paired: false).ShouldEngageAdb());

    [Fact]
    public void NoAuthSection_NoAdb()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Auth = null);
        var watcher = new UsbPhoneWatcher(new PhoneTunnelPorts(null, null), new HardwarePresence(new FixedUsb(OnePlusVid)), store);
        Assert.False(watcher.ShouldEngageAdb());
    }

    [Fact]
    public void PairedPhone_AndroidPhonePresent_Engages()
        => Assert.True(Watcher(paired: true, OnePlusVid).ShouldEngageAdb());

    [Fact]
    public void PairedPhone_OnlyAsusDevicePresent_NoAdb()
        => Assert.False(Watcher(paired: true, AsusVid).ShouldEngageAdb());

    [Fact]
    public void PairedPhone_EmptyEnumeration_Engages()
        => Assert.True(Watcher(paired: true).ShouldEngageAdb());
}
