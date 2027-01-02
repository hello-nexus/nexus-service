using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nexus.Service.Deck;

/// <summary>A hotkey key's default face; a port of nexus-web hotkeyCombo.ts hotkeyFace. Keep in sync with that file.</summary>
public static class DeckHotkeyFace
{
    private static readonly string[] ModOrder = { "Ctrl", "Alt", "Shift", "Meta" };

    private static readonly Dictionary<string, string> ModAlias = new(StringComparer.Ordinal)
    {
        ["ctrl"] = "Ctrl", ["control"] = "Ctrl", ["alt"] = "Alt", ["option"] = "Alt", ["opt"] = "Alt", ["shift"] = "Shift",
        ["meta"] = "Meta", ["cmd"] = "Meta", ["command"] = "Meta", ["win"] = "Meta", ["super"] = "Meta",
    };

    private static readonly Dictionary<string, string> KeyAlias = new(StringComparer.Ordinal)
    {
        ["esc"] = "escape", ["return"] = "enter", ["del"] = "delete",
    };

    private static readonly Dictionary<string, string> MacMods = new(StringComparer.Ordinal)
    {
        ["Ctrl"] = "⌃", ["Alt"] = "⌥", ["Shift"] = "⇧", ["Meta"] = "⌘",
    };

    private static readonly Dictionary<string, string> MacKeys = new(StringComparer.Ordinal)
    {
        ["escape"] = "⎋", ["enter"] = "↩", ["tab"] = "⇥", ["backspace"] = "⌫", ["delete"] = "⌦",
        ["pageup"] = "⇞", ["pagedown"] = "⇟", ["home"] = "↖", ["end"] = "↘",
    };

    private static readonly Dictionary<string, string> Arrows = new(StringComparer.Ordinal)
    {
        ["up"] = "↑", ["down"] = "↓", ["left"] = "←", ["right"] = "→",
    };

    private static readonly HashSet<string> WordKeys = new(StringComparer.Ordinal)
    {
        "escape", "enter", "tab", "backspace", "delete", "insert", "space", "pageup", "pagedown", "home", "end", "printscreen",
    };

    private static readonly Dictionary<string, string> NumpadSymbols = new(StringComparer.Ordinal)
    {
        ["numpadadd"] = "+", ["numpadsubtract"] = "-", ["numpadmultiply"] = "*", ["numpaddivide"] = "/", ["numpaddecimal"] = ".", ["numpadequal"] = "=",
    };

    /// <summary>The key a keypad digit or Decimal acts as with Num Lock off; keypad 5 has none and sends nothing.</summary>
    private static readonly Dictionary<string, string?> NumpadNav = new(StringComparer.Ordinal)
    {
        ["numpad0"] = "insert", ["numpad1"] = "end", ["numpad2"] = "down", ["numpad3"] = "pagedown", ["numpad4"] = "left", ["numpad5"] = null,
        ["numpad6"] = "right", ["numpad7"] = "home", ["numpad8"] = "up", ["numpad9"] = "pageup", ["numpaddecimal"] = "delete",
    };

    private static readonly Regex NumpadDigit = new("^numpad[0-9]$", RegexOptions.Compiled);

    /// <summary>The host platform name the face is formatted for ("macos", "linux", "windows").</summary>
    public static string HostPlatform => OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : "windows";

