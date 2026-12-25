using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Store;

/// <summary>
/// Persisted Marketplace install provenance for an app installed through <see cref="StoreInstaller"/>.
/// Records the verified StoreSignature inputs and the SHA-256 of the extracted manifest.json
/// so <see cref="Nexus.Service.Assist.Enrollment.MarketplaceAppEligibilityChecker"/> can distinguish
/// genuine Marketplace installs from side-loaded, Developer-mode, or tampered copies.
/// </summary>
public sealed class StoreInstallProvenance
{
    [JsonPropertyName("appId")]
    public string AppId { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("archiveSha256")]
    public string ArchiveSha256 { get; set; } = "";

    [JsonPropertyName("signature")]
    public string Signature { get; set; } = "";

    [JsonPropertyName("manifestSha256")]
    public string ManifestSha256 { get; set; } = "";

    [JsonPropertyName("isDeveloperMode")]
    public bool IsDeveloperMode { get; set; }

    [JsonPropertyName("declaredSupportAssist")]
    public bool DeclaredSupportAssist { get; set; }

    /// <summary>OS user ids (SID or uid) that approved <c>support.assist</c>; an approval counts only for the user who gave it.</summary>
    [JsonPropertyName("supportAssistApprovedBy")]
    public List<string> SupportAssistApprovedBy { get; set; } = new();

    public bool IsSupportAssistApprovedBy(string userId)
        => SupportAssistApprovedBy.Contains(userId, StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("installedAtUtc")]
    public string InstalledAtUtc { get; set; } = "";
}

public sealed class StoreProvenanceDocument
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("apps")]
    public Dictionary<string, StoreInstallProvenance> Apps { get; set; } = new(StringComparer.Ordinal);
}

