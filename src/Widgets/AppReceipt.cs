using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Store;

namespace Nexus.Service.Widgets;

/// <summary>Provenance file stored inside an app folder by the service; absent or invalid means no provenance.</summary>
public sealed class AppReceipt
{
    public int V { get; set; } = 1;
    public string Kind { get; set; } = AppReceiptKinds.Store;
    public string AppId { get; set; } = "";
    public string Version { get; set; } = "";

    /// <summary>Hash of the app's manifest.json at write time; an edited manifest voids the receipt.</summary>
    public string ManifestSha256 { get; set; } = "";

    /// <summary>The store's signed release record (store kind only): artifact hash and signature over id, version and hash.</summary>
    public string? Sha256 { get; set; }
    public string? Signature { get; set; }

    /// <summary>"install" when the service downloaded and verified the artifact, "catalog" when the migration matched an existing folder to the catalog record.</summary>
    public string Basis { get; set; } = "install";

    public DateTimeOffset IssuedAt { get; set; }
}

public static class AppReceiptKinds
{
    public const string Store = "store";
    public const string BundledCopy = "bundledCopy";
}

public static class AppReceipts
{
    public const string FileName = ".nexus-receipt.json";

    public static string ManifestHash(string dir)
    {
        var path = Path.Combine(dir, "manifest.json");
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    }

    public static void Write(string dir, AppReceipt receipt)
    {
        var json = JsonSerializer.Serialize(receipt, PersistenceJsonContext.Default.AppReceipt);
        AtomicJsonFile.Write(Path.Combine(dir, FileName), json);
    }

    public static AppReceipt? Read(string dir)
    {
        try
        {
            var path = Path.Combine(dir, FileName);
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize(File.ReadAllText(path), PersistenceJsonContext.Default.AppReceipt);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The receipt's kind when it proves this folder's provenance, else null. Store receipts re-verify the signature against the pinned key.</summary>
    public static string? Verify(string dir, AppManifest manifest, string publicKeySpki)
    {
        var receipt = Read(dir);
        if (receipt is null || receipt.V != 1) return null;
        if (!string.Equals(receipt.AppId, manifest.Id, StringComparison.Ordinal)
            || !string.Equals(receipt.Version, manifest.Version, StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            if (!string.Equals(receipt.ManifestSha256, ManifestHash(dir), StringComparison.OrdinalIgnoreCase)) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return receipt.Kind switch
        {
            AppReceiptKinds.Store when !string.IsNullOrWhiteSpace(receipt.Sha256)
                && StoreSignature.Verify(receipt.AppId, receipt.Version, receipt.Sha256!, receipt.Signature, publicKeySpki)
                => AppReceiptKinds.Store,
            AppReceiptKinds.BundledCopy => AppReceiptKinds.BundledCopy,
            _ => null,
        };
    }
}
