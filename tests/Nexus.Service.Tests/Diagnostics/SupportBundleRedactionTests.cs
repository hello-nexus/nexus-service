using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Nexus.Service.Diagnostics;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Xunit;

namespace Nexus.Service.Tests.Diagnostics;

/// <summary>
/// L8: Verifies that every <see cref="SupportBundleSecretAttribute"/>-marked
/// property in the <see cref="NexusSettings"/> object graph is blanked, zeroed,
/// nulled, or aliased by <see cref="SupportBundleBuilder.Redact(NexusSettings)"/>,
/// that non-secret diagnostic settings remain intact for support, and that no
/// secret-named property can be added to <see cref="NexusSettings"/> without
/// either carrying <see cref="SupportBundleSecretAttribute"/> or being explicitly
/// audited as non-secret.
/// </summary>
public sealed class SupportBundleRedactionTests
{
    private static readonly string[] SecretNameKeywords =
    {
        "Token",
        "Secret",
        "Password",
        "ApiKey",
        "RelayKey",
        "Credential",
        "PrivateKey",
        "Passphrase",
        "Cookie",
        "RefreshToken",
        "PushTarget",
        "SteamId",
        "InstallId",
        "StableKey",
        "AccountId",
        "Email",
        "UserId",
        "Hash",
    };

    /// <summary>
    /// Explicitly audited properties whose names contain a secret-like keyword
    /// (such as "Hash" or "Email") but hold non-secret metadata needed by support.
    /// Adding any new secret-named property to <see cref="NexusSettings"/> requires
    /// marking it with <see cref="SupportBundleSecretAttribute"/> and redacting it
    /// in <see cref="SupportBundleBuilder.Redact(NexusSettings)"/>.
    /// </summary>
    private static readonly HashSet<string> AuditedNonSecretProperties = new(StringComparer.Ordinal)
    {
        "NexusSettings.GlacialLcdPictureHashes",
        "TelemetrySettings.FleetSpecsHash",
        "TelemetrySettings.FleetOpenRgbHash",
        "CloudAccountRecord.EmailVerified",
        "CloudProfileSyncRecord.LastSyncedHash",
        "CloudProfileSyncRecord.LastPushedSetupHash",
        "CloudProfileSyncRecord.LastPushedCoolingHash",
        "AppliedMappingRef.ContentHash",
    };

