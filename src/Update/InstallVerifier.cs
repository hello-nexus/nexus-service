using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Nexus.Service.Update;

public enum InstallVerificationStatus
{
    /// <summary>No manifest on disk (dev build, wwwroot-dev, or a platform that does not ship one).</summary>
    NoManifest,
    /// <summary>A manifest exists but was written for a different build (a direct publish over an install leaves one behind), so it says nothing about these files.</summary>
    StaleManifest,
    Ok,
    Failed,
}

/// <summary>Outcome of one verification pass. <see cref="Problems"/> is capped; <see cref="ProblemCount"/> is the real total.</summary>
public sealed record InstallVerification(InstallVerificationStatus Status, IReadOnlyList<string> Problems, int ProblemCount, int FilesChecked)
{
    public static InstallVerification NoManifest { get; } = new(InstallVerificationStatus.NoManifest, Array.Empty<string>(), 0, 0);

    /// <summary>The build the checked manifest describes; null when no manifest was read.</summary>
    public string? ManifestVersion { get; init; }

    /// <summary>One line naming the first problems, for logs and the status API.</summary>
    public string Summary =>
        ProblemCount == 0
            ? "ok"
            : string.Join("; ", Problems) + (ProblemCount > Problems.Count ? $"; and {ProblemCount - Problems.Count} more" : "");
}

public static class InstallVerifier
{
    public const int MaxReportedProblems = 5;

    /// <summary>Which manifest entries a pass looks at.</summary>
    public enum Scope
    {
        /// <summary>The web bundle and the root-level binaries: what a start needs to serve the dashboard.</summary>
        Routine,
        /// <summary>Every entry.</summary>
        Full,
    }

    public static bool InRoutineScope(string path) =>
        path.StartsWith("wwwroot/", StringComparison.OrdinalIgnoreCase) || !path.Contains('/');

    /// <summary>
    /// Verifies <paramref name="installDir"/> against its manifest. <paramref name="hash"/> adds the
    /// SHA-256 comparison on top of existence + size. An unreadable manifest is a failure, since a
    /// truncated copy of it is exactly what an interrupted install leaves.
    /// </summary>
    public static InstallVerification Verify(string installDir, Scope scope, bool hash, string? expectedVersion = null)
    {
        var manifestPath = Path.Combine(installDir, InstallManifest.FileName);
        if (!File.Exists(manifestPath))
        {
            return InstallVerification.NoManifest;
        }

        InstallManifestFile? manifest;
        try
        {
            manifest = InstallManifest.Parse(File.ReadAllBytes(manifestPath));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            manifest = null;
        }
        if (manifest is null)
        {
            return new InstallVerification(InstallVerificationStatus.Failed, new[] { InstallManifest.FileName + " unreadable" }, 1, 0);
        }

        if (expectedVersion is not null && !string.Equals(manifest.Version, expectedVersion, StringComparison.OrdinalIgnoreCase))
        {
            return new InstallVerification(InstallVerificationStatus.StaleManifest, new[] { $"manifest is for {manifest.Version}, running {expectedVersion}" }, 0, 0)
            {
                ManifestVersion = manifest.Version,
            };
        }

        var problems = new List<string>();
        var problemCount = 0;
        var checkedCount = 0;
        void Report(string text)
        {
            problemCount++;
            if (problems.Count < MaxReportedProblems)
            {
                problems.Add(text);
            }
        }

        var root = Path.GetFullPath(installDir);
        foreach (var entry in manifest.Files)
        {
            if (scope == Scope.Routine && !InRoutineScope(entry.Path))
            {
                continue;
            }
            checkedCount++;
            if (!IsSafeRelative(entry.Path))
            {
                Report($"{entry.Path} (unsafe path in manifest)");
                continue;
            }
            var full = Path.Combine(root, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                var info = new FileInfo(full);
                if (!info.Exists)
                {
                    Report($"{entry.Path} missing");
                }
                else if (info.Length != entry.Size)
                {
                    Report($"{entry.Path} size {info.Length}, expected {entry.Size}");
                }
                else if (hash && !string.Equals(InstallManifest.HashFile(full), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    Report($"{entry.Path} hash mismatch");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Report($"{entry.Path} unreadable ({ex.GetType().Name})");
            }
        }

        return new InstallVerification(
            problemCount == 0 ? InstallVerificationStatus.Ok : InstallVerificationStatus.Failed,
            problems,
            problemCount,
            checkedCount)
        {
            ManifestVersion = manifest.Version,
        };
    }

    private static bool IsSafeRelative(string path) =>
        path.Length > 0
        && !Path.IsPathRooted(path)
        && !path.Contains('\\')
        && !path.Split('/').Any(static s => s == ".." || s == ".");
}
