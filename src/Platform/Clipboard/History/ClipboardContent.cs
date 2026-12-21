using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Nexus.Service.Transfer;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>One captured clipboard payload. Immutable; the store never mutates a value it holds.</summary>
internal abstract class ClipboardContent
{
    /// <summary>Equality key for dedupe: two captures with the same key are the same item.</summary>
    public abstract string Key { get; }

    /// <summary>Approximate resident bytes, charged against the history memory budget.</summary>
    public abstract long ByteSize { get; }
}

internal sealed class TextContent : ClipboardContent
{
    public TextContent(string text, int originalLength, bool truncated)
    {
        Text = text;
        OriginalLength = originalLength;
        Truncated = truncated;
        Key = "t:" + ClipboardHash.Of(Encoding.UTF8.GetBytes(text));
    }

    public string Text { get; }
    public int OriginalLength { get; }
    public bool Truncated { get; }
    public override string Key { get; }
    public override long ByteSize => (long)Text.Length * 2;

    /// <summary>Applies the per-item character cap. Never splits a surrogate pair.</summary>
    public static TextContent From(string raw, int maxChars = TransferInbox.MaxClipboardChars)
    {
        if (raw.Length <= maxChars)
        {
            return new TextContent(raw, raw.Length, false);
        }
        var cut = maxChars;
        if (char.IsHighSurrogate(raw[cut - 1]))
        {
            cut--;
        }
        return new TextContent(raw[..cut], raw.Length, true);
    }
}

internal sealed class FilesContent : ClipboardContent
{
    public FilesContent(IReadOnlyList<string> paths, bool wasCut)
    {
        Paths = paths;
        WasCut = wasCut;
        Key = "f:" + string.Join('\n', paths);
    }

    public IReadOnlyList<string> Paths { get; }

    /// <summary>The source marked the files as a move. Informational only: a re-copy is always a copy.</summary>
    public bool WasCut { get; }

    public override string Key { get; }

    public override long ByteSize
    {
        get
        {
            long chars = 0;
            foreach (var p in Paths)
            {
                chars += p.Length;
            }
            return chars * 2;
        }
    }
}

internal sealed class ImageContent : ClipboardContent
{
    public ImageContent(int width, int height, byte[]? png, byte[] thumbnail, bool tooLarge, string hash)
    {
        Width = width;
        Height = height;
        Png = png;
        Thumbnail = thumbnail;
        TooLarge = tooLarge;
        Key = "i:" + hash;
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Full compressed image; null when <see cref="TooLarge"/> (only the thumbnail is kept).</summary>
    public byte[]? Png { get; }
    public byte[] Thumbnail { get; }
    public bool TooLarge { get; }
    public override string Key { get; }
    public override long ByteSize => (Png?.Length ?? 0) + Thumbnail.Length;
}

internal static class ClipboardHash
{
    public static string Of(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data));
}
