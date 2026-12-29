using System.Collections.Generic;
using Nexus.Service.Persistence;

namespace Nexus.Service.Models.Profiles;

public class ListProfilesResponse : ApiResponse
{
    public List<ProfileEntry> Profiles { get; set; } = new();
    public string ActiveId { get; set; } = "";

    /// <summary>Set, with an empty list, while the signed-in account has not yet decided about a library that belongs to another account.</summary>
    public string? LibraryDecisionAccountId { get; set; }

    /// <summary>True, with an empty list, while a library swap has not finished (a hand-over that is still being applied or is stuck); the list returns on its own once it does.</summary>
    public bool LibraryRestorePending { get; set; }

    /// <summary>The account this answer was computed for, so a client can tell a list fetched before a sign-in from one fetched after.</summary>
    public string? ForAccountId { get; set; }

    /// <summary>Omitted for non-desktop callers.</summary>
    public List<ProfileAssignmentDto>? Assignments { get; set; }
    /// <summary>Omitted for non-desktop callers.</summary>
    public SessionUserDto? Session { get; set; }
}

public sealed class ProfileAssignmentDto
{
    public string ProfileId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>False when the login no longer resolves on this PC; <see cref="DisplayName"/> is then the cached label.</summary>
    public bool AccountAvailable { get; set; }
}

public sealed class SessionUserDto
{
    public bool Supported { get; set; }
    public string UserId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool IsAdmin { get; set; }
    /// <summary>Always written, null when the login has no assignment.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public string? AssignedProfileId { get; set; }
}

public sealed class SessionAccountDto
{
    public string UserId { get; set; } = "";
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool IsAdmin { get; set; }
}

public sealed class SessionAccountsResponse : ApiResponse
{
    public List<SessionAccountDto> Accounts { get; set; } = new();
}

public sealed class SetAssignmentBody
{
    public string UserId { get; set; } = "";
    /// <summary>When the login already holds another profile, drop that assignment and set this one in one step instead of answering 409.</summary>
    public bool Move { get; set; }
}

public sealed class AssignedToDto
{
    public string UserId { get; set; } = "";
    public string DisplayName { get; set; } = "";
}

/// <summary>403 body of a switch to a profile assigned to someone else.</summary>
public sealed class ProfileAssignedToOtherResponse : ApiResponse
{
    public AssignedToDto? AssignedTo { get; set; }
}

/// <summary>409 body when the login already holds another profile.</summary>
public sealed class UserAlreadyAssignedResponse : ApiResponse
{
    public string ProfileId { get; set; } = "";
}

public class ProfileResponse : ApiResponse
{
    public ProfileEntry? Profile { get; set; }

    /// <summary>What an import did with a PC setup in the bundle: "applied", "applied_unknown_machine" (the file names no machine) or "skipped_other_machine" or "skipped_new_profile" (a file imported as a new profile never touches the machine setup). Null when the bundle carried none.</summary>
    public string? PcSetup { get; set; }

    /// <summary>What an import did with the lighting wiring in the file. Null when the file carried none.</summary>
    public WiringImportOutcome? Wiring { get; set; }
}

public sealed class WiringImportOutcome
{
    /// <summary>"applied" (a replace), or "filled" (a new profile: only devices with no wiring on this PC took the file's).</summary>
    public string Outcome { get; set; } = "applied";
    /// <summary>Devices whose wiring was restored or filled in.</summary>
    public int Restored { get; set; }
    /// <summary>Present devices a new-profile import left alone because they already have wiring.</summary>
    public List<string> Kept { get; set; } = new();
    /// <summary>Devices the file covers that this PC does not show, so they were skipped.</summary>
    public List<string> Absent { get; set; } = new();
    /// <summary>Devices on this PC whose wiring in the file is malformed, so they kept theirs.</summary>
    public List<string> Invalid { get; set; } = new();
}

public class SwitchProfileResponse : ApiResponse
{
    public string Switched { get; set; } = "";
    public Preferences? Prefs { get; set; }
}

public class CreateProfileBody
{
    public string Name { get; set; } = "";
}

public class RenameProfileBody
{
    public string Name { get; set; } = "";
}

public class ImportProfileBody
{
    public string Name { get; set; } = "";
    public NexusSettings? Data { get; set; }
}

public sealed class ProfileExport
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string? Name { get; set; }
    public NexusSettings? Settings { get; set; }

    /// <summary>The profile's app data as <c>{ appId: { key: data } }</c>. Absent in a legacy export and in the settings payload of a cloud backup.</summary>
    public Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>>? AppData { get; set; }

    /// <summary>One-way digest (<c>PcSetupBackup.MachineDigest</c>) of the install id of the machine a profile FILE was exported on, so an import can tell its own machine's file from another's without the file carrying the id. Absent in a cloud payload and in older files.</summary>
    public string? InstallDigest { get; set; }

    /// <summary>This PC's lighting wiring, in a profile FILE only: device ids can name serials, so a cloud payload or a support rep's export never carries it.</summary>
    public DeviceWiring? DeviceWiring { get; set; }
}

/// <summary>Response of <c>POST /profiles/import/inspect</c>; nothing is written.</summary>
public sealed class ProfileInspectResponse : ApiResponse
{
    public string Name { get; set; } = "";
    public List<string> AppIds { get; set; } = new();

    /// <summary>"json" for a bundle or a legacy bare JSON file, "archive" for a legacy zip.</summary>
    public string Format { get; set; } = "json";
}

public class SharingResponse : ApiResponse
{
    public string? PrimaryProfileId { get; set; }
    public List<string> SharedCategories { get; set; } = new();
    public List<string> AllCategories { get; set; } = new();
    /// <summary>Preset count per category id for the active profile (lighting layout presets, Stream Deck presets across every deck). Categories with no preset concept report 0.</summary>
    public Dictionary<string, int> Counts { get; set; } = new();
}

public class SetPrimaryBody
{
    public string ProfileId { get; set; } = "";
}

public class SetCategorySharedBody
{
    public string Category { get; set; } = "";
    public bool Shared { get; set; }
}
