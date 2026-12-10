using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Cloud;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>
/// The dashboard's Billing tab: each /cloud/billing/x call goes to nexus-api's
/// /billing/x as the active account, and the cloud's status and body come back
/// untouched, with one exception: no cloud session, local or as the cloud
/// reports it, answers forbidden with the no_session code. Desktop bearer
/// only. A failure that never reached the cloud answers in the cloud's own
/// error shape, so the page reads one format.
/// </summary>
public static class CloudBillingRoutes
{
    private const long MaxBodyBytes = 16 * 1024;

    public static void MapCloudBillingEndpoints(this WebApplication app)
    {
        MapGet(app, CloudBillingService.Config);
        MapGet(app, CloudBillingService.Me);
        MapGet(app, CloudBillingService.Invoices);
        MapPost(app, CloudBillingService.Checkout);
        MapPost(app, CloudBillingService.Cancel);
        MapPost(app, CloudBillingService.Resume);
        MapPost(app, CloudBillingService.Withdraw);
        MapPost(app, CloudBillingService.PaymentMethod);
    }

    private static void MapGet(WebApplication app, string name) =>
        app.MapGet("/cloud/billing/" + name, async (CloudBillingService billing, CancellationToken ct) =>
            Relay(await billing.ForwardAsync(HttpMethod.Get, name, null, ct).ConfigureAwait(false)));

    private static void MapPost(WebApplication app, string name) =>
        app.MapPost("/cloud/billing/" + name, async (HttpRequest req, CloudBillingService billing, CancellationToken ct) =>
        {
            var (bytes, tooLarge) = await CloudRoutes.ReadBoundedAsync(req.Body, MaxBodyBytes, ct).ConfigureAwait(false);
            if (tooLarge)
            {
                return Error(StatusCodes.Status413PayloadTooLarge, "body_too_large", "Request body too large.");
            }
            var body = bytes is null || bytes.Length == 0 ? null : Encoding.UTF8.GetString(bytes);
            return Relay(await billing.ForwardAsync(HttpMethod.Post, name, body, ct).ConfigureAwait(false));
        });

    private static IResult Relay(CloudApiResult<CloudRawResponse> result)
    {
        // The dashboard reads an unauthorized answer from the service as its own pairing token being refused and
        // pairs again. A missing or ended cloud session is a different thing, so it never leaves with that status.
        if (!result.Offline && result.StatusCode == StatusCodes.Status401Unauthorized)
        {
            return Error(StatusCodes.Status403Forbidden, "no_session", "Not logged in.");
        }
        if (result.Success && result.Value is not null)
        {
            return CloudRoutes.RawPassthrough(result.Value, result.StatusCode);
        }
        if (result.Offline)
        {
            return Error(StatusCodes.Status502BadGateway, "offline", "Could not reach the Nexus cloud.");
        }
        var status = result.StatusCode is >= 400 and < 600 ? result.StatusCode : StatusCodes.Status502BadGateway;
        return Error(status, result.ErrorCode ?? "request_failed", result.ErrorMessage ?? "Request failed.");
    }

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new CloudErrorBody { Code = code, Message = message }, AppJsonContext.Default.CloudErrorBody, statusCode: status);
}
