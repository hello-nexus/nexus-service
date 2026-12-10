using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Persistence;
using Nexus.Service.Security;
using Nexus.Service.Telemetry;

namespace Nexus.Service.Cloud;

/// <summary>Outcome of a local account action that has no payload beyond success/failure.</summary>
public sealed class CloudActionResult
{
    public bool Success { get; init; }
    public int StatusCode { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }

    /// <summary>ISO timestamp from the upstream error body's retryAt field (e.g. username_cooldown). Null unless the server sent one.</summary>
    public string? ErrorRetryAt { get; init; }
    public string? ErrorEmail { get; init; }
    public bool Offline { get; init; }

    /// <summary>What a profile import did with a PC setup in the backup; null when it carried none.</summary>
    public string? PcSetup { get; init; }

    public static CloudActionResult Ok() => new() { Success = true, StatusCode = 200 };

    public static CloudActionResult Ok(string? pcSetup) => new() { Success = true, StatusCode = 200, PcSetup = pcSetup };

    public static CloudActionResult Fail(string code, string message, int statusCode = 400) =>
        new() { Success = false, StatusCode = statusCode, ErrorCode = code, ErrorMessage = message };

    public static CloudActionResult FromError<T>(CloudApiResult<T> result) => new()
    {
        Success = false,
        StatusCode = result.StatusCode,
        ErrorCode = result.ErrorCode,
        ErrorMessage = result.ErrorMessage,
        ErrorRetryAt = result.ErrorRetryAt,
        ErrorEmail = result.ErrorEmail,
        Offline = result.Offline,
    };
}

/// <summary>A <see cref="CloudActionResult"/> that also carries a value on success.</summary>
public sealed class CloudActionResult<T>
{
    public bool Success { get; init; }
    public int StatusCode { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public bool Offline { get; init; }
    public T? Value { get; init; }

    public static CloudActionResult<T> Ok(T value) => new() { Success = true, StatusCode = 200, Value = value };

    public static CloudActionResult<T> Fail(string code, string message, int statusCode = 400) =>
        new() { Success = false, StatusCode = statusCode, ErrorCode = code, ErrorMessage = message };

    public static CloudActionResult<T> FromError<TOther>(CloudApiResult<TOther> result) => new()
    {
        Success = false,
        StatusCode = result.StatusCode,
        ErrorCode = result.ErrorCode,
        ErrorMessage = result.ErrorMessage,
        Offline = result.Offline,
    };
}

public readonly record struct CloudRecoveryStatusSnapshot(string Status, bool RecoveryFresh);

/// <summary>
/// Token holder + identity/session manager for Nexus cloud accounts. Owns the
/// persisted <see cref="AuthSettings.CloudAccounts"/> list (refresh tokens,
/// account metadata) and an in-memory-only access-token cache (15 min JWTs -
/// never written to disk). Profile sync and device reporting are separate
/// services that react to <see cref="OnAccountActivated"/>,
/// <see cref="OnAccountSwitching"/>, and <see cref="OnAccountLoggedOut"/>
/// rather than being driven directly, so this class stays focused on
/// identity/session plumbing.
/// </summary>
public sealed class CloudAccountService
{
    private const int AccessTokenLifetimeMinutes = 15;
    private const int AccessTokenRefreshSkewSeconds = 45;
    private static readonly TimeSpan RecoveryPollInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RecoveryPollCap = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RecoveryFreshWindow = TimeSpan.FromMinutes(30);

    private readonly ICloudApiClient _api;
    private readonly IConfigStore _store;
    private readonly TimeProvider _clock;
    private readonly ISecretCipher _tokens;

    // Set when a platform cipher was supplied: tokens stored before it existed are then moved under it.
    private readonly bool _sealStoredTokens;
    private int _storedTokensChecked;
    private int _tokenStoreOutageLogged;

    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset ExpiresAt)> _accessTokens = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _refreshGates = new();

    // Outlasts the refresh request's own timeout, so an in-flight rotation always settles first.
    private static readonly TimeSpan ShutdownRefreshWait = CloudApiClient.DefaultRequestTimeout + TimeSpan.FromSeconds(2);
    private int _stopping;
    private readonly object _quiesceLock = new();
    private bool _quiesced;

    private readonly object _recoveryLock = new();
    private string? _recoveryGrantId;
    private string? _recoveryDeviceSecret;
    private string _recoveryStatus = "idle";
    private CancellationTokenSource? _recoveryCts;
    private string? _recoveryFreshAccountId;
    private DateTimeOffset _recoveryFreshUntil;