    [Fact]
    public void Every_SupportBundleSecret_marked_property_is_redacted_and_diagnostic_fields_preserved()
    {
        var markedPaths = DiscoverMarkedPropertyPaths(typeof(NexusSettings));
        Assert.True(markedPaths.Count >= 30, $"Expected at least 30 [SupportBundleSecret] property paths in NexusSettings graph, found {markedPaths.Count}.");

        var settings = new NexusSettings
        {
            HostDisplayName = "SENTINEL_HOST_DISPLAY_NAME",
            Auth = new AuthSettings
            {
                Token = "SENTINEL_AUTH_TOKEN",
                RemoteControlEnabled = true,
                RelayEnabled = true,
                ActiveCloudAccountId = "SENTINEL_CLOUD_ACCOUNT_ID",
                LibraryOwnerAccountId = "SENTINEL_LIBRARY_OWNER_ID",
                LibraryHeldFor = "SENTINEL_LIBRARY_HELD_FOR",
                PanelPhoneSessions =
                {
                    new PanelPhoneSessionToken
                    {
                        Id = "session-1",
                        Hash = "SENTINEL_SESSION_HASH",
                        Name = "SENTINEL_PHONE_NAME",
                        RelayKey = "SENTINEL_RELAY_KEY",
                        DeviceType = "iPhone",
                        PushTarget = new PanelPhonePushTarget
                        {
                            Platform = "apns",
                            Token = "SENTINEL_PUSH_TOKEN",
                        },
                    },
                },
                CloudAccounts =
                {
                    new CloudAccountRecord
                    {
                        AccountId = "SENTINEL_CLOUD_ACCOUNT_ID",
                        Email = "SENTINEL_CLOUD_EMAIL@example.com",
                        Username = "SENTINEL_CLOUD_USERNAME",
                        AvatarLarge = "https://cdn.example.com/SENTINEL_AVATAR_LARGE.png",
                        AvatarSmall = "https://cdn.example.com/SENTINEL_AVATAR_SMALL.png",
                        RefreshToken = "SENTINEL_REFRESH_TOKEN",
                        EmailVerified = true,
                    },
                },
            },
            ProfileAssignments =
            {
                new ProfileAssignment
                {
                    UserId = "SENTINEL_PROFILE_USER_ID",
                    ProfileId = "profile-default",
                    DisplayName = "SENTINEL_PROFILE_DISPLAY_NAME",
                },
            },
            Telemetry = new TelemetrySettings
            {
                CollectAnonymousData = true,
                InstallId = "SENTINEL_INSTALL_ID",
                FleetSpecsHash = "specs-hash-ok",
                FleetOpenRgbHash = "openrgb-hash-ok",
            },
            AiIntegration = new AiIntegrationSettings
            {
                Enabled = true,
                Port = 9420,
                Token = "SENTINEL_AI_TOKEN",
            },
            Obs = new ObsSettings
            {
                Host = "127.0.0.1",
                Port = 4455,
                Password = "SENTINEL_OBS_PASSWORD",
            },
            Steam = new SteamSettings
            {
                ApiKey = "SENTINEL_STEAM_API_KEY",
                SteamId = "SENTINEL_STEAM_ID",
            },
            Discord = new DiscordSettings
            {
                ClientId = "public-discord-app-id",
                ClientSecret = "SENTINEL_DISCORD_CLIENT_SECRET",
                RichPresenceEnabled = true,
            },
            HomeAssistant = new HomeAssistantSettings
            {
                Url = "http://homeassistant.local:8123",
                Token = "SENTINEL_HA_TOKEN",
                Enabled = true,
            },
            Weather = new WeatherSettings
            {
                Unit = "C",
                Locations =
                {
                    new WeatherSavedLocation
                    {
                        Lat = 37.7749,
                        Lon = -122.4194,
                        Label = "742 Evergreen Terrace 90210",
                        Cc = "US",
                    },
                    new WeatherSavedLocation
                    {
                        Lat = 47.6062,
                        Lon = -122.3321,
                        Label = "Seattle",
                        Cc = "US",
                    },
                },
            },
            SmartLights = new SmartLightsSettings
            {
                Devices =
                {
                    new SmartLightConfig
                    {
                        Id = "hue-1",
                        Brand = "hue",
                        Host = "192.168.1.20",
                        StableKey = "SENTINEL_SMARTLIGHT_STABLE_KEY",
                        Token = "SENTINEL_SMARTLIGHT_TOKEN",
                        Enabled = true,
                    },
                },
            },
        };
        settings.Lighting.BrightnessSchedule.SunLocation = new WeatherSavedLocation
        {
            Lat = 34.0522,
            Lon = -118.2437,
            Label = "1600 Sun Blvd 90001",
            Cc = "US",
        };

        // Verify our fixture populates EVERY reachable [SupportBundleSecret] path in the graph
        // (including shared types like WeatherSavedLocation at both Weather.Locations and Lighting.BrightnessSchedule.SunLocation).
        var sentinels = CollectPopulatedSentinels(settings, markedPaths);
        var missingPaths = markedPaths.Except(sentinels.PopulatedPaths, StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.True(missingPaths.Count == 0, "Unpopulated [SupportBundleSecret] paths in fixture: " + string.Join(", ", missingPaths));

        var redacted = SupportBundleBuilder.Redact(settings);
        var json = JsonSerializer.Serialize(redacted, PersistenceJsonContext.Default.NexusSettings);

        // No sentinel string may survive anywhere in the redacted JSON.
        foreach (var sentinel in sentinels.StringSentinels)
        {
            Assert.DoesNotContain(sentinel, json, StringComparison.Ordinal);
        }

        // Non-string marked properties must be cleared (coordinates zeroed, PushTarget nulled).
        Assert.All(redacted.Weather.Locations, loc =>
        {
            Assert.Equal(0, loc.Lat);
            Assert.Equal(0, loc.Lon);
        });
        Assert.NotNull(redacted.Lighting.BrightnessSchedule.SunLocation);
        Assert.Equal(0, redacted.Lighting.BrightnessSchedule.SunLocation!.Lat);
        Assert.Equal(0, redacted.Lighting.BrightnessSchedule.SunLocation.Lon);
        Assert.Equal("<redacted>", redacted.Lighting.BrightnessSchedule.SunLocation.Label);
        Assert.All(redacted.Auth!.PanelPhoneSessions, s => Assert.Null(s.PushTarget));

        // Diagnostic settings support relies on must remain intact.
        Assert.True(redacted.Auth.RemoteControlEnabled);
        Assert.True(redacted.Auth.RelayEnabled);
        Assert.Equal("account-1", redacted.Auth.ActiveCloudAccountId);
        Assert.Equal("iPhone", redacted.Auth.PanelPhoneSessions[0].DeviceType);
        Assert.Equal("profile-default", redacted.ProfileAssignments[0].ProfileId);
        Assert.Equal("specs-hash-ok", redacted.Telemetry.FleetSpecsHash);
        Assert.Equal("openrgb-hash-ok", redacted.Telemetry.FleetOpenRgbHash);
        Assert.Equal(9420, redacted.AiIntegration.Port);
        Assert.Equal("127.0.0.1", redacted.Obs.Host);
        Assert.Equal(4455, redacted.Obs.Port);
        Assert.True(redacted.Discord.RichPresenceEnabled);
        Assert.Equal("http://homeassistant.local:8123", redacted.HomeAssistant.Url);
        Assert.True(redacted.HomeAssistant.Enabled);
        Assert.Equal("C", redacted.Weather.Unit);
        Assert.Equal("<redacted>", redacted.Weather.Locations[0].Label);
        Assert.Equal("Seattle", redacted.Weather.Locations[1].Label);
        Assert.Equal("hue", redacted.SmartLights.Devices[0].Brand);
    }

    [Fact]
    public void Every_secret_named_property_in_NexusSettings_graph_is_marked_or_explicitly_audited()
    {
        var unguarded = new List<string>();
        foreach (var prop in DiscoverAllProperties(typeof(NexusSettings)))
        {
            if (prop.GetCustomAttribute<SupportBundleSecretAttribute>() is not null)
                continue;

            var key = $"{prop.DeclaringType!.Name}.{prop.Name}";
            if (AuditedNonSecretProperties.Contains(key))
                continue;

            if (SecretNameKeywords.Any(kw => prop.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                unguarded.Add(key);
            }
        }

        Assert.True(
            unguarded.Count == 0,
            "Found secret-named properties in NexusSettings graph without [SupportBundleSecret]: "
            + string.Join(", ", unguarded));
    }

    private static HashSet<string> DiscoverMarkedPropertyPaths(Type root)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var activeStack = new HashSet<Type>();

        void WalkType(Type type, string prefix)
        {
            if (!activeStack.Add(type))
                return;
            try
            {
                foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (prop.GetIndexParameters().Length > 0)
                        continue;
                    var path = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                    if (prop.GetCustomAttribute<SupportBundleSecretAttribute>() is not null)
                    {
                        paths.Add(path);
                    }

                    foreach (var (childType, isCollection) in UnwrapNestedModelTypesWithKind(prop.PropertyType))
                    {
                        var childPrefix = isCollection ? $"{path}[*]" : path;
                        WalkType(childType, childPrefix);
                    }
                }
            }
            finally
            {
                activeStack.Remove(type);
            }
        }

        WalkType(root, "");
        return paths;
    }

