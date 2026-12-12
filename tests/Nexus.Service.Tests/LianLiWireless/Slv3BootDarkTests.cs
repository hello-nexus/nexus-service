using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Lifecycle;
using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Lighting.Zones;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;
using Xunit;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3BootDarkTests
{
    private static readonly byte[] FanMac1 = Convert.FromHexString("112233445566");
    private static readonly byte[] FanMac2 = Convert.FromHexString("223344556677");

    private static (Slv3Hub Hub, Slv3TestHub.FakeSlv3Network Net, Slv3TestHub.FakeTxTransport Tx,
        InMemoryConfigStore Store, Slv3LightingDeviceProvider Provider, LightingEngine Engine,
        Slv3LightingFrameWriter Writer, SleepBlackoutCoordinator Coordinator, List<DeviceFrame> Frames)
        CreateSetup(bool secondChain = false, FeatureGates? gates = null, InMemoryConfigStore? existingStore = null)
    {
        var net = new Slv3TestHub.FakeSlv3Network();
        var tx = new Slv3TestHub.FakeTxTransport(net);
        var rx = new Slv3TestHub.FakeRxTransport(net);
        var hub = new Slv3Hub(new Slv3TestHub.FakeDiscovery(), port => port.Role == Slv3DongleRole.Tx ? tx : rx)
        {
            ConfirmNewChains = false,
            SleepMs = _ => { },
        };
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
        var coordinator = new SleepBlackoutCoordinator(engine, store, bridge: null, gates: effectiveGates, slv3Writer: writer);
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

    [Fact]
    public void Shutdown_uploads_black_with_safe_index_and_two_data_passes_then_saves_and_persists_flag()
    {
        var (hub, _, tx, store, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 200, 100, 50);
        writer.Tick();
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();

        var rgb = RgbSyncFramesFor(tx, FanMac1);
        var saves = SaveCfgFrames(tx);
        // 4 header repeats + 2 data passes of 1 packet = 6 RfRgbSync frames.
        Assert.Equal(6, rgb.Count);
        Assert.Single(saves);
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
        // Safe effect index starts with { rxType=1, channel=8 }.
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

        // Force non-black save so shutdown has work to do, then verify shutdown also skips chain 2.
        FillAll(frames, 50, 60, 70);
        writer.Tick();
        Assert.True(hub.SendShutdownSaveCfg());
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Empty(RgbSyncFramesFor(tx, FanMac2));
        Assert.Single(SaveCfgFrames(tx));
    }

    [Fact]
    public void Shutdown_skips_savecfg_when_last_save_already_stored_black_for_every_controlled_chain()
    {
        var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        // Lighting is already black and a SaveCfg already persisted it.
        FillAll(frames, 0, 0, 0);
        writer.Tick();
        Assert.True(hub.SendShutdownSaveCfg());
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();

        Assert.Empty(SaveCfgFrames(tx));
        Assert.Empty(RgbSyncFrames(tx));

        // Release shutdown hold, push color, save color, then shutdown again: now it must upload black and save.
        coordinator.OnHostShutdownCancelled();
        FillAll(frames, 255, 255, 0);
        writer.Tick();
        Assert.True(hub.SendShutdownSaveCfg());
        tx.SentFrames.Clear();

        coordinator.OnHostShutdown();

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
    public async Task Restore_runs_on_hand_back_even_after_reboot_and_clears_persisted_flag()
    {
        var sharedStore = new InMemoryConfigStore();
        // First session: shutdown saves black and persists the flag.
        {
            var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup(existingStore: sharedStore);
            using var _1 = hub;
            using var _2 = engine;
            using var _3 = writer;
            FillAll(frames, 255, 0, 0);
            writer.Tick();
            coordinator.OnHostShutdown();
            Assert.Contains(Slv3LightingDeviceProvider.DeviceIdFor(Convert.ToHexString(FanMac1)), sharedStore.Load().Devices.OffSavedLightingDevices);
        }

        // Second session (post-reboot): fresh hub and writer load the persisted flag.
        {
            var (hub, _, tx, store, provider, engine, writer, _, _) = CreateSetup(existingStore: sharedStore);
            using var _1 = hub;
            using var _2 = engine;
            using var _3 = writer;
            tx.SentFrames.Clear();

            var fan1Zones = ZoneResolution.Resolve(provider.BuildStructures().Single(), store.Load());
            store.Update(s => s.Devices.UncontrolledLightingDevices = fan1Zones.Select(z => z.Id).ToList());
            await writer.PendingRestore;

            Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
            Assert.Single(SaveCfgFrames(tx));
            Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
            Assert.False(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac1)));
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
    public void Restore_runs_when_lighting_feature_is_turned_off()
    {
        var (hub, _, tx, store, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 0, 0, 255);
        writer.Tick();
        coordinator.OnHostShutdown();
        coordinator.OnHostShutdownCancelled();
        tx.SentFrames.Clear();

        coordinator.BlankOutForFeatureOff();

        Assert.NotEmpty(RgbSyncFramesFor(tx, FanMac1));
        Assert.Single(SaveCfgFrames(tx));
        Assert.True(LastIndexOfCmd(tx, Slv3Protocol.RfRgbSync) < FirstIndexOfCmd(tx, Slv3Protocol.RfSaveCfg));
        Assert.False(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac1)));
        Assert.Empty(store.Load().Devices.OffSavedLightingDevices);
    }

    [Fact]
    public async Task Live_writer_cannot_push_colored_frame_between_black_upload_and_save()
    {
        var (hub, _, tx, _, _, engine, writer, coordinator, frames) = CreateSetup();
        using var _1 = hub;
        using var _2 = engine;
        using var _3 = writer;

        FillAll(frames, 255, 128, 64);
        writer.Tick();
        tx.SentFrames.Clear();

        // Attempt a colored live write right before SaveCfg during suspend.
        var injected = false;
        tx.OnSend = () =>
        {
            if (!injected && RgbSyncFramesFor(tx, FanMac1).Count >= 6)
            {
                injected = true;
                FillAll(frames, 255, 0, 0);
                writer.Tick();
                hub.SendRgbFrame(Convert.ToHexString(FanMac1), new[] { new Nexus.Service.Peripherals.Hyte.Np50.RgbColor(255, 0, 0) }, 100, 100, out _);
            }
        };

        await hub.OnSystemSuspending();
        tx.OnSend = null;

        Assert.True(injected);
        // Only the 6 black RfRgbSync packets went out before the 3 SaveCfg frames; no colored frame slipped in.
        Assert.Equal(6, RgbSyncFramesFor(tx, FanMac1).Count);
        Assert.True(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac1)));
        Assert.Equal(3, SaveCfgFrames(tx).Count);

        // Same check on shutdown: reset to colored, save color, then try to inject color mid-shutdown.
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
                hub.SendRgbFrame(Convert.ToHexString(FanMac1), new[] { new Nexus.Service.Peripherals.Hyte.Np50.RgbColor(0, 255, 0) }, 100, 100, out _);
            }
        };

        coordinator.OnHostShutdown();
        tx.OnSend = null;

        Assert.True(injected);
        Assert.Equal(6, RgbSyncFramesFor(tx, FanMac1).Count);
        Assert.True(hub.IsLastUploadedBlack(Convert.ToHexString(FanMac1)));
        Assert.Single(SaveCfgFrames(tx));
    }
}
