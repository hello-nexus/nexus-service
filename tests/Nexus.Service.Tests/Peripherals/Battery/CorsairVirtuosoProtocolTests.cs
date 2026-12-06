using System.Collections.Generic;
using Nexus.Service.Peripherals.Battery;
using Xunit;
using static Nexus.Service.Peripherals.Battery.CorsairVirtuosoProtocol;

namespace Nexus.Service.Tests.Peripherals.Battery;

public class CorsairVirtuosoProtocolTests
{
    // Captured: the dongle answered a battery get with 610 per-mille while iCUE showed High.
    private static readonly byte[] Reply610 = { 0x01, 0x01, 0x02, 0x00, 0x62, 0x02 };

    private static IReadOnlyList<(byte[] Report, long AtMs)> Window(params (byte[] Report, long AtMs)[] reports) => reports;

    [Fact]
    public void Get_request_is_report_02_to_the_headset_target_padded_to_the_output_length()
    {
        var frame = GetProperty(PropBattery, 65);

        Assert.Equal(65, frame.Length);
        Assert.Equal(new byte[] { 0x02, 0x09, 0x02, 0x0F }, frame[..4]);
        Assert.All(frame[4..], b => Assert.Equal(0, b));
        Assert.Equal(0x10, GetProperty(PropCharging, 65)[3]);
    }

    [Fact]
    public void Captured_battery_reply_is_610_per_mille()
    {
        var outcome = Evaluate(PropBattery, Window((Reply610, 40)));

        Assert.Equal(Verdict.Accepted, outcome.Verdict);
        Assert.Equal(610, outcome.Value);
    }

    [Fact]
    public void Charging_reply_2_is_discharging_and_1_is_charging()
    {
        Assert.Equal(Verdict.Accepted, Evaluate(PropCharging, Window((new byte[] { 0x01, 0x01, 0x02, 0x00, 0x02, 0x00 }, 30))).Verdict);
        Assert.False(Charging(2));
        Assert.True(Charging(1));
        Assert.Null(Charging(0));
        Assert.Null(Charging(3));
    }

    [Theory]
    [InlineData(new byte[] { 0x03, 0x01, 0x01, 0x10, 0x00, 0x01 }, 1)]
    [InlineData(new byte[] { 0x03, 0x01, 0x01, 0x10, 0x00, 0x02 }, 2)]
    public void Captured_charging_events_carry_the_state_in_byte_5(byte[] report, int expected)
    {
        Assert.Equal(expected, ChargingEventValue(report));
    }

    [Fact]
    public void Other_reports_are_not_charging_events()
    {
        Assert.Null(ChargingEventValue(new byte[] { 0x03, 0x01, 0x01, 0x0F, 0x62, 0x02 }));
        Assert.Null(ChargingEventValue(Reply610));
    }

    [Fact]
    public void Lighting_acks_are_not_get_replies_so_nothing_is_accepted_from_them()
    {
        var ack = new byte[] { 0x01, 0x01, 0x06, 0x00, 0x00, 0x00 };

        Assert.Equal(Verdict.NoReply, Evaluate(PropBattery, Window((ack, 10))).Verdict);
        Assert.Equal(Verdict.Accepted, Evaluate(PropBattery, Window((ack, 10), (Reply610, 40))).Verdict);
    }

    [Fact]
    public void A_battery_value_above_1000_per_mille_is_out_of_range()
    {
        var outcome = Evaluate(PropBattery, Window((new byte[] { 0x01, 0x01, 0x02, 0x00, 0xE9, 0x03 }, 20)));

        Assert.Equal(Verdict.OutOfRange, outcome.Verdict);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void A_battery_value_that_could_be_a_charging_reply_is_not_accepted(int value)
    {
        var outcome = Evaluate(PropBattery, Window((new byte[] { 0x01, 0x01, 0x02, 0x00, (byte)value, 0x00 }, 20)));

        Assert.Equal(Verdict.OutOfRange, outcome.Verdict);
    }

    [Fact]
    public void A_battery_value_just_above_the_charging_range_is_accepted()
    {
        Assert.Equal(Verdict.Accepted, Evaluate(PropBattery, Window((new byte[] { 0x01, 0x01, 0x02, 0x00, 0x04, 0x00 }, 20))).Verdict);
        Assert.Equal(Verdict.Accepted, Evaluate(PropBattery, Window((new byte[] { 0x01, 0x01, 0x02, 0x00, 0xE8, 0x03 }, 20))).Verdict);
    }

    [Fact]
    public void A_charging_reply_of_zero_is_not_accepted()
    {
        Assert.Equal(Verdict.OutOfRange, Evaluate(PropCharging, Window((new byte[] { 0x01, 0x01, 0x02, 0x00, 0x00, 0x00 }, 20))).Verdict);
    }

    [Fact]
    public void A_charging_value_above_3_is_out_of_range()
    {
        var outcome = Evaluate(PropCharging, Window((new byte[] { 0x01, 0x01, 0x02, 0x00, 0x62, 0x02 }, 20)));

        Assert.Equal(Verdict.OutOfRange, outcome.Verdict);
    }

    [Fact]
    public void A_nonzero_status_is_rejected()
    {
        var outcome = Evaluate(PropBattery, Window((new byte[] { 0x01, 0x01, 0x02, 0x01, 0x62, 0x02 }, 20)));

        Assert.Equal(Verdict.BadStatus, outcome.Verdict);
    }

    [Fact]
    public void A_second_get_reply_in_the_window_makes_both_ambiguous()
    {
        var other = new byte[] { 0x01, 0x01, 0x02, 0x00, 0x02, 0x00 };

        var outcome = Evaluate(PropBattery, Window((Reply610, 20), (other, 60)));

        Assert.Equal(Verdict.Ambiguous, outcome.Verdict);
    }

    [Fact]
    public void A_reply_after_the_window_is_late()
    {
        Assert.Equal(Verdict.Late, Evaluate(PropBattery, Window((Reply610, ReplyWindowMs + 1))).Verdict);
        Assert.Equal(Verdict.Accepted, Evaluate(PropBattery, Window((Reply610, ReplyWindowMs))).Verdict);
    }

    [Fact]
    public void No_reports_is_no_reply()
    {
        Assert.Equal(Verdict.NoReply, Evaluate(PropBattery, Window()).Verdict);
    }
}

public class AgreeingReadFilterTests
{
    [Fact]
    public void A_first_value_publishes_only_after_a_second_read_agrees()
    {
        var filter = new AgreeingReadFilter();

        Assert.Null(filter.Offer(610, out var needs));
        Assert.True(needs);
        Assert.Equal(610, filter.Offer(610, out needs));
        Assert.False(needs);
        Assert.Equal(610, filter.Published);
    }

    [Fact]
    public void A_stray_value_never_changes_the_published_one()
    {
        var filter = new AgreeingReadFilter();
        filter.Force(610);

        Assert.Null(filter.Offer(1000, out var needs));
        Assert.True(needs);
        // The next read is back to the real value: the stray is forgotten.
        Assert.Null(filter.Offer(610, out needs));
        Assert.False(needs);
        Assert.Equal(610, filter.Published);
    }

    [Fact]
    public void Two_agreeing_reads_change_the_published_value()
    {
        var filter = new AgreeingReadFilter();
        filter.Force(610);

        filter.Offer(590, out _);

        Assert.Equal(590, filter.Offer(590, out _));
        Assert.Equal(590, filter.Published);
    }
}
