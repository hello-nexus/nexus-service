using System;
using System.Threading.Tasks;
using Nexus.Service.Models.Clipboard;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>Result of a history operation: the updated payload, or a stable error code with the HTTP status the route returns.</summary>
public sealed record ClipboardHistoryOutcome(ClipboardHistoryPayload Payload, string? Error = null, string? Msg = null, int Status = 200)
{
    public bool Ok => Error is null;
}

/// <summary>
/// The clipboard history as the routes see it. One implementation owns the store
/// in this process; on Windows service mode another forwards to the user-session
/// helper that owns it.
/// </summary>
public interface IClipboardHistory
{
    /// <summary>Raised after any change to the payload (items, pause flag, support).</summary>
    event Action? Changed;

    Task<ClipboardHistoryPayload> GetAsync();
    Task<byte[]?> GetThumbnailAsync(string id);
    Task<ClipboardHistoryOutcome> CopyAsync(string id);
    Task<ClipboardHistoryOutcome> RemoveAsync(string id);
    Task<ClipboardHistoryOutcome> ClearAsync();
    Task<ClipboardHistoryOutcome> SetPausedAsync(bool paused);
}

public static class ClipboardHistoryErrors
{
    public const string NotFound = "notFound";
    public const string TooLarge = "tooLarge";
    public const string MissingFiles = "missingFiles";
    public const string Failed = "copyFailed";
    public const string Unsupported = "unsupported";
}