    private static IEnumerable<(Type Type, bool IsCollection)> UnwrapNestedModelTypesWithKind(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string)
            || underlying == typeof(decimal) || underlying == typeof(DateTime)
            || underlying == typeof(DateTimeOffset) || underlying == typeof(Guid)
            || underlying == typeof(JsonElement))
        {
            yield break;
        }

        if (underlying.IsArray && underlying.GetElementType() is { } elem)
        {
            foreach (var nested in UnwrapNestedModelTypesWithKind(elem))
                yield return (nested.Type, true);
            yield break;
        }

        if (underlying.IsGenericType)
        {
            var def = underlying.GetGenericTypeDefinition();
            if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IReadOnlyList<>)
                || def == typeof(HashSet<>) || def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>))
            {
                foreach (var arg in underlying.GetGenericArguments())
                {
                    foreach (var nested in UnwrapNestedModelTypesWithKind(arg))
                        yield return (nested.Type, true);
                }
                yield break;
            }
        }

        if (underlying.Namespace?.StartsWith("Nexus.Service", StringComparison.Ordinal) == true)
        {
            yield return (underlying, false);
        }
    }

    private static List<PropertyInfo> DiscoverAllProperties(Type root)
    {
        var visited = new HashSet<Type>();
        var result = new List<PropertyInfo>();
        var queue = new Queue<Type>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var type = queue.Dequeue();
            if (!visited.Add(type))
                continue;

            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0)
                    continue;
                result.Add(prop);

                foreach (var childType in UnwrapNestedModelTypes(prop.PropertyType))
                {
                    if (!visited.Contains(childType))
                        queue.Enqueue(childType);
                }
            }
        }

        return result;
    }

    private static IEnumerable<Type> UnwrapNestedModelTypes(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string)
            || underlying == typeof(decimal) || underlying == typeof(DateTime)
            || underlying == typeof(DateTimeOffset) || underlying == typeof(Guid)
            || underlying == typeof(JsonElement))
        {
            yield break;
        }

        if (underlying.IsArray && underlying.GetElementType() is { } elem)
        {
            foreach (var nested in UnwrapNestedModelTypes(elem))
                yield return nested;
            yield break;
        }

        if (underlying.IsGenericType)
        {
            var def = underlying.GetGenericTypeDefinition();
            if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IReadOnlyList<>)
                || def == typeof(HashSet<>) || def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>))
            {
                foreach (var arg in underlying.GetGenericArguments())
                {
                    foreach (var nested in UnwrapNestedModelTypes(arg))
                        yield return nested;
                }
                yield break;
            }
        }

        if (underlying.Namespace?.StartsWith("Nexus.Service", StringComparison.Ordinal) == true)
        {
            yield return underlying;
        }
    }

    private static (HashSet<string> PopulatedPaths, List<string> StringSentinels) CollectPopulatedSentinels(
        object root,
        HashSet<string> markedPaths)
    {
        var populated = new HashSet<string>(StringComparer.Ordinal);
        var strings = new List<string>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);

        void Walk(object? obj, string prefix)
        {
            if (obj is null) return;
            var type = obj.GetType();
            if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(JsonElement))
                return;
            if (!type.IsValueType && !seen.Add(obj))
                return;

            if (obj is IDictionary dict)
            {
                foreach (DictionaryEntry entry in dict)
                    Walk(entry.Value, $"{prefix}[*]");
                return;
            }

            if (obj is IEnumerable enumerable and not string)
            {
                foreach (var item in enumerable)
                    Walk(item, $"{prefix}[*]");
                return;
            }

            if (type.Namespace?.StartsWith("Nexus.Service", StringComparison.Ordinal) != true)
                return;

            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0)
                    continue;
                var path = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                var val = prop.GetValue(obj);
                if (markedPaths.Contains(path))
                {
                    if (val is string s && !string.IsNullOrEmpty(s))
                    {
                        populated.Add(path);
                        // For conditional properties like WeatherSavedLocation.Label, only the
                        // digit-bearing address sentinel is expected to be redacted.
                        var attr = prop.GetCustomAttribute<SupportBundleSecretAttribute>()!;
                        if (!attr.Conditional || s.Any(char.IsDigit))
                        {
                            strings.Add(s);
                        }
                    }
                    else if (val is double d && d != 0)
                    {
                        populated.Add(path);
                    }
                    else if (val is not null and not string and not double)
                    {
                        populated.Add(path);
                    }
                }
                Walk(val, path);
            }
        }

        Walk(root, "");
        return (populated, strings);
    }
}