    /// <summary>Fired whenever <paramref name="accountId"/> becomes the active account - including right after <see cref="OnAccountSwitching"/> on a switch, so a subscriber that only cares about "an account is active now" (device reporting) doesn't need to also watch the switch event.</summary>
    public event Action<string>? OnAccountActivated;

    /// <summary>Fired before the newly-active account's activation, only when a DIFFERENT account was previously active. CloudProfileSyncService uses this to archive the outgoing library and pull the incoming one wholesale.</summary>
    public event Action<string, string>? OnAccountSwitching;

    /// <summary>Fired when an account's local session is removed (logout or account deletion), regardless of whether it was the active account.</summary>
    public event Action<string>? OnAccountLoggedOut;

    public CloudAccountService(ICloudApiClient api, IConfigStore store)
        : this(api, store, TimeProvider.System)
    {
    }

    internal CloudAccountService(ICloudApiClient api, IConfigStore store, TimeProvider clock, ISecretCipher? tokens = null)
    {
        _api = api;
        _store = store;
        _clock = clock;
        _tokens = tokens ?? DefaultTokenCipher.Instance;
        _sealStoredTokens = tokens is not null;
    }

    /// <summary>The refresh token's protection wherever no platform cipher is supplied: DPAPI on Windows, as stored elsewhere.</summary>
    private sealed class DefaultTokenCipher : ISecretCipher
    {
        public static readonly DefaultTokenCipher Instance = new();

        public string Protect(string? plain) => SecretProtector.Protect(plain);

        public string Unprotect(string? stored) => SecretProtector.Unprotect(stored);

        // A value DPAPI cannot open reads as empty, which leaves the account as it always was here.
        public SecretRead TryUnprotect(string? stored, out string plain)
        {
            plain = SecretProtector.Unprotect(stored);
            return SecretRead.Read;
        }

        public bool IsProtected(string? stored) => SecretProtector.IsProtected(stored);
    }

    public string? ActiveAccountId => _store.Load().Auth?.ActiveCloudAccountId;

    public List<CloudAccountSummaryDto> ListAccounts()
    {
        var auth = _store.Load().Auth;
        if (auth is null)
        {
            return new List<CloudAccountSummaryDto>();
        }
        return auth.CloudAccounts.Select(a => new CloudAccountSummaryDto
        {
            AccountId = a.AccountId,
            Email = a.Email,
            Username = a.Username,
            Avatar = string.IsNullOrEmpty(a.AvatarLarge) && string.IsNullOrEmpty(a.AvatarSmall)
                ? null
                : new CloudAvatarDto { Large = a.AvatarLarge, Small = a.AvatarSmall },
            IsPrivate = a.IsPrivate,
            EmailVerified = a.EmailVerified,
            Active = a.AccountId == auth.ActiveCloudAccountId,
            LastSyncAt = a.LastSyncAt,
        }).ToList();
    }

    // ── register / login / logout ──────────────────────────────────────

    public async Task<CloudActionResult> RegisterAsync(string email, string password, string username, CancellationToken ct)
    {
        var result = await _api.RegisterAsync(new CloudRegisterRequest { Email = email, Password = password, Username = username }, ct)
            .ConfigureAwait(false);
        return result.Success ? CloudActionResult.Ok() : CloudActionResult.FromError(result);
    }

    public async Task<CloudActionResult> ResendVerificationAsync(string email, CancellationToken ct)
    {
        var result = await _api.ResendVerificationAsync(new CloudResendVerificationRequest { Email = email }, ct).ConfigureAwait(false);
        return result.Success ? CloudActionResult.Ok() : CloudActionResult.FromError(result);
    }

    public async Task<(CloudActionResult Result, string? AccountId)> LoginAsync(string identifier, string password, CancellationToken ct)
    {
        var installId = InstallIdentity.Resolve(_store);
        var request = new CloudLoginRequest
        {
            Identifier = identifier,
            Password = password,
            DeviceName = ResolveDeviceName(),
            InstallId = installId,
        };
        var result = await _api.LoginAsync(request, ct).ConfigureAwait(false);
        if (!result.Success || result.Value?.Account is null || string.IsNullOrEmpty(result.Value.AccessToken))
        {
            return (CloudActionResult.FromError(result), null);
        }

        var accountId = ApplySession(result.Value);
        return (CloudActionResult.Ok(), accountId);
    }

