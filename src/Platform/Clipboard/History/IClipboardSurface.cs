using System;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// The user's clipboard as one platform sees it. Implementations run where the
/// user's clipboard is visible: the user-session helper on Windows (the service
/// is SYSTEM in session 0), the service itself on macOS (LaunchAgent) and on
/// Linux (root daemon, reaching the session user's clipboard tools through
/// <c>LinuxSession</c>).
/// </summary>
internal interface IClipboardSurface : IDisposable
{
    /// <summary>False when the platform cannot read the clipboard (missing tool, no session).</summary>
    bool IsSupported { get; }

    /// <summary>Starts watching; <paramref name="changed"/> may fire on any thread, more than once per copy.</summary>
    void Start(Action changed);

    /// <summary>The OS clipboard change counter, or -1 when the platform has none.</summary>
    long ChangeToken();

    /// <summary>Reads the current clipboard into one history item, or null when it is empty, private or an unsupported format.</summary>
    ClipboardContent? Read();

    /// <summary>Replaces the clipboard with the content (files as a copy, never a move). Returns the change token after the write, or -1 on failure.</summary>
    long Write(ClipboardContent content);
}

/// <summary>Always unsupported: platforms without a clipboard reader.</summary>
internal sealed class NullClipboardSurface : IClipboardSurface
{
    public bool IsSupported => false;
    public void Start(Action changed) { }
    public long ChangeToken() => -1;
    public ClipboardContent? Read() => null;
    public long Write(ClipboardContent content) => -1;
    public void Dispose() { }
}