[JsonSerializable(typeof(StoreProvenanceDocument))]
[JsonSerializable(typeof(StoreInstallProvenance))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class StoreProvenanceJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Atomic persistent store for Marketplace install provenance and per-app capability approvals
/// (specifically <c>support.assist</c> approve-on-update state). Stored in the protected data root.
/// </summary>
public sealed class StoreProvenanceStore
{
    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly Action<string> _log;
    private Dictionary<string, StoreInstallProvenance> _records = new(StringComparer.Ordinal);

    /// <summary>Raised with the app id, the reason, and the user who withdrew approval (null: it ended for every user).</summary>
    public event Action<string, string, string?>? CapabilityRevokedOrRemoved;

    internal int CapabilityRevokedOrRemovedSubscriberCountForTest
        => CapabilityRevokedOrRemoved?.GetInvocationList().Length ?? 0;

    public StoreProvenanceStore(string? protectedDataRoot = null, Action<string>? log = null)
    {
        _log = log ?? (msg => ServiceLog.Warn(msg));
        var root = string.IsNullOrWhiteSpace(protectedDataRoot)
            ? NexusDataPaths.NexusRoot()
            : Path.GetFullPath(protectedDataRoot);
        _filePath = Path.Combine(root, "assist", "store-provenance.json");
        Load();
    }

    public bool TryGet(string appId, out StoreInstallProvenance? record)
    {
        if (string.IsNullOrWhiteSpace(appId))
        {
            record = null;
            return false;
        }

        lock (_gate)
        {
            if (_records.TryGetValue(appId, out var existing))
            {
                record = Clone(existing);
                return true;
            }
            record = null;
            return false;
        }
    }

    /// <summary>
    /// Records a verified Marketplace install/update.
    /// Approve-on-update rule: an update keeps the approvals of the previous Marketplace version;
    /// a version that newly declares <c>support.assist</c> starts with none.
    /// </summary>
    public void RecordMarketplaceInstall(
        string appId,
        string version,
        string archiveSha256,
        string signature,
        string manifestSha256,
        bool declaredSupportAssist,
        bool isDeveloperMode = false)
    {
        bool revoked = false;
        Exception? saveError = null;
        lock (_gate)
        {
            var hadPrevious = _records.TryGetValue(appId, out var prev);
            var hadPreviousApproval = hadPrevious
                && prev is not null
                && !prev.IsDeveloperMode
                && prev.DeclaredSupportAssist
                && prev.SupportAssistApprovedBy.Count > 0;

            // Persist provenance records only for apps that declare support.assist.
            // Non-assist apps perform zero disk I/O; if an update drops support.assist,
            // remove any existing record and notify if previously approved.
            if (!declaredSupportAssist)
            {
                if (hadPrevious)
                {
                    revoked = hadPreviousApproval;
                    _records.Remove(appId);
                    try
                    {
                        SaveLocked();
                    }
                    catch (Exception ex)
                    {
                        // Keep in-memory removal (fail-closed) and still fire revocation event below.
                        saveError = ex;
                    }
                }
            }
            else
            {
                var keepApprovals = hadPreviousApproval && !isDeveloperMode;
                if (hadPreviousApproval && !keepApprovals)
                    revoked = true;
                var record = new StoreInstallProvenance
                {
                    AppId = appId,
                    Version = version,
                    ArchiveSha256 = archiveSha256.ToLowerInvariant(),
                    Signature = signature,
                    ManifestSha256 = manifestSha256.ToLowerInvariant(),
                    IsDeveloperMode = isDeveloperMode,
                    DeclaredSupportAssist = true,
                    SupportAssistApprovedBy = keepApprovals ? [.. prev!.SupportAssistApprovedBy] : [],
                    InstalledAtUtc = DateTimeOffset.UtcNow.ToString("O"),
                };
                _records[appId] = record;
                try
                {
                    SaveLocked();
                }
                catch (Exception ex)
                {
                    // Fail closed for assist if provenance cannot be persisted, and still fire
                    // revocation if the app was previously approved.
                    _records.Remove(appId);
                    if (hadPreviousApproval)
                        revoked = true;
                    saveError = ex;
                }
            }
        }

        if (revoked)
            CapabilityRevokedOrRemoved?.Invoke(appId, "capability_revoked", null);
        if (saveError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(saveError).Throw();
    }

    /// <summary>Records or withdraws the approval of one OS user; other users keep theirs.</summary>
    public bool SetSupportAssistApproved(string appId, string userId, bool approved)
    {
        bool notifyRevoked = false;
        Exception? saveError = null;
        lock (_gate)
        {
            if (!_records.TryGetValue(appId, out var existing))
                return false;

            if (approved && (existing.IsDeveloperMode || !existing.DeclaredSupportAssist))
                return false;

            var wasApproved = existing.IsSupportAssistApprovedBy(userId);
            if (approved && !wasApproved)
                existing.SupportAssistApprovedBy.Add(userId);
            else if (!approved)
                existing.SupportAssistApprovedBy.RemoveAll(u => string.Equals(u, userId, StringComparison.OrdinalIgnoreCase));
            notifyRevoked = wasApproved && !approved;
            try
            {
                SaveLocked();
            }
            catch (Exception ex)
            {
                if (approved)
                {
                    // Fail closed: do not leave an unpersisted approval in memory.
                    if (!wasApproved)
                        existing.SupportAssistApprovedBy.Remove(userId);
                    throw;
                }
                // Keep in-memory revocation (fail closed) and still fire event below before rethrowing.
                saveError = ex;
            }
        }

        if (notifyRevoked)
            CapabilityRevokedOrRemoved?.Invoke(appId, "capability_revoked", userId);
        if (saveError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(saveError).Throw();
        return true;
    }

    public void Remove(string appId, string reason = "app_removed")
    {
        bool notify = false;
        Exception? saveError = null;
        lock (_gate)
        {
            if (_records.TryGetValue(appId, out var existing))
            {
                notify = existing.SupportAssistApprovedBy.Count > 0;
                _records.Remove(appId);
                try
                {
                    SaveLocked();
                }
                catch (Exception ex)
                {
                    // Keep in-memory removal (fail-closed) and still fire revocation event below.
                    saveError = ex;
                }
            }
        }

        if (notify)
            CapabilityRevokedOrRemoved?.Invoke(appId, reason, null);
        if (saveError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(saveError).Throw();
    }

    public static string ComputeFileSha256Hex(string filePath)
    {
        var bytes = File.ReadAllBytes(filePath);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private void Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_filePath))
                return;

            try
            {
                var json = File.ReadAllText(_filePath);
                var doc = JsonSerializer.Deserialize(json, StoreProvenanceJsonContext.Default.StoreProvenanceDocument);
                if (doc?.Apps is not null)
                {
                    _records = new Dictionary<string, StoreInstallProvenance>(doc.Apps, StringComparer.Ordinal);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Fail closed: corrupt provenance means no app has Marketplace provenance.
                _log($"[assist] failed to load store provenance store (fail closed): {ex.GetType().Name}: {ex.Message}");
                _records = new Dictionary<string, StoreInstallProvenance>(StringComparer.Ordinal);
            }
        }
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var doc = new StoreProvenanceDocument { Version = 1, Apps = _records };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, StoreProvenanceJsonContext.Default.StoreProvenanceDocument);
        var tmp = _filePath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, _filePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    private static StoreInstallProvenance Clone(StoreInstallProvenance src) => new()
    {
        AppId = src.AppId,
        Version = src.Version,
        ArchiveSha256 = src.ArchiveSha256,
        Signature = src.Signature,
        ManifestSha256 = src.ManifestSha256,
        IsDeveloperMode = src.IsDeveloperMode,
        DeclaredSupportAssist = src.DeclaredSupportAssist,
        SupportAssistApprovedBy = [.. src.SupportAssistApprovedBy],
        InstalledAtUtc = src.InstalledAtUtc,
    };
}
