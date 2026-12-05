using System.Collections.Generic;

namespace Nexus.Service.Persistence;

public sealed class ProfileManifest
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string ActiveProfileId { get; set; } = "";
    public List<ProfileEntry> Profiles { get; set; } = new();
}

/// <summary>One profile bound to one OS login. <see cref="DisplayName"/> is a cached label for when the account no longer resolves.</summary>
public sealed class ProfileAssignment
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string UserId { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string DisplayName { get; set; } = "";
}

public sealed class ProfileEntry
{
    /// <summary>Fields written by a newer build that this one does not know; kept so a save does not drop them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}
