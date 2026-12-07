using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Nexus.Service.Localization;

/// <summary>
/// Text the service itself puts in front of the user on surfaces that have no web
/// page to translate it: the tray menu, balloons and toasts, desktop and phone
/// alert sentences. The strings live in data/service-text.json, one object per
/// nexus-web locale, and a missing language or key falls back to English.
/// The language is read on every call, so a change applies to the next
/// notification and the next menu open without a restart.
/// </summary>
public static class ServiceText
{
    public const string Fallback = "en";
    private const string ResourceName = "service-text.json";

    private static readonly object Gate = new();
    private static Dictionary<string, Dictionary<string, string>>? _table;
    private static volatile Func<string?>? _languageSource;
    private static readonly System.Threading.AsyncLocal<string?> Override = new();

    /// <summary>Where the current UI language comes from: the settings store in the service, a pushed value in the user-session helper.</summary>
    public static void UseLanguageSource(Func<string?>? source) => _languageSource = source;

    /// <summary>Pins the language for the current async flow until disposed, ahead of the source. Lets a caller render one message in a chosen language without touching the shared setting.</summary>
    public static IDisposable WithLanguage(string? language)
    {
        var previous = Override.Value;
        Override.Value = language ?? Fallback;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Override.Value = previous;
    }

    /// <summary>The locale codes that have a table, English first.</summary>
    public static IReadOnlyCollection<string> Languages => Table().Keys;

    /// <summary>Every key of the English table, which is the complete key set.</summary>
    public static IReadOnlyCollection<string> Keys => Table()[Fallback].Keys;

    /// <summary>The saved UI language mapped to a locale that has a table, English when it has none.</summary>
    public static string Current()
    {
        if (Override.Value is { } pinned)
        {
            return Resolve(pinned);
        }
        string? saved = null;
        try { saved = _languageSource?.Invoke(); }
        catch { /* a failing source reads as unset */ }
        return Resolve(saved);
    }

    /// <summary>Exact locale code first (case-insensitive), then the part before the first dash, then English.</summary>
    public static string Resolve(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return Fallback;
        }
        var table = Table();
        var code = language.Trim().Replace('_', '-');
        foreach (var known in table.Keys)
        {
            if (string.Equals(known, code, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }
        var dash = code.IndexOf('-');
        if (dash > 0)
        {
            var baseCode = code[..dash];
            foreach (var known in table.Keys)
            {
                if (string.Equals(known, baseCode, StringComparison.OrdinalIgnoreCase))
                {
                    return known;
                }
            }
        }
        return Fallback;
    }

    /// <summary>The text for <paramref name="key"/> in the current UI language, with {0}-style placeholders filled from <paramref name="args"/>.</summary>
    public static string Get(string key, params object[] args) => For(Current(), key, args);

    /// <summary>The text for <paramref name="key"/> in an explicit language; an unknown language or key falls back to English, then to the key.</summary>
    public static string For(string? language, string key, params object[] args)
    {
        var table = Table();
        var locale = Resolve(language);
        if (!table[locale].TryGetValue(key, out var template) && !table[Fallback].TryGetValue(key, out template))
        {
            return key;
        }
        return args.Length == 0 ? template : string.Format(CultureInfo.InvariantCulture, template, args);
    }

    /// <summary>Cuts <paramref name="text"/> to at most <paramref name="max"/> UTF-16 units with a trailing ellipsis, never inside a surrogate pair. For fixed-size Win32 buffers.</summary>
    public static string Clip(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
        {
            return text ?? string.Empty;
        }
        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }
        return text[..Math.Max(cut, 0)] + "…";
    }

    private static Dictionary<string, Dictionary<string, string>> Table()
    {
        var table = _table;
        if (table is not null)
        {
            return table;
        }
        lock (Gate)
        {
            _table ??= Load();
            return _table;
        }
    }

    private static Dictionary<string, Dictionary<string, string>> Load()
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        try
        {
            using var stream = typeof(ServiceText).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is not null)
            {
                using var doc = JsonDocument.Parse(stream);
                foreach (var locale in doc.RootElement.EnumerateObject())
                {
                    var strings = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var entry in locale.Value.EnumerateObject())
                    {
                        strings[entry.Name] = entry.Value.GetString() ?? string.Empty;
                    }
                    result[locale.Name] = strings;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Console.Error.WriteLine($"[service-text] table unreadable: {ex.Message}");
        }
        if (!result.ContainsKey(Fallback))
        {
            result[Fallback] = new Dictionary<string, string>(StringComparer.Ordinal);
        }
        return result;
    }
}
