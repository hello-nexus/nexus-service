using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Cooling;
using Nexus.Service.Devices;
using Nexus.Service.Devices.Handlers;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Peripherals.Hid;
using Nexus.Service.Peripherals.Nzxt;
using Nexus.Service.Sockets;
using Xunit;

namespace Nexus.Service.Tests.NzxtFanController;

public class NzxtFanControllerTests
{
    private sealed class FakeHid : IHidDevice
    {
        public readonly List<byte[]> Writes = new();
        public readonly Queue<byte[]> Incoming = new();
        public bool Disposed;
        public int EmptyReadsBefore;
        public bool FailReads;
        public int RespondAfterStartReports;
        public Action? OnRead;

        public int VendorId => NzxtFanControllerProtocol.VendorId;
        public int Pid = NzxtFanControllerProtocol.ProductIds[0];
        public int ProductId => Pid;
        public string Path => "fake-nzxt-fan-controller";
        public string? Serial => null;
        public int UsagePage => 0xFF00;
        public int Usage => 1;

        public bool SetFeature(ReadOnlySpan<byte> report) => false;
        public bool GetFeature(Span<byte> buffer) => false;
        public bool GetInputReport(Span<byte> buffer) => false;
        public bool SetOutputReport(ReadOnlySpan<byte> report) => false;

        public bool Write(ReadOnlySpan<byte> report)
        {
            Writes.Add(report.ToArray());
            return true;
        }

        public int Read(Span<byte> buffer, int timeoutMs)
        {
            OnRead?.Invoke();
            if (FailReads)
            {
                return -1;
            }
            if (EmptyReadsBefore > 0 || Incoming.Count == 0 || Writes.Count(w => w[1] == 0x03) < RespondAfterStartReports)
            {
                EmptyReadsBefore = Math.Max(0, EmptyReadsBefore - 1);
                System.Threading.Thread.Sleep(Math.Min(timeoutMs, 5));
                return 0;
            }
            var next = Incoming.Dequeue();
            next.CopyTo(buffer);
            return next.Length;
        }

        public void Dispose() => Disposed = true;
    }

    private static byte[] Status((int Mode, int Rpm, int Duty)[] fans)
    {
        var report = new byte[NzxtFanControllerProtocol.ReportLength];
        report[0] = 0x67;
        report[1] = 0x02;
        for (int i = 0; i < fans.Length; i++)
        {
            report[16 + i] = (byte)fans[i].Mode;
            report[24 + 2 * i] = (byte)(fans[i].Rpm & 0xFF);
            report[25 + 2 * i] = (byte)(fans[i].Rpm >> 8);
            report[40 + i] = (byte)fans[i].Duty;
        }
        return report;
    }

    private static readonly (int, int, int)[] ThreeFans = { (2, 1200, 50), (1, 300, 20), (0, 0, 0) };

    /// <summary>Duties written to one channel through fixed-duty reports, in order.</summary>
    private static List<int> DutyWrites(FakeHid hid, int channel) =>
        hid.Writes
            .Where(w => w[0] == 0x62 && (w[2] & (1 << channel)) != 0)
            .Select(w => (int)w[3 + channel])
            .ToList();

    private static (NzxtFanControllerHub Hub, FakeHid Hid) Connected()
    {
        var hid = new FakeHid();
        hid.Incoming.Enqueue(Status(ThreeFans));
        var hub = new NzxtFanControllerHub();
        hub.Attach(hid);
        Assert.True(hub.Connect());
        return (hub, hid);
    }

    private static NzxtFanControllerHub CycleHub(Func<long> clock) => new() { StatusTimeoutMs = 20, Clock = clock };

    private static void ConnectCycle(NzxtFanControllerHub hub)
    {
        var hid = new FakeHid();
        hid.Incoming.Enqueue(Status(ThreeFans));
        hub.Attach(hid);
        Assert.True(hub.Connect());
    }

    [Fact]
    public void ConnectionCycles_FirstTwoLogThirdIsSkipped()
    {
        long now = 1000;
        var hub = CycleHub(() => now);
        var logged = new List<bool>();
        for (int i = 0; i < 3; i++)
        {
            ConnectCycle(hub);
            logged.Add(hub.LogConnectionCycle);
            now += 1000;
            hub.Detach();
            Assert.Equal(hub.LogConnectionCycle, hub.LogDisconnect);
        }

        Assert.Equal(new[] { true, true, false }, logged);
    }

