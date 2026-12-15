using Microsoft.AspNetCore.Http;
using Nexus.Service.Models.Lighting;
using Nexus.Service.Models.Profiles;

namespace Nexus.Service.Auth;

/// <summary>
/// Central support-lane response redaction. Strips Never-class personal data
/// (Deck layouts/actions, macros, update/conflict prefs, OS user SID/name,
/// cloud account IDs, and customer geolocation) from responses returned on
/// View/Change routes when a request is authenticated as a support session.
/// Non-support callers receive the unmodified response.
/// </summary>
public static class SupportResponseRedactor
{
    public static ListProfilesResponse Redact(HttpContext ctx, ListProfilesResponse response)
    {
        if (!SupportSessionContext.TryGetPrincipal(ctx, out _))
            return response;

        response.ForAccountId = null;
        response.LibraryDecisionAccountId = null;
        response.Assignments = null;
        response.Session = null;
        return response;
    }

    public static SwitchProfileResponse Redact(HttpContext ctx, SwitchProfileResponse response)
    {
        if (!SupportSessionContext.TryGetPrincipal(ctx, out _))
            return response;

        // Omit Prefs entirely so Panel.DashboardLayout (Deck actions/paths/text),
        // DashboardPresets, Update prefs, and Ui conflict auto-kill flags never leave the lane.
        response.Prefs = null;
        return response;
    }

    public static ProfileAssignedToOtherResponse Redact(HttpContext ctx, ProfileAssignedToOtherResponse response)
    {
        if (!SupportSessionContext.TryGetPrincipal(ctx, out _))
            return response;

        // Strip Windows SID and OS account display name.
        response.AssignedTo = null;
        return response;
    }

    public static BrightnessScheduleBody Redact(HttpContext ctx, BrightnessScheduleBody response)
    {
        if (!SupportSessionContext.TryGetPrincipal(ctx, out _))
            return response;

        // Strip customer physical location (lat/lon/label/country code) from View and Change responses.
        response.Location = null;
        if (response.Sun is not null)
        {
            response.Sun.ResolvedLocation = null;
            response.Sun.AutoLocation = null;
        }
        return response;
    }
}