    /// <summary>One line per modifier (one line of glyphs on macOS) and the key; null when the combo does not parse. <paramref name="word"/> maps a key name (ctrl, enter, numlock...) to its UI-language label.</summary>
    public static (IReadOnlyList<string> Mods, string Key)? For(string? combo, string platform, Func<string, string> word)
    {
        if (string.IsNullOrEmpty(combo))
        {
            return null;
        }
        var mods = new HashSet<string>(StringComparer.Ordinal);
        string? key = null;
        foreach (var raw in combo.Split('+'))
        {
            var token = raw.Trim().ToLowerInvariant();
            if (token.Length == 0)
            {
                return null;
            }
            if (ModAlias.TryGetValue(token, out var mod))
            {
                mods.Add(mod);
            }
            else if (key is not null)
            {
                return null;
            }
            else
            {
                key = KeyAlias.TryGetValue(token, out var alias) ? alias : token;
            }
        }
        if (key is null)
        {
            return null;
        }
        if (key == "numpadenter")
        {
            key = "enter";
        }
        string keyText;
        if (NumpadDigit.IsMatch(key))
        {
            keyText = key[6..];
        }
        else if (NumpadSymbols.TryGetValue(key, out var symbol))
        {
            keyText = symbol;
        }
        else if (key == "numlock")
        {
            keyText = word("numlock");
        }
        else if (platform == "macos" && MacKeys.TryGetValue(key, out var macKey))
        {
            keyText = macKey;
        }
        else if (WordKeys.Contains(key))
        {
            keyText = word(key);
        }
        else
        {
            keyText = Arrows.TryGetValue(key, out var arrow) ? arrow : key.ToUpperInvariant();
        }
        var ordered = ModOrder.Where(mods.Contains).ToList();
        if (platform == "macos")
        {
            return (ordered.Count > 0 ? new[] { string.Concat(ordered.Select(m => MacMods[m])) } : Array.Empty<string>(), keyText);
        }
        var labels = ordered.Select(m => m == "Meta" ? (platform == "windows" ? "Win" : "Super") : word(m.ToLowerInvariant())).ToList();
        return (labels, keyText);
    }

    /// <summary>True for a lone Num Lock combo, the face that shows the live Num Lock state; a combo with modifiers keeps its text face.</summary>
    public static bool IsNumLock(string? combo) => string.Equals(combo?.Trim(), "numlock", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the combo's key is a keypad digit or Decimal, whose keystroke and face follow Num Lock.</summary>
    public static bool FollowsNumLock(string? combo) => NumLockOffKey(combo, out _);

    /// <summary>The combo as it acts with Num Lock off, its keypad key swapped for the navigation key ("ctrl+numpad7" is "ctrl+home"); null for keypad 5 and for a combo that does not follow Num Lock.</summary>
    public static string? NumLockOffCombo(string? combo)
    {
        if (!NumLockOffKey(combo, out var nav) || nav is null)
        {
            return null;
        }
        return string.Join('+', combo!.Split('+').Select(t => ModAlias.ContainsKey(t.Trim().ToLowerInvariant()) ? t : nav));
    }

    private static bool NumLockOffKey(string? combo, out string? nav)
    {
        nav = null;
        if (string.IsNullOrEmpty(combo))
        {
            return false;
        }
        var keys = combo.Split('+').Select(t => t.Trim().ToLowerInvariant()).Where(t => !ModAlias.ContainsKey(t)).ToList();
        return keys.Count == 1 && NumpadNav.TryGetValue(keys[0], out nav);
    }

    /// <summary>Lines and font sizes (fractions of the key's side) that fit the face in the key at the web --leading-tight line height; matches nexus-web hotkeyFaceLayout.</summary>
    public static (IReadOnlyList<string> Mods, IReadOnlyList<string> Key, float ModsSize, float KeySize) Layout(IReadOnlyList<string> mods, string key)
    {
        var keyLines = KeyLines(key);
        var lines = mods.Count;
        var modsSize = lines > 0 ? Math.Min(0.18f, Math.Min(1.3f / Widest(mods), 0.44f / lines)) : 0f;
        var keySize = Math.Min(0.44f, Math.Min(1.39f / Widest(keyLines), ((0.88f - (lines > 0 ? 0.04f : 0f)) / 1.25f - lines * modsSize) / keyLines.Count));
        return (mods, keyLines, modsSize, keySize);
    }

    // East Asian and arrow/keyboard-symbol glyphs are weighted wider than a Latin letter.
    private static float GlyphWidth(string text) =>
        text.EnumerateRunes().Sum(r => (r.Value >= 0x2190 && r.Value <= 0x23FF) || r.Value >= 0x2E80 ? 1.6f : 1f);

    private static float Widest(IEnumerable<string> texts) => Math.Max(1f, texts.Select(GlyphWidth).DefaultIfEmpty(1f).Max());

    /// <summary>The key on one line, or two when it has a space, split at the space nearest its middle.</summary>
    private static IReadOnlyList<string> KeyLines(string key)
    {
        var at = -1;
        for (var i = key.IndexOf(' '); i >= 0; i = key.IndexOf(' ', i + 1))
        {
            if (at < 0 || Math.Abs(i - key.Length / 2f) < Math.Abs(at - key.Length / 2f))
            {
                at = i;
            }
        }
        return at < 0 ? new[] { key } : new[] { key[..at], key[(at + 1)..] };
    }
}
