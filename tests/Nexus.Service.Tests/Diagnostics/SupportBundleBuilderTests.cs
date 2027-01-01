using System.IO.Compression;
using System.Text.Json;
using Nexus.Service.Diagnostics;
using Nexus.Service.Models.Cooling;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Tests.Diagnostics;

public class SupportBundleBuilderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nexus-test-support-" + Guid.NewGuid().ToString("N")[..8]);

    public SupportBundleBuilderTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        Directory.CreateDirectory(Path.Combine(_root, "openrgb", "logs"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static Dictionary<string, byte[]> Entries(byte[] zipBytes)
    {
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var map = new Dictionary<string, byte[]>();
        foreach (var e in zip.Entries)
        {
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            map[e.FullName] = ms.ToArray();
        }
        return map;
    }

    [Fact]
    public void Writes_the_pc_setup_record_with_custom_item_names_blanked_and_omits_it_when_absent()
    {
        var response = new Nexus.Service.Models.Lighting.PcSetupResponse { Rev = 7 };
        response.Setup.Case.RadiatorMount = "front";
        response.Setup.Resolved.CaseLayout = JsonDocument.Parse("{\"cooler\":\"aio\"}").RootElement.Clone();
        response.Setup.Items.Add(new() { Id = "a", Kind = "desk", Custom = new() { Name = "Alex's desk", WidthMm = 1200 } });
        response.Setup.Resolved.Objects.Add(new() { Id = "a", Kind = "box", Label = "Alex's desk" });
        response.Setup.Items.Add(new() { Id = "b", Kind = "monitor", Catalog = new() { Title = "Some Monitor" } });

        var entries = Entries(SupportBundleBuilder.Build(new SupportBundleBuilder.Sources { PcSetup = response }));

        var text = System.Text.Encoding.UTF8.GetString(entries["diagnostics/pc-setup.json"]);
        var back = JsonSerializer.Deserialize(text, AppJsonContext.Default.PcSetupResponse)!;
        Assert.Equal(7, back.Rev);
        Assert.Equal("front", back.Setup.Case.RadiatorMount);
        Assert.Equal("aio", back.Setup.Resolved.CaseLayout!.Value.GetProperty("cooler").GetString());
        Assert.Equal("Some Monitor", back.Setup.Items[1].Catalog!.Title);
        Assert.DoesNotContain("Alex", text);
        Assert.Equal("Alex's desk", response.Setup.Items[0].Custom!.Name);
        Assert.Equal("Alex's desk", response.Setup.Resolved.Objects[0].Label);

        Assert.DoesNotContain("diagnostics/pc-setup.json", Entries(SupportBundleBuilder.Build(new SupportBundleBuilder.Sources())).Keys);
    }

    [Fact]
    public void A_throwing_pc_setup_load_leaves_the_file_out_and_the_bundle_intact()
    {
        var pcSetup = Nexus.Service.Routes.DiagnosticsHealthRoutes.TryLoadPcSetup(() => throw new IOException("disk"));
        Assert.Null(pcSetup);

        var entries = Entries(SupportBundleBuilder.Build(new SupportBundleBuilder.Sources { PcSetup = pcSetup }));

        Assert.Contains("support-info.json", entries.Keys);
        Assert.DoesNotContain("diagnostics/pc-setup.json", entries.Keys);
    }

    [Fact]
    public void Bundles_every_log_the_install_logs_the_daemon_logs_and_config_and_caps_oversized_logs_to_a_tail()
    {
        var logs = Path.Combine(_root, "logs");
        File.WriteAllText(Path.Combine(logs, "nexus-service.log"), "live\n");
        File.WriteAllText(Path.Combine(logs, "nexus-service-20260913-120000.log"), "rotated\n");
        var big = new byte[SupportBundleBuilder.MaxLogBytes + 4096];
        Array.Fill(big, (byte)'x');
        File.WriteAllBytes(Path.Combine(logs, "nexus-helper.log"), big);
        File.WriteAllText(Path.Combine(logs, "notes.txt"), "not a log");
        var orgb = Path.Combine(_root, "openrgb");
        File.WriteAllText(Path.Combine(orgb, "logs", "OpenRGB_20260913_120005.log"), "daemon\n");
        File.WriteAllText(Path.Combine(orgb, "OpenRGB.json"), "{}");
        File.WriteAllText(Path.Combine(orgb, "detector-map.json"), "{}");
        var updates = Path.Combine(_root, "updates");
        Directory.CreateDirectory(updates);
        File.WriteAllText(Path.Combine(updates, "ota-install-3.0.14-1757800000.log"), "inno\n");
        File.WriteAllText(Path.Combine(updates, "pending-install.json"), "{}");
        File.WriteAllText(Path.Combine(updates, "run-ota-3.0.14.cmd"), "@echo off");
        File.WriteAllText(Path.Combine(updates, "Nexus-Setup.exe"), "MZ");

        var entries = Entries(SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            LogsDirectory = logs,
            UpdatesDirectory = updates,
            OpenRgbConfigDirectory = orgb,
            Info = new SupportInfo { Version = "v1", MachineName = "box" },
            StartupSnapshot = "snap",
            Fans = new List<FanChannel> { new() { Id = "lianli-wireless:0C15CC881970:port0", DutyPercent = 74, Mode = FanModes.Manual } },
        }));

        Assert.Contains("logs/nexus-service.log", entries.Keys);
        Assert.Contains("logs/nexus-service-20260913-120000.log", entries.Keys);
        Assert.Contains("logs/nexus-helper.log", entries.Keys);
        Assert.DoesNotContain("logs/notes.txt", entries.Keys);
        Assert.Contains("openrgb/logs/OpenRGB_20260913_120005.log", entries.Keys);
        Assert.Contains("openrgb/OpenRGB.json", entries.Keys);
        Assert.Contains("openrgb/detector-map.json", entries.Keys);
        Assert.Contains("updates/ota-install-3.0.14-1757800000.log", entries.Keys);
        Assert.Contains("updates/pending-install.json", entries.Keys);
        Assert.DoesNotContain("updates/run-ota-3.0.14.cmd", entries.Keys);
        Assert.DoesNotContain("updates/Nexus-Setup.exe", entries.Keys);
        Assert.Contains("support-info.json", entries.Keys);
        Assert.Equal("snap", System.Text.Encoding.UTF8.GetString(entries["system-profile.txt"]));

        var helper = entries["logs/nexus-helper.log"];
        Assert.True(helper.Length < big.Length, "oversized log was not capped");
        Assert.StartsWith("[support-bundle] last 5 MB of", System.Text.Encoding.UTF8.GetString(helper[..40]));

        var info = JsonSerializer.Deserialize(entries["support-info.json"], AppJsonContext.Default.SupportInfo)!;
        Assert.Equal("box", info.MachineName);

        var fan = Assert.Single(JsonSerializer.Deserialize(entries["diagnostics/fans.json"], AppJsonContext.Default.ListFanChannel)!);
        Assert.Equal(74, fan.DutyPercent);
        Assert.Equal(FanModes.Manual, fan.Mode);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void The_config_of_a_stuck_ram_bus_run_ships_beside_the_real_one(bool stuck, bool leftover)
    {
        var real = Path.Combine(_root, "openrgb");
        var run = Path.Combine(_root, "openrgb-ram-bus-stuck");
        Directory.CreateDirectory(run);
        foreach (var (dir, text) in new[] { (real, "\"real\""), (run, "\"run\"") })
        {
            File.WriteAllText(Path.Combine(dir, "OpenRGB.json"), text);
            File.WriteAllText(Path.Combine(dir, "detector-map.json"), text);
        }

        var entries = Entries(SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            OpenRgbConfigDirectory = real,
            OpenRgbStuckRunDirectory = stuck ? run : "",
            OpenRgbStuckRunIsLeftover = leftover,
        }));

        Assert.Equal("\"real\"", System.Text.Encoding.UTF8.GetString(entries["openrgb/OpenRGB.json"]));
        var prefix = leftover ? "openrgb/ram-bus-stuck-leftover/" : "openrgb/ram-bus-stuck/";
        foreach (var name in new[] { prefix + "OpenRGB.json", prefix + "detector-map.json" })
        {
            Assert.Equal(stuck, entries.ContainsKey(name));
        }
        if (stuck)
        {
            Assert.Equal("\"run\"", System.Text.Encoding.UTF8.GetString(entries[prefix + "detector-map.json"]));
        }
    }

    [Fact]
    public void Per_user_fallback_logs_ship_under_a_user_prefix_and_profiles_are_deduplicated()
    {
        var alice = Path.Combine(_root, "Users", "alice");
        var aliceLogs = Path.Combine(alice, "AppData", "Local", "Nexus", "logs");
        Directory.CreateDirectory(aliceLogs);
        File.WriteAllText(Path.Combine(aliceLogs, "nexus-overlay.log"), "fallback\n");
        var bob = Path.Combine(_root, "Users", "bob");

        var dirs = SupportBundleBuilder.UserLogDirectoriesFor(new[] { alice, bob, alice.ToUpperInvariant() + Path.DirectorySeparatorChar });
        Assert.Equal(new[] { "alice", "bob" }, dirs.Select(d => d.Label));

        var entries = Entries(SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            LogsDirectory = Path.Combine(_root, "logs"),
            OpenRgbConfigDirectory = Path.Combine(_root, "openrgb"),
            UserLogDirectories = dirs,
        }));

        Assert.Contains("logs/user-1/nexus-overlay.log", entries.Keys);
        Assert.DoesNotContain(entries.Keys, k => k.StartsWith("logs/user-bob/"));
    }

    [Fact]
    public void Per_user_logs_behind_a_junction_or_linked_files_are_not_bundled()
    {
        var secret = Path.Combine(_root, "secret");
        Directory.CreateDirectory(secret);
        File.WriteAllText(Path.Combine(secret, "stolen.log"), "private");

        var carol = Path.Combine(_root, "Users", "carol");
        var carolNexus = Path.Combine(carol, "AppData", "Local", "Nexus");
        Directory.CreateDirectory(Path.GetDirectoryName(carolNexus)!);
        Nexus.Service.Tests.Lifecycle.TestLinks.CreateDirLink(carolNexus, secret);

        var dave = Path.Combine(_root, "Users", "dave");
        var daveLogs = Path.Combine(dave, "AppData", "Local", "Nexus", "logs");
        Directory.CreateDirectory(daveLogs);
        File.WriteAllText(Path.Combine(daveLogs, "ok.log"), "fine");
        if (!OperatingSystem.IsWindows())
        {
            // A file symlink needs a privilege on Windows; the dir junction above covers the Windows path.
            File.CreateSymbolicLink(Path.Combine(daveLogs, "linked.log"), Path.Combine(secret, "stolen.log"));
        }

        var entries = Entries(SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            LogsDirectory = Path.Combine(_root, "logs"),
            OpenRgbConfigDirectory = Path.Combine(_root, "openrgb"),
            UserLogDirectories = SupportBundleBuilder.UserLogDirectoriesFor(new[] { carol, dave }),
        }));

        Assert.Contains("logs/user-1/ok.log", entries.Keys);
        Assert.DoesNotContain("logs/user-dave/linked.log", entries.Keys);
        Assert.DoesNotContain(entries.Keys, k => k.StartsWith("logs/user-carol/"));
    }

    [Fact]
    public void Settings_ship_with_every_credential_blanked_and_nothing_else_touched()
    {
        var settings = new NexusSettings();
        settings.Auth!.Token = "session-bearer";
        settings.Auth.PanelPhoneSessions.Add(new PanelPhoneSessionToken { Hash = "s3cr3t-phone", RelayKey = "s3cr3t-relay", PushTarget = new PanelPhonePushTarget { Token = "s3cr3t-push", Platform = "ios" } });
        settings.Auth.CloudAccounts.Add(new CloudAccountRecord { AccountId = "acct", RefreshToken = "s3cr3t-refresh" });
        settings.Auth.RelayEnabled = true;
        settings.AiIntegration.Token = "s3cr3t-ai";
        settings.Obs.Password = "s3cr3t-obs";
        settings.Steam.ApiKey = "s3cr3t-steam";
        settings.Discord.ClientSecret = "s3cr3t-discord";
        settings.HomeAssistant.Token = "s3cr3t-ha";
        settings.SmartLights.Devices.Add(new SmartLightConfig { Token = "s3cr3t-hue", StableKey = "s3cr3t-key" });
        settings.HostDisplayName = "Moose";
        settings.Telemetry.InstallId = "s3cr3t-install";

        var entries = Entries(SupportBundleBuilder.Build(new SupportBundleBuilder.Sources
        {
            LogsDirectory = Path.Combine(_root, "logs"),
            OpenRgbConfigDirectory = Path.Combine(_root, "openrgb"),
            Settings = settings,
        }));

        var text = System.Text.Encoding.UTF8.GetString(entries["settings.json"]);
        Assert.DoesNotContain("session-bearer", text);
        Assert.DoesNotContain("s3cr3t", text);
        var shipped = JsonSerializer.Deserialize(text, PersistenceJsonContext.Default.NexusSettings)!;
        Assert.Equal("<redacted>", shipped.HostDisplayName);
        Assert.True(shipped.Auth!.RelayEnabled);
        Assert.Equal("account-1", shipped.Auth.CloudAccounts[0].AccountId);
        Assert.Single(shipped.Auth.PanelPhoneSessions);
        Assert.Null(shipped.Auth.PanelPhoneSessions[0].PushTarget);
        Assert.NotNull(settings.Auth.PanelPhoneSessions[0].PushTarget);
        Assert.Equal("session-bearer", settings.Auth.Token);
    }
}
