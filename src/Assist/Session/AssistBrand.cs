using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Assist.Envelope;

namespace Nexus.Service.Assist.Session;

/// <summary>What nexus-api returns for a support app (GET /assist/apps/:appId). A session keeps the one it started with.</summary>
public sealed record AssistBrand(
    string BrandId,
    string BrandName,
    IReadOnlyList<string> SmbiosManufacturers,
    int DefaultDurationMin,
    int MaxDurationMin,
    AssistPublicKey ApiKey)
{
    public const int MaxDurationLimitMinutes = 120;

    public string SanitizedDisplayName => StrictJsonReader.SanitizeDisplayText(BrandName, 64);
    public int DefaultDurationSeconds => DefaultDurationMin * 60;
    public int MaxDurationSeconds => MaxDurationMin * 60;
}

/// <summary>Caches the brand of an app for the status route. Offers always ask nexus-api again.</summary>
public sealed class AssistBrandLookup(IAssistApiClient api, IAssistClock clock)
{
    public const string Available = "available";
    public const string NotOffered = "not_offered";
    public const string Unavailable = "unavailable";
    /// <summary>Nexus has not asked: the user has not approved the app.</summary>
    public const string Unknown = "unknown";

    private const long AnswerSeconds = 3600;
    private const long FailureSeconds = 30;

    private readonly ConcurrentDictionary<string, (string Availability, AssistBrand? Brand, long ExpiresAtMono)> _cache = new(StringComparer.Ordinal);

    public async Task<(string Availability, AssistBrand? Brand)> GetAsync(string appId, CancellationToken ct)
    {
        if (_cache.TryGetValue(appId, out var hit) && clock.MonotonicNowSeconds < hit.ExpiresAtMono)
            return (hit.Availability, hit.Brand);

        string availability;
        AssistBrand? brand = null;
        try
        {
            brand = await api.GetBrandAsync(appId, ct).ConfigureAwait(false);
            availability = brand is null ? NotOffered : Available;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"[assist] brand lookup failed: {ex.GetType().Name}: {ex.Message}");
            availability = Unavailable;
        }
        _cache[appId] = (availability, brand, clock.MonotonicNowSeconds + (availability == Unavailable ? FailureSeconds : AnswerSeconds));
        return (availability, brand);
    }
}