    [Fact]
    public void StableConnection_LogsDisconnectAndRestartsCycleCounting()
    {
        long now = 1000;
        var hub = CycleHub(() => now);
        for (int i = 0; i < 4; i++)
        {
            ConnectCycle(hub);
            now += 1000;
            hub.Detach();
        }
        ConnectCycle(hub);
        Assert.False(hub.LogConnectionCycle);

        now += 600_000;
        hub.Detach();
        Assert.True(hub.LogDisconnect);

        ConnectCycle(hub);
        Assert.True(hub.LogConnectionCycle);
    }

    [Fact]
    public void Detach_WithoutConnection_DoesNotLogDisconnect()
    {
        var hub = CycleHub(() => 1000);
        hub.Detach();

        Assert.False(hub.LogDisconnect);
    }

    [Fact]
    public void Status_DecodesModeRpmAndDutyPerChannel()
    {
        Assert.True(NzxtFanControllerProtocol.TryDecodeStatus(Status(ThreeFans), out var fans));

        Assert.Equal(NzxtFanControllerProtocol.FanChannelCount, fans.Length);
        Assert.Equal(new NzxtFanReading(2, 1200, 50), fans[0]);
        Assert.Equal(new NzxtFanReading(1, 300, 20), fans[1]);
        Assert.Equal(new NzxtFanReading(0, 0, 0), fans[2]);
    }

    [Fact]
    public void Status_RpmIsLittleEndianAcrossTwoBytes()
    {
        Assert.True(NzxtFanControllerProtocol.TryDecodeStatus(Status(new[] { (2, 0x0A1B, 0) }), out var fans));

        Assert.Equal(0x0A1B, fans[0].Rpm);
    }

    [Theory]
    [InlineData(0x67, 0x01)]
    [InlineData(0x11, 0x01)]
    [InlineData(0x21, 0x03)]
    public void NonStatusReports_AreNotDecoded(int id, int sub)
    {
        var report = Status(ThreeFans);
        report[0] = (byte)id;
        report[1] = (byte)sub;

        Assert.False(NzxtFanControllerProtocol.TryDecodeStatus(report, out var fans));
        Assert.Empty(fans);
    }

    [Fact]
    public void ShortReport_IsNotDecoded()
    {
        Assert.False(NzxtFanControllerProtocol.TryDecodeStatus(new byte[] { 0x67, 0x02, 0, 0 }, out _));
    }

    [Theory]
    [InlineData(0, 0x01, 75, 0, 0)]
    [InlineData(1, 0x02, 0, 75, 0)]
    [InlineData(2, 0x04, 0, 0, 75)]
    public void FixedDuty_SetsTheChannelMaskAndItsOwnDutyByte(int channel, int mask, int d0, int d1, int d2)
    {
        var report = NzxtFanControllerProtocol.EncodeFixedDuty(channel, 75);

        Assert.Equal(NzxtFanControllerProtocol.ReportLength, report.Length);
        Assert.Equal(new byte[] { 0x62, 0x01, (byte)mask, (byte)d0, (byte)d1, (byte)d2 }, report.Take(6).ToArray());
        Assert.All(report.Skip(6), b => Assert.Equal(0, b));
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(150, 100)]
    public void FixedDuty_ClampsToPercentRange(int asked, int sent)
    {
        Assert.Equal((byte)sent, NzxtFanControllerProtocol.EncodeFixedDuty(0, asked)[3]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void FixedDuty_RejectsAChannelPastTheThreeFanHeaders(int channel)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NzxtFanControllerProtocol.EncodeFixedDuty(channel, 50));
    }

    [Fact]
    public void Connect_SendsOnlyTheTwoFanReportingCommands()
    {
        var (_, hid) = Connected();

        Assert.Equal(2, hid.Writes.Count);
        Assert.Equal(
            new byte[] { 0x60, 0x02, 0x01, 0xE8, 0x01, 0x01, 0xE8, 0x01 },
            hid.Writes[0].Take(8).ToArray());
        Assert.Equal(new byte[] { 0x60, 0x03 }, hid.Writes[1].Take(2).ToArray());
        Assert.All(hid.Writes, w => Assert.Equal(0x60, w[0]));
    }

