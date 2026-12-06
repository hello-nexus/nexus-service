using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Service.Serialization;

namespace Nexus.Service.Update;

/// <summary>Persisted count of automatic reinstall attempts for one target version.</summary>
public sealed class InstallAttemptRecord
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("attempts")] public int Attempts { get; set; }
}

/// <summary>
/// Attempt counter kept in the staging dir (under %ProgramData% on Windows) so a reboot
/// between attempts does not reset the cap. Keyed by version: a new target starts at zero.
/// </summary>
public sealed class InstallAttemptStore
{
    public const string FileName = "install-attempts.json";

    private readonly string _path;

    public InstallAttemptStore(string directory) => _path = Path.Combine(directory, FileName);

    public static InstallAttemptStore Default => new(UpdateDownloader.StagingDir);

    public int Get(string version)
    {
        try
        {
            if (!File.Exists(_path))
            {
                return 0;
            }
            var record = JsonSerializer.Deserialize(File.ReadAllBytes(_path), AppJsonContext.Default.InstallAttemptRecord);
            return record is not null && string.Equals(record.Version, version, StringComparison.OrdinalIgnoreCase)
                ? Math.Max(0, record.Attempts)
                : 0;
        }
        catch
        {
            // An unreadable counter must not grant unbounded retries: count it as spent.
            return InstallIntegrityPolicy.MaxAttempts;
        }
    }

    /// <summary>Records one more attempt and returns the new total.</summary>
    public int Increment(string version)
    {
        var next = Get(version) + 1;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var json = JsonSerializer.SerializeToUtf8Bytes(
                new InstallAttemptRecord { Version = version, Attempts = next },
                AppJsonContext.Default.InstallAttemptRecord);
            File.WriteAllBytes(_path, json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[install-integrity] attempt counter write failed: {ex.Message}");
        }
        return next;
    }

    public void Clear()
    {
        try { File.Delete(_path); } catch { }
    }
}

public enum InstallDecision
{
    /// <summary>The installed payload matches (or there is nothing to check): finish the install normally.</summary>
    Success,
    /// <summary>The payload is incomplete: run the staged installer again.</summary>
    Retry,
    /// <summary>The payload is incomplete and no further automatic attempt is allowed: surface the failure.</summary>
    Failed,
}

public static class InstallIntegrityPolicy
{
    /// <summary>Automatic reinstall attempts per version, across reboots.</summary>
    public const int MaxAttempts = 2;

    public static InstallDecision Decide(InstallVerification verification, int attemptsSoFar, bool installerAvailable)
    {
        if (verification.Status != InstallVerificationStatus.Failed)
        {
            return InstallDecision.Success;
        }
        return installerAvailable && attemptsSoFar < MaxAttempts ? InstallDecision.Retry : InstallDecision.Failed;
    }

    /// <summary>
    /// Verifies <paramref name="installDir"/>. A missing manifest is a skip, except when
    /// <paramref name="requireManifest"/> (an install the installer just wrote always ships one, so
    /// its absence means the manifest, copied last, never arrived). A dev layout (wwwroot-dev) always skips.
    /// </summary>
    public static InstallVerification Evaluate(string installDir, InstallVerifier.Scope scope, bool hash, bool requireManifest)
    {
        if (Directory.Exists(Path.Combine(installDir, "wwwroot-dev")))
        {
            return InstallVerification.NoManifest;
        }
        var result = InstallVerifier.Verify(installDir, scope, hash);
        if (result.Status == InstallVerificationStatus.NoManifest && requireManifest)
        {
            return new InstallVerification(InstallVerificationStatus.Failed, new[] { InstallManifest.FileName + " missing" }, 1, 0);
        }
        return result;
    }
}
