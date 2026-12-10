using System;
using System.Collections.Generic;
using System.Threading;
using System.Linq;
using Nexus.Service.Peripherals.Battery;
using Xunit;

namespace Nexus.Service.Tests.Peripherals.Battery;

// Reads or sets the process-wide UI language, so it never runs beside another test that does.
[Collection("ServiceTextGlobal")]
public class TrayBatterySnapshotTests
{
    private static PeripheralBatteryReading Reading(string name, float? percent, bool? charging = null, PeripheralBatteryState state = PeripheralBatteryState.Connected) =>
        new(name, percent, charging, state);

    [Fact]
    public void Kill_switch_off_builds_no_rows()
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("G915", 99f) }, enabled: false).Rows;

        Assert.Empty(rows);
    }

    [Fact]
    public void No_batteries_gives_title_only_tooltip()
    {
        var rows = TrayBatterySnapshot.Build(new List<PeripheralBatteryReading>(), enabled: true).Rows;

        Assert.Empty(rows);
        Assert.Equal("Nexus", TrayBatterySnapshot.Tooltip(rows));
    }

    [Theory]
    [InlineData(61f, false, "Virtuoso SE  61%")]
    [InlineData(40f, true, "Virtuoso SE  Charging")]
    [InlineData(60.6f, null, "Virtuoso SE  61%")]
    public void Menu_text_shows_percent_or_the_charging_word(float percent, bool? charging, string expected)
    {
        var row = Assert.Single(TrayBatterySnapshot.Build(new[] { Reading("Virtuoso SE", percent, charging) }, enabled: true).Rows);

        Assert.Equal(expected, TrayBatterySnapshot.MenuText(row));
    }

    [Fact]
    public void A_charging_device_shows_the_word_instead_of_its_percent_in_menu_and_tooltip()
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("Virtuoso SE", 1f, charging: true), Reading("Unplugged", null, charging: true) }, enabled: true).Rows;

        Assert.All(rows, r => Assert.Null(r.Percent));
        Assert.All(rows, r => Assert.True(r.Charging));
        Assert.Equal("Nexus\nUnplugged  Charging\nVirtuoso SE  Charging", TrayBatterySnapshot.Tooltip(rows.OrderBy(r => r.Name).ToList()));
        Assert.DoesNotContain("%", TrayBatterySnapshot.Tooltip(rows));
    }

    [Fact]
    public void Tooltip_lists_connected_devices_before_asleep_ones()
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("A", 50f, state: PeripheralBatteryState.Asleep), Reading("B", 70f) }, enabled: true).Rows;

        Assert.Equal("Nexus\nB  70%\nA  Asleep", TrayBatterySnapshot.Tooltip(rows));
    }

    [Fact]
    public void Unplugging_brings_the_percent_back()
    {
        var row = Assert.Single(TrayBatterySnapshot.Build(new[] { Reading("Virtuoso SE", 99f, charging: false) }, enabled: true).Rows);

        Assert.Equal("Virtuoso SE  99%", TrayBatterySnapshot.MenuText(row));
    }

    [Theory]
    [InlineData(PeripheralBatteryState.Asleep, "Asleep")]
    [InlineData(PeripheralBatteryState.Off, "Off")]
    [InlineData(PeripheralBatteryState.Unavailable, "Unavailable")]
    public void Stale_device_shows_its_state_word_in_menu_and_tooltip_never_a_percent(PeripheralBatteryState state, string word)
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("G915", 80f, charging: true, state: state) }, enabled: true).Rows;

        var row = Assert.Single(rows);
        Assert.Null(row.Percent);
        Assert.False(row.Charging);
        Assert.Equal(state, row.Away);
        Assert.Equal($"G915  {word}", TrayBatterySnapshot.MenuText(row));
        Assert.Equal($"Nexus\nG915  {word}", TrayBatterySnapshot.Tooltip(rows));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-3f)]
    public void A_zero_reading_is_never_shown(float percent)
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("G915", percent) }, enabled: true).Rows;

        Assert.Null(Assert.Single(rows).Percent);
        Assert.DoesNotContain("0%", TrayBatterySnapshot.Tooltip(rows));
    }

    [Fact]
    public void A_device_with_no_reading_yet_has_no_percent()
    {
        var rows = TrayBatterySnapshot.Build(new[] { Reading("G915", null) }, enabled: true).Rows;

        Assert.Null(Assert.Single(rows).Percent);
    }

    [Fact]
    public void Tooltip_lists_live_devices_one_per_line()
    {
        var rows = TrayBatterySnapshot.Build(new[]
        {
            Reading("Virtuoso SE", 61f),
            Reading("G915", 99f),
            Reading("Xbox Ctrl", 40f, charging: true),
        }, enabled: true).Rows;

        Assert.Equal("Nexus\nVirtuoso SE  61%\nG915  99%\nXbox Ctrl  Charging", TrayBatterySnapshot.Tooltip(rows));
    }

    [Fact]
    public void Tooltip_never_passes_the_win32_limit_and_drops_whole_lines()
    {
        var readings = Enumerable.Range(0, 20).Select(i => Reading($"Device number {i}", 50f + i)).ToList();
        var rows = TrayBatterySnapshot.Build(readings, enabled: true).Rows;

        var tip = TrayBatterySnapshot.Tooltip(rows);

        Assert.True(tip.Length <= TrayBatterySnapshot.MaxTipLength);
        Assert.StartsWith("Nexus\nDevice number 0  50%", tip);
        Assert.All(tip.Split('\n').Skip(1), line => Assert.EndsWith("%", line));
    }

    [Fact]
    public void An_oversize_name_is_skipped_and_a_later_short_one_still_fits()
    {
        var rows = TrayBatterySnapshot.Build(new[]
        {
            Reading(new string('x', 200), 50f),
            Reading("G915", 99f),
        }, enabled: true).Rows;

        Assert.Equal("Nexus\nG915  99%", TrayBatterySnapshot.Tooltip(rows));
    }

    [Fact]
    public void Store_raises_Changed_only_when_a_reading_actually_changes()
    {
        var store = new PeripheralBatteryStore();
        var raised = 0;
        store.Changed += () => raised++;

        store.Update(PeripheralBatteryStore.SourceCorsair, "k", "Headset", percent: 61f);
        store.Update(PeripheralBatteryStore.SourceCorsair, "k", "Headset", percent: 61f);
        store.Update(PeripheralBatteryStore.SourceCorsair, "k", "Headset", percent: 60f);
        store.MarkState("k", PeripheralBatteryState.Asleep);
        store.RemoveSource(PeripheralBatteryStore.SourceCorsair);

        Assert.Equal(4, raised);
    }
}