    private static readonly (int, int, int)[] FiveFans =
        { (2, 1200, 50), (1, 300, 20), (0, 0, 0), (2, 0x0A1B, 65), (1, 900, 35) };

    [Theory]
    [InlineData(0x2011)]
    [InlineData(0x2019)]
    [InlineData(0x201F)]
    public void SiblingProducts_KeepThreeChannelsAndStartReportingWith6003(int pid)
    {
        var hid = new FakeHid { Pid = pid };
        hid.Incoming.Enqueue(Status(FiveFans));
        var hub = new NzxtFanControllerHub();
        hub.Attach(hid);

        Assert.True(hub.Connect());

        Assert.Equal(NzxtFanControllerProtocol.FanChannelCount, hub.Fans.Length);
        Assert.Equal(new byte[] { 0x60, 0x03 }, hid.Writes[1].Take(2).ToArray());
        Assert.False(hub.SetFanDuty(3, 50));
        Assert.Equal(NzxtFanControllerHub.ProductName, hub.DisplayName);
    }

    [Fact]
    public void ControlHub_InitsWith6002Then6601()
    {
        var hid = new FakeHid { Pid = 0x2022 };
        hid.Incoming.Enqueue(Status(FiveFans));
        var hub = new NzxtFanControllerHub();
        hub.Attach(hid);

        Assert.True(hub.Connect());

        Assert.Equal(2, hid.Writes.Count);
        Assert.Equal(new byte[] { 0x60, 0x02, 0x01, 0xE8, 0x01, 0x01, 0xE8, 0x01 }, hid.Writes[0].Take(8).ToArray());
        Assert.Equal(new byte[] { 0x66, 0x01 }, hid.Writes[1].Take(2).ToArray());
        Assert.Equal(NzxtFanControllerHub.ControlHubName, hub.DisplayName);
    }

    [Fact]
    public void ControlHub_DecodesFiveChannelsIncludingFourAndFive()
    {
        var hid = new FakeHid { Pid = 0x2022 };
        hid.Incoming.Enqueue(Status(FiveFans));
        var hub = new NzxtFanControllerHub();
        hub.Attach(hid);
        Assert.True(hub.Connect());

        Assert.Equal(5, hub.Fans.Length);
        Assert.Equal(new NzxtFanReading(2, 0x0A1B, 65), hub.Fans[3]);
        Assert.Equal(new NzxtFanReading(1, 900, 35), hub.Fans[4]);
    }

    [Fact]
    public void ControlHub_DrivesChannelFiveAndRejectsASixth()
    {
        var hid = new FakeHid { Pid = 0x2022 };
        hid.Incoming.Enqueue(Status(FiveFans));
        var hub = new NzxtFanControllerHub();
        hub.Attach(hid);
        Assert.True(hub.Connect());
        hid.Writes.Clear();

        Assert.True(hub.SetFanDuty(4, 70));
        Assert.False(hub.SetFanDuty(5, 70));

        Assert.Equal(new byte[] { 0x62, 0x01, 0x10 }, hid.Writes.Single().Take(3).ToArray());
        Assert.Equal(70, hid.Writes.Single()[7]);
    }

    [Fact]
    public void ControlHub_SilenceResendsInitWith6601AndReconnectBroadcasts()
    {
        var hid = new FakeHid { Pid = 0x2022 };
        hid.Incoming.Enqueue(Status(FiveFans));
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);
        Assert.True(hub.Connect());
        hid.Writes.Clear();

        for (int i = 0; i < NzxtFanControllerHub.SilenceResendAfterMisses; i++)
        {
            Assert.False(hub.Poll());
        }

