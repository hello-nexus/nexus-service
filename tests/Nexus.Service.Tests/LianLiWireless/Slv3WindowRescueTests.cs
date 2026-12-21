using Nexus.Service.Lighting;
using Nexus.Service.Lighting.Engine;
using Nexus.Service.Peripherals.LianLiWireless;
using Nexus.Service.Persistence;

namespace Nexus.Service.Tests.LianLiWireless;

public class Slv3WindowRescueTests
{
    private const long Tpm = TimeSpan.TicksPerMillisecond;
    private const int RigLeds = 16;
    private const string LostIdx = "02080802";

    private sealed class Rig
    {
        public const double NowUtcMs = 1_001_000;

        public long Now = 1_000_000 * Tpm;
        public readonly Slv3Hub Hub;
        public readonly Slv3TestHub.FakeTxTransport Tx;
        public readonly Slv3LightingFrameWriter Writer;
        public readonly Slv3LightingFrameWriter.ChainRolling St;
        public readonly string Mac = "112233445566";

        public long HubNow => Now / Tpm;
        public Slv3DeviceWatch Watch => Hub.DeviceWatch;

        public Rig(int divisor = 1, int stretch = 1, int playedFrames = 10)
        {
            var (hub, net, tx) = Slv3TestHub.CreateConnected(() => Now / Tpm);
            net.Fans.Add(new Slv3TestHub.SimulatedFan { Mac = Convert.FromHexString(Mac), MasterMac = net.MasterMac, RxType = 1, FanCount = 1 });
            Assert.True(hub.DriveTick());
            var store = new InMemoryConfigStore();
            var identify = new Np50IdentifyTracker();
            Hub = hub;
            Tx = tx;
            Writer = new Slv3LightingFrameWriter(new LightingEngine(), hub, store, identify, new Slv3LightingDeviceProvider(hub, store, identify), () => Now);
            for (var i = 0; i < 8; i++)
            {
                var utc = 1_000_000.0 + i * 250;
                Writer._clock.Add((utc, 5_000 + 1.6002 * utc));
            }
            var current = (long)Math.Floor((5_000 + 1.6002 * NowUtcMs) / Slv3LightingFrameWriter.WindowIntervalTicks);
            St = new Slv3LightingFrameWriter.ChainRolling
            {
                WindowFirstFrame = current - playedFrames,
                WindowPayload = new byte[Slv3LightingFrameWriter.WindowFrames / divisor * RigLeds * 3],
                WindowLedCount = RigLeds,
                WindowDivisor = divisor,
                WindowFramesPlayed = Slv3LightingFrameWriter.WindowFrames,
                WindowStretchPlayed = stretch,
            };
            Writer._rolling[Mac] = St;
        }

        // The chain echoed an earlier window and its newest upload went out this long ago.
        public Rig Lost(int ageMs = 1_600)
        {
            var sent = HubNow - ageMs;
            Watch.NoteSent(Mac, "02080801", sent - 10_000);
            Watch.NoteReported(Mac, "02080801", sent - 9_900, _ => { });
            Watch.NoteSent(Mac, LostIdx, sent);
            return this;
        }

        // True when this tick started a rescue; it is awaited so its sends are on the fake TX.
        public async Task<bool> Tick()
        {
            Writer.UpdateStoredResend(Mac, St, NowUtcMs);
            if (St.Resend is null) return false;
            await St.Resend;
            return true;
        }

        public string LastSentIndex() => Convert.ToHexString(
            Tx.SentFrames.Last(f => f[1] == 0 && f[4] == Slv3Protocol.RfFrameType && f[5] == Slv3Protocol.RfRgbSync).AsSpan(18, 4));
    }

    [Theory]
    [InlineData(1_499, false)]
    [InlineData(1_500, true)]
    [InlineData(2_000, true)]
    [InlineData(2_301, false)]
    [InlineData(9_000, false)]
    public async Task A_rescue_goes_out_only_when_the_newest_upload_is_unechoed_for_1500_to_2300_ms(int ageMs, bool fires)
    {
        var rig = new Rig().Lost(ageMs);
        var sent = rig.Tx.SentFrames.Count;

        Assert.Equal(fires, await rig.Tick());

        Assert.Equal(fires, rig.Tx.SentFrames.Count > sent);
        Assert.Equal(fires ? 1 : 0, rig.Watch.TakeRescueStats(rig.Mac).Rescues);
    }

