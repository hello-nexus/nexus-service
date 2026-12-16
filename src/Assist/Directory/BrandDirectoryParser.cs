using System;
using System.Collections.Generic;
using System.Text.Json;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Directory;

/// <summary>
/// Strict AOT-safe Utf8JsonReader parser for the offline-signed brand directory payload
/// (Spec Section 3.3 Rule 3 and Section 6.1).
/// </summary>
internal static class BrandDirectoryParser
{
    public static bool TryParse(
        ReadOnlySpan<byte> payloadUtf8,
        byte[] payloadSha256,
        string signingKid,
        out BrandDirectory? directory,
        out BrandDirectoryFailure failure,
        out string? error)
    {
        directory = null;

        if (!StrictJsonReader.ValidateStructure(payloadUtf8, out var jsonError))
        {
            failure = BrandDirectoryFailure.InvalidJson;
            error = jsonError;
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(payloadUtf8, StrictJsonReader.StrictOptions);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                failure = BrandDirectoryFailure.InvalidSchema;
                error = "Brand directory payload must be a JSON object.";
                return false;
            }

            ulong? version = null;
            long? issuedAt = null;
            long? expiresAt = null;
            bool? globalKillSwitch = null;
            List<RelayEndpoint>? relayAllowlist = null;
            List<PinnedKeyEntry>? apiKeys = null;
            List<string>? revokedApiKids = null;
            ConsoleBundlesManifest? consoleBundles = null;
            List<BrandEntry>? brands = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    failure = BrandDirectoryFailure.InvalidSchema;
                    error = "Expected property name in brand directory root.";
                    return false;
                }

                var prop = reader.GetString()!;
                if (!reader.Read())
                {
                    failure = BrandDirectoryFailure.InvalidJson;
                    error = $"Unexpected end of JSON reading '{prop}'.";
                    return false;
                }

