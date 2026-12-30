using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Auth;
using Nexus.Service.Deck;
using Nexus.Service.Models;
using Nexus.Service.Serialization;

namespace Nexus.Service.Routes;

/// <summary>The 403 that asks whether an imported file's privileged actions are kept or dropped.</summary>
public sealed class DeckImportPrivilegedResponse
{
    public bool Error { get; set; } = true;
    public string Msg { get; set; } = "deck_action_requires_desktop";
    public List<string> Privileged { get; set; } = new();
}

/// <summary>
/// The privileged-action decision every import that brings deck keys goes through:
/// <c>privileged=keep|drop|ask</c>, absent means drop so an older client never fails. <c>allowPrivileged=1</c> reads as keep.
/// </summary>
internal static class DeckImportPrivilege
{
    /// <summary>The response to return instead of importing, or null with <paramref name="drop"/> saying whether to strip first.</summary>
    public static IResult? Check(HttpContext ctx, TokenService tokens, IEnumerable<DeckAction> privileged, out bool drop)
    {
        var choice = ctx.Request.Query["privileged"].ToString();
        if (choice.Length == 0 && ctx.Request.Query["allowPrivileged"] == "1")
        {
            choice = "keep";
        }
        drop = false;
        if (choice == "keep")
        {
            return ServiceTokenRequests.HasServiceToken(ctx, tokens) && !RemoteAssistRequest.IsRepMarked(ctx)
                ? null
                : Results.Json(ApiResponse.Fail("deck_action_requires_desktop"), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status403Forbidden);
        }
        if (choice != "ask")
        {
            drop = true;
            return null;
        }
        var kinds = privileged.Select(DeckLayoutPolicy.PrivilegedKind).Distinct().ToList();
        return kinds.Count == 0
            ? null
            : Results.Json(
                new DeckImportPrivilegedResponse { Privileged = kinds },
                AppJsonContext.Default.DeckImportPrivilegedResponse,
                statusCode: StatusCodes.Status403Forbidden);
    }
}
