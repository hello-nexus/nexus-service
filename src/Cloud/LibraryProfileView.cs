using System;
using System.Collections.Generic;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;

namespace Nexus.Service.Cloud;

/// <summary>The one place non-HTTP surfaces (the tray menu, the helper's switch request) list and switch local profiles under the library decision.</summary>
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

    /// <summary>The profile ids locked to another login, empty while the library is hidden so no ids or owner names leave with it.</summary>
    public static Dictionary<string, string> LockedProfiles(IConfigStore store, Func<Dictionary<string, string>> locked) =>
        CloudLibraryOwnership.IsHidden(store) ? new Dictionary<string, string>() : locked();

    /// <summary>Switches profile; false means the library is pending a decision.</summary>
    public static bool TrySwitch(ProfileManager profiles, IConfigStore store, string profileId, string source)
    {
        try
        {
            profiles.SwitchProfile(profileId, source);
        }
        catch (LibraryDecisionPendingException)
        {
            return false;
        }
        return true;
    }
}
