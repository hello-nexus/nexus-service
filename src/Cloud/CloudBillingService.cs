using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Serialization;

namespace Nexus.Service.Cloud;

public enum CloudBillingState
{
    /// <summary>No account is signed in, or the cloud refused the session.</summary>
    SignedOut,

    /// <summary>The cloud did not answer, or answered with a server error.</summary>
    Offline,

    /// <summary>The cloud answered, but not with a billing summary.</summary>
    Unavailable,
    Ok,
}

/// <summary>The active account's billing summary as last read; <see cref="Me"/> is set only for Ok.</summary>
public sealed record CloudBillingSnapshot(CloudBillingState State, CloudBillingMe? Me = null);

/// <summary>
/// The subscription side of the cloud account: relays the dashboard's billing
/// calls to nexus-api untouched, and keeps the last billing summary so Wingman
/// Cloud can tell an entitled account without a request per status read.
/// </summary>
public sealed class CloudBillingService
{
    public const string Config = "config";
    public const string Me = "me";
    public const string Invoices = "invoices";
    public const string Checkout = "checkout";
    public const string Cancel = "cancel";
    public const string Resume = "resume";
    public const string Withdraw = "withdraw";
    public const string PaymentMethod = "payment-method";

    private static readonly TimeSpan OkTtl = TimeSpan.FromSeconds(60);

    // Short, so a status poll during an outage does not wait out a request timeout each time.
    private static readonly TimeSpan FailureTtl = TimeSpan.FromSeconds(15);

    private readonly ICloudApiClient _api;
    private readonly CloudAccountService _accounts;
    private readonly TimeProvider _clock;
    private readonly object _lock = new();
    private Cached? _cached;

    private sealed record Cached(string AccountId, CloudBillingSnapshot Snapshot, DateTimeOffset Until);

    public CloudBillingService(ICloudApiClient api, CloudAccountService accounts)
        : this(api, accounts, TimeProvider.System)
    {
    }

    internal CloudBillingService(ICloudApiClient api, CloudAccountService accounts, TimeProvider clock)
    {
        _api = api;
        _accounts = accounts;
        _clock = clock;
    }

    /// <summary>
    /// Relays one billing call to nexus-api's /billing/<paramref name="name"/> as the active account;
    /// only the plan list also goes out without one. Success covers every response the cloud sent,
    /// error statuses included; a failed result is local: no account (the no_session refusal) or the
    /// cloud out of reach (Offline).
    /// </summary>
    public async Task<CloudApiResult<CloudRawResponse>> ForwardAsync(HttpMethod method, string name, string? rawJsonBody, CancellationToken ct)
    {
        var path = "/billing/" + name;
        var accountId = _accounts.ActiveAccountId;
        if (string.IsNullOrEmpty(accountId))
        {
            // The plan list is public; the cloud answers it per caller, so it goes out bare only when nobody is signed in.
            return name == Config
                ? await _api.SendRawAsync(method, path, rawJsonBody, null, ct).ConfigureAwait(false)
                : CloudApiResult<CloudRawResponse>.Fail(401, "no_session", "Not logged in.");
        }
        var result = await _accounts.WithAuthAsync(
            accountId, token => _api.SendRawAsync(method, path, rawJsonBody, token, ct), ct).ConfigureAwait(false);
        if (name == Config)
        {
            // A session the cloud just ended still gets the public answer.
            var sessionEnded = !result.Offline && (!result.Success || result.StatusCode == 401);
            return sessionEnded
                ? await _api.SendRawAsync(method, path, rawJsonBody, null, ct).ConfigureAwait(false)
                : result;
        }
        if (name == Me)
        {
            Store(accountId, Interpret(result));
        }
        else if (name is Cancel or Resume or Withdraw && Interpret(result) is { State: CloudBillingState.Ok } changed)
        {
            // These answer with the summary as it is after the change.
            Store(accountId, changed);
        }
        return result;
    }

    /// <summary>The active account's billing summary, read from the cloud when the kept one is stale.</summary>
    public async Task<CloudBillingSnapshot> GetSnapshotAsync(CancellationToken ct)
    {
        var accountId = _accounts.ActiveAccountId;
        if (string.IsNullOrEmpty(accountId))
        {
            return new CloudBillingSnapshot(CloudBillingState.SignedOut);
        }
        lock (_lock)
        {
            if (_cached is { } hit && hit.AccountId == accountId && hit.Until > _clock.GetUtcNow())
            {
                return hit.Snapshot;
            }
        }
        var result = await _accounts.WithAuthAsync(
            accountId, token => _api.SendRawAsync(HttpMethod.Get, "/billing/" + Me, null, token, ct), ct).ConfigureAwait(false);
        var snapshot = Interpret(result);
        Store(accountId, snapshot);
        return snapshot;
    }

    /// <summary>The summary last read for the active account, however old; null when none was read.</summary>
    public CloudBillingSnapshot? LastSnapshot
    {
        get
        {
            var accountId = _accounts.ActiveAccountId;
            lock (_lock)
            {
                return _cached is { } hit && hit.AccountId == accountId ? hit.Snapshot : null;
            }
        }
    }

    /// <summary>Folds an allowance the AI stream reported into the kept summary, so the meter moves without another read.</summary>
    public void ReportWingmanAllowance(string accountId, CloudWingmanAllowance allowance)
    {
        lock (_lock)
        {
            if (_cached is { Snapshot: { State: CloudBillingState.Ok, Me: { } me } } hit && hit.AccountId == accountId)
            {
                var updated = new CloudBillingMe { Enabled = me.Enabled, Features = me.Features, WingmanCloud = allowance };
                _cached = hit with { Snapshot = new CloudBillingSnapshot(CloudBillingState.Ok, updated) };
            }
        }
    }

    /// <summary>Drops the kept summary, so the next read asks the cloud.</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _cached = null;
        }
    }

    private void Store(string accountId, CloudBillingSnapshot snapshot)
    {
        var ttl = snapshot.State == CloudBillingState.Ok ? OkTtl : FailureTtl;
        lock (_lock)
        {
            _cached = new Cached(accountId, snapshot, _clock.GetUtcNow().Add(ttl));
        }
    }

    private static CloudBillingSnapshot Interpret(CloudApiResult<CloudRawResponse> result)
    {
        if (result.Offline)
        {
            return new CloudBillingSnapshot(CloudBillingState.Offline);
        }
        if (!result.Success || result.StatusCode == 401)
        {
            return new CloudBillingSnapshot(CloudBillingState.SignedOut);
        }
        if (result.StatusCode >= 500)
        {
            return new CloudBillingSnapshot(CloudBillingState.Offline);
        }
        if (result.StatusCode is < 200 or >= 300 || result.Value is null)
        {
            return new CloudBillingSnapshot(CloudBillingState.Unavailable);
        }
        try
        {
            var me = JsonSerializer.Deserialize(result.Value.Body, AppJsonContext.Default.CloudBillingMe);
            return me is null
                ? new CloudBillingSnapshot(CloudBillingState.Unavailable)
                : new CloudBillingSnapshot(CloudBillingState.Ok, me);
        }
        catch (JsonException)
        {
            return new CloudBillingSnapshot(CloudBillingState.Unavailable);
        }
    }
}
