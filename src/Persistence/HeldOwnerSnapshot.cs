namespace Nexus.Service.Persistence;

/// <summary>The owner's profile-scoped state as it was when a hold began, written next to its profile file so a restart can restore it without trusting live settings.</summary>
public sealed class HeldOwnerSnapshot
{
    public string OwnerAccountId { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public NexusSettings Snapshot { get; set; } = new();
}
