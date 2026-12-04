using System.Collections.Generic;

namespace Nexus.Service.Persistence;

public sealed class ProfileManifest
{
    public string ActiveProfileId { get; set; } = "";
    public List<ProfileEntry> Profiles { get; set; } = new();
}

/// <summary>One profile bound to one OS login. <see cref="DisplayName"/> is a cached label for when the account no longer resolves.</summary>
public sealed class ProfileAssignment
{
    public string UserId { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public string DisplayName { get; set; } = "";
}

public sealed class ProfileEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}
