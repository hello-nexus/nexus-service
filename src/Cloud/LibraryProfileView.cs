using System;
using System.Collections.Generic;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;

namespace Nexus.Service.Cloud;

/// <summary>
/// The one place non-HTTP surfaces (the Windows tray menu, the helper's switch request) read and
/// change the local profile list, so each honors the library decision the same way the routes do.
/// </summary>
public static class LibraryProfileView
{
    /// <summary>The profiles to show, or an empty list while the library belongs to another account.</summary>
    public static (List<ProfileEntry> Profiles, string ActiveId) Visible(ProfileManager profiles, IConfigStore store)
    {
        if (CloudLibraryOwnership.IsHidden(store))
        {
            return (new List<ProfileEntry>(), "");
        }
        var manifest = profiles.GetManifest();
        return (manifest.Profiles, manifest.ActiveProfileId);
    }

    /// <summary>Switches profile unless the library is pending a decision. False means refused.</summary>
    public static bool TrySwitch(ProfileManager profiles, IConfigStore store, string profileId)
    {
        if (CloudLibraryOwnership.IsHidden(store))
        {
            return false;
        }
        try
        {
            profiles.SwitchProfile(profileId);
        }
        catch (InvalidOperationException ex) when (ex.Message == "library_decision_pending")
        {
            return false;
        }
        return true;
    }
}
