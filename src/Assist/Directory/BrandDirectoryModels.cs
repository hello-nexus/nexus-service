using System;
using System.Collections.Generic;
using System.Net;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Directory;

public enum BrandStatus
{
    Active,
    Suspended,
}

public enum BrandDirectoryFailure
{
    None = 0,
    MissingDirectory,
    InvalidEnvelope,
    InvalidJson,
    InvalidSchema,
    VersionBelowFloor,
    VersionRollback,
    SameVersionDigestConflict,
    InvalidValidityWindow,
    NotYetValid,
    Expired,
    GlobalKillSwitchActive,
    BrandNotFound,
    BrandSuspended,
    PersistenceFailed,
}

public readonly record struct RelayEndpoint(string Host, int Port, string Path)
{
    public static bool TryParseStrictWss(string? rawUrl, out RelayEndpoint endpoint)
    {
        endpoint = default;
        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > 512)
            return false;

        // Reject any ASCII control chars, whitespace, non-ASCII, backslashes, or percent-encoding.
        for (var i = 0; i < rawUrl.Length; i++)
        {
            var ch = rawUrl[i];
            if (ch < 0x21 || ch >= 0x7F || ch == '\\' || ch == '%')
                return false;
        }

        if (rawUrl.Contains('@', StringComparison.Ordinal) ||
            rawUrl.Contains('?', StringComparison.Ordinal) ||
            rawUrl.Contains('#', StringComparison.Ordinal))
        {
            return false;
        }

        // Require exact lowercase wss:// scheme and check raw path portion before Uri.TryCreate normalizes dot-segments.
        if (!rawUrl.StartsWith("wss://", StringComparison.Ordinal))
            return false;
        var pathStart = rawUrl.IndexOf('/', "wss://".Length);
        if (pathStart < 0)
            return false;
        var rawPath = rawUrl.Substring(pathStart);
        var rawSegments = rawPath.Split('/');
        for (var i = 0; i < rawSegments.Length; i++)
        {
            if (rawSegments[i] is "." or "..")
                return false;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, "wss", StringComparison.Ordinal))
            return false;

        // Reject userinfo (user:pass@), query strings, and fragments.
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var normalizedHost = host.TrimEnd('.');
        if (string.IsNullOrEmpty(normalizedHost))
            return false;

        // Reject IP literals (IPv4/IPv6) and localhost (including trailing root dot).
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            return false;
        }
        if (IPAddress.TryParse(normalizedHost, out _))
        {
            return false;
        }
        if (string.Equals(normalizedHost, "localhost", StringComparison.OrdinalIgnoreCase) ||
            normalizedHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var port = uri.IsDefaultPort ? 443 : uri.Port;
        if (port <= 0 || port > 65535)
        {
            return false;
        }

        var path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path) ||
            !path.StartsWith('/') ||
            string.Equals(path, "/", StringComparison.Ordinal) ||
            !string.Equals(path, rawPath, StringComparison.Ordinal))
        {
            return false;
        }

        endpoint = new RelayEndpoint(normalizedHost.ToLowerInvariant(), port, path);
        return true;
    }

    public bool Matches(RelayEndpoint other) =>
        Port == other.Port &&
        string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path, other.Path, StringComparison.Ordinal);
}

public sealed record AllowedConsoleBundle(
    string WebCommit,
    ulong SecurityVersion,
    string BundleIntegrityDigest);

public sealed record ConsoleBundlesManifest(
    ulong MinSecurityVersion,
    IReadOnlyList<AllowedConsoleBundle> AllowedBundles,
    IReadOnlyList<string> RevokedWebCommits);

public sealed record BrandPcProofPolicy(
    int MinLevel,
    IReadOnlyList<string> SmbiosManufacturers,
    IReadOnlyList<string> AttestationPubkeys);

public sealed record BrandSessionPolicy(
    int DefaultDurationMin,
    int MaxDurationMin,
    IReadOnlyList<string> AllowedChangeGroups)
{
    public int DefaultDurationSeconds => checked(DefaultDurationMin * 60);
    public int MaxDurationSeconds => checked(MaxDurationMin * 60);
}