        Assert.Equal(2, hid.Writes.Count);
        Assert.Equal(new byte[] { 0x60, 0x02 }, hid.Writes[0].Take(2).ToArray());
        Assert.Equal(new byte[] { 0x66, 0x01 }, hid.Writes[1].Take(2).ToArray());
        Assert.Equal(5, hub.Fans.Length);
    }

    [Fact]
    public void FanChannelsPastTheAttachedDeviceCount_AreNotSoftwareControlled()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        hid.Writes.Clear();

        provider.DriveFanSpeed(NzxtFanControllerCoolingProvider.FanId(3), 60);

        Assert.Empty(hid.Writes);
        Assert.All(provider.GetFanChannels(), c => Assert.Equal(FanModes.Auto, c.Mode));
    }

    [Fact]
    public void ControlHub_Reattach_ReportsANewGeneration()
    {
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        var first = new FakeHid { Pid = 0x2022 };
        first.Incoming.Enqueue(Status(FiveFans));
        hub.Attach(first);
        Assert.True(hub.Connect());
        int gen = hub.Generation;
        hub.Detach();

        var second = new FakeHid { Pid = 0x2022 };
        second.Incoming.Enqueue(Status(FiveFans));
        hub.Attach(second);
        Assert.True(hub.Connect());

        Assert.NotEqual(gen, hub.Generation);
        Assert.Equal(5, hub.Fans.Length);
    }

    /// <summary>An enabled check that allows the given number of windows, then reports the gate off.</summary>
    private static Func<bool> WindowBudget(int windows)
    {
        int calls = 0;
        return () => ++calls <= windows;
    }

    [Fact]
    public void Connect_StopsWhenTheGateTurnsOffWithoutAStatusReport()
    {
        var hid = new FakeHid();
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);

        Assert.False(hub.Connect(default, WindowBudget(2)));
        Assert.False(hub.IsConnected);
    }

    private static byte[] Other(int id, int sub)
    {
        var report = new byte[NzxtFanControllerProtocol.ReportLength];
        report[0] = (byte)id;
        report[1] = (byte)sub;
        return report;
    }

    [Fact]
    public void Connect_FirstReportAfterSeveralWindowsConnectsOnTheSameHandleWithResends()
    {
        var hid = new FakeHid { RespondAfterStartReports = 4 };
        hid.Incoming.Enqueue(Status(ThreeFans));
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);

        Assert.True(hub.Connect());

        Assert.True(hub.IsConnected);
        Assert.False(hid.Disposed);
        Assert.Equal(4, StartReportingWrites(hid));
        Assert.Equal(4, hid.Writes.Count(w => w[0] == 0x60 && w[1] == 0x02));
    }

    [Fact]
    public void Connect_ReadableButSilentDeviceKeepsWaitingUntilTheGateTurnsOff()
    {
        var hid = new FakeHid();
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);

        Assert.False(hub.Connect(default, WindowBudget(25)));

        Assert.Equal(25, StartReportingWrites(hid));
        Assert.False(hub.LastReadFailed);
        Assert.False(hid.Disposed);
    }

    [Fact]
    public void Connect_ReturnsPromptlyWhenTheTokenIsCancelledMidWait()
    {
        using var cts = new System.Threading.CancellationTokenSource();
        var hid = new FakeHid { OnRead = () => cts.Cancel() };
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);

        Assert.False(hub.Connect(cts.Token));

        Assert.False(hub.IsConnected);
        Assert.False(hid.Disposed);
        Assert.Equal(1, StartReportingWrites(hid));
    }

    [Fact]
    public void Connect_ReturnsWhenTheGateTurnsOffMidWait()
    {
        bool enabled = true;
        var hid = new FakeHid { OnRead = () => enabled = false };
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);

        Assert.False(hub.Connect(default, () => enabled));

        Assert.False(hub.IsConnected);
        Assert.Equal(1, StartReportingWrites(hid));
    }

    [Fact]
    public void Connect_EndsWhenTheUsbDeviceVanishesDuringASilentWait()
    {
        bool present = true;
        bool absentReported = false;
        var hid = new FakeHid { OnRead = () => present = false };
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);
        var guard = ConnectGuard.Create(() => true, () => present, () => absentReported = true);

        Assert.False(hub.Connect(default, guard));

        Assert.True(absentReported);
        Assert.Equal(ConnectGuard.PresenceCheckEveryWindows - 1, StartReportingWrites(hid));
    }

    [Fact]
    public void Connect_ReadErrorGivesUpWithoutWaitingOutTheBound()
    {
        var hid = new FakeHid { FailReads = true };
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);

        Assert.False(hub.Connect());

        Assert.Equal(1, StartReportingWrites(hid));
        Assert.True(hub.LastReadFailed);
    }

    [Fact]
    public void Poll_ReadErrorMarksTheDeviceLostAtOnce()
    {
        var (hub, hid) = Connected();
        hid.FailReads = true;

        Assert.False(hub.Poll());

        Assert.True(hub.Lost);
    }

    [Fact]
    public void DescribeSilence_CountsReportsByIdAndNeverThrowsOnOddInput()
    {
        var hid = new FakeHid();
        for (int i = 0; i < 3; i++)
        {
            hid.Incoming.Enqueue(Other(0x21, 0x03));
        }
        hid.Incoming.Enqueue(new byte[] { 0x11 });
        for (int i = 0; i < 20; i++)
        {
            hid.Incoming.Enqueue(Other(0x30 + i, 0x01));
        }
        var hub = new NzxtFanControllerHub { StatusTimeoutMs = 20 };
        hub.Attach(hid);

        Assert.False(hub.Connect(default, WindowBudget(1)));
        var text = hub.DescribeSilence();

        Assert.Contains("21 03 x3", text);
        Assert.Contains("other x", text);
        Assert.Contains("no 67 02 yet", text);
    }

    [Fact]
    public void Poll_SkipsOtherReportsAndTakesTheNextStatus()
    {
        var (hub, hid) = Connected();
        var other = new byte[NzxtFanControllerProtocol.ReportLength];
        other[0] = 0x11;
        other[1] = 0x01;
        hid.Incoming.Enqueue(other);
        hid.Incoming.Enqueue(Status(new[] { (2, 900, 40) }));

        Assert.True(hub.Poll());

        Assert.Equal(900, hub.Fans[0].Rpm);
    }

    private static int StartReportingWrites(FakeHid hid) =>
        hid.Writes.Count(w => w[0] == 0x60 && w[1] == 0x03);

    private static int InitWrites(FakeHid hid) =>
        hid.Writes.Count(w => w[0] == 0x60 && (w[1] == 0x02 || w[1] == 0x03));

    [Fact]
    public void Poll_MissesBelowTheSilenceThresholdSendNothing()
    {
        var (hub, hid) = Connected();
        hub.StatusTimeoutMs = 20;
        hid.Writes.Clear();

        for (int i = 0; i < NzxtFanControllerHub.SilenceResendAfterMisses - 1; i++)
        {
            Assert.False(hub.Poll());
        }

        Assert.Equal(0, InitWrites(hid));
        Assert.False(hub.Lost);
    }

    [Fact]
    public void Poll_SilenceResendsTheInitExactlyOnceAtTheThreshold()
    {
        var (hub, hid) = Connected();
        hub.StatusTimeoutMs = 20;
        hid.Writes.Clear();

        for (int i = 0; i < NzxtFanControllerHub.MaxMissedPolls; i++)
        {
            Assert.False(hub.Poll());
        }

        Assert.Equal(2, hid.Writes.Count);
        Assert.Equal(new byte[] { 0x60, 0x02 }, hid.Writes[0].Take(2).ToArray());
        Assert.Equal(new byte[] { 0x60, 0x03 }, hid.Writes[1].Take(2).ToArray());
        Assert.True(hub.Lost);
    }

    [Fact]
    public void Poll_LossComesAfterTheSingleResendWithRoomToAnswerIt()
    {
        var (hub, hid) = Connected();
        hub.StatusTimeoutMs = 20;
        for (int i = 0; i < NzxtFanControllerHub.SilenceResendAfterMisses; i++)
        {
            Assert.False(hub.Poll());
        }
        hid.Writes.Clear();

        for (int i = NzxtFanControllerHub.SilenceResendAfterMisses; i < NzxtFanControllerHub.MaxMissedPolls - 1; i++)
        {
            Assert.False(hub.Poll());
            Assert.False(hub.Lost);
        }
        Assert.Empty(hid.Writes);

        Assert.False(hub.Poll());
        Assert.True(hub.Lost);
    }

    [Fact]
    public void Poll_ReplyAfterTheResendBeforeTheThresholdKeepsTheDeviceConnected()
    {
        var (hub, hid) = Connected();
        hub.StatusTimeoutMs = 20;
        for (int i = 0; i < NzxtFanControllerHub.SilenceResendAfterMisses + 2; i++)
        {
            hub.Poll();
        }
        hid.Incoming.Enqueue(Status(ThreeFans));

        Assert.True(hub.Poll());
        Assert.False(hub.Lost);
    }

    [Fact]
    public void Poll_StatusAfterTheResendRearmsIt()
    {
        var (hub, hid) = Connected();
        hub.StatusTimeoutMs = 20;
        for (int i = 0; i < NzxtFanControllerHub.SilenceResendAfterMisses; i++)
        {
            hub.Poll();
        }
        hid.Incoming.Enqueue(Status(ThreeFans));
        Assert.True(hub.Poll());
        hid.Writes.Clear();

        for (int i = 0; i < NzxtFanControllerHub.SilenceResendAfterMisses; i++)
        {
            hub.Poll();
        }

        Assert.Equal(2, InitWrites(hid));
    }

    [Fact]
    public void Silence_KeepsTheChannelsPresentWithTheLastReadings()
    {
        var (hub, _) = Connected();
        hub.StatusTimeoutMs = 20;
        var provider = new NzxtFanControllerCoolingProvider(hub);
        var before = provider.GetFanChannels();

        for (int i = 0; i < NzxtFanControllerHub.MaxMissedPolls - 1; i++)
        {
            hub.Poll();
            var channels = provider.GetFanChannels();
            Assert.Equal(NzxtFanControllerProtocol.FanChannelCount, channels.Count);
            Assert.Equal(before.Select(c => (c.Id, c.Rpm, c.DutyPercent)), channels.Select(c => (c.Id, c.Rpm, c.DutyPercent)));
        }
        Assert.True(hub.IsConnected);
        Assert.False(hub.Lost);
    }

    [Fact]
    public void Silence_DutyWrittenDuringSilenceIsStillSentAndReassertedAgainstTheNextReport()
    {
        var (hub, hid) = Connected();
        hub.StatusTimeoutMs = 20;
        var provider = new NzxtFanControllerCoolingProvider(hub);
        hub.Poll();
        hid.Writes.Clear();

        provider.SetFanSpeed(NzxtFanControllerCoolingProvider.FanId(0), 80);

        Assert.Single(hid.Writes, w => w[0] == 0x62 && w[1] == 0x01 && w[2] == 0x01 && w[3] == 80);
        hid.Writes.Clear();
        for (int i = 0; i < 3; i++)
        {
            hid.Incoming.Enqueue(Status(new[] { (2, 600, 25), (2, 600, 25), (2, 600, 25) }));
            Assert.True(hub.Poll());
            provider.ReassertControl();
        }
        Assert.Single(hid.Writes, w => w[0] == 0x62 && w[3] == 80);
    }

    [Fact]
    public void Poll_ShortSilenceStaysConnectedAndLongSilenceIsLost()
    {
        var (hub, hid) = Connected();
        hub.StatusTimeoutMs = 20;

        for (int i = 0; i < NzxtFanControllerHub.MaxMissedPolls - 1; i++)
        {
            Assert.False(hub.Poll());
        }
        Assert.False(hub.Lost);
        hid.Incoming.Enqueue(Status(ThreeFans));
        Assert.True(hub.Poll());
        for (int i = 0; i < NzxtFanControllerHub.MaxMissedPolls - 1; i++)
        {
            Assert.False(hub.Poll());
        }
        Assert.False(hub.Lost);

        Assert.False(hub.Poll());

        Assert.True(hub.Lost);
    }

    [Fact]
    public void ConnectAndDetachBroadcastCooling_FailedConnectDoesNot()
    {
        var ws = new MultiplexHub();
        var topics = new List<string>();
        ws.OnBroadcastForTest += (topic, _) => topics.Add(topic);
        using var sub = ws.AddTestSubscription(PanelTopics.Cooling);
        var hid = new FakeHid();
        var hub = new NzxtFanControllerHub(ws) { StatusTimeoutMs = 20 };
        hub.Attach(hid);

        Assert.False(hub.Connect(default, WindowBudget(2)));
        hub.Detach();
        Assert.Empty(topics);

        var hid2 = new FakeHid();
        hid2.Incoming.Enqueue(Status(ThreeFans));
        hub.Attach(hid2);
        Assert.True(hub.Connect());
        Assert.Single(topics);
        hub.Detach();

        Assert.Equal(2, topics.Count);
        Assert.All(topics, t => Assert.Equal(PanelTopics.Cooling, t));
    }

    [Fact]
    public void Detach_ClearsStateAndDisposesTheHandle()
    {
        var (hub, hid) = Connected();

        hub.Detach();

        Assert.False(hub.IsConnected);
        Assert.Empty(hub.Fans);
        Assert.True(hid.Disposed);
        Assert.False(hub.SetFanDuty(0, 50));
    }

    [Fact]
    public void Provider_ListsEveryHeaderUnderOneDevice()
    {
        var (hub, _) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);

        var channels = provider.GetFanChannels();

        Assert.Equal(new[] { "nzxt-fan-controller:fan0", "nzxt-fan-controller:fan1", "nzxt-fan-controller:fan2" },
            channels.Select(c => c.Id).ToArray());
        Assert.All(channels, c =>
        {
            Assert.Equal(NzxtFanControllerHub.DeviceId, c.DeviceId);
            Assert.Equal(NzxtFanControllerHub.ProductName, c.DeviceName);
            Assert.Equal(FanKinds.Fan, c.Kind);
            Assert.Equal(FanModes.Auto, c.Mode);
        });
        Assert.Equal(1200, channels[0].Rpm);
        Assert.Equal(50, channels[0].DutyPercent);
        var component = Assert.Single(provider.GetAll());
        Assert.Equal(NzxtFanControllerProtocol.FanChannelCount, component.Devices.Count);
    }

    [Fact]
    public void Provider_IsEmptyWhileDisconnected()
    {
        var provider = new NzxtFanControllerCoolingProvider(new NzxtFanControllerHub());

        Assert.Empty(provider.GetFanChannels());
        Assert.Empty(provider.GetAll());
        Assert.Empty(provider.GetTemperatureSources());
    }

    [Fact]
    public void SetFanSpeed_WritesTheDutyAndMarksTheChannelManual()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        hid.Writes.Clear();

        var applied = provider.SetFanSpeed("nzxt-fan-controller:fan1", 130);

        Assert.Equal(100, applied);
        var write = Assert.Single(hid.Writes);
        Assert.Equal(new byte[] { 0x62, 0x01, 0x02, 0, 100, 0 }, write.Take(6).ToArray());
        Assert.Equal(new[] { 100 }, DutyWrites(hid, 1));
        var channels = provider.GetFanChannels();
        Assert.Equal(FanModes.Manual, channels[1].Mode);
        Assert.Equal(FanModes.Auto, channels[0].Mode);
    }

    [Theory]
    [InlineData("nzxt-fan-controller:fan3")]
    [InlineData("nzxt-fan-controller:fan")]
    [InlineData("nzxt-fan-controller:fan-1")]
    [InlineData("nzxt-kraken:fan")]
    [InlineData("")]
    public void SetFanSpeed_IgnoresAnIdThatIsNotOneOfTheThreeChannels(string id)
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        hid.Writes.Clear();

        provider.DriveFanSpeed(id, 50);

        for (int ch = 0; ch < NzxtFanControllerProtocol.FanChannelCount; ch++)
        {
            Assert.Empty(DutyWrites(hid, ch));
        }
    }

    [Fact]
    public void Release_ReturnsTheChannelToAutoWithoutWriting()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        provider.DriveFanSpeed("nzxt-fan-controller:fan0", 60);
        hid.Writes.Clear();

        provider.ReleaseFan("nzxt-fan-controller:fan0");

        Assert.Empty(DutyWrites(hid, 0));
        Assert.Equal(FanModes.Auto, provider.GetFanChannels()[0].Mode);
    }

    private static void Reassert(NzxtFanControllerCoolingProvider provider, int times)
    {
        for (int i = 0; i < times; i++)
        {
            provider.ReassertControl();
        }
    }

    [Fact]
    public void Reassert_WritesAgainOnlyAfterSeveralReportsOffTheCommandedDuty()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        provider.DriveFanSpeed("nzxt-fan-controller:fan0", 80);
        hid.Writes.Clear();

        Reassert(provider, 2);
        Assert.Empty(DutyWrites(hid, 0));

        Reassert(provider, 1);
        Assert.Equal(new[] { 80 }, DutyWrites(hid, 0));
    }

    [Fact]
    public void Reassert_StopsAfterAFewResendsThatNeverConverge()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        provider.DriveFanSpeed("nzxt-fan-controller:fan0", 80);
        hid.Writes.Clear();

        Reassert(provider, 60);

        Assert.Equal(new[] { 80, 80, 80 }, DutyWrites(hid, 0));
    }

    [Fact]
    public void CapWarning_FiresOnceAfterTheLagAndRearmsOnANewDuty()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        provider.DriveFanSpeed("nzxt-fan-controller:fan0", 80);

        // Every allowed resend takes one lag; the cap is only reported after one more lag.
        Reassert(provider, 9);
        Assert.Equal(0, provider.CapWarnings);
        Reassert(provider, 2);
        Assert.Equal(0, provider.CapWarnings);
        Reassert(provider, 1);
        Assert.Equal(1, provider.CapWarnings);
        Reassert(provider, 30);
        Assert.Equal(1, provider.CapWarnings);

        provider.DriveFanSpeed("nzxt-fan-controller:fan0", 70);
        Reassert(provider, 12);
        Assert.Equal(2, provider.CapWarnings);
        Assert.Equal(new[] { 70, 70, 70, 70 }, DutyWrites(hid, 0).Skip(4).ToList());
    }

    [Fact]
    public void CapWarning_RearmsAfterTheChannelConverges()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        provider.DriveFanSpeed("nzxt-fan-controller:fan0", 80);
        Reassert(provider, 12);
        Assert.Equal(1, provider.CapWarnings);

        hid.Incoming.Enqueue(Status(new[] { (2, 1200, 80), (1, 300, 20), (0, 0, 0) }));
        Assert.True(hub.Poll());
        Reassert(provider, 1);
        hid.Incoming.Enqueue(Status(ThreeFans));
        Assert.True(hub.Poll());
        Reassert(provider, 12);

        Assert.Equal(2, provider.CapWarnings);
    }

    [Fact]
    public void Reassert_StartsOverAfterAReconnect()
    {
        var (hub, _) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        provider.DriveFanSpeed("nzxt-fan-controller:fan0", 80);
        Reassert(provider, 60);
        Assert.Equal(1, provider.CapWarnings);
        hub.Detach();
        var again = new FakeHid();
        again.Incoming.Enqueue(Status(ThreeFans));
        hub.Attach(again);
        Assert.True(hub.Connect());
        again.Writes.Clear();

        Reassert(provider, 3);
        Assert.Equal(new[] { 80 }, DutyWrites(again, 0));

        Reassert(provider, 9);
        Assert.Equal(2, provider.CapWarnings);
    }

    [Fact]
    public void Reassert_StillWritesAChannelWhoseModeByteReadsNone()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        provider.DriveFanSpeed("nzxt-fan-controller:fan2", 60);
        hid.Writes.Clear();

        Reassert(provider, 3);

        Assert.Equal(new[] { 60 }, DutyWrites(hid, 2));
    }

    [Fact]
    public void Reassert_LeavesAChannelAloneOnceItReportsTheCommandedDuty()
    {
        var (hub, hid) = Connected();
        var provider = new NzxtFanControllerCoolingProvider(hub);
        provider.DriveFanSpeed("nzxt-fan-controller:fan0", 50);
        hid.Writes.Clear();

        Reassert(provider, 6);

        Assert.Empty(DutyWrites(hid, 0));
    }

    [Fact]
    public void Handler_MatchesOnlySiblingProducts()
    {
        var handler = new NzxtFanControllerHandler(new NzxtFanControllerHub());

        Assert.Equal(
            new[] { new UsbId(0x1E71, 0x2011), new UsbId(0x1E71, 0x2019), new UsbId(0x1E71, 0x201F), new UsbId(0x1E71, 0x2022) },
            handler.Identifiers);
        Assert.False(handler.IsConnected(new[] { Entry(0x1E71, 0x2020), Entry(0x1E71, 0x2006), Entry(0x1E71, 0x3012), Entry(0x3402, 0x2011) }));
        Assert.False(handler.HasPage);
    }

    [Theory]
    [InlineData(0x2011)]
    [InlineData(0x2019)]
    [InlineData(0x201F)]
    [InlineData(0x2022)]
    public void Handler_ConnectedForEachSiblingProduct(int pid)
    {
        var handler = new NzxtFanControllerHandler(new NzxtFanControllerHub());

        Assert.True(handler.IsConnected(new[] { Entry(0x1E71, pid) }));
    }

    [Fact]
    public void Handler_IsOffByDefaultBecauseCamStartsWhitelisted()
    {
        Assert.False(DeviceControlPolicy.DefaultOn(NzxtFanControllerHub.DeviceId));
        Assert.Equal("nzxt-cam", DeviceControlPolicy.ConflictAppFor(NzxtFanControllerHub.DeviceId));
    }

    private static UsbDeviceEntry Entry(int vid, int pid) => new() { VendorId = vid, ProductId = pid };
}
