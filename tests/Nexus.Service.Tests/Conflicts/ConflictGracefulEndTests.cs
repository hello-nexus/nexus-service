using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Conflicts;
using Xunit;

namespace Nexus.Service.Tests.Conflicts;

public class ConflictGracefulEndTests
{
    private static readonly ConflictAppDefinition Graceful = new()
    {
        Id = "app",
        DisplayName = "App",
        ProcessNames = new[] { "App", "AppService" },
        GracefulProcessNames = new[] { "App" },
    };

    private static readonly ConflictAppDefinition Plain = new()
    {
        Id = "plain",
        DisplayName = "Plain",
        ProcessNames = new[] { "Plain" },
    };

    private sealed class Rig
    {
        public long Now;
        /// <summary>When the app's own process exits; null means it never does.</summary>
        public long? ExitsAt;
        /// <summary>A service or helper process that outlives the app until a kill.</summary>
        public bool Leftover;
        public bool BackOffRunning;
        /// <summary>How old the app already is when the end starts.</summary>
        public long AppAgeAtStartMs = 60_000;
        public SessionEndOutcome Outcome = SessionEndOutcome.Delivered;
        public long NoWindowsUntil;
        public readonly List<long> Sends = new();
        public readonly List<long> Kills = new();
        public readonly List<string> Log = new();
        public readonly ConflictGracefulEnd End;

        public Rig(long? exitsAt, bool canSend = true)
        {
            ExitsAt = exitsAt;
            End = new ConflictGracefulEnd(
                _ => ExitsAt is { } e && Now >= e ? Array.Empty<int>() : new[] { 4242 },
                _ => AppAgeAtStartMs + Now,
                (_, _) =>
                {
                    Sends.Add(Now);
                    return Now < NoWindowsUntil ? SessionEndOutcome.NoWindows : Outcome;
                },
                _ => (ExitsAt is not { } e || Now < e) || Leftover,
                _ => BackOffRunning,
                _ =>
                {
                    Kills.Add(Now);
                    ExitsAt = Now;
                    Leftover = false;
                },
                () => Now,
                ms => Now += ms,
                Log.Add,
                canSend);
        }
    }

    private static long Ms(TimeSpan t) => (long)t.TotalMilliseconds;

    [Fact]
    public void An_app_that_closes_on_the_request_is_never_killed()
    {
        var rig = new Rig(exitsAt: 3000);

        rig.End.End(Graceful);

        Assert.Single(rig.Sends);
        Assert.Empty(rig.Kills);
        Assert.Contains(rig.Log, l => l.Contains("closed after"));
    }

    [Fact]
    public void An_app_that_stays_is_killed_only_after_the_wait_from_the_delivery()
    {
        var rig = new Rig(exitsAt: null);

        rig.End.End(Graceful);

        Assert.InRange(Assert.Single(rig.Kills), Ms(ConflictGracefulEnd.Wait), Ms(ConflictGracefulEnd.Wait) + 1000);
    }

    [Fact]
    public void A_delivered_request_is_not_repeated_to_an_app_past_its_startup()
    {
        var rig = new Rig(exitsAt: null);

        rig.End.End(Graceful);

        Assert.Single(rig.Sends);
        Assert.InRange(Assert.Single(rig.Kills), Ms(ConflictGracefulEnd.Wait), Ms(ConflictGracefulEnd.Wait) + 1000);
    }

    [Fact]
    public void An_app_still_starting_up_is_asked_again_until_a_request_lands_past_the_startup_window()
    {
        var rig = new Rig(exitsAt: null) { AppAgeAtStartMs = 1000 };

        rig.End.End(Graceful);

        // Every Resend through the window, plus one past it, then the plain wait before the kill.
        Assert.True(rig.Sends.Count >= 8);
        Assert.True(rig.Sends.Last() + rig.AppAgeAtStartMs >= Ms(ConflictGracefulEnd.StartupWindow));
        Assert.All(rig.Sends.Zip(rig.Sends.Skip(1)), p => Assert.True(p.Second - p.First >= Ms(ConflictGracefulEnd.Resend)));
        Assert.True(Assert.Single(rig.Kills) >= Ms(ConflictGracefulEnd.StartupWindow) - rig.AppAgeAtStartMs + Ms(ConflictGracefulEnd.Wait));
    }