public sealed record BrandEntry(
    string BrandId,
    string BrandName,
    BrandStatus Status,
    IReadOnlyList<string> EntryPointAppIds,
    BrandPcProofPolicy PcProof,
    BrandSessionPolicy SessionPolicy)
{
    public string SanitizedDisplayName => StrictJsonReader.SanitizeDisplayText(BrandName, 64);

    public bool HasEntryPointApp(string appId)
    {
        if (string.IsNullOrEmpty(appId))
            return false;

        for (var i = 0; i < EntryPointAppIds.Count; i++)
        {
            if (string.Equals(EntryPointAppIds[i], appId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}

public sealed class BrandDirectory
{
    public const long MaxLifetimeSeconds = 2_592_000; // 30 days
    public const long IssuedAtFutureSkewSeconds = 30;
    public const int MinBrandDurationMinutes = 1;
    public const int MaxBrandDurationMinutes = 120;

    public ulong Version { get; }
    public long IssuedAtUnixSeconds { get; }
    public long ExpiresAtUnixSeconds { get; }
    public bool GlobalKillSwitch { get; }
    public IReadOnlyList<RelayEndpoint> RelayAllowlist { get; }
    public IReadOnlyList<PinnedKeyEntry> ApiKeys { get; }
    public IReadOnlyList<string> RevokedApiKids { get; }
    public ConsoleBundlesManifest ConsoleBundles { get; }
    public IReadOnlyList<BrandEntry> Brands { get; }
    public byte[] PayloadSha256 { get; }
    public string SigningKid { get; }

    public BrandDirectory(
        ulong version,
        long issuedAtUnixSeconds,
        long expiresAtUnixSeconds,
        bool globalKillSwitch,
        IReadOnlyList<RelayEndpoint> relayAllowlist,
        IReadOnlyList<PinnedKeyEntry> apiKeys,
        IReadOnlyList<string> revokedApiKids,
        ConsoleBundlesManifest consoleBundles,
        IReadOnlyList<BrandEntry> brands,
        byte[] payloadSha256,
        string signingKid)
    {
        Version = version;
        IssuedAtUnixSeconds = issuedAtUnixSeconds;
        ExpiresAtUnixSeconds = expiresAtUnixSeconds;
        GlobalKillSwitch = globalKillSwitch;
        RelayAllowlist = relayAllowlist;
        ApiKeys = apiKeys;
        RevokedApiKids = revokedApiKids;
        ConsoleBundles = consoleBundles;
        Brands = brands;
        PayloadSha256 = payloadSha256;
        SigningKid = signingKid;
    }

    public bool IsAllowedRelayUrl(string? rawUrl)
    {
        if (!RelayEndpoint.TryParseStrictWss(rawUrl, out var candidate))
            return false;

        for (var i = 0; i < RelayAllowlist.Count; i++)
        {
            if (RelayAllowlist[i].Matches(candidate))
                return true;
        }

        return false;
    }

    public BrandEntry? FindBrandById(string brandId)
    {
        if (string.IsNullOrEmpty(brandId))
            return null;

        for (var i = 0; i < Brands.Count; i++)
        {
            if (string.Equals(Brands[i].BrandId, brandId, StringComparison.Ordinal))
                return Brands[i];
        }

        return null;
    }

    public BrandEntry? FindBrandByEntryPointAppId(string appId)
    {
        if (string.IsNullOrEmpty(appId))
            return null;

        for (var i = 0; i < Brands.Count; i++)
        {
            if (Brands[i].HasEntryPointApp(appId))
                return Brands[i];
        }

        return null;
    }
}

public readonly record struct BrandDirectoryUpdateResult(
    bool IsValid,
    BrandDirectoryFailure Failure,
    string? Error,
    BrandDirectory? Directory)
{
    public static BrandDirectoryUpdateResult Ok(BrandDirectory directory) =>
        new(true, BrandDirectoryFailure.None, null, directory);

    public static BrandDirectoryUpdateResult Fail(BrandDirectoryFailure failure, string error) =>
        new(false, failure, error, null);
}
