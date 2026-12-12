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
    Task<ScanExplainOutcome> ExplainAsync(IReadOnlyList<ScanExplainItem> items, CancellationToken ct);
}

/// <summary>POST /wingman/scan/explain on nexus-api with the official-build credential and the account's bearer token.</summary>
public sealed class CloudScanExplainTransport : IScanExplainTransport
{
    public const string Path = "/wingman/scan/explain";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    private readonly CloudAccountService _accounts;
    private readonly CloudBillingService? _billing;
    private readonly IHttpClientFactory _http;

    public CloudScanExplainTransport(CloudAccountService accounts, CloudBillingService? billing, IHttpClientFactory http)
    {
        _accounts = accounts;
        _billing = billing;
        _http = http;
    }

    public async Task<ScanExplainOutcome> ExplainAsync(IReadOnlyList<ScanExplainItem> items, CancellationToken ct)
    {
        var unavailable = new ScanExplainOutcome(ScanExplainStatus.Unavailable, null);
        var failed = new ScanExplainOutcome(ScanExplainStatus.Failed, null);
        var accountId = _accounts.ActiveAccountId;
        if (!ClientCredential.IsOfficial || string.IsNullOrEmpty(accountId) || _billing is null)
        {
            return unavailable;
        }
        try
        {
            var snapshot = await _billing.GetSnapshotAsync(ct).ConfigureAwait(false);
            if (snapshot.State == CloudBillingState.Offline)
            {
                return failed;
            }
            if (snapshot.State != CloudBillingState.Ok || snapshot.Me is not { Enabled: true } me
                || !me.Features.Contains(NexusCloudWingmanProvider.EntitlementFeature))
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
