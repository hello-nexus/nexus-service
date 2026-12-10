using System.IO.Compression;
using Nexus.Service.Diagnostics;
using Nexus.Service.Diagnostics.EventLog;
using Nexus.Service.Platform;
using Nexus.Service.Routes;

namespace Nexus.Service.Tests.Diagnostics;

public class SupportBundleLiteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-test-lite-" + Guid.NewGuid().ToString("N")[..8]);

    public SupportBundleLiteTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private DeviceIncidentLog NewLog(Func<long> now) => new(() => _root, now);

    [Fact]
    public void Ring_wraps_and_snapshot_lists_only_the_newest_entries_oldest_first()
    {
        long t = 1_000_000;
        var log = NewLog(() => t += 2000);
        for (var i = 0; i < DeviceIncidentLog.RingSize + 10; i++)
        {
            log.Note("dev-1", "keeb", DeviceEventKind.WriteFail, code: i);
        }
        Assert.True(log.Snapshot("dev-1", "test"));
        log.WaitIdle();
        var lines = File.ReadAllLines(Path.Combine(_root, DeviceIncidentLog.FileName));
        Assert.Equal(DeviceIncidentLog.RingSize + 1, lines.Length);
        Assert.Contains($"({DeviceIncidentLog.RingSize} entries)", lines[0]);
        Assert.EndsWith("code=10", lines[1]);
        Assert.EndsWith($"code={DeviceIncidentLog.RingSize + 9}", lines[^1]);
    }

    [Fact]
    public void Snapshot_names_the_device_by_model_and_hash_never_the_raw_id()
    {
        var log = NewLog(() => 5000);
        log.Note("serial-ABC123", "keeb", DeviceEventKind.Disconnect);
        log.Snapshot("serial-ABC123", "device left");
        log.WaitIdle();
        var text = File.ReadAllText(Path.Combine(_root, DeviceIncidentLog.FileName));
        Assert.DoesNotContain("ABC123", text);
        Assert.Contains(DeviceIncidentLog.Label("keeb", "serial-ABC123"), text);
        Assert.Matches(@"keeb#[0-9a-f]{8}", DeviceIncidentLog.Label("keeb", "serial-ABC123"));
    }

    [Fact]
    public void Steady_successes_fold_into_one_entry_so_they_do_not_evict_failures()
    {
        long t = 10_000;
        var log = NewLog(() => t);
        log.Note("d", "np50", DeviceEventKind.WriteFail);
        for (var i = 0; i < 500; i++)
        {
            t += 1;
            log.Note("d", "np50", DeviceEventKind.WriteOk);
        }
        log.Snapshot("d", "test");
        log.WaitIdle();
        var lines = File.ReadAllLines(Path.Combine(_root, DeviceIncidentLog.FileName));
        Assert.Equal(3, lines.Length);
        Assert.Contains("WriteOk n=500", lines[2]);
    }

    [Fact]
    public void Snapshots_of_one_device_are_rate_limited_but_other_devices_and_later_times_pass()
    {
        long t = 100_000;
        var log = NewLog(() => t);
        log.Note("a", "x", DeviceEventKind.Stall);
        log.Note("b", "x", DeviceEventKind.Stall);
        Assert.True(log.Snapshot("a", "r"));
        t += 29_000;
        Assert.False(log.Snapshot("a", "r"));
        Assert.True(log.Snapshot("b", "r"));
        t += 32_000;
        Assert.True(log.Snapshot("a", "r"));
    }

    [Fact]
    public void Incident_file_rotates_once_past_its_cap()
    {
        var path = Path.Combine(_root, DeviceIncidentLog.FileName);
        File.WriteAllBytes(path, new byte[DeviceIncidentLog.MaxFileBytes + 1]);
        var log = NewLog(() => 5000);
        log.Note("a", "x", DeviceEventKind.Stall);
        log.Snapshot("a", "r");
        log.WaitIdle();
        Assert.True(File.Exists(Path.Combine(_root, "device-incidents.1.log")));
        Assert.True(new FileInfo(path).Length < 1000);
    }

    private string RotatedLog(string stamp, int bytes, DateTime written)
    {
        var path = Path.Combine(_root, $"nexus-service-{stamp}.log");
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTime(path, written);
        return path;
    }

    [Fact]
    public void Prune_drops_rotated_logs_older_than_the_age_limit_but_keeps_the_newest_few()
    {
        var now = new DateTime(2026, 10, 29, 12, 0, 0);
        var old = new[] { RotatedLog("20260101-000000", 10, now.AddDays(-30)), RotatedLog("20260102-000000", 10, now.AddDays(-29)),
            RotatedLog("20260103-000000", 10, now.AddDays(-28)), RotatedLog("20260104-000000", 10, now.AddDays(-27)) };
        var fresh = RotatedLog("20261028-000000", 10, now.AddDays(-1));
        ServiceLog.PruneRotated(_root, now, TimeSpan.FromDays(7), 1_000_000, minKeep: 3);
        Assert.False(File.Exists(old[0]));
        Assert.False(File.Exists(old[1]));
        Assert.True(File.Exists(old[2]));
        Assert.True(File.Exists(old[3]));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void Prune_drops_oldest_first_until_the_total_including_the_current_log_fits()
    {
        var now = new DateTime(2026, 10, 29, 12, 0, 0);
        File.WriteAllBytes(Path.Combine(_root, "nexus-service.log"), new byte[100]);
        var files = Enumerable.Range(1, 5).Select(i => RotatedLog($"2026102{i}-000000", 100, now.AddHours(-i))).ToArray();
        ServiceLog.PruneRotated(_root, now, TimeSpan.FromDays(7), 350, minKeep: 2);
        Assert.False(File.Exists(files[0]));
        Assert.False(File.Exists(files[1]));
        Assert.False(File.Exists(files[2]));
        Assert.True(File.Exists(files[3]));
        Assert.True(File.Exists(files[4]));
    }

    [Fact]
    public void Budget_takes_newest_logs_first_and_skips_what_no_longer_fits()
    {
        var t = new DateTime(2026, 10, 29, 0, 0, 0, DateTimeKind.Utc);
        SupportBundleBuilder.LogCandidate C(string n, int days, long len) => new(n, n, t.AddDays(days), len, false, null);
        var chosen = SupportBundleBuilder.SelectWithinBudget(
            new[] { C("old-small", -5, 10), C("newest", 0, 60), C("mid-big", -1, 60), C("mid-small", -2, 30) }, 100);
        Assert.Equal(new[] { "newest", "mid-small", "old-small" }, chosen.Select(c => c.EntryName));
    }

    [Fact]
    public void Live_service_log_gets_the_larger_cap_and_other_logs_keep_the_default()
    {
        var live = new SupportBundleBuilder.LogCandidate(SupportBundleBuilder.ServiceLogEntry, "x", DateTime.UtcNow, SupportBundleBuilder.MaxServiceLogBytes * 2, false, null);
        Assert.Equal(SupportBundleBuilder.MaxServiceLogBytes, live.Cost);
        Assert.True(SupportBundleBuilder.MaxServiceLogBytes > SupportBundleBuilder.MaxLogBytes);
    }

    [Fact]
    public void Timestamp_span_reads_first_and_last_line_stamps_and_skips_a_cut_first_line()
    {
        var text = "9fps cut mid line\n2026-12-03T10:00:00.123Z INF a\nnoise\n2026-12-06T19:54:13.656Z INF b\n";
        Assert.Equal(("2026-12-03T10:00:00.123Z", "2026-12-06T19:54:13.656Z"), SupportBundleBuilder.TimestampSpan(text));
        Assert.Equal(("", ""), SupportBundleBuilder.TimestampSpan("no stamps here"));
    }

    private static string Stamp(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static (string Log, string Spans) BundleServiceLog(string content, DateTime now)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-span-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "nexus-service.log"), content);
            var bytes = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources { LogsDirectory = dir, NowUtc = now });
            using var zip = new ZipArchive(new MemoryStream(bytes));
            string Read(string n) { using var r = new StreamReader(zip.GetEntry(n)!.Open()); return r.ReadToEnd(); }
            return (Read("logs/nexus-service.log"), Read("logs/included-spans.txt"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Service_log_longer_than_72h_ships_exactly_the_last_72h_and_keeps_stack_lines()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var text = Stamp(now.AddHours(-100)) + " INF old\n  at old.stack\n"
            + Stamp(now.AddHours(-72).AddSeconds(-1)) + " INF just outside\n"
            + Stamp(now.AddHours(-72)) + " INF edge\n  at edge.stack\n"
            + Stamp(now.AddHours(-1)) + " INF recent\n";
        var (log, spans) = BundleServiceLog(text, now);
        Assert.DoesNotContain("old", log.Replace("support-bundle", ""));
        Assert.DoesNotContain("just outside", log);
        Assert.Contains("INF edge\n  at edge.stack\n", log);
        Assert.Contains("INF recent", log);
        Assert.DoesNotContain("SHORT", spans);
    }

    [Fact]
    public void Service_log_under_72h_ships_whole()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var text = "partial first line\n" + Stamp(now.AddHours(-50)) + " INF a\n" + Stamp(now.AddHours(-1)) + " INF b\n";
        var (log, spans) = BundleServiceLog(text, now);
        Assert.Equal(text, log);
        Assert.DoesNotContain("SHORT", spans);
    }

    [Fact]
    public void Size_cap_cutting_into_the_window_records_the_shortfall()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var sb = new System.Text.StringBuilder();
        var t = now.AddHours(-10);
        var line = new string('x', 900);
        while (sb.Length < SupportBundleBuilder.MaxServiceLogBytes + 1_000_000)
        {
            sb.Append(Stamp(t)).Append(" INF ").Append(line).Append('\n');
            t = t.AddMilliseconds(100);
        }
        var (log, spans) = BundleServiceLog(sb.ToString(), now);
        Assert.StartsWith("[support-bundle] newest ", log);
        Assert.Contains("SHORT: less than 72 h shipped, size cap", spans);
    }

    private static Dictionary<string, string> BundleDir(Dictionary<string, string> files, DateTime now, Action<string>? touch = null, long maxBundle = SupportBundleBuilder.DefaultMaxBundleBytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-span-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var (n, c) in files)
            {
                File.WriteAllText(Path.Combine(dir, n), c);
            }
            touch?.Invoke(dir);
            var bytes = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources { LogsDirectory = dir, NowUtc = now, MaxBundleBytes = maxBundle });
            using var zip = new ZipArchive(new MemoryStream(bytes));
            var result = new Dictionary<string, string>();
            foreach (var e in zip.Entries)
            {
                using var r = new StreamReader(e.Open());
                result[e.FullName] = r.ReadToEnd();
            }
            return result;
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Archives_inside_the_window_ship_windowed_and_older_ones_ship_when_there_is_room()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var files = new Dictionary<string, string>
        {
            ["nexus-service.log"] = Stamp(now.AddHours(-2)) + " INF live\n",
            ["nexus-service-20261205-100000.log"] = Stamp(now.AddHours(-80)) + " INF too old\n" + Stamp(now.AddHours(-30)) + " INF archive in window\n",
            ["nexus-service-20261201-100000.log"] = Stamp(now.AddHours(-130)) + " INF stale archive\n",
        };
        var entries = BundleDir(files, now, dir =>
        {
            File.SetLastWriteTimeUtc(Path.Combine(dir, "nexus-service-20261205-100000.log"), now.AddHours(-29));
            File.SetLastWriteTimeUtc(Path.Combine(dir, "nexus-service-20261201-100000.log"), now.AddHours(-129));
        });
        var archive = entries["logs/nexus-service-20261205-100000.log"];
        Assert.Contains("archive in window", archive);
        Assert.DoesNotContain("too old", archive);
        Assert.Contains("stale archive", entries["logs/nexus-service-20261201-100000.log"]);
        Assert.Contains("INF live", entries["logs/nexus-service.log"]);
    }

    [Fact]
    public void A_bundle_over_the_compressed_ceiling_trims_the_service_log_newest_kept_and_records_the_shortfall()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var rng = new Random(1);
        var sb = new System.Text.StringBuilder();
        var buf = new byte[400];
        for (var i = 0; i < 2000; i++)
        {
            rng.NextBytes(buf);
            sb.Append(Stamp(now.AddHours(-70).AddMinutes(i * 2))).Append(" INF ").Append(Convert.ToBase64String(buf)).Append('\n');
        }
        var entries = BundleDir(new Dictionary<string, string> { ["nexus-service.log"] = sb.ToString() }, now, maxBundle: 400_000);
        var shipped = entries["logs/nexus-service.log"];
        Assert.True(shipped.Length < sb.Length);
        Assert.Contains(Stamp(now.AddHours(-70).AddMinutes(3998)), shipped);
        Assert.DoesNotContain("OVER CEILING", entries["logs/included-spans.txt"]);
        Assert.Contains("SHORT: less than 72 h shipped, compressed bundle ceiling", entries["logs/included-spans.txt"]);
    }

    [Fact]
    public void Other_logs_never_take_room_from_service_history_and_an_unfittable_bundle_is_marked()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var rng = new Random(2);
        var buf = new byte[400];
        string Noise(int lines, bool stamped)
        {
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < lines; i++)
            {
                rng.NextBytes(buf);
                sb.Append(stamped ? Stamp(now.AddHours(-10).AddMinutes(i)) + " INF " : "").Append(Convert.ToBase64String(buf)).Append('\n');
            }
            return sb.ToString();
        }
        var service = Noise(600, true);
        var files = new Dictionary<string, string> { ["nexus-service.log"] = service, ["nexus-helper.log"] = Noise(2000, false) };
        var entries = BundleDir(files, now, maxBundle: 600_000);
        Assert.Equal(service, entries["logs/nexus-service.log"]);
        Assert.False(entries.ContainsKey("logs/nexus-helper.log"));
        Assert.Contains("nexus-helper.log not shipped, compressed bundle ceiling", entries["logs/included-spans.txt"]);

        // Content that is not trimmable (the journal) can still push the zip over; the marker says so.
        rng.NextBytes(buf);
        var journal = string.Concat(Enumerable.Range(0, 200).Select(_ => { rng.NextBytes(buf); return Convert.ToBase64String(buf); }));
        var dir = Path.Combine(_root, "over");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "nexus-service.log"), Stamp(now) + " INF a\n");
        var bytes = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources { LogsDirectory = dir, NowUtc = now, MaxBundleBytes = 20_000, JournalText = journal });
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var rd = new StreamReader(zip.GetEntry("logs/included-spans.txt")!.Open());
        Assert.Contains("OVER CEILING", rd.ReadToEnd());
    }

    [Fact]
    public void Logs_without_timestamps_report_their_size_in_the_spans_file()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var entries = BundleDir(new Dictionary<string, string> { ["nexus-pawnio.log"] = "plain\n", ["nexus-service.log"] = Stamp(now) + " INF a\n" }, now);
        Assert.Contains("logs/nexus-pawnio.log 6 bytes, no timestamps", entries["logs/included-spans.txt"]);
    }

    [Fact]
    public void Link_logs_ship_even_with_a_zero_budget()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var dir = Path.Combine(_root, "zero");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "lianli-link.log"), Stamp(now.AddHours(-1)) + " SUM a\n");
        var bytes = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources { LogsDirectory = dir, NowUtc = now, LogBudgetBytes = 0 });
        using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.NotNull(zip.GetEntry("logs/lianli-link.log"));
    }

    private static string Noise(Random rng, int lines, Func<int, string> stamp)
    {
        var buf = new byte[400];
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < lines; i++)
        {
            rng.NextBytes(buf);
            sb.Append(stamp(i)).Append(" INF ").Append(Convert.ToBase64String(buf)).Append('\n');
        }
        return sb.ToString();
    }

    [Fact]
    public void A_trimmed_stream_ships_one_contiguous_newest_span_and_marks_older_files_not_shipped()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var rng = new Random(3);
        var files = new Dictionary<string, string>
        {
            ["nexus-service.log"] = Noise(rng, 1500, i => Stamp(now.AddHours(-20).AddMinutes(i))),
            ["nexus-service-20261205-100000.log"] = Noise(rng, 300, i => Stamp(now.AddHours(-60).AddMinutes(i))),
            ["nexus-service-20261201-100000.log"] = Noise(rng, 300, i => Stamp(now.AddHours(-120).AddMinutes(i))),
        };
        var entries = BundleDir(files, now, dir =>
        {
            File.SetLastWriteTimeUtc(Path.Combine(dir, "nexus-service-20261205-100000.log"), now.AddHours(-59));
            File.SetLastWriteTimeUtc(Path.Combine(dir, "nexus-service-20261201-100000.log"), now.AddHours(-119));
        }, maxBundle: 500_000);
        var spans = entries["logs/included-spans.txt"];
        Assert.True(entries["logs/nexus-service.log"].Length < files["nexus-service.log"].Length);
        Assert.DoesNotContain("logs/nexus-service-20261205-100000.log", entries.Keys);
        Assert.DoesNotContain("logs/nexus-service-20261201-100000.log", entries.Keys);
        Assert.Contains("nexus-service-20261205-100000.log not shipped, compressed bundle ceiling", spans);
        Assert.Contains("nexus-service-20261201-100000.log not shipped, compressed bundle ceiling", spans);
    }

    [Fact]
    public void A_late_burst_that_compresses_worse_still_stays_under_the_ceiling()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var rng = new Random(4);
        // Old content is highly repetitive; the newest third is random, so a head sample would overestimate the ratio.
        var calm = string.Concat(Enumerable.Range(0, 6000).Select(i => Stamp(now.AddHours(-60).AddSeconds(i * 20)) + " INF steady state tick\n"));
        var burst = Noise(rng, 1500, i => Stamp(now.AddHours(-10).AddSeconds(i)));
        var dir = Path.Combine(_root, "burst");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "nexus-service.log"), calm + burst);
        var bytes = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources { LogsDirectory = dir, NowUtc = now, MaxBundleBytes = 400_000 });
        Assert.True(bytes.Length <= 400_000, bytes.Length.ToString());
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var rd = new StreamReader(zip.GetEntry("logs/nexus-service.log")!.Open());
        Assert.Contains(Stamp(now.AddHours(-10).AddSeconds(1499)), rd.ReadToEnd());
    }

    [Fact]
    public void A_cap_dropped_service_archive_does_not_let_an_older_archive_ship_past_the_hole()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var big = string.Concat(Enumerable.Range(0, 130_000).Select(i => Stamp(now.AddHours(-30).AddMilliseconds(i)) + " INF " + new string('x', 200) + "\n"));
        var files = new Dictionary<string, string>
        {
            ["nexus-service.log"] = big,
            ["nexus-service-20261205-100000.log"] = Stamp(now.AddHours(-50)) + " INF in window archive\n",
            ["nexus-service-20261201-100000.log"] = Stamp(now.AddHours(-130)) + " INF old archive\n",
        };
        var entries = BundleDir(files, now, dir =>
        {
            File.SetLastWriteTimeUtc(Path.Combine(dir, "nexus-service-20261205-100000.log"), now.AddHours(-49));
            File.SetLastWriteTimeUtc(Path.Combine(dir, "nexus-service-20261201-100000.log"), now.AddHours(-129));
        });
        var spans = entries["logs/included-spans.txt"];
        Assert.DoesNotContain("logs/nexus-service-20261201-100000.log", entries.Keys);
        Assert.Contains("nexus-service-20261201-100000.log not shipped", spans);
        Assert.Contains("service log stream", spans);
        Assert.Contains("SHORT", spans);
        Assert.Contains("size cap of 28 MB", spans);
    }

    [Fact]
    public void A_link_log_last_written_before_the_window_is_skipped()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var files = new Dictionary<string, string>
        {
            ["lianli-link.log"] = Stamp(now.AddHours(-1)) + " SUM a\n",
            ["lianli-link.5.log"] = Stamp(now.AddHours(-100)) + " SUM b\n",
        };
        var entries = BundleDir(files, now, dir => File.SetLastWriteTimeUtc(Path.Combine(dir, "lianli-link.5.log"), now.AddHours(-99)));
        Assert.Contains("logs/lianli-link.log", entries.Keys);
        Assert.DoesNotContain("logs/lianli-link.5.log", entries.Keys);
        Assert.Contains("logs/lianli-link.5.log nothing in window", entries["logs/included-spans.txt"]);
    }

    [Fact]
    public void Link_log_files_stay_within_the_per_file_cap_so_a_tail_cut_is_the_only_cut()
    {
        Assert.True(Nexus.Service.Peripherals.LianLiWireless.Slv3LinkDiag.MaxFileBytes <= SupportBundleBuilder.MaxLogBytes);
    }

    [Fact]
    public void Budget_costs_an_oversized_log_at_its_tail_cap()
    {
        var c = new SupportBundleBuilder.LogCandidate("x", "x", DateTime.UtcNow, SupportBundleBuilder.MaxLogBytes * 10, false, null);
        Assert.Equal(SupportBundleBuilder.MaxLogBytes, c.Cost);
    }

    [Fact]
    public void Nexus_environment_lists_only_NEXUS_vars_and_redacts_secret_names()
    {
        var env = new System.Collections.Hashtable
        {
            ["NEXUS_DATA_ROOT"] = "/data", ["NEXUS_KLIPY_KEY"] = "abc", ["NEXUS_API_TOKEN"] = "t",
            ["NEXUS_X_PASSWORD"] = "p", ["NEXUS_MY_SECRET"] = "s", ["PATH"] = "/bin",
        };
        var result = SupportBundleExtras.NexusEnvironment(env);
        Assert.Equal(5, result.Count);
        Assert.Equal("/data", result["NEXUS_DATA_ROOT"]);
        Assert.All(new[] { "NEXUS_KLIPY_KEY", "NEXUS_API_TOKEN", "NEXUS_X_PASSWORD", "NEXUS_MY_SECRET" }, k => Assert.Equal("<redacted>", result[k]));
    }

    [Fact]
    public void Override_files_report_existing_files_relative_to_the_data_dir_and_skip_absent_ones()
    {
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "helper-disable.txt"), " gpu, fans \n");
        var result = SupportBundleExtras.OverrideFiles(new[] { Path.Combine(logs, "helper-disable.txt"), Path.Combine(logs, "missing.txt") }, _root);
        Assert.Single(result);
        Assert.Equal("gpu, fans", result[Path.Combine("logs", "helper-disable.txt")]);
    }

    [Theory]
    [InlineData(@"C:\Users\alice\AppData\Local\Nexus", @"C:\Users\<user>\AppData\Local\Nexus")]
    [InlineData(@"""C:\\Users\\Alice\\x""", @"""C:\\Users\\<user>\\x""")]
    [InlineData("/Users/alice/Library/Logs", "/Users/<user>/Library/Logs")]
    [InlineData("/home/alice/.local/state", "/home/<user>/.local/state")]
    [InlineData("host GAMING-PC crashed", "host <pc> crashed")]
    [InlineData(@"C:\Users\bob\x", @"C:\Users\<user>\x")]
    [InlineData(@"C:\Users\alice2\x", @"C:\Users\<user>\x")]
    [InlineData(@"C:\Users\alice", @"C:\Users\<user>")]
    [InlineData("GAMING-PC-2 and xGAMING-PC", "GAMING-PC-2 and xGAMING-PC")]
    [InlineData("PATH=/Users/alice:/usr/bin", "PATH=/Users/<user>:/usr/bin")]
    [InlineData(@"see C:\Users\alice.", @"see C:\Users\<user>.")]
    [InlineData("<file:///home/alice>", "<file:///home/<user>>")]
    public void Redactor_replaces_the_user_in_home_paths_and_the_machine_name(string input, string expected)
    {
        Assert.Equal(expected, new BundleRedactor(new[] { "alice" }, "gaming-pc").Apply(input));
    }

    private static DiagnosticIncident Crash(string path, string source = DiagnosticEventCatalog.SourceAppCrash) => new()
    {
        Source = source,
        App = new DiagnosticAppInfo { Name = Path.GetFileName(path), Path = path },
    };

    [Fact]
    public void Crash_filter_keeps_nexus_and_allowlisted_apps_and_non_crash_incidents_only()
    {
        var response = new IncidentsResponse
        {
            Incidents = new[]
            {
                Crash(@"C:\Program Files\Nexus\Nexus.Service.exe"),
                Crash(@"C:\Program Files\Corsair\iCUE.exe"),
                Crash(@"C:\Users\alice\Games\secret-game.exe"),
                Crash(@"C:\Windows\explorer.exe", source: DiagnosticEventCatalog.SourceGpuDriver),
            },
        };
        var kept = SupportBundleExtras.FilterCrashes(response, new[] { "iCUE" }).Incidents;
        Assert.Equal(3, kept.Count);
        Assert.DoesNotContain(kept, i => i.App!.Name == "secret-game.exe");
    }

    [Fact]
    public void Build_redacts_paths_in_logs_orders_by_budget_and_names_nothing_after_the_machine()
    {
        var logs = Path.Combine(_root, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "nexus-service.log"), @"opened C:\Users\alice\x on GAMING-PC");
        File.WriteAllBytes(Path.Combine(logs, "big-old.log"), new byte[2000]);
        File.SetLastWriteTimeUtc(Path.Combine(logs, "big-old.log"), DateTime.UtcNow.AddDays(-3));
        var zip = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            LogsDirectory = logs,
            OpenRgbConfigDirectory = Path.Combine(_root, "openrgb"),
            UpdatesDirectory = Path.Combine(_root, "updates"),
            UserNames = new[] { "alice" },
            MachineName = "GAMING-PC",
            LogBudgetBytes = 1000,
        });
        using var archive = new ZipArchive(new MemoryStream(zip));
        using var reader = new StreamReader(archive.GetEntry("logs/nexus-service.log")!.Open());
        Assert.Equal(@"opened C:\Users\<user>\x on <pc>", reader.ReadToEnd());
        Assert.Null(archive.GetEntry("logs/big-old.log"));
    }

    [Fact]
    public void Plist_version_is_read_from_an_xml_info_plist()
    {
        var plist = Path.Combine(_root, "Info.plist");
        File.WriteAllText(plist, "<dict><key>CFBundleShortVersionString</key>\n<string>5.2.1</string></dict>");
        Assert.Equal("5.2.1", VendorSoftwareProbe.ReadPlistVersion(plist));
        File.WriteAllText(plist, "bplist00");
        Assert.Null(VendorSoftwareProbe.ReadPlistVersion(plist));
    }

    private void Sys(string name, string vid, string pid, string product, string speed, string? serial = null)
    {
        var dir = Path.Combine(_root, "sys", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "idVendor"), vid + "\n");
        File.WriteAllText(Path.Combine(dir, "idProduct"), pid + "\n");
        File.WriteAllText(Path.Combine(dir, "product"), product + "\n");
        File.WriteAllText(Path.Combine(dir, "speed"), speed + "\n");
        if (serial is not null)
        {
            File.WriteAllText(Path.Combine(dir, "serial"), serial + "\n");
        }
    }

    [NonWindowsFact]
    public void Sysfs_topology_walks_the_hub_chain_up_to_the_root_hub_and_hashes_serials()
    {
        Sys("usb1", "1d6b", "0002", "xHCI Host Controller", "480");
        Sys("1-2", "05e3", "0610", "USB Hub", "480");
        Sys("1-2.3", "0bda", "5411", "Inner Hub", "480");
        Sys("1-2.3.1", "3402", "0001", "Keeb", "12", serial: "SECRET-SERIAL");
        Sys("1-4", "046d", "c52b", "Receiver", "12");
        Directory.CreateDirectory(Path.Combine(_root, "sys", "1-2.3.1:1.0"));
        var report = UsbTopology.ReadSysfs(Path.Combine(_root, "sys"), (vid, _) => vid == 0x3402);
        var device = Assert.Single(report.Devices);
        Assert.Equal("3402:0001", device.Device.VidPid);
        Assert.Equal("12 Mb/s", device.Device.Speed);
        Assert.Equal(new[] { "1-2.3", "1-2", "usb1" }, device.Parents.Select(p => p.Port));
        Assert.DoesNotContain("SECRET", System.Text.Json.JsonSerializer.Serialize(report, Nexus.Service.Serialization.AppJsonContext.Default.UsbTopologyReport));
        Assert.Matches("^[0-9a-f]{8}$", device.Device.Id);
    }

    [Fact]
    public void Topology_reports_unavailable_instead_of_throwing_when_the_tree_is_missing()
    {
        var report = UsbTopology.ReadSysfs(Path.Combine(_root, "nope"), (_, _) => true);
        Assert.NotNull(report.Unavailable);
        Assert.Empty(report.Devices);
    }

    [Fact]
    public void Topology_collect_lists_nothing_when_no_device_is_known()
    {
        var report = UsbTopology.Collect((_, _) => false);
        Assert.Empty(report.Devices);
    }

    [Fact]
    public void Write_health_feeds_the_incident_ring_and_forgetting_a_device_snapshots_it()
    {
        var log = NewLog(() => 5000);
        var health = new Nexus.Service.Lighting.LightingWriteHealth { Incidents = log };
        health.NoteFailure("dev-9", "keeb");
        health.Forget("dev-9");
        log.WaitIdle();
        var text = File.ReadAllText(Path.Combine(_root, DeviceIncidentLog.FileName));
        Assert.Contains("WriteFail", text);
        Assert.Contains("Disconnect", text);
        Assert.Contains("device left", text);
    }

    [Fact]
    public void Username_is_replaced_only_as_a_whole_home_path_segment_longest_name_first()
    {
        var redactor = new BundleRedactor(new[] { "a", "alice" }, "gaming-pc");
        // alicex is no listed name, so only the generic home-path rule catches it.
        Assert.Equal(@"C:\Users\<user>\x and \Users\<user>", redactor.Apply(@"C:\Users\alice\x and \Users\alicex"));
        Assert.Equal(@"C:\Users\<user>\x", redactor.Apply(@"C:\Users\a\x"));
        Assert.Equal("alice said hi", redactor.Apply("alice said hi"));
    }

    [Fact]
    public void Non_ascii_username_is_redacted_in_json_text_where_the_default_encoder_escapes_it()
    {
        var redactor = new BundleRedactor(new[] { "José" }, "gaming-pc");
        var json = System.Text.Json.JsonSerializer.Serialize(@"C:\Users\José\x");
        Assert.DoesNotContain("Jos", redactor.Apply(json));
        Assert.Contains("<user>", redactor.Apply(json));
    }

    [Theory]
    [InlineData("NEXUS")]
    [InlineData("RYZEN")]
    [InlineData("PC")]
    [InlineData("abc")]
    public void Generic_or_short_machine_names_are_not_replaced_in_free_text(string machine)
    {
        const string text = "Nexus service on a Ryzen pc: abc started";
        Assert.Equal(text, new BundleRedactor(Array.Empty<string>(), machine).Apply(text));
    }

    [Fact]
    public void Budget_always_ships_the_current_log_and_incident_logs_even_when_older_or_over_budget()
    {
        var t = new DateTime(2026, 10, 29, 0, 0, 0, DateTimeKind.Utc);
        SupportBundleBuilder.LogCandidate C(string n, int days, long len) => new(n, n, t.AddDays(days), len, false, null);
        var chosen = SupportBundleBuilder.SelectWithinBudget(
            new[] { C("logs/other.log", 0, 90), C("logs/nexus-service.log", -9, 50), C("logs/device-incidents.log", -8, 20) }, 100);
        Assert.Equal(new[] { "logs/device-incidents.log", "logs/nexus-service.log" }, chosen.Select(c => c.EntryName));
    }

    [Fact]
    public void Zip_entries_for_other_user_profiles_are_indexed_not_named_after_the_user()
    {
        var logs = Path.Combine(_root, "u", "alice", "AppData", "Local", "Nexus", "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "nexus-helper.log"), "x");
        var zip = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            LogsDirectory = Path.Combine(_root, "none"),
            OpenRgbConfigDirectory = Path.Combine(_root, "o"),
            UpdatesDirectory = Path.Combine(_root, "up"),
            UserLogDirectories = new[] { ("alice", logs) },
        });
        using var archive = new ZipArchive(new MemoryStream(zip));
        Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains("alice"));
    }

    [Fact]
    public void Repeated_forget_of_an_unknown_device_writes_nothing()
    {
        var log = NewLog(() => 5000);
        var health = new Nexus.Service.Lighting.LightingWriteHealth { Incidents = log };
        for (var i = 0; i < 20; i++)
        {
            health.Forget("uncontrolled-frame");
        }
        log.WaitIdle();
        Assert.False(File.Exists(Path.Combine(_root, DeviceIncidentLog.FileName)));
    }

    [Fact]
    public void Disconnect_snapshots_once_and_the_throttle_outlives_the_removed_ring()
    {
        long t = 100_000;
        var log = NewLog(() => t);
        log.Note("d", "x", DeviceEventKind.WriteFail);
        log.Disconnect("d", "left");
        log.Disconnect("d", "left again");
        t += 5_000;
        log.Note("d", "x", DeviceEventKind.WriteFail);
        log.Disconnect("d", "flap");
        log.WaitIdle();
        var text = File.ReadAllText(Path.Combine(_root, DeviceIncidentLog.FileName));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "^=== ", System.Text.RegularExpressions.RegexOptions.Multiline));
    }

    [Fact]
    public void Host_line_and_json_name_fields_are_redacted_even_for_a_generic_machine_name()
    {
        var redactor = new BundleRedactor(Array.Empty<string>(), "NEXUS");
        Assert.Equal("host: <pc> | Windows 11", redactor.Apply("host: NEXUS | Windows 11"));
        Assert.Equal("{\"pcName\":\"<pc>\"}", redactor.Apply("{\"pcName\":\"NEXUS\"}"));
        Assert.Equal("Nexus service", redactor.Apply("Nexus service"));
        var indented = System.Text.Json.JsonSerializer.Serialize(new { pcName = "NEXUS", other = "NEXUS" }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        var result = redactor.Apply(indented);
        Assert.Contains("\"pcName\": \"<pc>\"", result);
        Assert.Contains("\"other\": \"NEXUS\"", result);
    }

    [Fact]
    public void Queue_overflow_drops_extra_snapshots_without_hanging_and_pending_returns_to_zero()
    {
        using var gate = new ManualResetEventSlim(false);
        var log = new DeviceIncidentLog(() => { gate.Wait(); return _root; }, () => 5000);
        var queued = 0;
        for (var i = 0; i < 200; i++)
        {
            log.Note("d" + i, "x", DeviceEventKind.Stall);
            if (log.Snapshot("d" + i, "r"))
            {
                queued++;
            }
        }
        Assert.InRange(queued, 1, 66);
        gate.Set();
        log.WaitIdle();
        Assert.Equal(0, log.Pending);
        var text = File.ReadAllText(Path.Combine(_root, DeviceIncidentLog.FileName));
        Assert.Equal(queued, System.Text.RegularExpressions.Regex.Matches(text, "^=== ", System.Text.RegularExpressions.RegexOptions.Multiline).Count);
    }

    [Fact]
    public void A_dropped_snapshot_does_not_throttle_the_next_one()
    {
        using var gate = new ManualResetEventSlim(false);
        var log = new DeviceIncidentLog(() => { gate.Wait(); return _root; }, () => 5000);
        for (var i = 0; i < 200; i++)
        {
            log.Note("d" + i, "x", DeviceEventKind.Stall);
            log.Snapshot("d" + i, "r");
        }
        Assert.False(log.Snapshot("d199", "dropped"));
        gate.Set();
        log.WaitIdle();
        Assert.True(log.Snapshot("d199", "retry"));
    }
}
