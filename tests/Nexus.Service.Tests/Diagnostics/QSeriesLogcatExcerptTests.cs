using Nexus.Service.Diagnostics;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics;

public class QSeriesLogcatExcerptTests
{
    [Fact]
    public void FilterLogcat_KeepsRelevantTagsAndDropsNoise()
    {
        var raw = string.Join("\n",
            "11-28 I/chromium( 1): [INFO:CONSOLE(3)] \"boom\"",
            "11-28 E/ReactNativeJS( 1): TypeError x",
            "11-28 E/AndroidRuntime( 1): FATAL EXCEPTION: main",
            "11-28 I/ActivityManager( 1): Start proc com.hellonexus.qshell",
            "11-28 I/WifiService( 1): scanning",
            "11-28 D/SurfaceFlinger( 1): vsync");
        var lines = QSeriesLogcatExcerpt.FilterLogcat(raw).Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.DoesNotContain(lines, l => l.Contains("Wifi") || l.Contains("SurfaceFlinger"));
    }

    [Theory]
    [InlineData("I/chromium: user bob@example.com signed in")]
    [InlineData("I/qshell: account manager sync")]
    [InlineData("I/chromium: Authorization: Bearer abcdef")]
    [InlineData("I/chromium: token expired")]
    public void FilterLogcat_DropsAccountAndCredentialLines(string line)
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Fact]
    public void FilterLogcat_CapsSizeKeepingNewestLines()
    {
        var raw = string.Join("\n", Enumerable.Range(0, 1000).Select(i => $"I/chromium: line{i:D4} " + new string('x', 90)));
        var result = QSeriesLogcatExcerpt.FilterLogcat(raw, 10_000);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result) <= 10_000);
        Assert.Contains("line0999", result);
        Assert.DoesNotContain("line0000", result);
    }

    [Fact]
    public void FilterPackageDump_KeepsOnlyVersionFields()
    {
        var raw = "Packages:\n  versionCode=12 minSdk=1\n  versionName=1.2.3\n  lastUpdateTime=2026-11-01\n  userId=10\n";
        var result = QSeriesLogcatExcerpt.FilterPackageDump(raw);
        Assert.Equal(3, result.Split('\n').Length);
        Assert.DoesNotContain("userId", result);
    }

    [Fact]
    public void Compose_NotesFailedSectionsAndEntryNameIsSafe()
    {
        var text = QSeriesLogcatExcerpt.Compose("S1", new (string, string?, string?)[] { ("logcat", null, "timed out"), ("x", "ok", null) });
        Assert.Contains("skipped: timed out", text);
        Assert.Contains("ok", text);
        Assert.Equal("diagnostics/qseries-a_b-logcat.txt", QSeriesLogcatExcerpt.EntryName("a/b"));
    }

    [Fact]
    public void Build_WritesQSeriesLogcatEntry()
    {
        var bytes = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            QSeriesLogcats = new[] { ("SER1", "hello") },
        });
        using var zip = new System.IO.Compression.ZipArchive(new System.IO.MemoryStream(bytes));
        Assert.NotNull(zip.GetEntry("diagnostics/qseries-SER1-logcat.txt"));
    }

    [Theory]
    [InlineData("I/chromium: blob 0123456789abcdef0123456789abcdef0123")]
    [InlineData("I/chromium: data QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVo0MTIzNDU2")]
    public void FilterLogcat_DropsOpaqueBlobs(string line)
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Fact]
    public void FilterLogcat_TruncatesLongLinesAndKeepsPlainConsoleLines()
    {
        var result = QSeriesLogcatExcerpt.FilterLogcat("I/chromium: " + string.Concat(Enumerable.Repeat("ab ", 400)) + "\nI/chromium: plain message");
        var lines = result.Split('\n');
        Assert.InRange(lines[0].Length, QSeriesLogcatExcerpt.MaxLineChars - 3, QSeriesLogcatExcerpt.MaxLineChars);
        Assert.Equal("I/chromium: plain message", lines[1]);
    }

    [Fact]
    public void FilterActivityDump_KeepsResumedLines()
    {
        var result = QSeriesLogcatExcerpt.FilterActivityDump("  mResumedActivity: ActivityRecord{x}\n  other\n  topResumedActivity=y\n");
        Assert.Equal(2, result.Split('\n').Length);
    }

    [Fact]
    public void Label_NeverPrintsLanAddress()
    {
        Assert.DoesNotContain("192.168", QSeriesLogcatExcerpt.EntryName("192.168.1.5:5555"));
        Assert.DoesNotContain("192.168", QSeriesLogcatExcerpt.Compose("192.168.1.5:5555", System.Array.Empty<(string, string?, string?)>()));
    }

    [Fact]
    public void Build_DedupesEntryNames()
    {
        var bytes = SupportBundleBuilder.Build(new SupportBundleBuilder.Sources { QSeriesLogcats = new[] { ("a:1", "x"), ("a:2", "y") } });
        using var zip = new System.IO.Compression.ZipArchive(new System.IO.MemoryStream(bytes));
        Assert.NotNull(zip.GetEntry("diagnostics/qseries-network-logcat.txt"));
        Assert.NotNull(zip.GetEntry("diagnostics/qseries-network-2-logcat.txt"));
    }

    [Fact]
    public async Task CollectAsync_PerCallTimeoutIsNotedAndOthersContinue()
    {
        var r = await QSeriesLogcatExcerpt.CollectAsync(Ser("S1"),
            async (s, cmd, t) =>
            {
                if (cmd == QSeriesLogcatExcerpt.ErrorLogcatCommand)
                {
                    await Task.Delay(Timeout.Infinite, t);
                }
                return "versionName=1";
            },
            System.TimeSpan.FromMilliseconds(100), System.TimeSpan.FromSeconds(30), false, CancellationToken.None);
        var text = Assert.Single(r).Text;
        Assert.Contains("skipped: timed out", text);
        Assert.Contains("versionName=1", text);
    }

    [Fact]
    public async Task CollectAsync_TotalBudgetKeepsPartialResults()
    {
        var r = await QSeriesLogcatExcerpt.CollectAsync(Ser("S1", "S2"),
            async (s, cmd, t) =>
            {
                if (s == "S2")
                {
                    await Task.Delay(Timeout.Infinite, t);
                }
                return "versionName=1";
            },
            System.TimeSpan.FromSeconds(30), System.TimeSpan.FromMilliseconds(150), false, CancellationToken.None);
        Assert.Equal(2, r.Count);
        Assert.DoesNotContain("export time limit", r[0].Text);
        Assert.Contains("skipped: export time limit", r[1].Text);
    }

    [Fact]
    public async Task CollectAsync_CallerCancelPropagates_AndFlashSkips()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<System.OperationCanceledException>(() => QSeriesLogcatExcerpt.CollectAsync(Ser("S1"),
            (s, c, t) => Task.FromCanceled<string>(t), System.TimeSpan.FromSeconds(1), System.TimeSpan.FromSeconds(1), false, cts.Token));
        var skipped = await QSeriesLogcatExcerpt.CollectAsync(Ser("S1"),
            (s, c, t) => Task.FromResult("x"), System.TimeSpan.FromSeconds(1), System.TimeSpan.FromSeconds(1), true, CancellationToken.None);
        Assert.Empty(skipped);
    }

    private static System.Func<CancellationToken, Task<IReadOnlyList<string>>> Ser(params string[] serials) =>
        _ => Task.FromResult<IReadOnlyList<string>>(serials);

    [Fact]
    public async Task CollectAsync_ShellIgnoringTheTokenStillTimesOut()
    {
        var gate = new TaskCompletionSource<string>();
        var r = await QSeriesLogcatExcerpt.CollectAsync(Ser("S1"), (s, c, t) => gate.Task,
            System.TimeSpan.FromMilliseconds(100), System.TimeSpan.FromSeconds(30), false, CancellationToken.None);
        Assert.Contains("skipped: timed out", Assert.Single(r).Text);
        gate.SetException(new System.InvalidOperationException("late"));
    }

    [Fact]
    public async Task CollectAsync_ListingIgnoringTheTokenIsBoundedAndNoted()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<string>>();
        var r = await QSeriesLogcatExcerpt.CollectAsync(_ => gate.Task, (s, c, t) => Task.FromResult("x"),
            System.TimeSpan.FromMilliseconds(100), System.TimeSpan.FromSeconds(30), false, CancellationToken.None);
        var entry = Assert.Single(r);
        Assert.Contains("q-series logcat skipped: timed out", entry.Text);
        var failed = await QSeriesLogcatExcerpt.CollectAsync(_ => Task.FromException<IReadOnlyList<string>>(new System.InvalidOperationException()),
            (s, c, t) => Task.FromResult("x"), System.TimeSpan.FromSeconds(1), System.TimeSpan.FromSeconds(1), false, CancellationToken.None);
        Assert.Contains("skipped: InvalidOperationException", Assert.Single(failed).Text);
    }

    [Fact]
    public void FilterLogcat_KeepsLongPathsDropsNothingForSlashes()
    {
        var line = "I/chromium: loading /data/app/com.hellonexus.qshell-1/base/assets/index-123/main/bundle/file";
        Assert.Equal(line, QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Fact]
    public async Task CollectAsync_ShellBlockingSynchronouslyIsStillBounded()
    {
        using var release = new ManualResetEventSlim();
        var r = await QSeriesLogcatExcerpt.CollectAsync(Ser("S1"),
            (s, c, t) =>
            {
                release.Wait();
                return Task.FromResult("x");
            },
            System.TimeSpan.FromMilliseconds(100), System.TimeSpan.FromSeconds(30), false, CancellationToken.None);
        Assert.Contains("skipped: timed out", Assert.Single(r).Text);
        release.Set();
    }

    [Fact]
    public void FilterLogcat_DropsSlashBase64KeepsPaths()
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat("I/chromium: v Qm9v/Zm9vYmFy+MTIzNDU2Nzg5MEFCQ0RFRkdISUo="));
        var path = "I/chromium: /data/app/com.hellonexus.qshell-xyz/base.apk";
        Assert.Equal(path, QSeriesLogcatExcerpt.FilterLogcat(path));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat("I/chromium: /files/ab12cd34ef56ab12cd34ef56ab12cd34ef56/x"));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(
            "I/chromium: \"GET http://localhost:9400/cloud/profiles/0b5e3c1a-9f2d-4c7e-8a11-3d6f0e2b9c44/p1\" 404"));
    }

    [Fact]
    public void FilterLogcat_DropsMixedCaseRunWithoutDigit()
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat("I/chromium: v abcdefghijKLMNOPQRSTuvwxyzABCDEFGHIJklmnop"));
    }

    [Fact]
    public void FilterLogcat_SecretStraddlingTheCutDoesNotLeakAFragment()
    {
        var uuid = "0b5e3c1a-9f2d-4c7e-8a11-3d6f0e2b9c44";
        var prefix = "I/chromium: " + new string('a', QSeriesLogcatExcerpt.MaxLineChars - 12 - 30).Replace("aaaa", "aaa ");
        var line = prefix + uuid + " tail";
        var result = QSeriesLogcatExcerpt.FilterLogcat(line);
        Assert.DoesNotContain("0b5e3c1a-9f2d-4c7e-8a11-3d6f0e", result);
    }

    [Fact]
    public void CutAtCap_RemovesPartialRunTouchingTheCut()
    {
        var line = new string(' ', QSeriesLogcatExcerpt.MaxLineChars - 5) + "abcdefghij klm";
        var cut = QSeriesLogcatExcerpt.CutAtCap(line);
        Assert.Equal(QSeriesLogcatExcerpt.MaxLineChars - 5, cut.Length);
    }

    [Fact]
    public void FilterLogcat_StopsWhenBudgetIsCancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = QSeriesLogcatExcerpt.FilterLogcat("I/chromium: a\nI/chromium: b", QSeriesLogcatExcerpt.MaxLogcatBytes, cts.Token);
        Assert.Contains("truncated: export time limit", result);
        Assert.DoesNotContain("chromium: a", result);
    }

    [Fact]
    public void CreateReceiver_KeepsLogcatWithErrorLookingLines()
    {
        var receiver = QSeriesLogcatExcerpt.CreateReceiver();
        foreach (var line in new[]
        {
            "I/chromium( 1): start",
            "E/chromium( 1): open failed: Permission denied",
            "W/qshell( 1): helper: not found",
            "W/qshell( 1): cfg: No such file or directory",
            "W/WebView( 1): Unknown option x",
            "I/chromium( 1): Aborting.",
            "I/chromium( 1): end",
        })
        {
            receiver.AddOutput(line);
        }
        receiver.Flush();
        var result = QSeriesLogcatExcerpt.FilterLogcat(receiver.ToString());
        Assert.Equal(7, result.Split('\n').Length);
    }

    [Theory]
    [InlineData("I/chromium: GET http://127.0.0.1:9400/panel?token=abc123&x=1")]
    [InlineData("I/chromium: https://h/x?access_token=v")]
    [InlineData("I/chromium: https://h/x?api_key=v&a=1")]
    [InlineData("I/chromium: https://h/x?sig=v")]
    [InlineData("I/chromium: {\"authToken\":\"v\"}")]
    [InlineData("I/chromium: apiKey: 'v'")]
    [InlineData("I/chromium: apiKey = v")]
    [InlineData("I/chromium: msg {\\\"authToken\\\":\\\"v\\\"}")]
    [InlineData("I/chromium: {\"sessionKey\":\"v2.local.abc.def.ghi.jkl.mno.pqr.stu.vwx.yz")]
    [InlineData("I/qshell: Password reset")]
    public void FilterLogcat_DropsLinesNamingASensitiveField(string line)
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Fact]
    public void FilterLogcat_LongDottedSessionKeyPastTheWindowIsDropped()
    {
        var line = "I/chromium: {\"sessionKey\":\"v2.local." + string.Concat(Enumerable.Repeat("ab.", 300));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Theory]
    [InlineData("I/chromium: Uncaught TypeError: x is not a function (index.js:12)")]
    [InlineData("I/qshell: unicode font loaded, keyboard ready, design signal ok")]
    [InlineData("E/AndroidRuntime: FATAL EXCEPTION: main")]
    public void FilterLogcat_KeepsPlainLines(string line)
    {
        Assert.Equal(line, QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Fact]
    public void FilterLogcat_DropsFrameNoiseEvenOnQshellSurfaceLines()
    {
        var noise = "11-28 12:00:00.123  100  100 D BufferQueueProducer: queueBuffer: fps=55 [com.hellonexus.qshell/com.hellonexus.qshell.MainActivity#0]";
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(noise));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(noise, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true));
        var surfaceOnly = "11-28 12:00:00.123  100  100 I Other: shown [com.hellonexus.qshell/Main#0]";
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(surfaceOnly));
    }

    [Fact]
    public void FilterLogcat_ScopedKeepsChromiumConsoleLineAndPlainAppLines()
    {
        var raw = "11-28 12:00:00.123  4321  4321 I chromium: [INFO:CONSOLE(7)] \"panel loaded\", source: app (7)\n"
            + "11-28 12:00:00.456  4321  4321 W SomeTag: app message";
        Assert.Equal(2, QSeriesLogcatExcerpt.FilterLogcat(raw, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true).Split('\n').Length);
    }

    [Theory]
    [InlineData("4321\n", 4321)]
    [InlineData("u0_a12  4321  1 1000 500 0 0 S com.hellonexus.qshell", 4321)]
    [InlineData("", null)]
    [InlineData("com.hellonexus.qshell: not found", null)]
    [InlineData("u0_a12  4400  1 1000 500 0 0 S com.hellonexus.qshell:remote", null)]
    [InlineData("4321 4399\n", 4321)]
    public void ParsePid_ReadsPidofOrPsOutput(string output, int? expected)
    {
        Assert.Equal(expected, QSeriesLogcatExcerpt.ParsePid(output));
    }

    [Fact]
    public async Task CollectAsync_ScopesLogcatToThePidAndNotesAMissingPid()
    {
        var commands = new List<string>();
        var r = await QSeriesLogcatExcerpt.CollectAsync(Ser("S1"),
            (s, cmd, t) =>
            {
                commands.Add(cmd);
                return Task.FromResult(cmd == QSeriesLogcatExcerpt.PidCommand ? "4321\n" : cmd.StartsWith("logcat") ? "11-28 12:00:00.1  4321  4321 I chromium: hello" : "");
            },
            System.TimeSpan.FromSeconds(1), System.TimeSpan.FromSeconds(5), false, CancellationToken.None);
        Assert.Contains("logcat -d -v threadtime -t 2000 --pid=4321", commands);
        Assert.Contains("chromium: hello", Assert.Single(r).Text);

        var missing = await QSeriesLogcatExcerpt.CollectAsync(Ser("S1"),
            (s, cmd, t) => Task.FromResult(cmd.StartsWith("logcat") ? "11-28 12:00:00.1  9  9 E chromium: boom" : ""),
            System.TimeSpan.FromSeconds(1), System.TimeSpan.FromSeconds(5), false, CancellationToken.None);
        var text = Assert.Single(missing).Text;
        Assert.Contains("qshell is not running", text);
        Assert.Contains("chromium: boom", text);
    }

    [Theory]
    [InlineData("I/chromium: GET https://h/v1?apikey=Zx81kQ")]
    [InlineData("I/chromium: AUTHTOKEN=v")]
    [InlineData("I/chromium: accesstoken=v")]
    [InlineData("I/chromium: clientsecret=v")]
    [InlineData("I/chromium: Cookie: sid=v")]
    [InlineData("I/chromium: Set-Cookie: x=y")]
    public void FilterLogcat_DropsOneWordCompoundsAndCookies(string line)
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true));
    }

    [Theory]
    [InlineData("I/chromium: keyboard ready")]
    [InlineData("I/chromium: unicode font loaded")]
    public void FilterLogcat_KeepsKeyboardAndUnicodeLines(string line)
    {
        Assert.Equal(line, QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Theory]
    [InlineData("E WifiConfigManager: connect SSID \"Smith-Home\" failed chromium")]
    [InlineData("E wpa_supplicant: wlan0: x chromium")]
    [InlineData("E chromium: peer aa:bb:cc:dd:ee:ff")]
    [InlineData("E chromium: peer AA-BB-CC-DD-EE-FF")]
    [InlineData("E chromium: connect to 192.168.1.20:9400")]
    [InlineData("E chromium: BluetoothAdapter gone")]
    [InlineData("E chromium: bt_stack gone")]
    [InlineData("E chromium: could not reach 192.168.1.20.")]
    [InlineData("E chromium: connect to [fe80::1a2b:3cff:fe4d:5e6f]:9400 failed")]
    [InlineData("E chromium: global 2601:646:8a00:1::23 failed")]
    [InlineData("E chromium: id a1b2c3d4e5f6")]
    [InlineData("E chromium: hostapd restart")]
    public void FilterLogcat_DropsNetworkIdentityInEverySection(string line)
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true, errorsOnly: true));
    }

    [Theory]
    [InlineData("E chromium: bind 127.0.0.1:9400 and 0.0.0.0 ok")]
    public void FilterLogcat_KeepsLoopbackAndUnspecifiedAddresses(string line)
    {
        Assert.Equal(line, QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Theory]
    [InlineData("11-28 12:00:00.1  1  1 E AndroidRuntime: FATAL EXCEPTION", true)]
    [InlineData("11-28 12:00:00.1  1  1 E ActivityManager: ANR in com.hellonexus.qshell", true)]
    [InlineData("11-28 12:00:00.1  1  1 F DEBUG: signal 11 tombstone", true)]
    [InlineData("11-28 12:00:00.1  1  1 E chromium: renderer gone", true)]
    [InlineData("11-28 12:00:00.1  1  1 E SomeDaemon: random failure", false)]
    [InlineData("11-28 12:00:00.1  1  1 E StorageManager: volume failed", false)]
    public void FilterLogcat_ErrorsSectionKeepsOnlyCrashAndWebStackTags(string line, bool kept)
    {
        var result = QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true, errorsOnly: true);
        Assert.Equal(kept ? line : "", result);
    }

    [Theory]
    [InlineData("11-28 12:00:00.123  4321  4321 I chromium: at 10:23:21.023 done")]
    [InlineData("11-28 12:00:00.123  4321  4321 I chromium: bind [::1]:9400 and 127.0.0.1")]
    [InlineData("11-28 12:00:00.123  4321  4321 I chromium: order 123456789012 placed")]
    public void FilterLogcat_KeepsTimestampsAndLoopbackLines(string line)
    {
        Assert.Equal(line, QSeriesLogcatExcerpt.FilterLogcat(line));
    }

    [Theory]
    [InlineData("11-28 12:00:00.1  1  1 E vold: worker died")]
    [InlineData("11-28 12:00:00.1  1  1 E SomeHal: debug dump failed")]
    [InlineData("11-28 12:00:00.1  1  1 E SomeHal: FATAL ANR tombstone")]
    public void FilterLogcat_ErrorsSectionDoesNotMatchMessageText(string line)
    {
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true, errorsOnly: true));
    }

    private const string Prefix = "11-29 10:23:21.023  1234  1250 ";

    [Theory]
    [InlineData("E chromium: connect to [fe80::1a2b:3cff:fe4d:5e6f]:9400 failed")]
    [InlineData("E chromium: peer addr:fe80::1a2b:3cff:fe4d:5e6f failed")]
    [InlineData("E chromium: ip:2001:db8::5 refused")]
    [InlineData("E chromium: host:fe80::1 refused")]
    [InlineData("E chromium: peer[0]:fe80::1a2b:3cff:fe4d:5e6f failed")]
    [InlineData("E chromium: addr(v6):fe80::1 refused")]
    [InlineData("E chromium: could not reach 192.168.1.20.")]
    [InlineData("E chromium: WebSocket to ws://10.0.0.7:9400 closed")]
    [InlineData("E chromium: id a1b2c3d4e5f6")]
    [InlineData("E chromium: peer aa:bb:cc:dd:ee:ff")]
    [InlineData("E chromium: connected to SSID x")]
    [InlineData("E chromium: NetworkChangeNotifier wlan0 up")]
    public void Adversarial_NetworkIdentityLinesAreDroppedInEveryMode(string body)
    {
        var line = Prefix + body;
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true));
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true, errorsOnly: true));
    }

    [Theory]
    [InlineData("I chromium: [INFO:CONSOLE(12)] \"Panel mounted\", source: http://127.0.0.1:9400/panel (12)")]
    [InlineData("E AndroidRuntime: FATAL EXCEPTION: main")]
    [InlineData("E AndroidRuntime: java.lang.NullPointerException: Attempt to invoke virtual method on a null object reference")]
    [InlineData("W chromium: [WARNING:render_frame_host.cc(512)] Frame reload requested")]
    [InlineData("I qshell: widget tree ready in 412 ms")]
    [InlineData("E chromium: [ERROR:CONSOLE(88)] \"Uncaught TypeError: Cannot read properties of undefined (reading 'width')\", source: http://127.0.0.1:9400/assets/index.js (88)")]
    [InlineData("W ReactNativeJS: Running \"qshell\" with {\"rootTag\":1}")]
    [InlineData("E chromium: [ERROR:gpu_process_host.cc(995)] GPU process exited unexpectedly: exit status 139")]
    [InlineData("I ActivityManager: Start proc 1234:com.hellonexus.qshell/u0a54 for activity")]
    [InlineData("W WebView: Loading http://127.0.0.1:9400/panel/phone finished")]
    public void Adversarial_PlainWebStackLinesAreKeptInEveryMode(string body)
    {
        var line = Prefix + body;
        Assert.Equal(line, QSeriesLogcatExcerpt.FilterLogcat(line));
        Assert.Equal(line, QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true));
        Assert.Equal(line, QSeriesLogcatExcerpt.FilterLogcat(line, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true, errorsOnly: true));
    }

    [Fact]
    public void ErrorsOnly_FullPrefixLineKeptWithoutTheAddressAndDroppedWith()
    {
        var with = Prefix + "E chromium: connect to [fe80::1]:9400 failed";
        var without = Prefix + "E chromium: connect failed";
        Assert.Equal("", QSeriesLogcatExcerpt.FilterLogcat(with, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true, errorsOnly: true));
        Assert.Equal(without, QSeriesLogcatExcerpt.FilterLogcat(without, QSeriesLogcatExcerpt.MaxLogcatBytes, default, scoped: true, errorsOnly: true));
    }

    private const string EventsSample =
        "11-30 12:00:01.100  1000  1100 I am_kill: [0,4321,sandboxed_process0:com.android.webview/u0i1,0,isolated not needed]\n" +
        "11-30 12:00:02.200  1000  1100 I am_proc_died: [0,4321,com.hellonexus.qshell,0]\n" +
        "11-30 12:00:03.300  1000  1100 I am_proc_start: [0,5555,10010,com.hellonexus.qshell,activity,com.hellonexus.qshell/.MainActivity]\n" +
        "11-30 12:00:04.400  1000  1100 I am_wtf: [0,1000,system_server,-1,ActivityManager,Binding service SandboxedProcessService0 without owner]\n" +
        "11-30 12:00:05.500  1000  1100 I am_kill: [0,777,com.example.other,0,remove task]\n" +
        "11-30 12:00:06.600  1000  1100 I am_proc_start: [0,888,10020,com.example.other,activity,com.example.other/.Main]\n" +
        "11-30 12:00:07.700  1000  1100 I am_create_activity: [0,1,2,com.hellonexus.qshell/.MainActivity]\n" +
        "11-30 12:00:08.800  1000  1100 I am_kill: [0,4321,com.hellonexus.qshell,0,bearer abcdef]\n" +
        "11-30 12:00:09.900  1000  1100 I am_proc_died: [0,5,sandboxed_process0:com.android.webview/u0i1,0] 192.168.1.20\n" +
        "11-30 12:00:10.100  1000  1100 I am_proc_start: [0,6001,99001,com.android.webview:sandboxed_process0:org.chromium.content.app.SandboxedProcessService0:0,webview_service,com.hellonexus.qshell/org.chromium.content.app.SandboxedProcessService0:0]\n" +
        "11-30 12:00:11.200  1000  1100 I am_kill: [0,6001,com.android.webview:sandboxed_process0:org.chromium.content.app.SandboxedProcessService0:0,0,isolated not needed]";

    [Fact]
    public void EventsFilter_KeepsRendererLifecycleLinesAboutWebViewAndQshellOnly()
    {
        var text = QSeriesLogcatExcerpt.FilterLogcat(EventsSample, scoped: true, eventsOnly: true);
        Assert.Contains("isolated not needed", text);
        Assert.Contains("am_proc_died: [0,4321,com.hellonexus.qshell", text);
        Assert.Contains("am_proc_start: [0,5555", text);
        Assert.Contains("without owner", text);
        Assert.Contains("am_proc_start: [0,6001,99001,com.android.webview:sandboxed_process0:org.chromium.content.app.SandboxedProcessService0:0,webview_service,com.hellonexus.qshell/org.chromium.content.app.SandboxedProcessService0:0]", text);
        Assert.Contains("am_kill: [0,6001,com.android.webview:sandboxed_process0:org.chromium.content.app.SandboxedProcessService0:0,0,isolated not needed]", text);
        Assert.DoesNotContain("com.example.other", text);
        Assert.DoesNotContain("am_create_activity", text);
    }

    [Fact]
    public void EventsFilter_StillFailsClosedOnCredentialAndNetworkLines()
    {
        var text = QSeriesLogcatExcerpt.FilterLogcat(EventsSample, scoped: true, eventsOnly: true);
        Assert.DoesNotContain("bearer", text);
        Assert.DoesNotContain("192.168", text);
    }

    [Fact]
    public async Task CollectAsync_AddsTheRendererEventsSection()
    {
        var r = await QSeriesLogcatExcerpt.CollectAsync(Ser("S1"),
            (s, cmd, t) => Task.FromResult(cmd == QSeriesLogcatExcerpt.EventsLogcatCommand ? EventsSample : "versionName=1"),
            System.TimeSpan.FromSeconds(5), System.TimeSpan.FromSeconds(30), false, CancellationToken.None);
        var text = Assert.Single(r).Text;
        Assert.Contains("## renderer lifecycle (events)", text);
        Assert.Contains("isolated not needed", text);
    }

    [Fact]
    public void EventsFilter_KeepsTheNewestLinesWhenTheByteCapBites()
    {
        var lines = Enumerable.Range(1, 50)
            .Select(i => $"11-30 12:00:{i:00}.000  1000  1100 I am_kill: [0,{i},com.hellonexus.qshell,0,remove task]");
        var text = QSeriesLogcatExcerpt.FilterLogcat(string.Join("\n", lines), 600, default, scoped: true, eventsOnly: true);
        Assert.Contains("12:00:50.000", text);
        Assert.DoesNotContain("12:00:01.000", text);
        Assert.True(text.IndexOf("12:00:49.000", System.StringComparison.Ordinal) < text.IndexOf("12:00:50.000", System.StringComparison.Ordinal));
    }

    [Fact]
    public void EventsFilter_WithASpentBudgetStillKeepsTheNewestEventAndNotTheOldest()
    {
        var lines = Enumerable.Range(1, 50)
            .Select(i => $"11-30 12:00:{i:00}.000  1000  1100 I am_kill: [0,{i},com.hellonexus.qshell,0,remove task]");
        using var spent = new CancellationTokenSource();
        spent.Cancel();
        var text = QSeriesLogcatExcerpt.FilterLogcat(string.Join("\n", lines), QSeriesLogcatExcerpt.MaxLogcatBytes, spent.Token, scoped: true, eventsOnly: true);
        Assert.Contains("12:00:50.000", text);
        Assert.DoesNotContain("12:00:01.000", text);
        Assert.Contains("truncated: export time limit", text);
    }

    [Fact]
    public async Task CollectAsync_ReadsTheEventsBeforeTheHeavyLogcats()
    {
        var order = new System.Collections.Generic.List<string>();
        await QSeriesLogcatExcerpt.CollectAsync(Ser("S1"),
            (s, cmd, t) => { order.Add(cmd); return Task.FromResult(cmd == QSeriesLogcatExcerpt.PidCommand ? "4321" : "versionName=1"); },
            System.TimeSpan.FromSeconds(5), System.TimeSpan.FromSeconds(30), false, CancellationToken.None);
        Assert.True(order.IndexOf(QSeriesLogcatExcerpt.EventsLogcatCommand) < order.IndexOf(QSeriesLogcatExcerpt.PidCommand));
        Assert.True(order.IndexOf(QSeriesLogcatExcerpt.EventsLogcatCommand) < order.IndexOf(QSeriesLogcatExcerpt.ErrorLogcatCommand));
    }
}
