using Nexus.Service.Platform.Clipboard.History;

namespace Nexus.Service.Tests.Clipboard;

/// <summary>In-memory clipboard for the history tests: records writes, hands out a change counter like the OS does.</summary>
internal sealed class FakeClipboardSurface : IClipboardSurface
{
    public bool Supported { get; set; } = true;
    public long Token { get; set; } = 1;
    public ClipboardContent? Current { get; set; }
    public int ReadCount { get; private set; }
    public List<ClipboardContent> Writes { get; } = new();
    public bool WriteFails { get; set; }
    public Action? Changed { get; private set; }

    public bool IsSupported => Supported;
    public void Start(Action changed) => Changed = changed;
    public long ChangeToken() => Token;

    public ClipboardContent? Read()
    {
        ReadCount++;
        return Current;
    }

    public long Write(ClipboardContent content)
    {
        if (WriteFails)
        {
            return -1;
        }
        Writes.Add(content);
        Current = content;
        Token++;
        return Token;
    }

    /// <summary>Simulates another program copying: counter moves, content changes, listener fires.</summary>
    public void CopyExternally(ClipboardContent content)
    {
        Current = content;
        Token++;
        Changed?.Invoke();
    }

    public void Dispose() { }
}

internal static class Content
{
    public static TextContent Text(string text) => TextContent.From(text);

    public static FilesContent Files(params string[] paths) => new(paths, false);

    public static ImageContent Image(string tag, int pngBytes = 10, int thumbBytes = 4, bool tooLarge = false)
        => new(8, 6, tooLarge ? null : new byte[pngBytes], new byte[thumbBytes], tooLarge, tag);
}
