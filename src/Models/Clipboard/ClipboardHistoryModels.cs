using System.Collections.Generic;

namespace Nexus.Service.Models.Clipboard;

/// <summary>
/// Wire payload of <c>GET /clipboard/history</c> and the <c>clipboard-history</c>
/// topic. Never persisted: the history lives in memory only.
/// </summary>
public sealed class ClipboardHistoryPayload
{
    public bool Supported { get; set; }
    public bool Paused { get; set; }
    public List<ClipboardHistoryItem> Items { get; set; } = new();
}

public sealed class ClipboardHistoryItem
{
    public string Id { get; set; } = "";

    /// <summary>"text", "image" or "files".</summary>
    public string Kind { get; set; } = "";

    /// <summary>ISO 8601 UTC.</summary>
    public string CopiedAt { get; set; } = "";

    /// <summary>Text kind: the first characters of the text, for display.</summary>
    public string? Text { get; set; }
    public int? CharCount { get; set; }
    public bool? Truncated { get; set; }
    public ClipboardImageInfo? Image { get; set; }
    public List<ClipboardFileInfo>? Files { get; set; }

    /// <summary>False when a tap cannot re-copy the item (oversized image, no file left on disk).</summary>
    public bool Available { get; set; }
}

public sealed class ClipboardImageInfo
{
    public int Width { get; set; }
    public int Height { get; set; }
    public bool TooLarge { get; set; }
}

public sealed class ClipboardFileInfo
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public bool Exists { get; set; }
}

/// <summary>Body of <c>PUT /clipboard/history/paused</c>.</summary>
public sealed class ClipboardPausedBody
{
    public bool Paused { get; set; }
}

/// <summary>4xx body of the clipboard history routes: <c>error</c> is a stable code, <c>msg</c> is display text.</summary>
public sealed class ClipboardHistoryError
{
    public string Error { get; set; } = "";
    public string Msg { get; set; } = "";
}
