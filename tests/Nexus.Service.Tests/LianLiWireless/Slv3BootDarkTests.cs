using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Engine.Effects;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Nexus.Service.Platform.Linux;
using Xunit;
using RgbColor = Nexus.Service.Peripherals.Hyte.Np50.RgbColor;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3BootDarkTests
{
    private static readonly byte[] FanMac1 = Convert.FromHexString("112233445566");
    private static readonly byte[] FanMac2 = Convert.FromHexString("223344556677");

    private static (Slv3Hub Hub, Slv3TestHub.FakeSlv3Network Net, Slv3TestHub.FakeTxTransport Tx,
        InMemoryConfigStore Store, Slv3LightingDeviceProvider Provider, LightingEngine Engine,
        Slv3LightingFrameWriter Writer, SleepBlackoutCoordinator Coordinator, List<DeviceFrame> Frames)
        CreateSetup(
            bool secondChain = false,
            FeatureGates? gates = null,
            InMemoryConfigStore? existingStore = null,
            int? suspendFirstSendCapMs = null,
            TimeSpan? slv3ShutdownBudget = null,
            Action<Slv3TestHub.FakeSlv3Network>? addExtraFans = null,
            Func<long>? nowMs = null,
            Action<IReadOnlyDictionary<string, int>>? ownedSave = null)
    {
        var net = new Slv3TestHub.FakeSlv3Network();
        var tx = new Slv3TestHub.FakeTxTransport(net);
        var rx = new Slv3TestHub.FakeRxTransport(net);
        var hub = suspendFirstSendCapMs is { } cap
            ? new Slv3Hub(new Slv3TestHub.FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx, nowMs)
            {
                ConfirmNewChains = false,
                SleepMs = _ => { },
                SuspendFirstSendCapMs = cap,
            }
            : new Slv3Hub(new Slv3TestHub.FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx, nowMs)
            {
                ConfirmNewChains = false,
                SleepMs = _ => { },
            };
        hub.OwnedDevicesSave = ownedSave;
        Assert.True(hub.EnsureConnected());
        net.Fans.Add(new Slv3TestHub.SimulatedFan
        {
            Mac = FanMac1,
            MasterMac = net.MasterMac,
            RxType = 1,
            FanCount = 1,
            FansType = Slv3Protocol.DevTypeSlv3Fan,
        });
        if (secondChain)
        {
            net.Fans.Add(new Slv3TestHub.SimulatedFan
            {
                Mac = FanMac2,
                MasterMac = net.MasterMac,
                RxType = 2,
                FanCount = 1,
                FansType = Slv3Protocol.DevTypeSlv3Fan,
            });
        }
        addExtraFans?.Invoke(net);
        Assert.True(hub.DriveTick());

        var store = existingStore ?? new InMemoryConfigStore();
        var identify = new Np50IdentifyTracker();
        var provider = new Slv3LightingDeviceProvider(hub, store, identify);
        var frames = new List<DeviceFrame>(provider.BuildFrames(0));

        var engine = new LightingEngine();
        engine.UpdateDevices(frames.ToArray());

        var autoClock = 0L;
        var effectiveGates = gates ?? FeatureGates.AllEnabled;
        var writer = new Slv3LightingFrameWriter(
            engine, hub, store, identify, provider,
            () => { autoClock += 200 * TimeSpan.TicksPerMillisecond; return autoClock; },
            effectiveGates);
        var coordinator = slv3ShutdownBudget is { } budget
            ? new SleepBlackoutCoordinator(engine, store, bridge: null, gates: effectiveGates, slv3Writer: writer)
            {
                Slv3ShutdownBudget = budget,
            }
            : new SleepBlackoutCoordinator(engine, store, bridge: null, gates: effectiveGates, slv3Writer: writer);
        return (hub, net, tx, store, provider, engine, writer, coordinator, frames);
    }

    private static void FillAll(IReadOnlyList<DeviceFrame> frames, byte r, byte g, byte b)
    {
        foreach (var frame in frames)
        {
            frame.Fill(r, g, b);
            frame.Publish();
        }
    }

    private static List<byte[]> RgbSyncFrames(Slv3TestHub.FakeTxTransport tx) =>
        tx.SentFrames.FindAll(f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
            && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync);

    private static List<byte[]> RgbSyncFramesFor(Slv3TestHub.FakeTxTransport tx, byte[] mac) =>
        tx.SentFrames.FindAll(f => f.Length >= 12 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
            && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync
            && f.AsSpan(6, 6).SequenceEqual(mac));

    private static List<byte[]> SaveCfgFrames(Slv3TestHub.FakeTxTransport tx) =>
        tx.SentFrames.FindAll(f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
            && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfSaveCfg);

    private static int FirstIndexOfCmd(Slv3TestHub.FakeTxTransport tx, byte rfCmd) =>
        tx.SentFrames.FindIndex(f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
            && f[4] == Slv3Protocol.RfFrameType && f[5] == rfCmd);

    private static int LastIndexOfCmd(Slv3TestHub.FakeTxTransport tx, byte rfCmd) =>
        tx.SentFrames.FindLastIndex(f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
            && f[4] == Slv3Protocol.RfFrameType && f[5] == rfCmd);

    private static byte[] BuildSolidRaw(int ledCount, byte r, byte g, byte b)
    {
        var raw = new byte[ledCount * 3];
        for (var i = 0; i < ledCount; i++)
        {
            raw[i * 3] = r;
            raw[i * 3 + 1] = g;
            raw[i * 3 + 2] = b;
        }
        return raw;
    }

    private static byte[] ExtractFirstDataChunk(List<byte[]> rgbFrames)
    {
        var dataFrame = rgbFrames.First(f => f.Length >= 24 && f[22] == 1);
        return dataFrame.AsSpan(24).ToArray();
    }

    [Fact]
    public async Task Shutdown_uploads_black_with_safe_index_and_two_data_passes_then_saves_and_persists_flag()
    {
        var (hub, _, tx, store, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 200, 100, 50);
        writer.Tick();
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;

        var rgb = RgbSyncFramesFor(tx, FanMac1);
        var saves = SaveCfgFrames(tx);
        Assert.Equal(6, rgb.Count);
        Assert.Single(saves);
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
        Assert.Equal(1, rgb[0][18]);
        Assert.Equal(Slv3Protocol.DefaultChannel, rgb[0][19]);
        Assert.Contains(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1)), store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Suspend_uploads_black_before_existing_three_savecfg_with_no_extra_save()
    {
        var (hub, _, tx, store, _, engine, writer, _, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 200, 100, 50);
        writer.Tick();
        tx.SentFrames.Clear();

        await hub.OnSystemSuspending();

        var rgb = RgbSyncFramesFor(tx, FanMac1);
        var saves = SaveCfgFrames(tx);
        Assert.Equal(6, rgb.Count);
        Assert.Equal(3, saves.Count);
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
        Assert.Contains(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1)), store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Lighting_gate_off_skips_black_upload_on_shutdown_and_suspend()
    {
        var store = new InMemoryConfigStore();
        store.Update(s => s.Features.Lighting = false);
        var gates = new FeatureGates(store);
        var (hub, _, tx, _, _, engine, writer, coordinator, _) = CreateSetup(gates: gates, existingStore: store);
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;
        Assert.Empty(RgbSyncFrames(tx));
        Assert.Empty(SaveCfgFrames(tx));

        await hub.OnSystemSuspending();
        Assert.Empty(RgbSyncFrames(tx));
        Assert.Equal(3, SaveCfgFrames(tx).Count);
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Sleep_blackout_setting_off_sends_nothing_on_shutdown_and_no_black_on_suspend()
    {
        var (hub, _, tx, store, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;
        store.Update(s => s.Lighting.SleepBlackout = false);
        FillAll(frames, 255, 0, 0);
        writer.Tick();
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;
        Assert.Empty(RgbSyncFrames(tx));
        Assert.Empty(SaveCfgFrames(tx));

        await hub.OnSystemSuspending();
        Assert.Empty(RgbSyncFrames(tx));
        Assert.Equal(3, SaveCfgFrames(tx).Count);
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Uncontrolled_chains_are_skipped_on_shutdown_and_suspend()
    {
        var (hub, _, tx, store, provider, engine, writer, coordinator, frames) = CreateSetup(secondChain: true);
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        var fan2Zones = ZoneResolution.Resolve(
            provider.BuildStructures().Single(s => s.DeviceId == Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac2))),
            store.Load());
        store.Update(s => s.Devices.UncontrolledLightingDevices = fan2Zones.Select(z => z.Id).ToList());
        FillAll(frames, 120, 120, 120);
        writer.Tick();
        tx.SentFrames.Clear();

        await hub.OnSystemSuspending();

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Empty(RgbSyncFramesFor(tx, FanMac2));
        Assert.Equal(3, SaveCfgFrames(tx).Count);
        Assert.Contains(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1)), store.Load().Devices.OffSavedLightingDevices);
        Assert.DoesNotContain(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac2)), store.Load().Devices.OffSavedLightingDevices);

        FillAll(frames, 50, 60, 70);
        writer.Tick();
        Assert.True(hub.SendShutdownSaveCfg());
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Empty(RgbSyncFramesFor(tx, FanMac2));
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public async Task Shutdown_skips_savecfg_when_last_save_already_stored_black_for_every_controlled_chain()
    {
        var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 0, 0, 0);
        writer.Tick();
        Assert.True(hub.SendShutdownSaveCfg());
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;

        Assert.Empty(SaveCfgFrames(tx));
        Assert.Empty(RgbSyncFrames(tx));

        coordinator.OnHostShutdownCancelled();
        FillAll(frames, 255, 255, 0);
        writer.Tick();
        Assert.True(hub.SendShutdownSaveCfg());
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public async Task Plain_service_stop_sends_no_black_and_no_savecfg()
    {
        var (hub, _, tx, store, _, engine, writer, _, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 10, 20, 30);
        writer.Tick();
        tx.SentFrames.Clear();

        await writer.StopAsync(default);

        Assert.Empty(RgbSyncFrames(tx));
        Assert.Empty(SaveCfgFrames(tx));
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Restore_stores_current_live_frame_on_hand_back_and_last_sent_frame_after_reboot()
    {
        var sharedStore = new InMemoryConfigStore();
        var ledCount = Slv3Protocol.LedsPerFanFor(Slv3FanFamily.Slv3Led);
        byte[] rawPreBlackout = BuildSolidRaw(ledCount, 12, 34, 56);
        byte[] expectedPreBlackout = Slv3RgbFrame.BuildFrameBuffer(rawPreBlackout, 100);
        byte[] expectedLive = Slv3RgbFrame.BuildFrameBuffer(BuildSolidRaw(ledCount, 90, 80, 70), 100);

        // Session 1: live color pushed, then shutdown saves black and persists the pre-blackout frame.
        {
            var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup(existingStore: sharedStore);
            using var _1 = hub;
            using var _2 = engine;
            using var _3 = writer;
            FillAll(frames, 12, 34, 56);
            writer.Tick();
            coordinator.OnHostShutdown();
            await coordinator.LastSlv3ShutdownTask;
            Assert.Contains(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1)), sharedStore.Load().Devices.OffSavedLightingDevices);
        }

        // Session 2: post-reboot with a live frame painted, hand-back restores that current live frame.
        {
            var (hub, net, tx, store, provider, engine, writer, _, frames) = CreateSetup(existingStore: sharedStore);
            using var _1 = hub;
            using var _2 = engine;
            using var _3 = writer;
            FillAll(frames, 90, 80, 70);
            tx.SentFrames.Clear();

            var fan1Zones = ZoneResolution.Resolve(provider.BuildStructures().Single(), store.Load());
            store.Update(s => s.Devices.UncontrolledLightingDevices = fan1Zones.Select(z => z.Id).ToList());
            await writer.PendingRestore;

            var rgb = RgbSyncFramesFor(tx, FanMac1);
            Assert.NotEmpty(rgb);
            Assert.Single(SaveCfgFrames(tx));
            var expectedPacket = Slv3RgbFrame.BuildPackets(FanMac1, net.MasterMac, new byte[4], TinyUz.Compress(expectedLive), ledCount, 1, 100)[1];
            Assert.Equal(expectedPacket.AsSpan(20, 36).ToArray(), ExtractFirstDataChunk(rgb).AsSpan(0, 36).ToArray());
            Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
        }

        // Session 3: Lighting off with no live frame restores the persisted pre-blackout frame.
        {
            sharedStore.Update(s =>
            {
                s.Devices.UncontrolledLightingDevices = new();
                s.Devices.OffSavedLightingDevices = [Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1))];
                s.Devices.LianLiWireless.BlackoutRestoreFrames = new Dictionary<string, string>
                {
                    [Convert.ToHexString(FanMac1)] = Convert.ToBase64String(rawPreBlackout),
                };
            });
            var (hub, net, tx, store, _, engine, writer, coordinator, _) = CreateSetup(existingStore: sharedStore);
            using var _1 = hub;
            using var _2 = engine;
            using var _3 = writer;
            tx.SentFrames.Clear();

            coordinator.BlankOutForFeatureOff();

            var rgb = RgbSyncFramesFor(tx, FanMac1);
            Assert.NotEmpty(rgb);
            Assert.Single(SaveCfgFrames(tx));
            var expectedPacket = Slv3RgbFrame.BuildPackets(FanMac1, net.MasterMac, new byte[4], TinyUz.Compress(expectedPreBlackout), ledCount, 1, 100)[1];
            Assert.Equal(expectedPacket.AsSpan(20, 36).ToArray(), ExtractFirstDataChunk(rgb).AsSpan(0, 36).ToArray());
            Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
        }
    }

    [Fact]
    public async Task Restore_runs_when_sleep_blackout_is_turned_off()
    {
        var (hub, _, tx, store, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 0, 255, 0);
        writer.Tick();
        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;
        coordinator.OnHostShutdownCancelled();
        tx.SentFrames.Clear();

        store.Update(s => s.Lighting.SleepBlackout = false);
        await writer.PendingRestore;

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Single(SaveCfgFrames(tx));
        Assert.False(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac1)));
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Restore_retries_after_failed_attempt_including_with_lighting_off()
    {
        var store = new InMemoryConfigStore();
        var (hub, _, tx, _, provider, engine, writer, coordinator, frames) = CreateSetup(existingStore: store);
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 40, 80, 120);
        writer.Tick();
        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;
        coordinator.OnHostShutdownCancelled();

        // Fail TX during Lighting-off restore so the flag stays persisted.
        tx.FailSends = true;
        tx.SentFrames.Clear();
        coordinator.BlankOutForFeatureOff();
        Assert.Contains(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1)), store.Load().Devices.OffSavedLightingDevices);

        // Lighting is now off and TX recovers; next retry restores and clears the flag.
        store.Update(s => s.Features.Lighting = false);
        var offGates = new FeatureGates(store);
        using var writerOff = new Slv3LightingFrameWriter(engine, hub, store, new Np50IdentifyTracker(), provider, gates: offGates);
        tx.FailSends = false;
        tx.SentFrames.Clear();

        await writerOff.StartAsync(default);
        await writerOff.PendingRestore;
        await writerOff.StopAsync(default);

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Single(SaveCfgFrames(tx));
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Unbind_restores_flagged_chain_before_unbinding()
    {
        var (hub, _, tx, store, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 100, 150, 200);
        writer.Tick();
        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;
        coordinator.OnHostShutdownCancelled();
        tx.SentFrames.Clear();

        hub.SetLockBoundDevices(false);
        Assert.True(hub.Unbind(Convert.ToHexString(FanMac1), out _));

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Single(SaveCfgFrames(tx));
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfSaveCfg) < FirstIndexOfCmd(tx, Slv3Protocol.RfBind));
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    private sealed class DarkAioRig
    {
        public required Slv3Hub Hub;
        public required Slv3TestHub.FakeSlv3Network Net;
        public required Slv3TestHub.FakeTxTransport Tx;
        public required InMemoryConfigStore Store;
        public required LightingEngine Engine;
        public required Slv3LightingFrameWriter Writer;
        public long Clock = 1_000_000;
        public bool Dark = true;
        public Dictionary<string, int> Owned = new();

        // Unlock ends the USB panel's lock-dark; the RF brightness fades back up, and the hold ends one pass after it is level.
        public void UnlockAndSettle()
        {
            Dark = false;
            Assert.True(Hub.DriveTick());
            Clock += 5000;
            for (var i = 0; i < 4; i++)
            {
                Assert.True(Hub.DriveTick());
            }
        }
    }

    // Fans blacked out at shutdown, next to a HydroShift II whose USB panel is lock-dark (the hold is on).
    private static async Task<DarkAioRig> BlackedOutFansWithDarkAio(bool secondChain = false)
    {
        var aioMac = Convert.FromHexString("AA0000000009");
        DarkAioRig? rig = null;
        var owned = new Dictionary<string, int>();
        var (hub, net, tx, store, _, engine, writer, coordinator, frames) = CreateSetup(
            secondChain: secondChain,
            addExtraFans: n => n.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = aioMac, MasterMac = n.MasterMac, RxType = 3, DevType = 10, FanCount = 0 }),
            nowMs: () => rig?.Clock ?? 1_000_000,
            ownedSave: o => owned = new Dictionary<string, int>(o));
        rig = new DarkAioRig { Hub = hub, Net = net, Tx = tx, Store = store, Engine = engine, Writer = writer };
        hub.RunInBackground = work => work();
        rig.Owned = owned;
        hub.OwnedDevicesSave = o => rig.Owned = new Dictionary<string, int>(o);
        FillAll(frames, 100, 150, 200);
        writer.Tick();
        writer.Tick();
        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;
        coordinator.OnHostShutdownCancelled();
        Assert.Contains(IdOf(FanMac1), store.Load().Devices.OffSavedLightingDevices);
        hub.AioScreens = () => new Dictionary<string, Slv3AioScreen>
        {
            [Convert.ToHexString(aioMac)] = Slv3Protocol.AioScreenFrom(30, 4, "#FF0000", "#00FF00", "#0000FF", true, true, true, true, false, sleepWhenLocked: false, nexusWidgets: true),
        };
        hub.UsbAioMac = () => Convert.ToHexString(aioMac);
        hub.UsbAioLockDark = () => rig.Dark;
        Assert.True(hub.DriveTick());
        Assert.True(hub.DriveTick());
        hub.SetLockBoundDevices(false);
        tx.SentFrames.Clear();
        return rig;
    }

    private static string IdOf(byte[] mac) => Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(mac));

    private static int ReleaseIndexFor(Slv3TestHub.FakeTxTransport tx, byte[] mac) =>
        tx.SentFrames.FindIndex(f => f.Length > 17 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0 && f[4] == Slv3Protocol.RfFrameType
            && f[5] == Slv3Protocol.RfBind && f.AsSpan(6, 6).SequenceEqual(mac) && f.AsSpan(12, 6).ToArray().All(b => b == 0));

    // The re-run's own restore: an upload to this fan, then a SaveCfg, both before its release.
    private static void AssertRestoredThenReleased(Slv3TestHub.FakeTxTransport tx, byte[] mac)
    {
        var release = ReleaseIndexFor(tx, mac);
        Assert.True(release >= 0, $"{Convert.ToHexString(mac)} was never released");
        var upload = tx.SentFrames.FindLastIndex(release, f => f.Length >= 12 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
            && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync && f.AsSpan(6, 6).SequenceEqual(mac));
        var save = tx.SentFrames.FindLastIndex(release, f => f.Length >= 6 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
            && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfSaveCfg);
        Assert.True(upload >= 0 && save > upload, "the release did not follow its own restore upload and save");
    }

    [Fact]
    public async Task Unbinding_a_blacked_out_fan_while_an_hs2_screen_is_forced_dark_waits_and_restores_before_the_release()
    {
        var rig = await BlackedOutFansWithDarkAio();
        using var _1 = rig.Hub;
        using var _2 = rig.Engine;
        using var _3 = rig.Writer;

        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac1), out var error), error);
        Assert.True(rig.Hub.DriveTick());
        Assert.Empty(SaveCfgFrames(rig.Tx));
        Assert.Equal(-1, ReleaseIndexFor(rig.Tx, FanMac1));
        Assert.Contains(IdOf(FanMac1), rig.Store.Load().Devices.OffSavedLightingDevices);

        var mark = rig.Tx.SentFrames.Count;
        rig.UnlockAndSettle();

        AssertRestoredThenReleased(rig.Tx, FanMac1);
        Assert.True(ReleaseIndexFor(rig.Tx, FanMac1) > mark);
        Assert.DoesNotContain(IdOf(FanMac1), rig.Store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task A_bind_after_the_waiting_unbind_is_queued_cancels_it()
    {
        var rig = await BlackedOutFansWithDarkAio();
        using var _1 = rig.Hub;
        using var _2 = rig.Engine;
        using var _3 = rig.Writer;
        var queued = new List<Action>();
        rig.Hub.RunInBackground = queued.Add;

        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac1), out var error), error);
        rig.UnlockAndSettle();
        Assert.Single(queued);

        Assert.True(rig.Hub.Bind(Convert.ToHexString(FanMac1), out error), error);
        queued[0]();
        Assert.True(rig.Hub.DriveTick());

        Assert.Equal(-1, ReleaseIndexFor(rig.Tx, FanMac1));
        Assert.Contains(rig.Hub.State.Fans, f => f.Mac == Convert.ToHexString(FanMac1) && f.BoundToUs);
    }

    [Fact]
    public async Task A_fan_that_leaves_the_list_while_its_unbind_waits_is_still_dropped_from_the_owned_list()
    {
        var rig = await BlackedOutFansWithDarkAio();
        using var _1 = rig.Hub;
        using var _2 = rig.Engine;
        using var _3 = rig.Writer;
        Assert.Contains(Convert.ToHexString(FanMac1), rig.Owned.Keys);

        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac1), out var error), error);
        rig.Net.Fans.RemoveAll(f => f.Mac.AsSpan().SequenceEqual(FanMac1));
        Assert.True(rig.Hub.DriveTick());
        rig.Clock += 31_000;
        Assert.True(rig.Hub.DriveTick());
        Assert.DoesNotContain(rig.Hub.State.Fans, f => f.Mac == Convert.ToHexString(FanMac1));
        rig.UnlockAndSettle();

        Assert.DoesNotContain(Convert.ToHexString(FanMac1), rig.Owned.Keys);
    }

    [Fact]
    public async Task A_waiting_unbind_survives_a_dongle_disconnect_and_runs_after_reconnect()
    {
        var rig = await BlackedOutFansWithDarkAio();
        using var _1 = rig.Hub;
        using var _2 = rig.Engine;
        using var _3 = rig.Writer;

        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac1), out var error), error);
        rig.Hub.Disconnect();
        Assert.True(rig.Hub.EnsureConnected());
        Assert.True(rig.Hub.DriveTick());
        Assert.True(rig.Hub.DriveTick());
        Assert.Equal(-1, ReleaseIndexFor(rig.Tx, FanMac1));

        rig.UnlockAndSettle();

        AssertRestoredThenReleased(rig.Tx, FanMac1);
    }

    [Fact]
    public async Task After_a_reconnect_a_waiting_unbind_needs_a_good_poll_and_never_drops_a_present_fan_unreleased()
    {
        var rig = await BlackedOutFansWithDarkAio();
        using var _1 = rig.Hub;
        using var _2 = rig.Engine;
        using var _3 = rig.Writer;
        var queued = new List<Action>();
        rig.Hub.RunInBackground = queued.Add;
        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac1), out var error), error);
        rig.UnlockAndSettle();
        Assert.Single(queued);

        // The queued run lands after a reconnect, before any poll has refilled the device list.
        rig.Hub.Disconnect();
        Assert.True(rig.Hub.EnsureConnected());
        rig.Hub.RunInBackground = work => work();
        queued[0]();
        Assert.Equal(-1, ReleaseIndexFor(rig.Tx, FanMac1));
        Assert.Contains(Convert.ToHexString(FanMac1), rig.Owned.Keys);

        rig.Net.RxBusy = true;
        rig.Hub.DriveTick();
        Assert.Equal(-1, ReleaseIndexFor(rig.Tx, FanMac1));
        Assert.Contains(Convert.ToHexString(FanMac1), rig.Owned.Keys);

        rig.Net.RxBusy = false;
        Assert.True(rig.Hub.DriveTick());

        AssertRestoredThenReleased(rig.Tx, FanMac1);
        Assert.DoesNotContain(IdOf(FanMac1), rig.Store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Turning_the_lock_setting_on_while_an_unbind_waits_cancels_it()
    {
        var rig = await BlackedOutFansWithDarkAio();
        using var _1 = rig.Hub;
        using var _2 = rig.Engine;
        using var _3 = rig.Writer;

        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac1), out var error), error);
        rig.Hub.SetLockBoundDevices(true);
        rig.UnlockAndSettle();
        Assert.True(rig.Hub.DriveTick());

        Assert.Equal(-1, ReleaseIndexFor(rig.Tx, FanMac1));
        Assert.Contains(rig.Hub.State.Fans, f => f.Mac == Convert.ToHexString(FanMac1) && f.BoundToUs);
    }

    [Fact]
    public async Task A_failed_schedule_of_the_waiting_unbind_is_retried_on_a_later_tick()
    {
        var rig = await BlackedOutFansWithDarkAio();
        using var _1 = rig.Hub;
        using var _2 = rig.Engine;
        using var _3 = rig.Writer;
        var throwOnce = true;
        rig.Hub.RunInBackground = work =>
        {
            if (throwOnce)
            {
                throwOnce = false;
                throw new InvalidOperationException("scheduler down");
            }
            work();
        };

        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac1), out var error), error);
        rig.UnlockAndSettle();

        Assert.False(throwOnce);
        AssertRestoredThenReleased(rig.Tx, FanMac1);
    }

    [Fact]
    public async Task Two_unbinds_while_held_each_restore_and_save_before_their_own_release()
    {
        var rig = await BlackedOutFansWithDarkAio(secondChain: true);
        using var _1 = rig.Hub;
        using var _2 = rig.Engine;
        using var _3 = rig.Writer;
        Assert.Contains(IdOf(FanMac2), rig.Store.Load().Devices.OffSavedLightingDevices);

        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac1), out var error), error);
        Assert.True(rig.Hub.Unbind(Convert.ToHexString(FanMac2), out error), error);
        Assert.True(rig.Hub.DriveTick());
        Assert.Equal(-1, ReleaseIndexFor(rig.Tx, FanMac1));
        Assert.Equal(-1, ReleaseIndexFor(rig.Tx, FanMac2));

        rig.UnlockAndSettle();

        AssertRestoredThenReleased(rig.Tx, FanMac1);
        AssertRestoredThenReleased(rig.Tx, FanMac2);
        Assert.Empty(rig.Store.Load().Devices.OffSavedLightingDevices.Where(id => id == IdOf(FanMac1) || id == IdOf(FanMac2)));
    }

    [Fact]
    public async Task Lancool217_and_Flex_chains_are_untouched_by_blackout_and_restore()
    {
        var lc217Mac = Convert.FromHexString("AA0000000002");
        var flexMac = Convert.FromHexString("AA0000000003");
        var (hub, _, tx, store, _, engine, writer, coordinator, frames) = CreateSetup(addExtraFans: net =>
        {
            net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = lc217Mac, MasterMac = net.MasterMac, RxType = 4, DevType = Slv3Protocol.DevTypeLancool217 });
            net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = flexMac, MasterMac = net.MasterMac, RxType = 5, FanCount = 1, FansType = 43 });
        });
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 100, 100, 100);
        writer.Tick();
        tx.SentFrames.Clear();

        await hub.OnSystemSuspending();

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Empty(RgbSyncFramesFor(tx, lc217Mac));
        Assert.Empty(RgbSyncFramesFor(tx, flexMac));
        var saved = store.Load().Devices.OffSavedLightingDevices;
        Assert.Contains(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1)), saved);
        Assert.DoesNotContain(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(lc217Mac)), saved);
        Assert.DoesNotContain(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(flexMac)), saved);

        // Even if pre-flagged, restore skips excluded families.
        store.Update(s => s.Devices.OffSavedLightingDevices =
        [
            Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(lc217Mac)),
            Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(flexMac)),
        ]);
        tx.SentFrames.Clear();

        coordinator.BlankOutForFeatureOff();

        Assert.Empty(RgbSyncFrames(tx));
        Assert.Empty(SaveCfgFrames(tx));
    }

    [Fact]
    public async Task HydroShift_chain_is_included_in_suspend_blackout_and_restore()
    {
        var hs2Mac = Convert.FromHexString("AA0000000001");
        var hs2Id = Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(hs2Mac));
        var (hub, _, tx, store, _, engine, writer, coordinator, frames) = CreateSetup(addExtraFans: net =>
        {
            net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = hs2Mac, MasterMac = net.MasterMac, RxType = 3, DevType = 10 });
        });
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 200, 100, 50);
        writer.Tick();
        writer.Tick();
        tx.SentFrames.Clear();

        await hub.OnSystemSuspending();

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.NotEmpty(RgbSyncFramesFor(tx, hs2Mac));
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
        Assert.Equal(3, SaveCfgFrames(tx).Count);
        Assert.Contains(hs2Id, store.Load().Devices.OffSavedLightingDevices);

        tx.SentFrames.Clear();
        coordinator.BlankOutForFeatureOff();

        Assert.NotEmpty(RgbSyncFramesFor(tx, hs2Mac));
        Assert.Single(SaveCfgFrames(tx));
        Assert.DoesNotContain(hs2Id, store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Suspend_skips_already_black_chains_and_uploads_only_non_black_before_first_savecfg()
    {
        var (hub, _, tx, store, _, engine, writer, _, frames) = CreateSetup(secondChain: true);
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        // Paint both chains colored first, then turn chain 1 black so only chain 2 needs blackout on suspend.
        FillAll(frames, 200, 100, 50);
        writer.Tick();
        writer.Tick();
        var fan1Id = Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1));
        foreach (var frame in frames)
        {
            if (frame.Id.StartsWith(fan1Id, StringComparison.OrdinalIgnoreCase))
            {
                frame.Fill(0, 0, 0);
                frame.Publish();
            }
        }
        writer.Tick();
        Assert.True(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac1)));
        Assert.False(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac2)));
        tx.SentFrames.Clear();

        await hub.OnSystemSuspending();

        Assert.Empty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Equal(6, RgbSyncFramesFor(tx, FanMac2).Count);
        Assert.Equal(3, SaveCfgFrames(tx).Count);
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
        var saved = store.Load().Devices.OffSavedLightingDevices;
        Assert.Contains(fan1Id, saved);
        Assert.Contains(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac2)), saved);
    }

    [Fact]
    public async Task Suspend_blackout_budget_scales_with_pending_chains_and_stays_bounded()
    {
        Assert.Equal(0, Slv3LightingFrameWriter.ComputeSuspendBlackoutBudgetMs(0));
        var one = Slv3LightingFrameWriter.ComputeSuspendBlackoutBudgetMs(1);
        var two = Slv3LightingFrameWriter.ComputeSuspendBlackoutBudgetMs(2);
        var many = Slv3LightingFrameWriter.ComputeSuspendBlackoutBudgetMs(10);
        Assert.True(one >= Slv3LightingFrameWriter.SuspendBlackoutMinMs);
        Assert.True(two > one);
        Assert.Equal(Slv3LightingFrameWriter.SuspendBlackoutCapMs, many);

        var extraMacs = new[]
        {
            Convert.FromHexString("334455667701"),
            Convert.FromHexString("334455667702"),
        };
        var (hub, _, tx, _, _, engine, writer, _, frames) = CreateSetup(secondChain: true, addExtraFans: net =>
        {
            net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = extraMacs[0], MasterMac = net.MasterMac, RxType = 3, FanCount = 1, FansType = Slv3Protocol.DevTypeSlv3Fan });
            net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = extraMacs[1], MasterMac = net.MasterMac, RxType = 4, FanCount = 1, FansType = Slv3Protocol.DevTypeSlv3Fan });
        });
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 180, 90, 45);
        for (var i = 0; i < 4; i++) writer.Tick();
        tx.SentFrames.Clear();

        await hub.OnSystemSuspending();

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac2));
        Assert.NotEmpty(RgbSyncFramesFor(tx, extraMacs[0]));
        Assert.NotEmpty(RgbSyncFramesFor(tx, extraMacs[1]));
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
        Assert.Equal(3, SaveCfgFrames(tx).Count);
    }

    [Fact]
    public async Task Suspend_sends_savecfg_first_when_inline_cap_cannot_fit_black_plus_savecfg()
    {
        var (hub, _, tx, _, _, engine, writer, _, frames) = CreateSetup(suspendFirstSendCapMs: 400);
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 200, 100, 50);
        writer.Tick();
        tx.SentFrames.Clear();

        await hub.OnSystemSuspending();

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Equal(3, SaveCfgFrames(tx).Count);
        Assert.True(FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg) < FirstIndexOfCmd(tx, Slv3Protocol.RfRgbSync));
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < LastIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
    }

    [Fact]
    public async Task Suspend_does_not_take_rgb_save_hold_when_sleep_blackout_is_off()
    {
        var (hub, _, tx, store, _, engine, writer, _, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;
        store.Update(s => s.Lighting.SleepBlackout = false);
        FillAll(frames, 255, 0, 0);
        writer.Tick();
        tx.SentFrames.Clear();

        var sawHold = false;
        tx.OnSend = () =>
        {
            if (hub.IsRgbSaveHeld) sawHold = true;
        };

        await hub.OnSystemSuspending();
        tx.OnSend = null;

        Assert.False(sawHold);
        Assert.False(hub.IsRgbSaveHeld);
        Assert.Equal(3, SaveCfgFrames(tx).Count);
    }

    [Fact]
    public async Task Suspend_does_not_flag_skipped_already_black_chain_when_all_savecfg_fail()
    {
        var (hub, _, tx, store, _, engine, writer, _, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 0, 0, 0);
        writer.Tick();
        Assert.True(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac1)));
        tx.SentFrames.Clear();
        tx.FailSends = true;

        await hub.OnSystemSuspending();

        Assert.Empty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Shutdown_with_slow_or_dead_tx_does_not_delay_coordinator()
    {
        var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup(
            slv3ShutdownBudget: TimeSpan.FromMilliseconds(150));
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 200, 50, 50);
        writer.Tick();
        tx.SentFrames.Clear();

        using var txBlocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        tx.OnSend = () =>
        {
            txBlocked.Set();
            release.Wait(TimeSpan.FromSeconds(5));
        };

        coordinator.OnHostShutdown();

        // Coordinator returned without waiting for the blocked Lian Li TX task.
        Assert.False(coordinator.LastSlv3ShutdownTask.IsCompleted);
        Assert.True(txBlocked.Wait(TimeSpan.FromSeconds(5)));
        release.Set();
        await coordinator.LastSlv3ShutdownTask;
    }

    [Fact]
    public void LinuxPrepareForShutdown_waits_for_slv3_shutdown_before_releasing_delay()
    {
        var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 180, 90, 45);
        writer.Tick();
        tx.SentFrames.Clear();

        var listener = new LinuxResumeListener(null!, blackout: coordinator)
        {
            SetOsShutdown = _ => { },
            AcquireShutdownDelay = () => true,
        };
        var slv3DoneAtRelease = false;
        var saveSentAtRelease = false;
        listener.ReleaseShutdownDelay = () =>
        {
            slv3DoneAtRelease = coordinator.LastSlv3ShutdownTask.IsCompleted;
            saveSentAtRelease = SaveCfgFrames(tx).Count > 0;
        };

        listener.HandlePrepareForShutdown(true);

        Assert.True(slv3DoneAtRelease);
        Assert.True(saveSentAtRelease);
    }

    [Fact]
    public async Task Fade_before_shutdown_does_not_overwrite_pre_fade_restore_frame()
    {
        var (hub, net, tx, store, _, engine, writer, coordinator, _) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;
        var ledCount = Slv3Protocol.LedsPerFanFor(Slv3FanFamily.Slv3Led);
        var expectedPreFade = Slv3RgbFrame.BuildFrameBuffer(BuildSolidRaw(ledCount, 200, 100, 50), 100);

        engine.FrameIntervalMs = 5;
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.FramePublished += () => rendered.TrySetResult();
        engine.SetEffect(new FlatColorEffect(200, 100, 50));
        Assert.True(await Task.WhenAny(rendered.Task, Task.Delay(5000)) == rendered.Task);
        writer.Tick();

        // Start a real blackout fade on the render loop so dimmed frames are published before shutdown.
        Assert.True(engine.BeginBlackoutFade(TimeSpan.FromMilliseconds(200)));
        var faded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.FramePublished += () => faded.TrySetResult();
        Assert.True(await Task.WhenAny(faded.Task, Task.Delay(5000)) == faded.Task);
        writer.Tick();

        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;
        coordinator.OnHostShutdownCancelled();
        engine.Stop();
        tx.SentFrames.Clear();

        coordinator.BlankOutForFeatureOff();

        var rgb = RgbSyncFramesFor(tx, FanMac1);
        Assert.NotEmpty(rgb);
        Assert.Single(SaveCfgFrames(tx));
        var expectedPacket = Slv3RgbFrame.BuildPackets(FanMac1, net.MasterMac, new byte[4], TinyUz.Compress(expectedPreFade), ledCount, 1, 100)[1];
        Assert.Equal(expectedPacket.AsSpan(20, 36).ToArray(), ExtractFirstDataChunk(rgb).AsSpan(0, 36).ToArray());
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Cancelled_shutdown_never_strands_the_rgb_save_hold()
    {
        var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 100, 100, 100);
        writer.Tick();
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();
        coordinator.OnHostShutdownCancelled();
        await coordinator.LastSlv3ShutdownTask;

        Assert.False(hub.IsRgbSaveHeld);
    }

    [Fact]
    public async Task Suspend_sends_first_savecfg_within_cap_even_with_many_chains()
    {
        var (hub, _, tx, _, _, engine, writer, _, _) = CreateSetup(
            suspendFirstSendCapMs: 300,
            addExtraFans: net =>
            {
                for (byte slot = 2; slot <= 10; slot++)
                {
                    net.Fans.Add(new Slv3TestHub.SimulatedFan
                    {
                        Mac = new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, slot },
                        MasterMac = net.MasterMac,
                        RxType = slot,
                        FanCount = 1,
                        FansType = Slv3Protocol.DevTypeSlv3Fan,
                    });
                }
            });
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;
        tx.SentFrames.Clear();

        var sw = Stopwatch.StartNew();
        var sequence = hub.OnSystemSuspending();
        var firstReturnMs = sw.ElapsedMilliseconds;
        await sequence;

        Assert.True(firstReturnMs < 450, $"OnSystemSuspending returned in {firstReturnMs}ms, exceeding cap");
        Assert.Equal(3, SaveCfgFrames(tx).Count);
    }

    [Fact]
    public async Task Live_writer_and_contending_thread_cannot_push_colored_frame_between_black_upload_and_save()
    {
        var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 255, 128, 64);
        writer.Tick();
        tx.SentFrames.Clear();

        using var stopContender = new CancellationTokenSource();
        var contenderEntered = new ManualResetEventSlim();
        var contender = Task.Run(() =>
        {
            contenderEntered.Set();
            while (!stopContender.IsCancellationRequested)
            {
                FillAll(frames, 255, 0, 0);
                writer.Tick();
                hub.SendRgbFrame(Convert.ToHexString(FanMac1), new[] { new RgbColor(255, 0, 0) }, 100, 100, out _);
            }
        });
        Assert.True(contenderEntered.Wait(TimeSpan.FromSeconds(5)));

        // Hold engaged inside suspend prevents any colored frame between black upload and SaveCfg.
        var injected = false;
        tx.OnSend = () =>
        {
            if (!injected && RgbSyncFramesFor(tx, FanMac1).Count >= 6)
            {
                injected = true;
                FillAll(frames, 255, 0, 0);
                writer.Tick();
                hub.SendRgbFrame(Convert.ToHexString(FanMac1), new[] { new RgbColor(255, 0, 0) }, 100, 100, out _);
            }
        };

        await hub.OnSystemSuspending();
        tx.OnSend = null;
        stopContender.Cancel();
        await contender;

        Assert.True(injected);
        Assert.Equal(3, SaveCfgFrames(tx).Count);
        var lastRgbBeforeSave = tx.SentFrames
            .Take(LastIndexOfCmd(tx, Slv3Protocol.RfSaveCfg))
            .Where(f => f.Length >= 12 && f[0] == Slv3Protocol.UsbSendRf && f[1] == 0
                && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync
                && f.AsSpan(6, 6).SequenceEqual(FanMac1))
            .ToList();
        Assert.NotEmpty(lastRgbBeforeSave);
        var blackExpected = Slv3RgbFrame.BuildPackets(
            FanMac1, new byte[6], new byte[4],
            TinyUz.Compress(new byte[Slv3Protocol.LedsPerFanFor(Slv3FanFamily.Slv3Led) * 3]),
            Slv3Protocol.LedsPerFanFor(Slv3FanFamily.Slv3Led), 1, 100)[1];
        var lastDataBeforeSave = lastRgbBeforeSave.Last(f => f.Length >= 24 && f[22] == 1);
        Assert.Equal(blackExpected.AsSpan(20, 20).ToArray(), lastDataBeforeSave.AsSpan(24, 20).ToArray());

        // Same guarantee on shutdown.
        FillAll(frames, 10, 200, 30);
        writer.Tick();
        Assert.True(hub.SendShutdownSaveCfg());
        tx.SentFrames.Clear();
        injected = false;
        tx.OnSend = () =>
        {
            if (!injected && RgbSyncFramesFor(tx, FanMac1).Count >= 6)
            {
                injected = true;
                FillAll(frames, 0, 255, 0);
                writer.Tick();
                hub.SendRgbFrame(Convert.ToHexString(FanMac1), new[] { new RgbColor(0, 255, 0) }, 100, 100, out _);
            }
        };

        coordinator.OnHostShutdown();
        await coordinator.LastSlv3ShutdownTask;
        tx.OnSend = null;

        Assert.True(injected);
        Assert.Equal(6, RgbSyncFramesFor(tx, FanMac1).Count);
        Assert.True(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac1)));
        Assert.Single(SaveCfgFrames(tx));
    }
}