    [Fact]
    public void An_app_that_only_reacts_after_its_startup_is_not_killed()
    {
        var rig = new Rig(exitsAt: null) { AppAgeAtStartMs = 1000 };
        var end = new ConflictGracefulEnd(
            _ => rig.ExitsAt is { } e && rig.Now >= e ? Array.Empty<int>() : new[] { 7 },
            _ => 1000 + rig.Now,
            (_, _) =>
            {
                rig.Sends.Add(rig.Now);
                // A request sent while the app is still starting is delivered but ignored.
                if (1000 + rig.Now >= Ms(ConflictGracefulEnd.StartupWindow)) rig.ExitsAt ??= rig.Now + 2000;
                return SessionEndOutcome.Delivered;
            },
            _ => rig.ExitsAt is not { } e || rig.Now < e,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.Empty(rig.Kills);
    }

    [Fact]
    public void An_app_with_no_windows_yet_is_asked_again_and_not_killed_early()
    {
        var rig = new Rig(exitsAt: null) { NoWindowsUntil = 7000 };
        rig.Outcome = SessionEndOutcome.Delivered;
        var end = new ConflictGracefulEnd(
            _ => rig.ExitsAt is { } e && rig.Now >= e ? Array.Empty<int>() : new[] { 7 },
            _ => 60_000 + rig.Now,
            (_, _) =>
            {
                rig.Sends.Add(rig.Now);
                if (rig.Now < rig.NoWindowsUntil) return SessionEndOutcome.NoWindows;
                rig.ExitsAt ??= rig.Now + 2500;
                return SessionEndOutcome.Delivered;
            },
            _ => rig.ExitsAt is not { } e || rig.Now < e,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.Empty(rig.Kills);
        Assert.True(rig.Sends.Count >= 3);
    }

    [Fact]
    public void A_helper_that_never_answers_gets_the_long_wait_before_the_kill()
    {
        var rig = new Rig(exitsAt: null) { Outcome = SessionEndOutcome.HelperUnavailable };

        rig.End.End(Graceful);

        Assert.InRange(Assert.Single(rig.Kills), Ms(ConflictGracefulEnd.NotReachableWait), Ms(ConflictGracefulEnd.NotReachableWait) + 1000);
        Assert.Contains(rig.Log, l => l.Contains("HelperUnavailable"));
    }

    [Fact]
    public void A_helper_that_comes_up_late_still_gets_its_request_delivered()
    {
        var rig = new Rig(exitsAt: null);
        var end = new ConflictGracefulEnd(
            _ => rig.ExitsAt is { } e && rig.Now >= e ? Array.Empty<int>() : new[] { 7 },
            _ => 60_000 + rig.Now,
            (_, _) =>
            {
                rig.Sends.Add(rig.Now);
                if (rig.Now < 12_000) return SessionEndOutcome.HelperUnavailable;
                rig.ExitsAt ??= rig.Now + 2000;
                return SessionEndOutcome.Delivered;
            },
            _ => rig.ExitsAt is not { } e || rig.Now < e,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.Empty(rig.Kills);
    }

    [Fact]
    public void A_refused_request_means_a_higher_integrity_app_and_is_killed_at_once()
    {
        var rig = new Rig(exitsAt: null) { Outcome = SessionEndOutcome.Refused };

        rig.End.End(Graceful);

        Assert.Equal(new long[] { 0 }, rig.Kills);
    }

    [Fact]
    public void Leftover_services_are_ended_the_moment_the_app_itself_is_gone()
    {
        var rig = new Rig(exitsAt: 2000) { Leftover = true };

        rig.End.End(Graceful);

        // The app exits at 2000 ms; the leftover is ended right then, not after the wait.
        Assert.InRange(Assert.Single(rig.Kills), 2000, 2500);
    }

    [Fact]
    public void A_launcher_up_before_the_app_process_is_waited_for_not_killed()
    {
        // The app's own process appears 8 s in, then closes on the request.
        var rig = new Rig(exitsAt: null) { Leftover = true };
        long appUpAt = 8000;
        var end = new ConflictGracefulEnd(
            _ => rig.Now >= appUpAt && (rig.ExitsAt is not { } e || rig.Now < e) ? new[] { 7 } : Array.Empty<int>(),
            _ => 60_000,
            (_, _) =>
            {
                rig.Sends.Add(rig.Now);
                rig.ExitsAt ??= rig.Now + 2000;
                return SessionEndOutcome.Delivered;
            },
            _ => true,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.All(rig.Sends, t => Assert.True(t >= appUpAt));
        // The launcher left over is ended only once the app has closed.
        Assert.All(rig.Kills, t => Assert.True(t >= appUpAt));
    }

    [Fact]
    public void A_send_that_throws_counts_as_no_helper_and_the_hard_kill_still_follows()
    {
        var rig = new Rig(exitsAt: null);
        var end = new ConflictGracefulEnd(
            _ => rig.ExitsAt is { } e && rig.Now >= e ? Array.Empty<int>() : new[] { 7 },
            _ => 60_000,
            (_, _) => throw new System.IO.IOException("pipe closed"),
            _ => rig.ExitsAt is not { } e || rig.Now < e,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms,
            rig.Log.Add);

        end.End(Graceful);

        Assert.InRange(Assert.Single(rig.Kills), Ms(ConflictGracefulEnd.NotReachableWait), Ms(ConflictGracefulEnd.NotReachableWait) + 1000);
        Assert.Contains(rig.Log, l => l.Contains("pipe closed"));
    }

    [Fact]
    public void Each_send_is_given_no_more_than_what_is_left_of_the_deadline()
    {
        var rig = new Rig(exitsAt: null);
        var timeouts = new List<int>();
        var end = new ConflictGracefulEnd(
            _ => new[] { 7 },
            _ => 60_000,
            (_, timeoutMs) =>
            {
                timeouts.Add(timeoutMs);
                rig.Now += timeoutMs;
                return SessionEndOutcome.HelperUnavailable;
            },
            _ => true,
            _ => false,
            _ => rig.Kills.Add(rig.Now),
            () => rig.Now,
            ms => rig.Now += ms);

        end.End(Graceful);

        Assert.Equal((int)Ms(ConflictGracefulEnd.NotReachableWait), timeouts[0]);
        Assert.True(timeouts.Count >= 1);
        // Even when every send uses its whole allowance, the kill comes at the deadline, not a send later.
        Assert.True(Assert.Single(rig.Kills) <= Ms(ConflictGracefulEnd.NotReachableWait) + 2500);
    }

    [Fact]
    public void While_an_installer_runs_nothing_is_sent_and_nothing_is_ended()
    {
        var rig = new Rig(exitsAt: null) { BackOffRunning = true };

        rig.End.End(Graceful);
        rig.End.End(Plain);

        Assert.Empty(rig.Sends);
        Assert.Empty(rig.Kills);
    }

    [Fact]
    public void Without_a_way_to_send_the_app_is_killed_at_once()
    {
        var rig = new Rig(exitsAt: null, canSend: false);

        rig.End.End(Graceful);

        Assert.Empty(rig.Sends);
        Assert.Equal(new long[] { 0 }, rig.Kills);
    }

    [Fact]
    public void An_app_with_no_graceful_names_is_killed_at_once()
    {
        var rig = new Rig(exitsAt: null);

        rig.End.End(Plain);

        Assert.Empty(rig.Sends);
        Assert.Equal(new long[] { 0 }, rig.Kills);
    }

    [Fact]
    public void An_app_already_gone_is_left_alone()
    {
        var rig = new Rig(exitsAt: 0);

        rig.End.End(Graceful);

        Assert.Empty(rig.Sends);
        Assert.Empty(rig.Kills);
    }

    [Fact]
    public void The_outcome_reports_running_before_and_after()
    {
        var rig = new Rig(exitsAt: 3000);

        var outcome = rig.End.EndWithOutcome(Graceful);

        Assert.True(outcome.RunningBefore);
        Assert.False(outcome.RunningAfter);
        Assert.True(outcome.Killed);
    }

    [Fact]
    public void The_catalog_ends_the_icue_main_process_gracefully()
    {
        var icue = ConflictAppCatalog.All.Single(a => a.Id == "icue");

        Assert.Contains("iCUE", icue.GracefulProcessNames);
        Assert.All(icue.GracefulProcessNames, n => Assert.Contains(n, icue.ProcessNames));
    }

    [Fact]
    public void Immediate_kill_pauses_spd_waits_outside_smbus_kills_and_reclaims_in_order()
    {
        var events = new List<string>();
        var ender = new ConflictGracefulEnd(
            _ => Array.Empty<int>(),
            _ => 0,
            (_, _) => SessionEndOutcome.Delivered,
            _ => false,
            _ => false,
            def => events.Add($"kill:{def.Id}"),
            () => 0,
            _ => { },
            canSend: true,
            pauseSpd: () =>
            {
                events.Add("pause");
                return new ActionDisposable(() => events.Add("unpause"));
            },
            waitOutsideSmbus: () => events.Add("wait"),
            reclaimSmbus: reason => events.Add($"reclaim:{reason}"));

        ender.End(Plain);

        Assert.Equal(
            new[] { "pause", "wait", "kill:plain", "reclaim:after conflict kill (plain)", "unpause" },
            events);
    }

    [Fact]
    public void Hard_kill_throwing_still_reclaims_smbus_and_unpauses_spd()
    {
        var events = new List<string>();
        var ender = new ConflictGracefulEnd(
            _ => Array.Empty<int>(),
            _ => 0,
            (_, _) => SessionEndOutcome.Delivered,
            _ => false,
            _ => false,
            _ =>
            {
                events.Add("kill");
                throw new InvalidOperationException("boom");
            },
            () => 0,
            _ => { },
            canSend: true,
            pauseSpd: () =>
            {
                events.Add("pause");
                return new ActionDisposable(() => events.Add("unpause"));
            },
            waitOutsideSmbus: () => events.Add("wait"),
            reclaimSmbus: reason => events.Add($"reclaim:{reason}"));

        Assert.Throws<InvalidOperationException>(() => ender.End(Plain));

        Assert.Equal(
            new[] { "pause", "wait", "kill", "reclaim:after conflict kill (plain)", "unpause" },
            events);
    }

    [Fact]
    public void Graceful_exit_reclaims_smbus_under_spd_pause()
    {
        var now = 0L;
        var events = new List<string>();
        var ender = new ConflictGracefulEnd(
            _ => now >= 1000 ? Array.Empty<int>() : new[] { 4242 },
            _ => 60_000 + now,
            (_, _) => SessionEndOutcome.Delivered,
            _ => now < 1000,
            _ => false,
            def => events.Add($"kill:{def.Id}"),
            () => now,
            ms => now += ms,
            canSend: true,
            pauseSpd: () =>
            {
                events.Add("pause");
                return new ActionDisposable(() => events.Add("unpause"));
            },
            waitOutsideSmbus: () => events.Add("wait"),
            reclaimSmbus: reason => events.Add($"reclaim:{reason}"));

        ender.End(Graceful);

        Assert.Equal(
            new[] { "pause", "wait", "reclaim:after conflict close (app)", "unpause" },
            events);
    }

    [Fact]
    public void Setting_conflict_does_not_pause_spd_or_reclaim_smbus()
    {
        var setting = new ConflictAppDefinition
        {
            Id = "windows-dynamic-lighting",
            DisplayName = "Windows Dynamic Lighting",
            IsSetting = true,
        };
        var events = new List<string>();
        var ender = new ConflictGracefulEnd(
            _ => Array.Empty<int>(),
            _ => 0,
            (_, _) => SessionEndOutcome.Delivered,
            _ => false,
            _ => false,
            def => events.Add($"kill:{def.Id}"),
            () => 0,
            _ => { },
            canSend: true,
            pauseSpd: () =>
            {
                events.Add("pause");
                return new ActionDisposable(() => events.Add("unpause"));
            },
            waitOutsideSmbus: () => events.Add("wait"),
            reclaimSmbus: reason => events.Add($"reclaim:{reason}"));

        ender.End(setting);

        Assert.Equal(new[] { "kill:windows-dynamic-lighting" }, events);
    }

    [Fact]
    public void Smbus_conflict_hard_kill_holds_kill_gate_and_lock_around_kill_under_spd_pause()
    {
        var smbusApp = new ConflictAppDefinition
        {
            Id = "msi-led-keeper",
            DisplayName = "MSI LED Keeper",
            ProcessNames = new[] { "LEDKeeper2" },
            UsesSmbus = true,
        };
        var events = new List<string>();
        var ender = new ConflictGracefulEnd(
            _ => Array.Empty<int>(),
            _ => 0,
            (_, _) => SessionEndOutcome.Delivered,
            _ => false,
            _ => false,
            def => events.Add($"kill:{def.Id}"),
            () => 0,
            _ => { },
            canSend: true,
            pauseSpd: () =>
            {
                events.Add("pause");
                return new ActionDisposable(() => events.Add("unpause"));
            },
            waitOutsideSmbus: () => events.Add("wait"),
            reclaimSmbus: reason => events.Add($"reclaim:{reason}"),
            enterSmbusKillGate: () =>
            {
                events.Add("gate:enter");
                return new ActionDisposable(() => events.Add("gate:exit"));
            },
            runUnderSmbusKillLock: (def, kill) =>
            {
                events.Add($"lock:enter:{def.Id}");
                try { kill(); }
                finally { events.Add($"lock:exit:{def.Id}"); }
            });

        ender.End(smbusApp);

        Assert.Equal(
            new[]
            {
                "pause",
                "wait",
                "gate:enter",
                "lock:enter:msi-led-keeper",
                "kill:msi-led-keeper",
                "lock:exit:msi-led-keeper",
                "reclaim:after conflict kill (msi-led-keeper)",
                "gate:exit",
                "unpause",
            },
            events);
    }

    [Fact]
    public void Non_smbus_conflict_hard_kill_skips_smbus_kill_lock_and_gate()
    {
        var events = new List<string>();
        var ender = new ConflictGracefulEnd(
            _ => Array.Empty<int>(),
            _ => 0,
            (_, _) => SessionEndOutcome.Delivered,
            _ => false,
            _ => false,
            def => events.Add($"kill:{def.Id}"),
            () => 0,
            _ => { },
            canSend: true,
            pauseSpd: () =>
            {
                events.Add("pause");
                return new ActionDisposable(() => events.Add("unpause"));
            },
            waitOutsideSmbus: () => events.Add("wait"),
            reclaimSmbus: reason => events.Add($"reclaim:{reason}"),
            enterSmbusKillGate: () =>
            {
                events.Add("gate:enter");
                return new ActionDisposable(() => events.Add("gate:exit"));
            },
            runUnderSmbusKillLock: (def, kill) =>
            {
                events.Add($"lock:enter:{def.Id}");
                kill();
            });

        ender.End(Plain);

        Assert.Equal(
            new[] { "pause", "wait", "kill:plain", "reclaim:after conflict kill (plain)", "unpause" },
            events);
    }

    [Fact]
    public void Catalog_marks_smbus_conflict_apps()
    {
        var byId = ConflictAppCatalog.All.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);

        Assert.True(byId["msi-center"].UsesSmbus);
        Assert.True(byId["msi-led-keeper"].UsesSmbus);
        Assert.True(byId["msi-mystic-light"].UsesSmbus);
        Assert.True(byId["icue"].UsesSmbus);
        Assert.True(byId["signalrgb"].UsesSmbus);
        Assert.True(byId["armoury-crate"].UsesSmbus);
        Assert.True(byId["gigabyte-rgb-fusion"].UsesSmbus);
        Assert.True(byId["fan-control"].UsesSmbus);

        Assert.False(byId["windows-dynamic-lighting"].UsesSmbus);
        Assert.False(byId["logitech-ghub"].UsesSmbus);
        Assert.False(byId["elgato-stream-deck"].UsesSmbus);
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