                switch (prop)
                {
                    case "version":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var v) || v == 0)
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            error = "version must be a positive safe uint64.";
                            return false;
                        }
                        version = v;
                        break;

                    case "issued_at":
                        if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var iat) || iat <= 0)
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            error = "issued_at must be a positive safe int64.";
                            return false;
                        }
                        issuedAt = iat;
                        break;

                    case "expires_at":
                        if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var exp) || exp <= 0)
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            error = "expires_at must be a positive safe int64.";
                            return false;
                        }
                        expiresAt = exp;
                        break;

                    case "global_kill_switch":
                        if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False))
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            error = "global_kill_switch must be a boolean.";
                            return false;
                        }
                        globalKillSwitch = reader.GetBoolean();
                        break;

                    case "relay_allowlist":
                        if (!TryReadRelayAllowlist(ref reader, out relayAllowlist, out error))
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            return false;
                        }
                        break;

                    case "api_keys":
                        if (!TryReadApiKeys(ref reader, out apiKeys, out error))
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            return false;
                        }
                        break;

                    case "revoked_api_kids":
                        if (!TryReadStringArray(ref reader, "revoked_api_kids", allowEmptyItems: false, out revokedApiKids, out error))
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            return false;
                        }
                        for (var i = 0; i < revokedApiKids.Count; i++)
                        {
                            if (!PinnedKeyEntry.IsValidDirectoryKid(revokedApiKids[i]))
                            {
                                failure = BrandDirectoryFailure.InvalidSchema;
                                error = $"Invalid revoked_api_kids entry '{revokedApiKids[i]}'.";
                                return false;
                            }
                        }
                        break;

                    case "console_bundles":
                        if (!TryReadConsoleBundles(ref reader, out consoleBundles, out error))
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            return false;
                        }
                        break;

                    case "brands":
                        if (!TryReadBrands(ref reader, out brands, out error))
                        {
                            failure = BrandDirectoryFailure.InvalidSchema;
                            return false;
                        }
                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }

            if (version is null || issuedAt is null || expiresAt is null || globalKillSwitch is null ||
                relayAllowlist is null || apiKeys is null || revokedApiKids is null ||
                consoleBundles is null || brands is null)
            {
                failure = BrandDirectoryFailure.InvalidSchema;
                error = "Brand directory payload is missing one or more required fields.";
                return false;
            }

            long lifetime;
            try
            {
                lifetime = checked(expiresAt.Value - issuedAt.Value);
            }
            catch (OverflowException)
            {
                failure = BrandDirectoryFailure.InvalidValidityWindow;
                error = "Directory validity window overflowed.";
                return false;
            }

            if (lifetime <= 0 || lifetime > BrandDirectory.MaxLifetimeSeconds)
            {
                failure = BrandDirectoryFailure.InvalidValidityWindow;
                error = $"Directory lifetime ({lifetime} s) must satisfy 0 < expires_at - issued_at <= {BrandDirectory.MaxLifetimeSeconds}.";
                return false;
            }

            directory = new BrandDirectory(
                version.Value,
                issuedAt.Value,
                expiresAt.Value,
                globalKillSwitch.Value,
                relayAllowlist,
                apiKeys,
                revokedApiKids,
                consoleBundles,
                brands,
                payloadSha256,
                signingKid);

            failure = BrandDirectoryFailure.None;
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            failure = BrandDirectoryFailure.InvalidJson;
            error = $"Failed to parse brand directory JSON: {ex.Message}";
            return false;
        }
    }

    private static bool TryReadRelayAllowlist(ref Utf8JsonReader reader, out List<RelayEndpoint> endpoints, out string? error)
    {
        endpoints = new List<RelayEndpoint>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "relay_allowlist must be an array.";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (endpoints.Count == 0)
                {
                    error = "relay_allowlist must be non-empty.";
                    return false;
                }
                error = null;
                return true;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                error = "relay_allowlist entries must be strings.";
                return false;
            }

            var rawUrl = reader.GetString();
            if (!RelayEndpoint.TryParseStrictWss(rawUrl, out var endpoint))
            {
                error = $"Invalid relay_allowlist endpoint '{rawUrl}'.";
                return false;
            }

            endpoints.Add(endpoint);
        }

        error = "Unexpected end of relay_allowlist array.";
        return false;
    }

    private static bool TryReadApiKeys(ref Utf8JsonReader reader, out List<PinnedKeyEntry> keys, out string? error)
    {
        keys = new List<PinnedKeyEntry>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "api_keys must be an array.";
            return false;
        }

        var seenKids = new HashSet<string>(StringComparer.Ordinal);

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (keys.Count == 0)
                {
                    error = "api_keys must be non-empty.";
                    return false;
                }
                error = null;
                return true;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = "api_keys entries must be objects.";
                return false;
            }

            string? kid = null;
            string? spkiBase64 = null;
            long? notBefore = null;
            long? notAfter = null;
            List<string>? purposes = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                var prop = reader.GetString()!;
                if (!reader.Read())
                {
                    error = "Unexpected end of api_keys entry.";
                    return false;
                }

                switch (prop)
                {
                    case "kid":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "api_keys[].kid must be a string.";
                            return false;
                        }
                        kid = reader.GetString();
                        break;

                    case "spki_der":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "api_keys[].spki_der must be a base64 string.";
                            return false;
                        }
                        spkiBase64 = reader.GetString();
                        break;

                    case "not_before":
                        if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var nb))
                        {
                            error = "api_keys[].not_before must be a safe int64.";
                            return false;
                        }
                        notBefore = nb;
                        break;

                    case "not_after":
                        if (!StrictJsonReader.TryReadSafeInt64(ref reader, out var na))
                        {
                            error = "api_keys[].not_after must be a safe int64.";
                            return false;
                        }
                        notAfter = na;
                        break;

                    case "purposes":
                        if (!TryReadStringArray(ref reader, "api_keys[].purposes", allowEmptyItems: false, out purposes, out error))
                            return false;
                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }

            if (!PinnedKeyEntry.IsValidDirectoryKid(kid) ||
                !PinnedKeyEntry.TryDecodeSpkiBase64Url(spkiBase64, out var spkiDer) ||
                notBefore is null || notAfter is null || notAfter.Value <= notBefore.Value ||
                purposes is null || purposes.Count == 0)
            {
                error = "Invalid api_keys entry.";
                return false;
            }

            for (var i = 0; i < purposes.Count; i++)
            {
                if (!AssistKeyPurposes.IsValidApiKeyPurpose(purposes[i]))
                {
                    error = $"Unsupported api_keys purpose '{purposes[i]}'.";
                    return false;
                }
            }

            if (!seenKids.Add(kid!))
            {
                error = $"Duplicate kid '{kid}' in api_keys.";
                return false;
            }

            keys.Add(new PinnedKeyEntry(kid!, spkiDer, notBefore.Value, notAfter.Value, purposes));
        }

        error = "Unexpected end of api_keys array.";
        return false;
    }

    private static bool TryReadConsoleBundles(ref Utf8JsonReader reader, out ConsoleBundlesManifest? manifest, out string? error)
    {
        manifest = null;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "console_bundles must be an object.";
            return false;
        }

        ulong? minSecVersion = null;
        List<AllowedConsoleBundle>? allowedBundles = null;
        List<string>? revokedCommits = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = "Unexpected end of console_bundles object.";
                return false;
            }

            switch (prop)
            {
                case "min_security_version":
                    if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var msv))
                    {
                        error = "console_bundles.min_security_version must be a safe uint64.";
                        return false;
                    }
                    minSecVersion = msv;
                    break;

                case "allowed_bundles":
                    if (!TryReadAllowedBundles(ref reader, out allowedBundles, out error))
                        return false;
                    break;

                case "revoked_web_commits":
                    if (!TryReadStringArray(ref reader, "console_bundles.revoked_web_commits", allowEmptyItems: false, out revokedCommits, out error))
                        return false;
                    for (var i = 0; i < revokedCommits.Count; i++)
                    {
                        if (!StrictJsonReader.IsLowercaseHex(revokedCommits[i], 40))
                        {
                            error = $"Invalid revoked web_commit '{revokedCommits[i]}'.";
                            return false;
                        }
                    }
                    break;

                default:
                    reader.Skip();
                    break;
            }
        }

        if (minSecVersion is null || allowedBundles is null || revokedCommits is null)
        {
            error = "console_bundles is missing required fields.";
            return false;
        }

        manifest = new ConsoleBundlesManifest(minSecVersion.Value, allowedBundles, revokedCommits);
        error = null;
        return true;
    }

    private static bool TryReadAllowedBundles(ref Utf8JsonReader reader, out List<AllowedConsoleBundle> bundles, out string? error)
    {
        bundles = new List<AllowedConsoleBundle>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "console_bundles.allowed_bundles must be an array.";
            return false;
        }

        var seenCommits = new HashSet<string>(StringComparer.Ordinal);

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                error = null;
                return true;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = "allowed_bundles entries must be objects.";
                return false;
            }

            string? webCommit = null;
            ulong? securityVersion = null;
            string? integrityDigest = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                var prop = reader.GetString()!;
                if (!reader.Read())
                {
                    error = "Unexpected end of allowed_bundles entry.";
                    return false;
                }

                switch (prop)
                {
                    case "web_commit":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "allowed_bundles[].web_commit must be a string.";
                            return false;
                        }
                        webCommit = reader.GetString();
                        break;

                    case "security_version":
                        if (!StrictJsonReader.TryReadSafeUInt64(ref reader, out var sv))
                        {
                            error = "allowed_bundles[].security_version must be a safe uint64.";
                            return false;
                        }
                        securityVersion = sv;
                        break;

                    case "bundle_integrity_digest":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "allowed_bundles[].bundle_integrity_digest must be a string.";
                            return false;
                        }
                        integrityDigest = reader.GetString();
                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }

            if (!StrictJsonReader.IsLowercaseHex(webCommit, 40) ||
                securityVersion is null ||
                string.IsNullOrWhiteSpace(integrityDigest))
            {
                error = "Invalid allowed_bundles entry.";
                return false;
            }

            if (!seenCommits.Add(webCommit!))
            {
                error = $"Duplicate web_commit '{webCommit}' in allowed_bundles.";
                return false;
            }

            bundles.Add(new AllowedConsoleBundle(webCommit!, securityVersion.Value, integrityDigest!));
        }

        error = "Unexpected end of allowed_bundles array.";
        return false;
    }

    private static bool TryReadBrands(ref Utf8JsonReader reader, out List<BrandEntry> brands, out string? error)
    {
        brands = new List<BrandEntry>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = "brands must be an array.";
            return false;
        }

        var seenBrandIds = new HashSet<string>(StringComparer.Ordinal);
        var seenAppIds = new HashSet<string>(StringComparer.Ordinal);

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (brands.Count == 0)
                {
                    error = "brands must be non-empty.";
                    return false;
                }
                error = null;
                return true;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                error = "brands entries must be objects.";
                return false;
            }

            string? brandId = null;
            string? brandName = null;
            BrandStatus? status = null;
            List<string>? entryPointAppIds = null;
            BrandPcProofPolicy? pcProof = null;
            BrandSessionPolicy? sessionPolicy = null;

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;

                var prop = reader.GetString()!;
                if (!reader.Read())
                {
                    error = "Unexpected end of brand entry.";
                    return false;
                }

                switch (prop)
                {
                    case "brand_id":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "brands[].brand_id must be a string.";
                            return false;
                        }
                        brandId = reader.GetString();
                        break;

                    case "brand_name":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "brands[].brand_name must be a string.";
                            return false;
                        }
                        brandName = reader.GetString();
                        break;

                    case "status":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            error = "brands[].status must be a string.";
                            return false;
                        }
                        var statusRaw = reader.GetString();
                        if (string.Equals(statusRaw, "active", StringComparison.Ordinal))
                        {
                            status = BrandStatus.Active;
                        }
                        else if (string.Equals(statusRaw, "suspended", StringComparison.Ordinal))
                        {
                            status = BrandStatus.Suspended;
                        }
                        else
                        {
                            error = $"Unsupported brand status '{statusRaw}'.";
                            return false;
                        }
                        break;

                    case "entry_point_app_ids":
                        if (!TryReadStringArray(ref reader, "brands[].entry_point_app_ids", allowEmptyItems: false, out entryPointAppIds, out error))
                            return false;
                        break;

                    case "pc_proof":
                        if (!TryReadPcProof(ref reader, out pcProof, out error))
                            return false;
                        break;

                    case "session_policy":
                        if (!TryReadSessionPolicy(ref reader, out sessionPolicy, out error))
                            return false;
                        break;

                    default:
                        reader.Skip();
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(brandId) ||
                string.IsNullOrWhiteSpace(brandName) ||
                brandName.Length > 64 ||
                status is null ||
                entryPointAppIds is null ||
                pcProof is null ||
                sessionPolicy is null)
            {
                error = "Brand entry is missing required fields or exceeds length limits.";
                return false;
            }

            if (!seenBrandIds.Add(brandId))
            {
                error = $"Duplicate brand_id '{brandId}'.";
                return false;
            }

            for (var i = 0; i < entryPointAppIds.Count; i++)
            {
                if (!seenAppIds.Add(entryPointAppIds[i]))
                {
                    error = $"Entry point app id '{entryPointAppIds[i]}' is assigned to multiple brands.";
                    return false;
                }
            }

            brands.Add(new BrandEntry(brandId, brandName, status.Value, entryPointAppIds, pcProof, sessionPolicy));
        }

        error = "Unexpected end of brands array.";
        return false;
    }

    private static bool TryReadPcProof(ref Utf8JsonReader reader, out BrandPcProofPolicy? policy, out string? error)
    {
        policy = null;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "brands[].pc_proof must be an object.";
            return false;
        }

        int? minLevel = null;
        List<string>? manufacturers = null;
        List<string>? attestationPubkeys = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = "Unexpected end of pc_proof object.";
                return false;
            }

            switch (prop)
            {
                case "min_level":
                    if (!StrictJsonReader.TryReadSafeInt32(ref reader, out var ml) || ml < 1 || ml > 4)
                    {
                        error = "pc_proof.min_level must be an integer between 1 and 4.";
                        return false;
                    }
                    minLevel = ml;
                    break;

                case "smbios_manufacturers":
                    if (!TryReadStringArray(ref reader, "pc_proof.smbios_manufacturers", allowEmptyItems: false, out manufacturers, out error))
                        return false;
                    break;

                case "attestation_pubkeys":
                    if (!TryReadStringArray(ref reader, "pc_proof.attestation_pubkeys", allowEmptyItems: false, out attestationPubkeys, out error))
                        return false;
                    for (var i = 0; i < attestationPubkeys.Count; i++)
                    {
                        if (attestationPubkeys[i].Length > 256)
                        {
                            error = "pc_proof.attestation_pubkeys entries must be <= 256 characters.";
                            return false;
                        }
                    }
                    break;

                default:
                    reader.Skip();
                    break;
            }
        }

        if (minLevel is null || manufacturers is null || attestationPubkeys is null)
        {
            error = "pc_proof is missing required fields.";
            return false;
        }

        policy = new BrandPcProofPolicy(minLevel.Value, manufacturers, attestationPubkeys);
        error = null;
        return true;
    }

    private static bool TryReadSessionPolicy(ref Utf8JsonReader reader, out BrandSessionPolicy? policy, out string? error)
    {
        policy = null;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            error = "brands[].session_policy must be an object.";
            return false;
        }

        int? defaultMin = null;
        int? maxMin = null;
        List<string>? allowedChangeGroups = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                break;

            var prop = reader.GetString()!;
            if (!reader.Read())
            {
                error = "Unexpected end of session_policy object.";
                return false;
            }

            switch (prop)
            {
                case "default_duration_min":
                    if (!StrictJsonReader.TryReadSafeInt32(ref reader, out var dm))
                    {
                        error = "session_policy.default_duration_min must be a safe int32.";
                        return false;
                    }
                    defaultMin = dm;
                    break;

                case "max_duration_min":
                    if (!StrictJsonReader.TryReadSafeInt32(ref reader, out var mm))
                    {
                        error = "session_policy.max_duration_min must be a safe int32.";
                        return false;
                    }
                    maxMin = mm;
                    break;

                case "allowed_change_groups":
                    if (!TryReadStringArray(ref reader, "session_policy.allowed_change_groups", allowEmptyItems: false, out allowedChangeGroups, out error))
                        return false;
                    break;

                default:
                    reader.Skip();
                    break;
            }
        }

        if (defaultMin is null || maxMin is null || allowedChangeGroups is null)
        {
            error = "session_policy is missing required fields.";
            return false;
        }

        // Spec Section 6.1: 1 <= default_duration_min <= max_duration_min <= 120 (fail closed).
        if (defaultMin.Value < BrandDirectory.MinBrandDurationMinutes ||
            defaultMin.Value > maxMin.Value ||
            maxMin.Value > BrandDirectory.MaxBrandDurationMinutes)
        {
            error = $"session_policy durations ({defaultMin.Value}, {maxMin.Value}) violate 1 <= default_duration_min <= max_duration_min <= 120.";
            return false;
        }

        policy = new BrandSessionPolicy(defaultMin.Value, maxMin.Value, allowedChangeGroups);
        error = null;
        return true;
    }

    private static bool TryReadStringArray(
        ref Utf8JsonReader reader,
        string fieldName,
        bool allowEmptyItems,
        out List<string> items,
        out string? error)
    {
        items = new List<string>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            error = $"{fieldName} must be an array.";
            return false;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                error = null;
                return true;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                error = $"{fieldName} elements must be strings.";
                return false;
            }

            var value = reader.GetString()!;
            if (!allowEmptyItems && string.IsNullOrWhiteSpace(value))
            {
                error = $"{fieldName} must not contain empty strings.";
                return false;
            }

            items.Add(value);
        }

        error = $"Unexpected end of {fieldName} array.";
        return false;
    }
}
