using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Peripherals.AsiahorseUmbra;
using Xunit;

namespace Nexus.Service.Tests.AsiahorseUmbra;

public class UmbraHubTests
{
    private static (UmbraHub hub, UmbraDeviceFake fake) Connected(bool leadingReportId = false,
        int productId = UmbraProtocol.ProductIdV2, int leds = 6)
    {
        var fake = new UmbraDeviceFake(leadingReportId, productId);
        fake.Ports[9][0] = leds;
        var hub = new UmbraHub();
        hub.Attach(fake);
        Assert.True(hub.Connect());
        return (hub, fake);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Connect_reads_info_and_ports(bool leadingReportId)
    {
        var (hub, _) = Connected(leadingReportId);
        using (hub)
        {
            var snap = hub.Snapshot;
            Assert.True(hub.IsConnected);
            Assert.Equal("CDAB2F9648BC44FE", snap.DeviceId);
            Assert.Equal("1.0.6", snap.Firmware);
            Assert.Equal(6, snap.Ports[9].LedCount);
            Assert.Equal(6, snap.TotalLeds());
            Assert.Equal(1, hub.ConnectEpoch);
        }
    }

    [Fact]
    public void Connect_sends_only_info_and_port_reads()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            Assert.Equal(new byte[] { 0x00, 0x01 }, fake.Writes.Select(w => w[4]).ToArray());
        }
    }

    [Fact]
    public void ReleaseWithHandBack_writes_the_frames_then_drops_the_device()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            fake.Writes.Clear();
            var effect = UmbraProtocol.EncodeSyncEffect(new UmbraEffectBlock(1, 3, 1, 153, new byte[12]));

            hub.ReleaseWithHandBack(new[] { UmbraProtocol.EncodeAuthority(true), effect });

            Assert.Equal(new byte[] { 0xFD, 0x03 }, fake.Writes.Select(w => w[4]).ToArray());
            Assert.False(hub.IsConnected);
            Assert.False(hub.SendFrame(effect));
            Assert.Equal(2, fake.Writes.Count);
        }
    }

    [Fact]
    public void Connect_fails_when_the_device_does_not_answer()
    {
        var hub = new UmbraHub();
        hub.Attach(new SilentDevice());
        using (hub)
        {
            Assert.False(hub.Connect());
            Assert.False(hub.IsConnected);
        }
    }

    [Fact]
    public void WritePort_writes_then_rereads_and_publishes_the_device_values()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            fake.Writes.Clear();

            Assert.True(hub.WritePort(2, UmbraPortField.LedCount, 24));

            Assert.Equal(new byte[] { 0x02, 0x01 }, fake.Writes.Select(w => w[4]).ToArray());
            Assert.Equal(24, hub.Snapshot.Ports[2].LedCount);
        }
    }

    [Fact]
    public void WritePort_rejects_a_port_out_of_range()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            fake.Writes.Clear();
            Assert.False(hub.WritePort(10, UmbraPortField.LedCount, 1));
            Assert.Empty(fake.Writes);
        }
    }

    [Fact]
    public void SetFanDuty_clamps_and_records_the_duty()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            fake.Writes.Clear();

            Assert.True(hub.SetFanDuty(140));

            Assert.Equal(100, fake.Writes[0][5]);
            Assert.Equal(100, hub.Snapshot.FanDuty);
        }
    }

    [Fact]
    public void SetBootFixed_sends_both_frames_then_republishes_the_info()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            fake.Writes.Clear();

            Assert.True(hub.SetBootFixed());

            Assert.Equal(new byte[] { 0x0B, 0x03, 0x00 }, fake.Writes.Select(w => w[4]).ToArray());
            Assert.False(hub.Snapshot.BootMemory);
        }
    }

    [Fact]
    public void SetSelfCheck_republishes_the_info()
    {
        var (hub, _) = Connected();
        using (hub)
        {
            Assert.True(hub.SetSelfCheck(false));
            Assert.False(hub.Snapshot.SelfCheck);
        }
    }

    [Fact]
    public void PollInfo_is_false_only_when_the_device_is_gone()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            Assert.True(hub.PollInfo());
            fake.Gone = true;
            Assert.False(hub.PollInfo());
        }
    }

    [Fact]
    public void V1_skips_disabled_timed_out_and_undecodable_info_polls_and_can_recover_on_the_last_try()
    {
        var (hub, fake) = Connected(productId: UmbraProtocol.ProductIdV1, leds: 0);
        using (hub)
        {
            fake.Writes.Clear();
            Assert.True(hub.PollInfo(lightingEnabled: false, out var changed));
            Assert.False(changed);
            fake.InfoReplyOverride = Array.Empty<byte>();
            Assert.True(hub.PollInfo(lightingEnabled: true, out changed));
            Assert.False(changed);
            fake.InfoReplyOverride = UmbraDeviceFake.InfoReply()[..5];
            Assert.True(hub.PollInfo(lightingEnabled: true, out changed));
            Assert.False(changed);
            Assert.All(fake.Writes, w => Assert.Equal(UmbraProtocol.CmdInfo, w[4]));

            fake.InfoReplyOverride = null;
            fake.Ports[0][0] = 255;
            for (var i = 0; i < 14; i++)
            {
                Assert.True(hub.PollInfo(lightingEnabled: true, out changed));
                Assert.False(changed);
            }
            fake.Ports[1][0] = 12;
            Assert.True(hub.PollInfo(lightingEnabled: true, out changed));
            Assert.True(changed);
            Assert.Equal(12, hub.Snapshot.TotalLeds());
            Assert.Equal(15, fake.Writes.Count(w => w[4] == UmbraProtocol.CmdReadPorts));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(UmbraProtocol.FrameLength)]
    public void Empty_v1_stays_connected_and_stops_retrying_even_when_port_replies_are_missing_or_short(int replyLength)
    {
        var (hub, fake) = Connected(productId: UmbraProtocol.ProductIdV1, leds: 0);
        using (hub)
        {
            fake.Writes.Clear();
            fake.PortReplyOverride = UmbraDeviceFake.PortReply(fake.Ports)[..replyLength];
            for (var i = 0; i < 16; i++)
            {
                Assert.True(hub.PollInfo(lightingEnabled: true, out var changed));
                Assert.False(changed);
            }
            Assert.Equal(15, fake.Writes.Count(w => w[4] == UmbraProtocol.CmdReadPorts));
            Assert.All(fake.Writes, w => Assert.True(w[4] is UmbraProtocol.CmdInfo or UmbraProtocol.CmdReadPorts));

            fake.Writes.Clear();
            fake.BootMemory = false;
            Assert.True(hub.PollInfo(lightingEnabled: true, out _));
            Assert.Equal(UmbraProtocol.CmdInfo, Assert.Single(fake.Writes)[4]);
            Assert.False(hub.Snapshot.BootMemory);
            Assert.Equal(0, hub.Snapshot.TotalLeds());
            Assert.True(hub.IsConnected);
            Assert.Equal(1, hub.ConnectEpoch);
        }
    }

    [Theory]
    [InlineData(UmbraProtocol.ProductIdV2, 0)]
    [InlineData(UmbraProtocol.ProductIdV1, 6)]
    public void Polling_skips_ports_for_v2_and_a_v1_with_leds(int productId, int leds)
    {
        var (hub, fake) = Connected(productId: productId, leds: leds);
        using (hub)
        {
            fake.Writes.Clear();
            Assert.True(hub.PollInfo(lightingEnabled: true, out var changed));
            Assert.False(changed);
            Assert.Equal(UmbraProtocol.CmdInfo, Assert.Single(fake.Writes)[4]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_v1_port_read_that_finds_leds_stops_retries_until_reconnect(bool manualRefresh)
    {
        var (hub, fake) = Connected(productId: UmbraProtocol.ProductIdV1, leds: 0);
        using (hub)
        {
            fake.Ports[0][0] = 8;
            if (manualRefresh)
            {
                Assert.True(hub.RefreshPorts());
            }
            else
            {
                Assert.True(hub.PollInfo(lightingEnabled: true, out var changed));
                Assert.True(changed);
            }
            fake.Writes.Clear();
            fake.Ports[0][0] = 0;
            Assert.True(hub.PollInfo(lightingEnabled: true, out var portsChanged));
            Assert.False(portsChanged);
            Assert.Equal(UmbraProtocol.CmdInfo, Assert.Single(fake.Writes)[4]);
            Assert.Equal(8, hub.Snapshot.TotalLeds());

            hub.Detach();
            hub.Attach(fake);
            Assert.True(hub.Connect());
            fake.Ports[1][0] = 12;
            Assert.True(hub.PollInfo(lightingEnabled: true, out portsChanged));
            Assert.True(portsChanged);
            Assert.Equal(12, hub.Snapshot.TotalLeds());
        }
    }

    [Fact]
    public async Task RestartAsync_sends_the_restart_and_completes_when_the_device_reconnects()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            var epoch = hub.ConnectEpoch;
            fake.Writes.Clear();

            var restart = hub.RestartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            Assert.Equal(0xFC, fake.Writes[0][4]);
            Assert.True(hub.IsRestarting);
            Assert.False(restart.IsCompleted);

            hub.Detach();
            var replacement = new UmbraDeviceFake();
            replacement.Ports[0][0] = 12;
            hub.Attach(replacement);
            Assert.True(hub.Connect());

            Assert.Equal(UmbraRestartResult.Reconnected, await restart);
            Assert.False(hub.IsRestarting);
            Assert.True(hub.ConnectEpoch > epoch);
            Assert.Equal(12, hub.Snapshot.Ports[0].LedCount);
        }
    }

    [Fact]
    public async Task RestartAsync_times_out_when_the_device_never_returns()
    {
        var (hub, _) = Connected();
        using (hub)
        {
            Assert.Equal(UmbraRestartResult.TimedOut, await hub.RestartAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None));
            Assert.False(hub.IsRestarting);
        }
    }

    [Fact]
    public async Task A_second_restart_while_one_is_pending_is_busy()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            var first = hub.RestartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            fake.Writes.Clear();

            Assert.Equal(UmbraRestartResult.Busy, await hub.RestartAsync(TimeSpan.FromSeconds(5), CancellationToken.None));

            Assert.Empty(fake.Writes);
            Assert.True(hub.IsRestarting);
            hub.Detach();
            hub.Attach(new UmbraDeviceFake());
            Assert.True(hub.Connect());
            Assert.Equal(UmbraRestartResult.Reconnected, await first);
        }
    }

    [Fact]
    public async Task Frames_given_to_RestartAsync_are_written_before_the_restart()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            fake.Writes.Clear();

            var restart = hub.RestartAsync(TimeSpan.FromSeconds(5), CancellationToken.None,
                UmbraProtocol.EncodeSetPort(3, UmbraPortField.LedCount, 10));

            Assert.Equal(new byte[] { 0x02, 0xFC }, fake.Writes.Select(w => w[4]).ToArray());
            Assert.Equal(new byte[] { 3, 0, 10 }, fake.Writes[0][5..8]);
            hub.Detach();
            hub.Attach(new UmbraDeviceFake());
            Assert.True(hub.Connect());
            Assert.Equal(UmbraRestartResult.Reconnected, await restart);
        }
    }

    [Fact]
    public async Task A_restart_that_is_busy_writes_none_of_its_frames()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            var first = hub.RestartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            fake.Writes.Clear();

            var second = await hub.RestartAsync(TimeSpan.FromSeconds(5), CancellationToken.None,
                UmbraProtocol.EncodeSetPort(3, UmbraPortField.LedCount, 10));

            Assert.Equal(UmbraRestartResult.Busy, second);
            Assert.Empty(fake.Writes);
            hub.Detach();
            hub.Attach(new UmbraDeviceFake());
            Assert.True(hub.Connect());
            await first;
        }
    }

    [Fact]
    public async Task Auto_detect_clears_every_manual_count_then_restarts()
    {
        var (hub, fake) = Connected();
        using (hub)
        {
            fake.Writes.Clear();

            var restart = hub.RestartAsync(TimeSpan.FromSeconds(5), CancellationToken.None,
                Nexus.Service.Routes.AsiahorseUmbraRouteLogic.ClearManualCounts());

            Assert.Equal(11, fake.Writes.Count);
            for (var p = 0; p < 10; p++)
            {
                Assert.Equal(new byte[] { 0x02, (byte)p, 0x00, 0x00 }, fake.Writes[p][4..8]);
            }
            Assert.Equal(0xFC, fake.Writes[10][4]);
            Assert.DoesNotContain(fake.Writes, w => w[4] is 0xFA or 0xF9 or 0xFF);
            hub.Detach();
            hub.Attach(new UmbraDeviceFake());
            Assert.True(hub.Connect());
            await restart;
        }
    }

    [Fact]
    public async Task A_cancelled_restart_keeps_the_restarting_state_until_the_device_returns()
    {
        var (hub, _) = Connected();
        using (hub)
        {
            using var cts = new CancellationTokenSource();
            var restart = hub.RestartAsync(TimeSpan.FromSeconds(30), cts.Token);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restart);
            Assert.True(hub.IsRestarting);

            hub.Detach();
            hub.Attach(new UmbraDeviceFake());
            Assert.True(hub.Connect());
            Assert.False(hub.IsRestarting);
        }
    }

    [Fact]
    public async Task A_cancelled_restart_still_expires_when_the_device_never_returns()
    {
        var (hub, _) = Connected();
        using (hub)
        {
            using var cts = new CancellationTokenSource();
            var restart = hub.RestartAsync(TimeSpan.FromMilliseconds(100), cts.Token);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restart);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (hub.IsRestarting && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.False(hub.IsRestarting);
        }
    }

    [Fact]
    public void Connect_refuses_a_bad_model_after_an_earlier_good_connect()
    {
        using var hub = new UmbraHub();
        hub.Attach(new UmbraDeviceFake { ModelCode = 10 });
        Assert.False(hub.Connect());
        hub.Detach();
        hub.Attach(new UmbraDeviceFake());
        Assert.True(hub.Connect());
        hub.Detach();
        hub.Attach(new UmbraDeviceFake { ModelCode = 10 });

        Assert.False(hub.Connect());
    }

    [Fact]
    public void Connect_refuses_a_model_code_other_than_the_umbra_v2()
    {
        var fake = new UmbraDeviceFake { ModelCode = 10 };
        using var hub = new UmbraHub();
        hub.Attach(fake);

        Assert.False(hub.Connect());
        Assert.False(hub.IsConnected);
        Assert.Equal(0, hub.ConnectEpoch);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(10)]
    public void Connect_refuses_a_wrong_model_code_for_fe05(int modelCode)
    {
        var fake = new UmbraDeviceFake(productId: UmbraProtocol.ProductIdV1) { ModelCode = modelCode };
        using var hub = new UmbraHub();
        hub.Attach(fake);

        Assert.False(hub.Connect());
        Assert.False(hub.IsConnected);
        Assert.Equal(0, hub.ConnectEpoch);
    }

    [Fact]
    public void Connect_accepts_fe05_with_the_supported_model_code()
    {
        var fake = new UmbraDeviceFake(productId: UmbraProtocol.ProductIdV1) { ModelCode = UmbraProtocol.ModelCode };
        using var hub = new UmbraHub();
        hub.Attach(fake);

        Assert.True(hub.Connect());
        Assert.True(hub.IsConnected);
        Assert.Equal(UmbraProtocol.ProductIdV1, hub.ProductId);
        Assert.Equal("Asiahorse Umbra V1", hub.ModelName);
        Assert.Equal(1, hub.ConnectEpoch);
    }

    [Fact]
    public void Fe05_garbage_reply_logs_connect_failure_once_not_on_every_retry()
    {
        var logs = new System.Collections.Generic.List<string>();
        using var hub = new UmbraHub(logs.Add);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            hub.Attach(new GarbageDevice(), UmbraProtocol.ProductIdV1);
            Assert.False(hub.Connect());
            hub.Detach();
        }

        var line = Assert.Single(logs);
        Assert.Contains("step=info-request", line);
        Assert.Contains("pid=0xFE05", line);
        Assert.Contains("DEADBEEF", line);
    }

    [Fact]
    public void Attach_prefers_explicit_product_id_when_device_reports_zero()
    {
        var fake = new UmbraDeviceFake(productId: 0);
        using var hub = new UmbraHub();
        hub.Attach(fake, UmbraProtocol.ProductIdV1);

        Assert.True(hub.Connect());
        Assert.Equal(UmbraProtocol.ProductIdV1, hub.ProductId);
        Assert.Equal("Asiahorse Umbra V1", hub.ModelName);
    }

    private sealed class GarbageDevice : Nexus.Service.Peripherals.Hid.IHidDevice
    {
        private static readonly byte[] Payload = { 0xDE, 0xAD, 0xBE, 0xEF };
        private int _reads;
        public int VendorId => UmbraProtocol.VendorId;
        public int ProductId => 0;
        public string Path => "garbage";
        public string? Serial => null;
        public int UsagePage => 0xFF00;
        public int Usage => 0x01;
        public bool SetFeature(ReadOnlySpan<byte> report) => false;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool Write(ReadOnlySpan<byte> report) => true;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => false;
        public int Read(Span<byte> buffer, int timeoutMs)
        {
            if (_reads++ > 0) return 0;
            Payload.CopyTo(buffer);
            return Payload.Length;
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task RestartAsync_fails_without_a_connection()
    {
        using var hub = new UmbraHub();
        Assert.Equal(UmbraRestartResult.NoDevice, await hub.RestartAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None));
    }

    [Fact]
    public void Detach_clears_the_snapshot()
    {
        var (hub, _) = Connected();
        using (hub)
        {
            hub.Detach();

            Assert.False(hub.IsConnected);
            Assert.Equal(0, hub.Snapshot.TotalLeds());
        }
    }

    private sealed class SilentDevice : Nexus.Service.Peripherals.Hid.IHidDevice
    {
        public int VendorId => 0;
        public int ProductId => 0;
        public string Path => "silent";
        public string? Serial => null;
        public int UsagePage => 0;
        public int Usage => 0;
        public bool SetFeature(ReadOnlySpan<byte> report) => false;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool Write(ReadOnlySpan<byte> report) => true;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => false;
        public int Read(Span<byte> buffer, int timeoutMs) => 0;
        public void Dispose() { }
    }
}
