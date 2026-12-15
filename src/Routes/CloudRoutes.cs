using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nexus.Service.Auth;
using Nexus.Service.Cloud;
using Nexus.Service.Models;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Sockets;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>
/// Local /cloud/... surface for the dashboard's account UI. Desktop-bearer
/// only (no .AllowPanel()) except /cloud/games/scores, which the panel
/// games submit from - the cloud bearer stays server-side either way, since
/// CloudAccountService/CloudProfileSyncService hold the actual tokens and
/// these routes are thin proxies plus local session/sync state.
/// </summary>
public static class CloudRoutes
{
    private const long MaxAvatarBytes = 5 * 1024 * 1024;
    private static readonly string[] AllowedAvatarContentTypes = { "image/png", "image/jpeg", "image/webp" };
    private const long MaxBenchmarkSubmitBytes = 256 * 1024;
    private const long MaxDevicePutBytes = 64 * 1024;
    private const long MaxBenchmarkDeleteBytes = 4 * 1024;
    private const long MaxGameScoreSubmitBytes = 4 * 1024;

    public static void MapCloudEndpoints(this WebApplication app)
    {
        app.MapGet("/cloud/accounts", (CloudAccountService accounts) =>
        {
            return Results.Json(new CloudAccountsResponse
            {
                Accounts = accounts.ListAccounts(),
                ActiveAccountId = accounts.ActiveAccountId,
            }, AppJsonContext.Default.CloudAccountsResponse);
        }).SupportNever();

        app.MapPost("/cloud/register", async (CloudRegisterBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Email) || string.IsNullOrWhiteSpace(body.Password) || string.IsNullOrWhiteSpace(body.Username))
            {
                return Results.BadRequest(ApiResponse.Fail("email, password, and username are required."));
            }
            var result = await accounts.RegisterAsync(body.Email, body.Password, body.Username, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/resend-verification", async (CloudResendVerificationBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Email))
            {
                return Results.BadRequest(ApiResponse.Fail("email is required."));
            }
            var result = await accounts.ResendVerificationAsync(body.Email, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/login", async (CloudLoginBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Identifier) || string.IsNullOrWhiteSpace(body.Password))
            {
                return Results.BadRequest(ApiResponse.Fail("identifier and password are required."));
            }
            var (result, accountId) = await accounts.LoginAsync(body.Identifier, body.Password, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                return CloudResult(result);
            }
            var account = accountId is null ? null : FindAccount(accounts, accountId);
            return Results.Json(new CloudLoginResponse { Account = account }, AppJsonContext.Default.CloudLoginResponse);
        }).SupportNever();

        app.MapPost("/cloud/logout", async (CloudLogoutBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.AccountId))
            {
                return Results.BadRequest(ApiResponse.Fail("accountId is required."));
            }
            await accounts.LogoutAsync(body.AccountId, ct).ConfigureAwait(false);
            return Results.Ok(ApiResponse.Ok());
        }).SupportNever();

        app.MapPost("/cloud/accounts/{accountId}/activate", (string accountId, CloudAccountService accounts) =>
        {
            var result = accounts.Activate(accountId);
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/recovery/start", async (CloudRecoveryStartBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Email))
            {
                return Results.BadRequest(ApiResponse.Fail("email is required."));
            }
            var result = await accounts.StartRecoveryAsync(body.Email, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        // Called by hellonexus.com's /auth/recover page when it is open in a browser on this computer.
        app.MapPost("/cloud/recovery/link", async (CloudRecoveryLinkBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Token))
            {
                return Results.BadRequest(ApiResponse.Fail("token is required."));
            }
            var result = await accounts.LinkRecoveryAsync(body.Token, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/recovery/code", async (CloudRecoveryCodeBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Code))
            {
                return Results.BadRequest(ApiResponse.Fail("code is required."));
            }
            var result = await accounts.SubmitRecoveryCodeAsync(body.Code, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapGet("/cloud/recovery/status", (CloudAccountService accounts) =>
        {
            var status = accounts.GetRecoveryStatus();
            return Results.Json(new CloudRecoveryStatusResponse
            {
                Status = status.Status,
                RecoveryFresh = status.RecoveryFresh,
            }, AppJsonContext.Default.CloudRecoveryStatusResponse);
        }).SupportNever();

        app.MapPost("/cloud/password", async (CloudPasswordBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.NewPassword))
            {
                return Results.BadRequest(ApiResponse.Fail("newPassword is required."));
            }
            var result = await accounts.ChangePasswordAsync(body.CurrentPassword, body.NewPassword, ct).ConfigureAwait(false);
            // 202: nexus-api holds the change until the emailed link is confirmed; the UI must say so.
            if (result.Success && result.StatusCode == StatusCodes.Status202Accepted)
            {
                return Results.Json(ApiResponse.Ok(), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status202Accepted);
            }
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/username", async (CloudUsernameBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Username))
            {
                return Results.BadRequest(ApiResponse.Fail("username is required."));
            }
            var result = await accounts.ChangeUsernameAsync(body.Username, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapPatch("/cloud/account", async (CloudSetPrivateBody body, CloudAccountService accounts, CancellationToken ct) =>
        {
            var result = await accounts.SetPrivateAsync(body.IsPrivate, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        // DELETE bodies are not implicitly inferred by minimal APIs (unlike
        // POST/PUT/PATCH) - [FromBody] opts in explicitly. An unmarked complex
        // parameter here throws InvalidOperationException at route-registration
        // time, taking the whole service down.
        app.MapDelete("/cloud/account", async ([FromBody] CloudDeleteAccountBody? body, CloudAccountService accounts, CancellationToken ct) =>
        {
            var result = await accounts.DeleteAccountAsync(body?.CurrentPassword, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/avatar", async (HttpRequest req, CloudAccountService accounts, CancellationToken ct) =>
        {
            var contentType = req.ContentType ?? "";
            if (Array.IndexOf(AllowedAvatarContentTypes, contentType) < 0)
            {
                return Results.BadRequest(ApiResponse.Fail("Unsupported content type. Use image/png, image/jpeg, or image/webp."));
            }
            if (req.ContentLength is long declared && declared > MaxAvatarBytes)
            {
                return Results.BadRequest(ApiResponse.Fail("Image too large (max 5MB)."));
            }

            var (bytes, tooLarge) = await ReadBoundedAsync(req.Body, MaxAvatarBytes, ct).ConfigureAwait(false);
            if (tooLarge)
            {
                return Results.BadRequest(ApiResponse.Fail("Image too large (max 5MB)."));
            }
            if (bytes is null || bytes.Length == 0)
            {
                return Results.BadRequest(ApiResponse.Fail("Empty upload."));
            }

            var result = await accounts.UploadAvatarAsync(bytes, contentType, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
            }
            return Results.Json(new CloudAvatarResponse { Avatar = result.Value }, AppJsonContext.Default.CloudAvatarResponse);
        }).SupportNever();

        app.MapGet("/cloud/sync/status", (CloudProfileSyncService sync) =>
            Results.Json(sync.GetStatus(), AppJsonContext.Default.CloudSyncStatusResponse)).SupportNever();

        app.MapPost("/cloud/sync/now", async (CloudSyncNowBody? body, CloudProfileSyncService sync) =>
        {
            var result = await sync.TriggerNowAsync(string.IsNullOrWhiteSpace(body?.ProfileId) ? null : body.ProfileId).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/sync/library-decision", async (CloudLibraryDecisionBody body, CloudProfileSyncService sync, CancellationToken ct) =>
        {
            // The service's decision event refetches connected UIs.
            var result = await sync.ResolveLibraryDecisionAsync(body.Keep, body.AccountId, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/sync/resolve", async (CloudSyncResolveBody body, CloudProfileSyncService sync, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.ProfileId) || string.IsNullOrWhiteSpace(body.Choice))
            {
                return Results.BadRequest(ApiResponse.Fail("profileId and choice are required."));
            }
            var result = await sync.ResolveConflictAsync(body.ProfileId, body.Choice, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        // The cross-machine library: every machine on the account and what it
        // has backed up. Sync itself never pulls another machine's profile;
        // this plus /cloud/profiles/import is the only way one machine's
        // config reaches another, and it takes an explicit user choice.
        app.MapGet("/cloud/profiles/library", async (CloudProfileLibraryService library, CancellationToken ct) =>
        {
            var result = await library.GetLibraryAsync(ct).ConfigureAwait(false);
            if (!result.Success || result.Value is null)
            {
                return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
            }
            return Results.Json(result.Value, AppJsonContext.Default.CloudLibraryResponse);
        }).SupportNever();

        app.MapDelete("/cloud/profiles/{installId}/{profileId}", async (string installId, string profileId, CloudProfileLibraryService library, CancellationToken ct) =>
        {
            var result = await library.DeleteAsync(installId, profileId, ct).ConfigureAwait(false);
            return CloudResult(result);
        }).SupportNever();

        app.MapPost("/cloud/profiles/import", async (CloudImportRequest body, CloudProfileLibraryService library, MultiplexHub hub, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.InstallId) || string.IsNullOrWhiteSpace(body.ProfileId))
            {
                return Results.BadRequest(ApiResponse.Fail("installId and profileId are required."));
            }
            var result = await library.ImportAsync(body, ct).ConfigureAwait(false);
            if (!result.Success && result.ErrorCode == "profile_name_taken")
            {
                // The prompt has to name the profile that actually clashed.
                return Results.Json(
                    new CloudImportConflictResponse { Error = true, Msg = "profile_name_taken", Name = library.LastConflictName },
                    AppJsonContext.Default.CloudImportConflictResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }
            if (result.Success && library.LastImportReplacedActive)
            {
                // Replacing the profile in use changes theme/lighting/cooling
                // under connected UIs; without this the dashboard keeps the old
                // accent until the user switches profiles and back. Mirrors
                // what /profiles/import does on replace.
                PanelTopics.BroadcastPrefs(hub);
                PanelTopics.BroadcastLighting(hub);
                PanelTopics.BroadcastCooling(hub);
            }
            if (result.Success && result.PcSetup is { } setupOutcome)
            {
                return Results.Ok(new CloudImportResponse { PcSetup = setupOutcome });
            }
            return CloudResult(result);
        }).SupportNever();

        // Thin forwarder: the dashboard posts the benchmark result JSON as-is
        // (no local DTO) to the cloud leaderboard, authenticated with the
        // active account's bearer when signed in, anonymous when signed out.
        // The upstream status/body are relayed verbatim either way.
        app.MapPost("/cloud/benchmarks/submit", async (HttpRequest req, CloudAccountService accounts, ICloudApiClient api, CancellationToken ct) =>
        {
            var (bytes, tooLarge) = await ReadBoundedAsync(req.Body, MaxBenchmarkSubmitBytes, ct).ConfigureAwait(false);
            if (tooLarge)
            {
                return Results.BadRequest(ApiResponse.Fail("Benchmark submission too large."));
            }
            var rawJson = bytes is null || bytes.Length == 0 ? "{}" : Encoding.UTF8.GetString(bytes);

            var accountId = accounts.ActiveAccountId;
            var result = accountId is null
                ? await api.PostRawAsync("/benchmarks/submit", rawJson, null, ct).ConfigureAwait(false)
                : await accounts.WithAuthAsync(accountId, token => api.PostRawAsync("/benchmarks/submit", rawJson, token, ct), ct).ConfigureAwait(false);

            if (!result.Success)
            {
                return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
            }
            return RawPassthrough(result.Value!, result.StatusCode);
        }).SupportNever();

        // Removes the caller's own leaderboard entry. The body carries the
        // submitting browser's deviceId; upstream also accepts the bearer.
        app.MapDelete("/cloud/benchmarks/{id}", async (string id, HttpRequest req, CloudAccountService accounts, ICloudApiClient api, CancellationToken ct) =>
        {
            var (bytes, tooLarge) = await ReadBoundedAsync(req.Body, MaxBenchmarkDeleteBytes, ct).ConfigureAwait(false);
            if (tooLarge)
            {
                return Results.BadRequest(ApiResponse.Fail("Benchmark removal too large."));
            }
            var rawJson = bytes is null || bytes.Length == 0 ? "{}" : Encoding.UTF8.GetString(bytes);
            var path = "/benchmarks/" + Uri.EscapeDataString(id);

            var result = await ForwardDeviceRequestAsync(accounts, api, HttpMethod.Delete, path, rawJson, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
            }
            return RawPassthrough(result.Value!, result.StatusCode);
        }).SupportNever();

        // Thin forwarder for the panel games' score submission, same raw
        // passthrough shape as /cloud/benchmarks/submit: no local DTO, bearer
        // attached when signed in, anonymous otherwise, upstream status/body
        // relayed verbatim. Panel-reachable (unlike the rest of this file)
        // because Snake/Blocks submit from the Y70/monitor/phone panel
        // surfaces, not the desktop dashboard; the cloud bearer itself is
        // attached server-side and never leaves this process.
        app.MapPost("/cloud/games/scores", async (HttpRequest req, CloudAccountService accounts, ICloudApiClient api, CancellationToken ct) =>
        {
            var (bytes, tooLarge) = await ReadBoundedAsync(req.Body, MaxGameScoreSubmitBytes, ct).ConfigureAwait(false);
            if (tooLarge)
            {
                return Results.BadRequest(ApiResponse.Fail("Game score submission too large."));
            }
            var rawJson = bytes is null || bytes.Length == 0 ? "{}" : Encoding.UTF8.GetString(bytes);

            var accountId = accounts.ActiveAccountId;
            var result = accountId is null
                ? await api.PostRawAsync("/games/scores", rawJson, null, ct).ConfigureAwait(false)
                : await accounts.WithAuthAsync(accountId, token => api.PostRawAsync("/games/scores", rawJson, token, ct), ct).ConfigureAwait(false);

            if (!result.Success)
            {
                return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
            }
            return RawPassthrough(result.Value!, result.StatusCode);
        }).AllowPanel().SupportNever();

        // Read side of the same two boards. The browser cannot attach the build
        // credential, so these reads go through the service like the writes
        // above rather than straight to api.hellonexus.com; that also keeps them
        // working once the API starts requiring it. Panel-reachable for the same
        // reason the score POST is.
        app.MapGet("/cloud/benchmarks/leaderboard", async (HttpRequest req, ICloudApiClient api, CancellationToken ct) =>
            await ForwardGetAsync(api, "/benchmarks/leaderboard" + req.QueryString.Value, ct).ConfigureAwait(false))
            .AllowPanel().SupportNever();

        app.MapGet("/cloud/benchmarks/versions", async (ICloudApiClient api, CancellationToken ct) =>
            await ForwardGetAsync(api, "/benchmarks/versions", ct).ConfigureAwait(false))
            .AllowPanel().SupportNever();

        // Scales the run modal's columns; pinned to this machine's scoring version so a Mac gets portable-scoring ranges.
        app.MapGet("/cloud/benchmarks/ranges", async (Nexus.Service.Benchmarks.IBenchmarkProvider provider, ICloudApiClient api, CancellationToken ct) =>
            await ForwardGetAsync(api, "/benchmarks/ranges?scoringVersion=" + Uri.EscapeDataString(provider.ScoringVersion), ct).ConfigureAwait(false))
            .AllowPanel().SupportNever();

        app.MapGet("/cloud/games/scores", async (HttpRequest req, ICloudApiClient api, CancellationToken ct) =>
            await ForwardGetAsync(api, "/games/scores" + req.QueryString.Value, ct).ConfigureAwait(false))
            .AllowPanel().SupportNever();

        // Community FPS estimates: the dashboard resolves its rig to a signature
        // then fetches the per-game table. Same browser-cannot-sign reason to
        // proxy as the boards above.
        app.MapGet("/cloud/fps/signature", async (HttpRequest req, ICloudApiClient api, CancellationToken ct) =>
            await ForwardGetAsync(api, "/fps/signature" + req.QueryString.Value, ct).ConfigureAwait(false))
            .AllowPanel().SupportNever();

        app.MapGet("/cloud/fps/table/{sigKey}", async (string sigKey, ICloudApiClient api, CancellationToken ct) =>
            await ForwardGetAsync(api, "/fps/table/" + Uri.EscapeDataString(sigKey), ct).ConfigureAwait(false))
            .AllowPanel().SupportNever();

        // Thin forwarders for the dashboard's device-management UI: same raw
        // passthrough shape as /cloud/benchmarks/submit, no local DTO, bearer
        // attached when signed in.
        app.MapGet("/cloud/account/devices", async (CloudAccountService accounts, ICloudApiClient api, CancellationToken ct) =>
        {
            var result = await ForwardDeviceRequestAsync(accounts, api, HttpMethod.Get, "/account/devices", null, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
            }
            return RawPassthrough(result.Value!, result.StatusCode);
        }).SupportNever();

        app.MapPut("/cloud/account/devices/{installId}", async (string installId, HttpRequest req, CloudAccountService accounts, ICloudApiClient api, CancellationToken ct) =>
        {
            var (bytes, tooLarge) = await ReadBoundedAsync(req.Body, MaxDevicePutBytes, ct).ConfigureAwait(false);
            if (tooLarge)
            {
                return Results.BadRequest(ApiResponse.Fail("Device update too large."));
            }
            var rawJson = bytes is null || bytes.Length == 0 ? "{}" : Encoding.UTF8.GetString(bytes);
            var path = "/account/devices/" + Uri.EscapeDataString(installId);

            var result = await ForwardDeviceRequestAsync(accounts, api, HttpMethod.Put, path, rawJson, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
            }
            return RawPassthrough(result.Value!, result.StatusCode);
        }).SupportNever();

        app.MapDelete("/cloud/account/devices/{installId}", async (string installId, CloudAccountService accounts, ICloudApiClient api, CancellationToken ct) =>
        {
            var path = "/account/devices/" + Uri.EscapeDataString(installId);
            var result = await ForwardDeviceRequestAsync(accounts, api, HttpMethod.Delete, path, null, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
            }
            return RawPassthrough(result.Value!, result.StatusCode);
        }).SupportNever();
    }

    /// <summary>Attaches the active account's bearer when signed in; forwards anonymously otherwise, leaving upstream to reject with its own status.</summary>
    private static Task<CloudApiResult<CloudRawResponse>> ForwardDeviceRequestAsync(
        CloudAccountService accounts, ICloudApiClient api, HttpMethod method, string path, string? rawJsonBody, CancellationToken ct)
    {
        var accountId = accounts.ActiveAccountId;
        return accountId is null
            ? api.SendRawAsync(method, path, rawJsonBody, null, ct)
            : accounts.WithAuthAsync(accountId, token => api.SendRawAsync(method, path, rawJsonBody, token, ct), ct);
    }

    /// <summary>Reads a request body up to maxBytes, checking the running total after every chunk so a chunked upload (no Content-Length) never buffers unbounded memory before the size check runs.</summary>
    internal static async Task<(byte[]? Bytes, bool TooLarge)> ReadBoundedAsync(Stream source, long maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return (null, true);
            }
            await ms.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return (ms.ToArray(), false);
    }

    private static CloudAccountSummaryDto? FindAccount(CloudAccountService accounts, string accountId)
    {
        foreach (var a in accounts.ListAccounts())
        {
            if (a.AccountId == accountId)
            {
                return a;
            }
        }
        return null;
    }

    private static IResult CloudResult(CloudActionResult result)
    {
        if (result.Success)
        {
            return Results.Ok(ApiResponse.Ok());
        }
        return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline, result.ErrorRetryAt, result.ErrorEmail);
    }

    private static IResult CloudResult<T>(CloudApiResult<T> result)
    {
        if (result.Success)
        {
            return Results.Ok(ApiResponse.Ok());
        }
        return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline, result.ErrorRetryAt, result.ErrorEmail);
    }

    /// <summary>Anonymous GET passthrough: upstream status and body relayed verbatim.</summary>
    private static async Task<IResult> ForwardGetAsync(ICloudApiClient api, string path, CancellationToken ct)
    {
        var result = await api.SendRawAsync(HttpMethod.Get, path, null, null, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return CloudApiFailure(result.StatusCode, result.ErrorCode, result.ErrorMessage, result.Offline);
        }
        return RawPassthrough(result.Value!, result.StatusCode);
    }

    /// <summary>Kestrel throws if a body is written under 204/205/304, so those relay bodyless.</summary>
    private static IResult RawPassthrough(CloudRawResponse raw, int statusCode)
    {
        return statusCode is 204 or 205 or 304
            ? Results.StatusCode(statusCode)
            : Results.Text(raw.Body, raw.ContentType, statusCode: statusCode);
    }

    private static IResult CloudApiFailure(int statusCode, string? errorCode, string? errorMessage, bool offline, string? retryAt = null, string? email = null)
    {
        var msg = offline
            ? "Could not reach the Nexus cloud."
            : !string.IsNullOrEmpty(errorCode) ? errorCode
            : !string.IsNullOrEmpty(errorMessage) ? errorMessage
            : "Request failed.";
        var status = statusCode is >= 400 and < 600 ? statusCode : StatusCodes.Status502BadGateway;
        if (!string.IsNullOrEmpty(retryAt) || !string.IsNullOrEmpty(email))
        {
            return Results.Json(new CloudFailureResponse { Error = true, Msg = msg, RetryAt = retryAt, Email = email }, AppJsonContext.Default.CloudFailureResponse, statusCode: status);
        }
        return Results.Json(ApiResponse.Fail(msg), AppJsonContext.Default.ApiResponse, statusCode: status);
    }
}
