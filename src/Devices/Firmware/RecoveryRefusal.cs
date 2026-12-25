namespace Nexus.Service.Devices.Firmware;

/// <summary>Machine codes for a refused POST /devices/firmware/recover or /recover-again (FlashStartResponse.Reason).</summary>
public static class RecoveryRefusal
{
    /// <summary>Another flash is running.</summary>
    public const string Busy = "busy";
    /// <summary>The device type is not one the stranded board or the last pick offers, or the request is incomplete.</summary>
    public const string NotCandidate = "notCandidate";
    public const string VersionNotLatest = "versionNotLatest";
    /// <summary>Recover-again with no recovery remembered.</summary>
    public const string NoPick = "noPick";
    /// <summary>No identified stranded device (recover), or the recovered device is not running its chosen image (recover-again).</summary>
    public const string NotConnected = "notConnected";
    public const string SerialMismatch = "serialMismatch";
    public const string SerialUnknown = "serialUnknown";
    /// <summary>More than one board of the chosen type is connected.</summary>
    public const string MultipleBoards = "multipleBoards";
    /// <summary>More than one device is in update mode.</summary>
    public const string MultipleInDfu = "multipleInDfu";
    /// <summary>A device is already in update mode (recover-again).</summary>
    public const string AlreadyInDfu = "alreadyInDfu";
    /// <summary>No bundled image for the requested type and version.</summary>
    public const string NoImage = "noImage";
    /// <summary>dfu-util is not installed.</summary>
    public const string ToolMissing = "toolMissing";
}
