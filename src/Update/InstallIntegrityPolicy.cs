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

    /// <summary>
    /// Records one more attempt. False when the new count could not be persisted and read back:
    /// the caller must then treat the attempt as spent and not retry, or the cap would not hold
    /// across a reboot.
    /// </summary>
    public bool TryIncrement(string version, out int attempts)
    {
        var next = Get(version) + 1;
        attempts = next;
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
            return false;
        }
        return Get(version) == next;
    }

    /// <summary>Gives back an attempt that was counted but never launched (a launch deferred by an OS shutdown).</summary>
    public void Refund(string version)
    {
        var current = Get(version);
        if (current <= 1)
        {
            Clear();
            return;
        }
        try
        {
            File.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(
                new InstallAttemptRecord { Version = version, Attempts = current - 1 },
                AppJsonContext.Default.InstallAttemptRecord));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[install-integrity] attempt counter refund failed: {ex.Message}");
        }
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

    /// <summary>
    /// <paramref name="wouldDowngrade"/>: the staged installer is older than the running build, so
    /// rerunning it would take the machine backwards. Never retried; straight to the failure state.
    /// </summary>
    public static InstallDecision Decide(InstallVerification verification, int attemptsSoFar, bool installerAvailable, bool wouldDowngrade = false)
    {
        if (verification.Status != InstallVerificationStatus.Failed)
        {
            return InstallDecision.Success;
        }
        return installerAvailable && !wouldDowngrade && attemptsSoFar < MaxAttempts ? InstallDecision.Retry : InstallDecision.Failed;
    }

    /// <summary>True when rerunning the marker's installer over the running build would be a downgrade the user did not ask for. A channel switch (exact version) is asked for.</summary>
    public static bool WouldDowngrade(StagedInstallMarker marker, string runningVersion) =>
        !marker.ExactVersion && VersionCompare.IsNewer(runningVersion, marker.Version);

    /// <summary>
    /// Verifies <paramref name="installDir"/>. A missing manifest is a skip, except when
    /// <paramref name="requireManifest"/> (an install the installer just wrote always ships one, so
    /// its absence means the manifest, copied last, never arrived). A dev layout (wwwroot-dev) always skips.
    /// </summary>
    public static InstallVerification Evaluate(string installDir, InstallVerifier.Scope scope, bool hash, bool requireManifest, string? expectedVersion = null)
    {
        if (Directory.Exists(Path.Combine(installDir, "wwwroot-dev")))
        {
            return InstallVerification.NoManifest;
        }
        var result = InstallVerifier.Verify(installDir, scope, hash, expectedVersion);
        if (result.Status == InstallVerificationStatus.NoManifest && requireManifest)
        {
            return new InstallVerification(InstallVerificationStatus.Failed, new[] { InstallManifest.FileName + " missing" }, 1, 0);
        }
        return result;
    }
}

/// <summary>Persisted copy of the damage summary.</summary>
public sealed class InstallDamageRecord
{
    [JsonPropertyName("detail")] public string Detail { get; set; } = "";
}

/// <summary>
/// Damage state kept in the staging dir. It outlives the pending-install marker (deleted once
/// attempts are spent) and is cleared only by a verified-good check, never by a restart.
/// </summary>
public sealed class InstallDamageStore
{
    public const string FileName = "install-damage.json";

    private readonly string _path;

    public InstallDamageStore(string directory) => _path = Path.Combine(directory, FileName);

    public static InstallDamageStore Default => new(UpdateDownloader.StagingDir);

    /// <summary>The recorded summary, or null when no damage is recorded. An unreadable record counts as damage.</summary>
    public string? Read()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }
            var record = JsonSerializer.Deserialize(File.ReadAllBytes(_path), AppJsonContext.Default.InstallDamageRecord);
            return string.IsNullOrEmpty(record?.Detail) ? "damage record unreadable" : record.Detail;
        }
        catch
        {
            return "damage record unreadable";
        }
    }

    public void Write(string detail)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(
                new InstallDamageRecord { Detail = detail }, AppJsonContext.Default.InstallDamageRecord));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[install-integrity] damage record write failed: {ex.Message}");
        }
    }

    public void Clear()
    {
        try { File.Delete(_path); } catch { }
    }
}
