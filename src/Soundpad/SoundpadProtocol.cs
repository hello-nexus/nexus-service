using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;

namespace Nexus.Service.Soundpad;

public sealed class SoundpadSound
{
    /// <summary>1-based position in Soundpad's "All sounds" list.</summary>
    public int Index { get; set; }
    public string Title { get; set; } = "";
    /// <summary>The sound's file path.</summary>
    public string Url { get; set; } = "";
    public string? Duration { get; set; }
}

/// <summary>
/// Soundpad remote control (pipe <c>\\.\pipe\sp_remote_control</c>): one UTF-8
/// request, one reply. A reply starting with "R-" is a status code (R-200 ok);
/// anything else is content.
/// </summary>
public static class SoundpadProtocol
{
    public const string PipeName = "sp_remote_control";
    public const string StopCommand = "DoStopSound()";
    public const string SoundlistCommand = "GetSoundlist()";

    /// <summary>Plays on the microphone (others hear it) and the speakers; lowercase bools match Leppsoft's reference client.</summary>
    public static string PlayCommand(int index) => string.Create(CultureInfo.InvariantCulture, $"DoPlaySound({index}, true, true)");

    public static string SoundAtCommand(int index) => string.Create(CultureInfo.InvariantCulture, $"GetSoundlist({index},{index})");

    public static bool IsSuccess(string? reply) => reply is not null && reply.StartsWith("R-200", StringComparison.Ordinal);

    /// <summary>Null when the reply is a status code or not a soundlist.</summary>
    public static List<SoundpadSound>? ParseSoundlist(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply) || reply.StartsWith("R-", StringComparison.Ordinal))
        {
            return null;
        }
        var sounds = new List<SoundpadSound>();
        try
        {
            using var reader = XmlReader.Create(new StringReader(reply), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var sawRoot = false;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }
                if (reader.Name == "Soundlist")
                {
                    sawRoot = true;
                    continue;
                }
                if (reader.Name != "Sound" || !int.TryParse(reader.GetAttribute("index"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                {
                    continue;
                }
                var url = reader.GetAttribute("url") ?? "";
                var title = reader.GetAttribute("title");
                sounds.Add(new SoundpadSound
                {
                    Index = index,
                    Url = url,
                    Title = string.IsNullOrWhiteSpace(title) ? FileStem(url) : title,
                    Duration = reader.GetAttribute("duration"),
                });
            }
            return sawRoot ? sounds : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    // Soundpad paths are Windows paths; Path on the Mac/Linux build does not split on '\'.
    private static string FileStem(string url)
    {
        var name = url[(url.LastIndexOfAny(['\\', '/']) + 1)..];
        var dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    /// <summary>
    /// The index to play for a key bound to <paramref name="index"/> and file
    /// <paramref name="url"/>: the stored index while it still holds that file,
    /// else wherever the file moved to, else null (the sound was removed).
    /// An empty url trusts the index.
    /// </summary>
    public static int? Resolve(int index, string? url, IReadOnlyList<SoundpadSound> sounds)
    {
        if (string.IsNullOrEmpty(url))
        {
            return index;
        }
        foreach (var s in sounds)
        {
            if (s.Index == index && string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }
        foreach (var s in sounds)
        {
            if (string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase))
            {
                return s.Index;
            }
        }
        return null;
    }
}