    /// <summary>Applies a fresh login/recovery session: upserts the account record, rotates the stored refresh token, caches the access token, sets it active, and fires the activation events. Returns the accountId.</summary>
    private string ApplySession(CloudAuthSession session)
    {
        var account = session.Account!;
        // Protected before the store is entered: the cipher may wait on the Keychain, and the store's lock is shared by every writer.
        var storedRefreshToken = _tokens.Protect(session.RefreshToken);
        string? previousActiveId = null;
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            previousActiveId = s.Auth.ActiveCloudAccountId;
            var rec = s.Auth.CloudAccounts.FirstOrDefault(a => a.AccountId == account.Id);
            if (rec is null)
            {
                rec = new CloudAccountRecord { AccountId = account.Id };
                s.Auth.CloudAccounts.Add(rec);
            }
            ApplyAccountFields(rec, account);
            rec.RefreshToken = storedRefreshToken;
            s.Auth.ActiveCloudAccountId = account.Id;
        });
        _store.FlushNow();

        _accessTokens[account.Id] = (session.AccessToken, _clock.GetUtcNow().AddMinutes(AccessTokenLifetimeMinutes));
        FireActivation(previousActiveId, account.Id);
        return account.Id;
    }

    /// <summary>Switches the active pointer to an already-stored account (multi-account switcher) - no re-login, reuses the stored refresh token.</summary>
    public CloudActionResult Activate(string accountId)
    {
        string? previousActiveId = null;
        var found = false;
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            previousActiveId = s.Auth.ActiveCloudAccountId;
            found = s.Auth.CloudAccounts.Any(a => a.AccountId == accountId);
            if (found)
            {
                s.Auth.ActiveCloudAccountId = accountId;
            }
        });
        if (!found)
        {
            return CloudActionResult.Fail("not_found", "Account not found.", 404);
        }
        if (previousActiveId != accountId)
        {
            FireActivation(previousActiveId, accountId);
        }
        return CloudActionResult.Ok();
    }

    public async Task LogoutAsync(string accountId, CancellationToken ct)
    {
        var storedRefreshToken = _store.Load().Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId)?.RefreshToken;
        var refreshToken = _tokens.Unprotect(storedRefreshToken);
        RemoveAccountLocally(accountId);

        if (!string.IsNullOrEmpty(refreshToken))
        {
            try
            {
                await _api.LogoutAsync(refreshToken, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"[cloud] server-side logout failed (local session already dropped): {ex.Message}");
            }
        }
    }

    public async Task<CloudActionResult> DeleteAccountAsync(string? currentPassword, CancellationToken ct)
    {
        var accountId = ActiveAccountId;
        if (accountId is null)
        {
            return CloudActionResult.Fail("no_session", "Not logged in.", 401);
        }
        var result = await WithAuthAsync(accountId,
            token => _api.DeleteAccountAsync(token, currentPassword, ct), ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return CloudActionResult.FromError(result);
        }
        RemoveAccountLocally(accountId);
        return CloudActionResult.Ok();
    }

    private void RemoveAccountLocally(string accountId)
    {
        _store.Update(s =>
        {
            s.Auth ??= new AuthSettings();
            s.Auth.CloudAccounts.RemoveAll(a => a.AccountId == accountId);
            if (s.Auth.ActiveCloudAccountId == accountId)
            {
                s.Auth.ActiveCloudAccountId = null;
            }
        });
        _accessTokens.TryRemove(accountId, out _);
        try
        {
            OnAccountLoggedOut?.Invoke(accountId);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[cloud] OnAccountLoggedOut handler failed: {ex.Message}");
        }
    }

    private void FireActivation(string? previousActiveId, string newAccountId)
    {
        if (!string.IsNullOrEmpty(previousActiveId) && previousActiveId != newAccountId)
        {
            try
            {
                OnAccountSwitching?.Invoke(previousActiveId, newAccountId);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[cloud] OnAccountSwitching handler failed: {ex.Message}");
            }
        }
        try
        {
            OnAccountActivated?.Invoke(newAccountId);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[cloud] OnAccountActivated handler failed: {ex.Message}");
        }
    }

    // ── access token / refresh ──────────────────────────────────────────

    /// <summary>Returns a usable access token for the account, refreshing first if the cached one is missing or near expiry. Null when there is no stored session (or the refresh token was rejected, in which case the local session is dropped).</summary>
    public async Task<string?> GetValidAccessTokenAsync(string accountId, CancellationToken ct) =>
        (await GetValidAccessTokenDetailedAsync(accountId, ct).ConfigureAwait(false)).Token;

    /// <summary>Same as <see cref="GetValidAccessTokenAsync"/>, but says when a null token is because the refresh failed transiently (offline, 5xx, malformed reply) rather than being refused.</summary>
    private async Task<(string? Token, bool Unreachable)> GetValidAccessTokenDetailedAsync(string accountId, CancellationToken ct)
    {
        if (_accessTokens.TryGetValue(accountId, out var cached) &&
            cached.ExpiresAt > _clock.GetUtcNow().AddSeconds(AccessTokenRefreshSkewSeconds))
        {
            return (cached.Token, false);
        }
        return await RefreshDetailedAsync(accountId, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Rotates the refresh token against the cloud and caches the new access
    /// token. Serialized per account: the refresh token rotates on every use
    /// and a reuse trips the server's whole-family revocation, so two
    /// concurrent callers (CloudProfileSyncService's tick and
    /// CloudDeviceReporter's tick both deciding to refresh near-simultaneously)
    /// must never present the same pre-rotation token at once. The rotated
    /// refresh token is persisted to settings BEFORE the access token is
    /// cached/returned, so a crash in between leaves the durable session
    /// usable (the old refresh token is already dead on the server either way
    /// - rotation is one-shot).
    /// </summary>
    internal async Task<string?> RefreshAsync(string accountId, CancellationToken ct) =>
        (await RefreshDetailedAsync(accountId, ct).ConfigureAwait(false)).Token;

    private Task<(string? Token, bool Unreachable)> RefreshDetailedAsync(string accountId, CancellationToken ct)
    {
        if (Volatile.Read(ref _stopping) != 0)
        {
            return Task.FromResult<(string?, bool)>((null, false));
        }
        var gate = _refreshGates.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        return RefreshGatedAsync(accountId, gate, ct);
    }

    private async Task<(string? Token, bool Unreachable)> RefreshGatedAsync(string accountId, SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-checked under the gate: a caller that added its gate after
            // QuiesceForShutdown enumerated them must not start a rotation.
            if (Volatile.Read(ref _stopping) != 0)
            {
                return (null, false);
            }
            return await RefreshCoreAsync(accountId).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(string? Token, bool Unreachable)> RefreshCoreAsync(string accountId)
    {
        SealStoredTokensOnce();
        var storedRefreshToken = _store.Load().Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId)?.RefreshToken;
        var read = _tokens.TryUnprotect(storedRefreshToken, out var refreshToken);
        if (read == SecretRead.Unavailable)
        {
            // The key store may answer later, so this is an outage, not a sign-out.
            if (Interlocked.Exchange(ref _tokenStoreOutageLogged, 1) == 0)
            {
                Console.Error.WriteLine("[cloud] the stored session cannot be read right now (key store not answering); treating the cloud as unreachable");
            }
            return (null, true);
        }
        if (read == SecretRead.Unreadable)
        {
            // An account that lists as signed in and can never get a token helps nobody: it is signed out for real.
            Console.Error.WriteLine($"[cloud] the stored session for {accountId} was sealed under a key this build cannot use; signing it out");
            RemoveAccountLocally(accountId);
            return (null, false);
        }
        if (string.IsNullOrEmpty(refreshToken))
        {
            return (null, false);
        }

        // Never cancelled by the caller, only by the client's own timeout: an
        // abort after the server rotated would lose the new token, and the next
        // refresh would present the old one and trip reuse detection.
        var result = await _api.RefreshAsync(refreshToken, CancellationToken.None).ConfigureAwait(false);
        if (!result.Success || result.Value is null || string.IsNullOrEmpty(result.Value.AccessToken))
        {
            // A definitive 401/403 means the server rejected this refresh token
            // outright - reuse-detection revoked the whole family, or it was
            // explicitly revoked (password change, remote logout). Any other
            // failure (5xx, malformed 200 body, or offline) is transient: the
            // refresh token itself may still be good, so the session stays and
            // the caller retries later instead of forcing every machine to log
            // back in on a server blip.
            var rejected = !result.Offline && (result.StatusCode == 401 || result.StatusCode == 403);
            if (rejected)
            {
                Console.Error.WriteLine($"[cloud] refresh rejected ({result.StatusCode} {result.ErrorCode}: {result.ErrorMessage}); signing out {accountId}");
                RemoveAccountLocally(accountId);
            }
            return (null, !rejected);
        }

        var session = result.Value;
        var rotatedRefreshToken = _tokens.Protect(session.RefreshToken);
        _store.Update(s =>
        {
            var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
            if (rec is null)
            {
                return;
            }
            rec.RefreshToken = rotatedRefreshToken;
            if (session.Account is not null)
            {
                ApplyAccountFields(rec, session.Account);
            }
        });
        // The server has already retired the old token, so the new one goes to disk now, not after the debounce.
        _store.FlushNow();

        var expiresAt = _clock.GetUtcNow().AddMinutes(AccessTokenLifetimeMinutes);
        _accessTokens[accountId] = (session.AccessToken, expiresAt);
        return (session.AccessToken, false);
    }

    /// <summary>
    /// Moves refresh tokens that were stored plain under the platform cipher, once per run, for every
    /// account and not only the one refreshing. A token the cipher hands back unprotected stays as it
    /// is, so a cipher that cannot work here, or one with sealing off, writes nothing to the store at all.
    /// </summary>
    private void SealStoredTokensOnce()
    {
        if (!_sealStoredTokens || Interlocked.Exchange(ref _storedTokensChecked, 1) != 0)
        {
            return;
        }
        // Sealed before the store is touched: the cipher may wait on the Keychain, and the store's lock is shared by every writer.
        var sealedByPlain = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var plain in (_store.Load().Auth?.CloudAccounts ?? new List<CloudAccountRecord>()).Select(a => a.RefreshToken).ToList())
        {
            if (string.IsNullOrEmpty(plain) || _tokens.IsProtected(plain) || sealedByPlain.ContainsKey(plain))
            {
                continue;
            }
            var stored = _tokens.Protect(plain);
            if (_tokens.IsProtected(stored))
            {
                sealedByPlain[plain] = stored;
            }
        }
        if (sealedByPlain.Count == 0)
        {
            return;
        }
        var changed = _store.TryUpdate(s =>
        {
            var any = false;
            foreach (var rec in s.Auth?.CloudAccounts ?? new List<CloudAccountRecord>())
            {
                // Only a token that is still the one sealed above: a rotation in between stored its own.
                if (sealedByPlain.TryGetValue(rec.RefreshToken, out var stored))
                {
                    rec.RefreshToken = stored;
                    any = true;
                }
            }
            return any;
        });
        if (changed)
        {
            _store.FlushNow();
        }
    }

    /// <summary>Stops new refreshes and waits for in-flight ones, so a token the server already rotated is on disk before the process exits. Idempotent; a second caller blocks until the first finishes.</summary>
    public void QuiesceForShutdown()
    {
        lock (_quiesceLock)
        {
            if (_quiesced)
            {
                return;
            }
            Interlocked.Exchange(ref _stopping, 1);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var (accountId, gate) in _refreshGates)
            {
                var remaining = ShutdownRefreshWait - sw.Elapsed;
                var busy = gate.CurrentCount == 0;
                // Acquired and never released: callers already queued on the gate stay out.
                if (!gate.Wait(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero))
                {
                    Console.Error.WriteLine($"[cloud] shutdown: refresh for {accountId} still in flight after {sw.ElapsedMilliseconds}ms");
                }
                else if (busy)
                {
                    Console.Error.WriteLine($"[cloud] shutdown: waited {sw.ElapsedMilliseconds}ms for {accountId}'s in-flight token refresh");
                }
            }
            _store.FlushNow();
            _quiesced = true;
        }
    }

    /// <summary>Runs an authenticated call, refreshing and retrying exactly once on a 401. Shared by every /account/... proxy so the "expired token -> refresh -> retry" behavior lives in one place.</summary>
    public async Task<CloudApiResult<T>> WithAuthAsync<T>(
        string accountId, Func<string, Task<CloudApiResult<T>>> call, CancellationToken ct)
    {
        var (token, unreachable) = await GetValidAccessTokenDetailedAsync(accountId, ct).ConfigureAwait(false);
        if (token is null)
        {
            // An outage during refresh is not a sign-out: callers map Offline to "unavailable", not "log in".
            return unreachable
                ? CloudApiResult<T>.NetworkError("Cloud unreachable while refreshing the session.")
                : CloudApiResult<T>.Fail(401, "no_session", "Not logged in.");
        }

        var result = await call(token).ConfigureAwait(false);
        if (result.StatusCode != 401)
        {
            return result;
        }

        var (refreshed, refreshUnreachable) = await RefreshDetailedAsync(accountId, ct).ConfigureAwait(false);
        if (refreshed is null)
        {
            return refreshUnreachable ? CloudApiResult<T>.NetworkError("Cloud unreachable while refreshing the session.") : result;
        }
        return await call(refreshed).ConfigureAwait(false);
    }

    // ── account management proxies ──────────────────────────────────────

    public Task<CloudApiResult<CloudVoid>> ChangePasswordAsync(string? currentPassword, string newPassword, CancellationToken ct)
    {
        var accountId = ActiveAccountId;
        if (accountId is null)
        {
            return Task.FromResult(CloudApiResult<CloudVoid>.Fail(401, "no_session", "Not logged in."));
        }
        return WithAuthAsync(accountId, token =>
            _api.ChangePasswordAsync(token, new CloudChangePasswordRequest { CurrentPassword = currentPassword, NewPassword = newPassword }, ct), ct);
    }

    public async Task<CloudApiResult<CloudVoid>> ChangeUsernameAsync(string username, CancellationToken ct)
    {
        var accountId = ActiveAccountId;
        if (accountId is null)
        {
            return CloudApiResult<CloudVoid>.Fail(401, "no_session", "Not logged in.");
        }
        var result = await WithAuthAsync(accountId, token =>
            _api.ChangeUsernameAsync(token, new CloudChangeUsernameRequest { Username = username }, ct), ct).ConfigureAwait(false);
        if (result.Success)
        {
            _store.Update(s =>
            {
                var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
                rec?.Username = username;
            });
        }
        return result;
    }

    public async Task<CloudApiResult<CloudVoid>> SetPrivateAsync(bool isPrivate, CancellationToken ct)
    {
        var accountId = ActiveAccountId;
        if (accountId is null)
        {
            return CloudApiResult<CloudVoid>.Fail(401, "no_session", "Not logged in.");
        }
        var result = await WithAuthAsync(accountId, token => _api.SetPrivateAsync(token, isPrivate, ct), ct).ConfigureAwait(false);
        if (result.Success)
        {
            _store.Update(s =>
            {
                var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
                rec?.IsPrivate = isPrivate;
            });
        }
        return result;
    }

    public async Task<CloudApiResult<CloudAvatarDto>> UploadAvatarAsync(byte[] bytes, string contentType, CancellationToken ct)
    {
        var accountId = ActiveAccountId;
        if (accountId is null)
        {
            return CloudApiResult<CloudAvatarDto>.Fail(401, "no_session", "Not logged in.");
        }
        var result = await WithAuthAsync(accountId, token => _api.UploadAvatarAsync(token, bytes, contentType, ct), ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return result.Offline
                ? CloudApiResult<CloudAvatarDto>.NetworkError(result.ErrorMessage ?? "")
                : CloudApiResult<CloudAvatarDto>.Fail(result.StatusCode, result.ErrorCode, result.ErrorMessage);
        }
        if (result.Value is null)
        {
            // ToResultAsync only builds a Success result from a non-null
            // parsed body, so this is unreachable through the real HTTP
            // client - kept as a real failure (not a 200 with an empty
            // avatar) in case a future caller constructs the result directly.
            return CloudApiResult<CloudAvatarDto>.Fail(result.StatusCode, "invalid_response", "Empty or malformed response body.");
        }

        var avatar = new CloudAvatarDto { Large = result.Value.Large, Small = result.Value.Small };
        _store.Update(s =>
        {
            var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
            if (rec is not null)
            {
                rec.AvatarLarge = avatar.Large;
                rec.AvatarSmall = avatar.Small;
            }
        });
        return CloudApiResult<CloudAvatarDto>.Ok(avatar, result.StatusCode);
    }

    // ── recovery (device-code style polling) ────────────────────────────

    public async Task<CloudActionResult> StartRecoveryAsync(string email, CancellationToken ct)
    {
        var grantId = Guid.NewGuid().ToString("N");
        var deviceSecret = GenerateDeviceSecret();

        // Nothing local moves until the cloud accepts. A refused start - the
        // cap on how often reset mail goes to one address, or being offline -
        // must leave a recovery already in flight running: its link is in the
        // user's inbox, and cancelling the poll here would leave that link
        // approving a grant nobody is watching.
        var result = await _api.RecoveryStartAsync(
            new CloudRecoveryStartRequest { Email = email, GrantId = grantId, DeviceSecret = deviceSecret }, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return CloudActionResult.FromError(result);
        }

        // pollToken is read from the CTS created for THIS call, inside the same
        // lock - a concurrent second StartRecoveryAsync call (double-click
        // resend) must not be able to swap _recoveryCts out from under this one
        // between here and the loop below reading it.
        CancellationTokenSource? previousCts;
        CancellationToken pollToken;
        lock (_recoveryLock)
        {
            previousCts = _recoveryCts;
            _recoveryCts = new CancellationTokenSource();
            pollToken = _recoveryCts.Token;
            _recoveryGrantId = grantId;
            _recoveryDeviceSecret = deviceSecret;
            _recoveryStatus = "pending";
        }
        previousCts?.Cancel();
        previousCts?.Dispose();

        _ = Task.Run(() => PollRecoveryLoopAsync(grantId, deviceSecret, pollToken), CancellationToken.None);
        return CloudActionResult.Ok();
    }

    /// <summary>The emailed link is open in a browser on this computer: its page hands over the token, and the grant's own proof approves it without a code.</summary>
    public async Task<CloudActionResult> LinkRecoveryAsync(string token, CancellationToken ct)
    {
        if (!TryGetPendingRecovery(out var grantId, out var deviceSecret))
        {
            return CloudActionResult.Fail("no_recovery", "No password reset is waiting on this computer.", 404);
        }
        var result = await _api.RecoveryCompleteAsync(
            new CloudRecoveryCompleteRequest { Token = token, GrantId = grantId, DeviceSecret = deviceSecret }, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return CloudActionResult.FromError(result);
        }
        // The loop would pick this up on its next tick; polling now signs the app in while the page still says so.
        await SubmitRecoveryPollAsync(grantId, deviceSecret, code: null, ct).ConfigureAwait(false);
        return CloudActionResult.Ok();
    }

    /// <summary>The code the emailed link's page showed on another device, typed into this one.</summary>
    public async Task<CloudActionResult> SubmitRecoveryCodeAsync(string code, CancellationToken ct)
    {
        if (!TryGetPendingRecovery(out var grantId, out var deviceSecret))
        {
            return CloudActionResult.Fail("no_recovery", "No password reset is waiting on this computer.", 404);
        }
        return await SubmitRecoveryPollAsync(grantId, deviceSecret, code, ct).ConfigureAwait(false);
    }

    private async Task<CloudActionResult> SubmitRecoveryPollAsync(string grantId, string deviceSecret, string? code, CancellationToken ct)
    {
        var result = await _api.RecoveryPollAsync(
            new CloudRecoveryPollRequest { GrantId = grantId, DeviceSecret = deviceSecret, Code = code }, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            if (result.ErrorCode == "code_attempts_exhausted")
            {
                SetRecoveryStatus(grantId, "expired");
            }
            return CloudActionResult.FromError(result);
        }
        var poll = result.Value!;
        if (!string.IsNullOrEmpty(poll.AccessToken) && !string.IsNullOrEmpty(poll.RefreshToken) && poll.Account is not null)
        {
            HandleRecoveryApproved(grantId, poll);
            return CloudActionResult.Ok();
        }
        if (string.Equals(poll.Status, "expired", StringComparison.OrdinalIgnoreCase))
        {
            SetRecoveryStatus(grantId, "expired");
            return CloudActionResult.Fail("expired", "This password reset has expired.", 410);
        }
        return CloudActionResult.Fail("pending", "Not approved yet.", 409);
    }

    private bool TryGetPendingRecovery(out string grantId, out string deviceSecret)
    {
        lock (_recoveryLock)
        {
            grantId = _recoveryGrantId ?? "";
            deviceSecret = _recoveryDeviceSecret ?? "";
            return _recoveryStatus == "pending" && grantId.Length > 0 && deviceSecret.Length > 0;
        }
    }

    private bool IsRecoveryPending(string grantId)
    {
        lock (_recoveryLock)
        {
            return _recoveryGrantId == grantId && _recoveryStatus == "pending";
        }
    }

    public CloudRecoveryStatusSnapshot GetRecoveryStatus()
    {
        lock (_recoveryLock)
        {
            var fresh = _recoveryFreshAccountId is not null
                && _recoveryFreshAccountId == ActiveAccountId
                && _clock.GetUtcNow() < _recoveryFreshUntil;
            return new CloudRecoveryStatusSnapshot(_recoveryStatus, fresh);
        }
    }

    private async Task PollRecoveryLoopAsync(string grantId, string deviceSecret, CancellationToken ct)
    {
        var deadline = _clock.GetUtcNow().Add(RecoveryPollCap);
        try
        {
            using var timer = new PeriodicTimer(RecoveryPollInterval, _clock);
            while (!ct.IsCancellationRequested && _clock.GetUtcNow() < deadline)
            {
                // A typed code or the page's hand-over can settle the grant between ticks.
                if (!IsRecoveryPending(grantId))
                {
                    return;
                }
                CloudApiResult<CloudRecoveryPollResponse>? result = null;
                try
                {
                    result = await _api.RecoveryPollAsync(
                        new CloudRecoveryPollRequest { GrantId = grantId, DeviceSecret = deviceSecret }, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"[cloud] recovery poll failed, retrying: {ex.Message}");
                }

                if (result is { Success: true, Value: { } poll })
                {
                    if (!string.IsNullOrEmpty(poll.AccessToken) && !string.IsNullOrEmpty(poll.RefreshToken) && poll.Account is not null)
                    {
                        HandleRecoveryApproved(grantId, poll);
                        return;
                    }
                    if (string.Equals(poll.Status, "expired", StringComparison.OrdinalIgnoreCase))
                    {
                        SetRecoveryStatus(grantId, "expired");
                        return;
                    }
                }

                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    return;
                }
            }
            SetRecoveryStatus(grantId, "expired");
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer StartRecoveryAsync call, or shutdown. Not an error.
        }
    }

    private void HandleRecoveryApproved(string grantId, CloudRecoveryPollResponse poll)
    {
        // ApplySession's activation event is pushed to clients, which then read
        // the recovery-fresh window, so the window is written before it fires.
        lock (_recoveryLock)
        {
            if (_recoveryGrantId == grantId)
            {
                _recoveryStatus = "approved";
            }
            _recoveryFreshAccountId = poll.Account!.Id;
            _recoveryFreshUntil = _clock.GetUtcNow().Add(RecoveryFreshWindow);
        }

        ApplySession(new CloudAuthSession
        {
            AccessToken = poll.AccessToken!,
            RefreshToken = poll.RefreshToken!,
            Account = poll.Account,
        });
    }

    /// <summary>Only a pending grant moves: a poll that lost the race to claim an already-approved grant must not report it expired.</summary>
    private void SetRecoveryStatus(string grantId, string status)
    {
        lock (_recoveryLock)
        {
            if (_recoveryGrantId == grantId && _recoveryStatus == "pending")
            {
                _recoveryStatus = status;
            }
        }
    }

    // ── shared helpers ───────────────────────────────────────────────────

    private static void ApplyAccountFields(CloudAccountRecord rec, CloudAccountDto dto)
    {
        rec.Email = dto.Email;
        rec.Username = dto.Username;
        rec.IsPrivate = dto.IsPrivate;
        rec.EmailVerified = dto.EmailVerified;
        rec.AvatarLarge = dto.Avatar?.Large ?? "";
        rec.AvatarSmall = dto.Avatar?.Small ?? "";
        if (string.IsNullOrEmpty(rec.CreatedAt))
        {
            rec.CreatedAt = dto.CreatedAt;
        }
    }

    private string ResolveDeviceName()
    {
        var host = _store.Load().HostDisplayName;
        if (!string.IsNullOrWhiteSpace(host))
        {
            return host;
        }
        try
        {
            return Environment.MachineName;
        }
        catch
        {
            return "Nexus PC";
        }
    }

    private static string GenerateDeviceSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").TrimEnd('=');
    }

    /// <summary>Marks the last successful sync time shown in the account switcher (ListAccounts). Called by CloudProfileSyncService after each completed sync pass.</summary>
    public void MarkSynced(string accountId, DateTimeOffset when)
    {
        _store.Update(s =>
        {
            var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
            rec?.LastSyncAt = when.ToString("o");
        });
    }

    /// <summary>
    /// Stable per-machine id for authenticated cloud calls (device
    /// registration, profile sync attribution). Reads/writes the same
    /// Telemetry.InstallId field <see cref="InstallIdentity.Resolve"/> uses,
    /// but without the anonymous-data opt-out gate: an authenticated cloud
    /// account attaches a device via an explicit opt-in (login), a separate
    /// consent from the anonymous fleet heartbeat: the installId privacy
    /// invariant. Shared by
    /// CloudDeviceReporter and CloudProfileSyncService.
    /// </summary>
    internal string ResolveStableInstallId()
    {
        var id = _store.Load().Telemetry.InstallId;
        if (!string.IsNullOrEmpty(id))
        {
            return id;
        }
        var generated = Guid.NewGuid().ToString("N");
        _store.Update(s => s.Telemetry.InstallId = generated);
        return generated;
    }
}
