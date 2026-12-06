using System;
using System.IO;
using System.Linq;
using System.Text;
using Nexus.Service.Update;
using Xunit;

namespace Nexus.Service.Tests.Update;

/// <summary>
/// Install manifest generation/parse, startup verification, the retry decision and the persisted
/// attempt counter. These run on the host filesystem: Windows file locking and the Inno script
/// are not exercised here.
/// </summary>
public sealed class InstallIntegrityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"nexus-integrity-{Guid.NewGuid():N}");

    public InstallIntegrityTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Put(string rel, string content)
    {
        var full = Path.Combine(_dir, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    private void SeedPayload()
    {
        Put("Nexus.exe", "exe-bytes");
        Put("wwwroot/index.html", "<html></html>");
        Put("wwwroot/assets/app.js", "console.log(1)");
        Put("tools/adb/adb.exe", "adb");
    }

    private static InstallVerification Full(string dir) =>
        InstallVerifier.Verify(dir, InstallVerifier.Scope.Full, hash: true);

    [Fact]
    public void Generate_lists_files_sorted_with_forward_slashes_and_skips_excluded()
    {
        SeedPayload();
        Put("openrgb/PawnIOLib.dll", "x64 stub");
        Put("openrgb-arm64/PawnIOLib.dll", "arm stub");
        Put("openrgb/OpenRGB.exe", "orgb");
        Put("old.dll.nexus-stale", "stale");
        Put("._junk", "fork");
        Put("cache/shaders/a.bin", "runtime");

        var manifest = InstallManifest.Generate(_dir, "1.2.3");

        Assert.Equal("1.2.3", manifest.Version);
        Assert.Equal(
            new[] { "Nexus.exe", "openrgb/OpenRGB.exe", "tools/adb/adb.exe", "wwwroot/assets/app.js", "wwwroot/index.html" },
            manifest.Files.Select(f => f.Path).ToArray());
        var exe = manifest.Files.Single(f => f.Path == "Nexus.exe");
        Assert.Equal(9, exe.Size);
        Assert.Equal(InstallManifest.HashFile(Path.Combine(_dir, "Nexus.exe")), exe.Sha256);
        Assert.Equal(64, exe.Sha256.Length);
    }

    [Fact]
    public void WriteTo_then_Parse_roundtrips_and_never_lists_itself()
    {
        SeedPayload();
        var count = InstallManifest.WriteTo(_dir, "9.9.9");
        Assert.Equal(4, count);

        var parsed = InstallManifest.Parse(File.ReadAllBytes(Path.Combine(_dir, InstallManifest.FileName)));
        Assert.NotNull(parsed);
        Assert.Equal("9.9.9", parsed!.Version);
        Assert.Equal(4, parsed.Files.Count);
        Assert.DoesNotContain(parsed.Files, f => f.Path == InstallManifest.FileName);

        // Regenerating with the manifest present yields the same inventory.
        Assert.Equal(4, InstallManifest.Generate(_dir, "9.9.9").Files.Count);
    }

    [Fact]
    public void Parse_rejects_unknown_schema()
    {
        var json = Encoding.UTF8.GetBytes("{\"schema\":99,\"version\":\"1\",\"files\":[]}");
        Assert.Null(InstallManifest.Parse(json));
    }

    [Fact]
    public void Verify_without_manifest_skips()
    {
        SeedPayload();
        Assert.Equal(InstallVerificationStatus.NoManifest, Full(_dir).Status);
    }

    [Fact]
    public void Verify_intact_install_is_ok()
    {
        SeedPayload();
        InstallManifest.WriteTo(_dir, "1.0.0");
        var v = Full(_dir);
        Assert.Equal(InstallVerificationStatus.Ok, v.Status);
        Assert.Equal(4, v.FilesChecked);
    }

    [Fact]
    public void Verify_reports_missing_file()
    {
        SeedPayload();
        InstallManifest.WriteTo(_dir, "1.0.0");
        File.Delete(Path.Combine(_dir, "wwwroot", "index.html"));

        var v = Full(_dir);
        Assert.Equal(InstallVerificationStatus.Failed, v.Status);
        Assert.Contains("wwwroot/index.html missing", v.Problems);
    }

    [Fact]
    public void Verify_reports_size_mismatch_even_without_hashing()
    {
        SeedPayload();
        InstallManifest.WriteTo(_dir, "1.0.0");
        Put("wwwroot/assets/app.js", "console.log(1);;;;");

        var v = InstallVerifier.Verify(_dir, InstallVerifier.Scope.Full, hash: false);
        Assert.Equal(InstallVerificationStatus.Failed, v.Status);
        Assert.Single(v.Problems);
        Assert.Contains("wwwroot/assets/app.js size", v.Problems[0]);
    }

    [Fact]
    public void Verify_hash_mismatch_is_caught_only_when_hashing()
    {
        SeedPayload();
        InstallManifest.WriteTo(_dir, "1.0.0");
        // Same length, different bytes: the old copy of a rewritten file.
        Put("Nexus.exe", "EXE-BYTES");

        Assert.Equal(InstallVerificationStatus.Ok, InstallVerifier.Verify(_dir, InstallVerifier.Scope.Full, hash: false).Status);
        var v = Full(_dir);
        Assert.Equal(InstallVerificationStatus.Failed, v.Status);
        Assert.Contains("Nexus.exe hash mismatch", v.Problems);
    }

    [Fact]
    public void Verify_routine_scope_checks_wwwroot_and_root_files_only()
    {
        SeedPayload();
        InstallManifest.WriteTo(_dir, "1.0.0");
        File.Delete(Path.Combine(_dir, "tools", "adb", "adb.exe"));

        Assert.Equal(InstallVerificationStatus.Ok, InstallVerifier.Verify(_dir, InstallVerifier.Scope.Routine, hash: false).Status);
        Assert.Equal(InstallVerificationStatus.Failed, Full(_dir).Status);

        File.Delete(Path.Combine(_dir, "wwwroot", "index.html"));
        Assert.Equal(InstallVerificationStatus.Failed, InstallVerifier.Verify(_dir, InstallVerifier.Scope.Routine, hash: false).Status);
    }

    [Fact]
    public void Verify_caps_reported_problems_but_counts_all()
    {
        for (var i = 0; i < 9; i++)
        {
            Put($"wwwroot/f{i}.js", "x");
        }
        InstallManifest.WriteTo(_dir, "1.0.0");
        for (var i = 0; i < 9; i++)
        {
            File.Delete(Path.Combine(_dir, "wwwroot", $"f{i}.js"));
        }

        var v = Full(_dir);
        Assert.Equal(9, v.ProblemCount);
        Assert.Equal(InstallVerifier.MaxReportedProblems, v.Problems.Count);
        Assert.EndsWith("and 4 more", v.Summary);
    }

    [Fact]
    public void Verify_truncated_manifest_is_a_failure()
    {
        SeedPayload();
        InstallManifest.WriteTo(_dir, "1.0.0");
        var path = Path.Combine(_dir, InstallManifest.FileName);
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);

        var v = Full(_dir);
        Assert.Equal(InstallVerificationStatus.Failed, v.Status);
        Assert.Contains("unreadable", v.Summary);
    }

    [Fact]
    public void Verify_rejects_manifest_paths_that_escape_the_install_dir()
    {
        SeedPayload();
        var json = "{\"schema\":1,\"version\":\"1\",\"files\":[{\"path\":\"../evil.dll\",\"size\":1,\"sha256\":\"00\"}]}";
        File.WriteAllText(Path.Combine(_dir, InstallManifest.FileName), json);

        var v = Full(_dir);
        Assert.Equal(InstallVerificationStatus.Failed, v.Status);
        Assert.Contains("unsafe path", v.Summary);
    }

    [Fact]
    public void Evaluate_skips_a_dev_layout_even_when_a_manifest_is_required()
    {
        SeedPayload();
        Directory.CreateDirectory(Path.Combine(_dir, "wwwroot-dev"));

        var v = InstallIntegrityPolicy.Evaluate(_dir, InstallVerifier.Scope.Full, hash: true, requireManifest: true);
        Assert.Equal(InstallVerificationStatus.NoManifest, v.Status);
    }

    [Theory]
    [InlineData(false, InstallVerificationStatus.NoManifest)]
    [InlineData(true, InstallVerificationStatus.Failed)]
    public void Evaluate_missing_manifest_is_a_failure_only_when_required(bool require, InstallVerificationStatus expected)
    {
        SeedPayload();
        var v = InstallIntegrityPolicy.Evaluate(_dir, InstallVerifier.Scope.Full, hash: true, requireManifest: require);
        Assert.Equal(expected, v.Status);
    }

    private static InstallVerification Failed() =>
        new(InstallVerificationStatus.Failed, new[] { "wwwroot/index.html missing" }, 1, 3);

    private static InstallVerification Ok() => new(InstallVerificationStatus.Ok, Array.Empty<string>(), 0, 3);

    [Theory]
    [InlineData(0, true, InstallDecision.Retry)]
    [InlineData(1, true, InstallDecision.Retry)]
    [InlineData(2, true, InstallDecision.Failed)]
    [InlineData(5, true, InstallDecision.Failed)]
    [InlineData(0, false, InstallDecision.Failed)]
    public void Decide_failed_payload_retries_within_the_cap_only_with_an_installer(int attempts, bool installer, InstallDecision expected)
    {
        Assert.Equal(expected, InstallIntegrityPolicy.Decide(Failed(), attempts, installer));
    }

    [Fact]
    public void Decide_verified_or_unchecked_payload_is_success_regardless_of_attempts()
    {
        Assert.Equal(InstallDecision.Success, InstallIntegrityPolicy.Decide(Ok(), 2, installerAvailable: false));
        Assert.Equal(InstallDecision.Success, InstallIntegrityPolicy.Decide(InstallVerification.NoManifest, 0, installerAvailable: true));
    }

    [Fact]
    public void Attempt_counter_persists_per_version_across_instances()
    {
        var first = new InstallAttemptStore(_dir);
        Assert.Equal(0, first.Get("3.1.11"));
        Assert.Equal(1, first.Increment("3.1.11"));
        Assert.Equal(2, first.Increment("3.1.11"));

        // A fresh instance models a reboot: the count survives.
        var afterReboot = new InstallAttemptStore(_dir);
        Assert.Equal(2, afterReboot.Get("3.1.11"));
        Assert.Equal(InstallDecision.Failed, InstallIntegrityPolicy.Decide(Failed(), afterReboot.Get("3.1.11"), installerAvailable: true));

        // A different target starts clean, and Clear resets.
        Assert.Equal(0, afterReboot.Get("3.1.12"));
        afterReboot.Clear();
        Assert.Equal(0, afterReboot.Get("3.1.11"));
    }

    [Fact]
    public void Attempt_counter_unreadable_file_counts_as_spent()
    {
        File.WriteAllText(Path.Combine(_dir, InstallAttemptStore.FileName), "{not json");
        Assert.Equal(InstallIntegrityPolicy.MaxAttempts, new InstallAttemptStore(_dir).Get("3.1.11"));
    }
}