    [Fact]
    public async Task One_lost_upload_is_rescued_once()
    {
        var rig = new Rig().Lost();
        Assert.True(await rig.Tick());
        Assert.False(await rig.Tick());
        rig.Now += 1_600 * Tpm;
        Assert.False(await rig.Tick());
    }

    [Fact]
    public async Task No_rescue_goes_out_during_an_upload_an_intent_a_recovery_or_after_the_echo()
    {
        var busy = new Rig().Lost();
        busy.St.Upload = new TaskCompletionSource<bool>().Task;
        Assert.False(await busy.Tick());

        var intent = new Rig().Lost();
        intent.St.IntentPending = true;
        Assert.False(await intent.Tick());

        var recovering = new Rig().Lost();
        recovering.St.Recovering = true;
        Assert.False(await recovering.Tick());

        var echoed = new Rig().Lost();
        echoed.Watch.NoteReported(echoed.Mac, LostIdx, echoed.HubNow, _ => { });
        Assert.False(await echoed.Tick());
    }

    [Fact]
    public async Task A_chain_is_not_rescued_past_three_in_a_row_without_an_echo()
    {
        var rig = new Rig().Lost();
        for (var i = 0; i < Slv3DeviceWatch.MaxRescuesWithoutEcho; i++)
        {
            rig.Watch.NoteRescueStart(rig.Mac, "02080801", rig.HubNow - 1_600);
        }
        Assert.False(await rig.Tick());
    }

    [Fact]
    public async Task A_rescue_the_chain_echoes_is_saved_and_one_whose_original_echoes_is_spurious()
    {
        var saved = new Rig().Lost();
        Assert.True(await saved.Tick());
        Assert.NotEqual(LostIdx, saved.LastSentIndex());
        saved.Watch.NoteReported(saved.Mac, saved.LastSentIndex(), saved.HubNow, _ => { });
        Assert.Equal((1, 1, 0, 0), saved.Watch.TakeRescueStats(saved.Mac));

        var spurious = new Rig().Lost();
        Assert.True(await spurious.Tick());
        spurious.Watch.NoteReported(spurious.Mac, LostIdx, spurious.HubNow, _ => { });
        Assert.Equal((1, 0, 1, 0), spurious.Watch.TakeRescueStats(spurious.Mac));
    }

    [Fact]
    public async Task A_reduced_window_is_rescued_but_one_from_another_plan_or_almost_played_out_is_not()
    {
        Assert.True(await new Rig(divisor: 2).Lost().Tick());
        Assert.False(await new Rig(stretch: 3).Lost().Tick());
        Assert.False(await new Rig(playedFrames: 40).Lost().Tick());
    }

    [Fact]
    public async Task A_rescue_the_budget_has_no_room_for_sends_nothing_and_does_not_count_against_the_chain()
    {
        var rig = new Rig().Lost();
        rig.Hub.TxBudget.Add(Slv3TxBudget.PayloadsPerSecond);
        var sent = rig.Tx.SentFrames.Count;

        rig.Writer.UpdateStoredResend(rig.Mac, rig.St, Rig.NowUtcMs);
        Assert.True(SpinWait.SpinUntil(() => rig.Hub.TxBudget.QueuedFor(rig.Mac), 5_000));
        rig.Now += Slv3LightingFrameWriter.RescueMaxAgeMs * Tpm;
        // The clock jump also empties the budget window, so it is filled again before the queue looks.
        rig.Hub.TxBudget.Add(Slv3TxBudget.PayloadsPerSecond);
        await rig.St.Resend!;

        Assert.Equal(sent, rig.Tx.SentFrames.Count);
        Assert.Equal(0, rig.Watch.TakeRescueStats(rig.Mac).Rescues);
        Assert.True(rig.Watch.RescueAllowed(rig.Mac));
    }
}