public class TrayBatteryPublisherTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static TrayBatteriesPayload Payload(params (string Name, int? Percent)[] rows)
    {
        var p = new TrayBatteriesPayload();
        foreach (var (name, percent) in rows)
        {
            p.Rows.Add(new TrayBatteryRow { Name = name, Percent = percent });
        }
        return p;
    }

    private static Task Within(Task t) => t.WaitAsync(Wait);

    [Fact]
    public void SameAs_compares_rows_by_value_and_order()
    {
        Assert.True(Payload(("A", 5), ("B", null)).SameAs(Payload(("A", 5), ("B", null))));
        Assert.False(Payload(("A", 5)).SameAs(Payload(("A", 6))));
        Assert.False(Payload(("A", 5)).SameAs(Payload(("A", 5), ("B", 1))));
        Assert.False(Payload().SameAs(null));
    }

    // Records completed sends; tests await a send count through a completion source, never a timer.
    private sealed class Probe
    {
        private readonly object _lock = new();
        private readonly List<(int Count, TaskCompletionSource Done)> _waiters = new();
        public readonly List<int> Sent = new();
        public volatile int Percent = 1;
        public Func<Task>? DuringBuild;
        public Func<int, Task>? OnSend;

        public TrayBatteryPublisher Publisher()
        {
            return new TrayBatteryPublisher(
                () =>
                {
                    // The value is read first, so a change made while the build is held is missed by this pass.
                    var read = Percent;
                    DuringBuild?.Invoke().GetAwaiter().GetResult();
                    return Payload(("A", read));
                },
                async p =>
                {
                    var v = p.Rows[0].Percent!.Value;
                    if (OnSend is not null)
                    {
                        await OnSend(v);
                    }
                    lock (_lock)
                    {
                        Sent.Add(v);
                        foreach (var w in _waiters.Where(w => Sent.Count >= w.Count).ToList())
                        {
                            w.Done.TrySetResult();
                            _waiters.Remove(w);
                        }
                    }
                });
        }

        public Task Reached(int count)
        {
            lock (_lock)
            {
                if (Sent.Count >= count)
                {
                    return Task.CompletedTask;
                }
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((count, tcs));
                return tcs.Task;
            }
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Identical_payloads_are_not_resent_and_force_resends()
    {
        var probe = new Probe();
        var publisher = probe.Publisher();

        publisher.Signal();
        await Within(probe.Reached(1));

        // A second build of the same payload must not send; its build is observed through a signal.
        var built = Signal();
        probe.DuringBuild = () =>
        {
            built.TrySetResult();
            return Task.CompletedTask;
        };
        publisher.Signal();
        await Within(built.Task);
        probe.DuringBuild = null;
        publisher.Signal(force: true);
        await Within(probe.Reached(2));

        Assert.Equal(new[] { 1, 1 }, probe.Sent);
    }

    [Fact]
    public async Task An_exact_xbox_reading_change_from_90_to_100_reaches_the_tooltip()
    {
        var store = new PeripheralBatteryStore();
        var ingest = new XboxBatteryIngest(store, () => true, BatteryTestLog.Create(out _));
        var tips = new List<string>();
        var sent = new SemaphoreSlim(0);
        var publisher = new TrayBatteryPublisher(
            () => TrayBatterySnapshot.Build(store.Readings(), enabled: true),
            p =>
            {
                lock (tips)
                {
                    tips.Add(TrayBatterySnapshot.Tooltip(p.Rows));
                }
                sent.Release();
                return Task.CompletedTask;
            });
        store.Changed += () => publisher.Signal();
        static XboxBatterySnapshotPayload Snapshot(int percent)
        {
            var payload = new XboxBatterySnapshotPayload();
            payload.Controllers.Add(new XboxBatteryEntry { Id = "abcd", Name = "Xbox Wireless Controller", Percent = percent, Level = -1 });
            return payload;
        }

        ingest.Apply(Snapshot(90));
        await Within(sent.WaitAsync());
        ingest.Apply(Snapshot(100));
        await Within(sent.WaitAsync());

        lock (tips)
        {
            Assert.Equal(new[] { "Nexus\nXbox Wireless Controller  90%", "Nexus\nXbox Wireless Controller  100%" }, tips);
        }
    }

    [Fact]
    public async Task A_signal_during_the_build_is_not_lost()
    {
        var probe = new Probe();
        var inBuild = Signal();
        var release = Signal();
        var first = true;
        probe.DuringBuild = async () =>
        {
            if (!first)
            {
                return;
            }
            first = false;
            inBuild.TrySetResult();
            await release.Task;
        };
        var publisher = probe.Publisher();

        publisher.Signal();
        await Within(inBuild.Task);
        // The first build already holds the old value; the change and its signal land mid-build.
        probe.Percent = 2;
        publisher.Signal();
        release.SetResult();
        await Within(probe.Reached(2));

        Assert.Equal(new[] { 1, 2 }, probe.Sent);
    }

    [Fact]
    public async Task A_failed_send_does_not_make_the_same_payload_skip_later()
    {
        var probe = new Probe();
        var failed = Signal();
        var fail = true;
        probe.OnSend = _ =>
        {
            if (fail)
            {
                failed.TrySetResult();
                throw new InvalidOperationException("pipe down");
            }
            return Task.CompletedTask;
        };
        var publisher = probe.Publisher();

        publisher.Signal();
        await Within(failed.Task);
        fail = false;
        publisher.Signal();
        await Within(probe.Reached(1));

        Assert.Equal(new[] { 1 }, probe.Sent);
    }

    [Fact]
    public async Task Two_sends_never_overlap()
    {
        var probe = new Probe();
        var active = 0;
        var maxActive = 0;
        var inSend = Signal();
        var release = Signal();
        var gated = true;
        probe.OnSend = async _ =>
        {
            var now = Interlocked.Increment(ref active);
            maxActive = Math.Max(maxActive, now);
            if (gated)
            {
                gated = false;
                inSend.TrySetResult();
                await release.Task;
            }
            Interlocked.Decrement(ref active);
        };
        var publisher = probe.Publisher();

        publisher.Signal();
        await Within(inSend.Task);
        probe.Percent = 2;
        publisher.Signal();
        publisher.Signal();
        release.SetResult();
        await Within(probe.Reached(2));

        Assert.Equal(1, maxActive);
        Assert.Equal(new[] { 1, 2 }, probe.Sent);
    }
}
