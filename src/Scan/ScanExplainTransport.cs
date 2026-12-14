using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Cloud;
using Nexus.Service.Common;
using Nexus.Service.Serialization;
using Nexus.Service.Wingman;

namespace Nexus.Service.Scan;

public enum ScanExplainStatus
{
    Ok,
    /// <summary>No official build, no signed-in account, or no Wingman Pro: nothing was sent.</summary>
    Unavailable,
    /// <summary>The call failed or timed out; the items stay unexplained and are retried next scan.</summary>
    Failed,
}

public sealed record ScanExplainOutcome(ScanExplainStatus Status, ScanExplainResponse? Response);

public interface IScanExplainTransport
{
    /// <summary>True when the signed-in account has Wingman Pro and this is an official build; nothing is sent otherwise.</summary>
    Task<bool> IsActiveAsync(CancellationToken ct);

    Task<ScanExplainOutcome> ExplainAsync(IReadOnlyList<ScanExplainItem> items, CancellationToken ct);
}

/// <summary>POST /wingman/scan/explain on nexus-api with the official-build credential and the account's bearer token.</summary>
public sealed class CloudScanExplainTransport : IScanExplainTransport
{
    public const string Path = "/wingman/scan/explain";
    // api.hellonexus.com sits behind Cloudflare, which gives up on an origin after 100 s (a 524); the client stops first. The api keeps
    // what it answered, so the scan asks again once and gets those answers back without a new model call.
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(95);

    private readonly CloudAccountService _accounts;
    private readonly CloudBillingService? _billing;
    private readonly IHttpClientFactory _http;

    public CloudScanExplainTransport(CloudAccountService accounts, CloudBillingService? billing, IHttpClientFactory http)
    {
        _accounts = accounts;
        _billing = billing;
        _http = http;
    }

    public async Task<bool> IsActiveAsync(CancellationToken ct)
    {
        try
        {
            return await EntitledAsync(ct).ConfigureAwait(false) == Entitlement.Yes;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private enum Entitlement
    {
        Yes,
        No,
        Offline,
    }

    private async Task<Entitlement> EntitledAsync(CancellationToken ct)
    {
        if (!ClientCredential.IsOfficial || string.IsNullOrEmpty(_accounts.ActiveAccountId) || _billing is null)
        {
            return Entitlement.No;
        }
        var snapshot = await _billing.GetSnapshotAsync(ct).ConfigureAwait(false);
        if (snapshot.State == CloudBillingState.Offline)
        {
            return Entitlement.Offline;
        }
        return snapshot.State == CloudBillingState.Ok && snapshot.Me is { Enabled: true } me
            && me.Features.Contains(NexusCloudWingmanProvider.EntitlementFeature)
            ? Entitlement.Yes
            : Entitlement.No;
    }

    public async Task<ScanExplainOutcome> ExplainAsync(IReadOnlyList<ScanExplainItem> items, CancellationToken ct)
    {
        var unavailable = new ScanExplainOutcome(ScanExplainStatus.Unavailable, null);
        var failed = new ScanExplainOutcome(ScanExplainStatus.Failed, null);
        var accountId = _accounts.ActiveAccountId;
        try
        {
            var entitled = await EntitledAsync(ct).ConfigureAwait(false);
            if (entitled == Entitlement.Offline)
            {
                return failed;
            }
            if (entitled == Entitlement.No || string.IsNullOrEmpty(accountId))
            {
                return unavailable;
            }
            var token = await _accounts.GetValidAccessTokenAsync(accountId, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(token))
            {
                return failed;
            }
            using var client = _http.CreateClient();
            client.Timeout = RequestTimeout;
            ClientCredential.Apply(client);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var body = JsonSerializer.Serialize(new ScanExplainRequest { Items = new List<ScanExplainItem>(items) }, AppJsonContext.Default.ScanExplainRequest);
            using var request = new HttpRequestMessage(HttpMethod.Post, CloudApiEndpoint.BaseUrl + Path)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if ((int)response.StatusCode == 403)
            {
                return unavailable;
            }
            if (!response.IsSuccessStatusCode)
            {
                return failed;
            }
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize(json, AppJsonContext.Default.ScanExplainResponse);
            return parsed is null ? failed : new ScanExplainOutcome(ScanExplainStatus.Ok, parsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return failed;
        }
    }
}
