using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nexus.Service.Scan;

/// <summary>Item identity, a line-for-line mirror of nexus-api scan-normalize.ts; Fixtures/scan-key-vectors.json, copied from nexus-api test/fixtures, pins both sides to the same outputs.</summary>
public static partial class ScanKey
{
    public const int KeyMaxLength = 200;

    private static readonly HashSet<string> PublisherNoise = new(StringComparer.Ordinal)
    {
        "inc", "incorporated", "ltd", "limited", "llc", "corp", "corporation", "co", "company", "gmbh", "plc", "ag", "sa",
        "bv", "pte", "srl", "sro", "sarl", "oy", "ab",
    };

    private static readonly HashSet<string> ArchWords = new(StringComparer.Ordinal)
    {
        "x64", "x86", "x32", "amd64", "arm64", "win64", "win32", "64bit", "32bit", "64", "32", "bit", "bits",
    };

    [GeneratedRegex(@"[\p{Cc}\p{Zl}\p{Zp}]", RegexOptions.CultureInvariant)]
    private static partial Regex Control();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^v?[0-9]+([._-][0-9]+)*[a-z]{0,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Version();

    [GeneratedRegex(@"[\s_-]+(x64|x86|amd64|arm64|64[\s-]?bit|32[\s-]?bit)(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)]
    private static partial Regex ArchSuffix();

    [GeneratedRegex(@"\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlnum();

    [GeneratedRegex(@"[^\p{L}\p{N}+#]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonProduct();

    public static string CleanText(string? value) =>
        string.IsNullOrEmpty(value) ? "" : Spaces().Replace(Control().Replace(value, " "), " ").Trim();

    public static string NormalizePublisher(string? value)
    {
        var text = Fold(CleanText(value));
        text = text.Replace("®", "").Replace("™", "").Replace("©", "").Replace("'", "").Replace("’", "").Replace(".", "").Replace(",", "");
        text = NonAlnum().Replace(text, " ");
        return string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !PublisherNoise.Contains(w)));
    }

    public static string NormalizeProduct(string? value)
    {
        var baseText = Fold(CleanText(value)).Replace("®", "").Replace("™", "").Replace("©", "");
        var tokens = ArchSuffix().Replace(Bracketed().Replace(baseText, " "), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kept = tokens
            .Where((t, i) => i == 0 || !(Version().IsMatch(t) || ArchWords.Contains(t)))
            .Select(t => NonProduct().Replace(t, ""))
            .Where(t => t.Length > 0)
            .ToList();
        return kept.Count > 0 ? string.Join(' ', kept) : NonProduct().Replace(baseText, " ").Trim();
    }

    public static string ExeBase(string? value)
    {
        var parts = CleanText(value).ToLowerInvariant().Split('\\', '/');
        return parts[^1].Trim();
    }

    /// <summary>The identity the api derives from one request item; it never trusts a client key, so neither side sends one.</summary>
    public static string ForRequest(string kind, string? name, string? publisher, string? signer, string? exe)
    {
        var installed = kind is ScanKinds.App or ScanKinds.StoreApp;
        var key = installed
            ? NormalizePublisher(Nonempty(publisher) ?? signer) + "|" + NormalizeProduct(name)
            : NormalizePublisher(Nonempty(signer) ?? publisher) + "|" + (Nonempty(ExeBase(exe)) ?? NormalizeProduct(name));
        return key.Length <= KeyMaxLength ? key : key[..KeyMaxLength];
    }

    public static string ForProgram(string? publisher, string? name) => ForRequest(ScanKinds.App, name, publisher, null, null);

    public static string ForUnowned(string? signer, string? exe, string? name) => ForRequest(ScanKinds.Process, name, null, signer, exe);

    private static string? Nonempty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static string Fold(string text)
    {
        try
        {
            return CompatFold(text).Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is ArgumentException or PlatformNotSupportedException)
        {
            return CompatFold(text).ToLowerInvariant();
        }
    }

    // The service runs with invariant globalization, where Normalize can silently skip compatibility characters; the common ones are folded here to match NFKC.
    private static string CompatFold(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\u2122':
                    sb.Append("TM");
                    break;
                case '\u2120':
                    sb.Append("SM");
                    break;
                case '\u00B2':
                    sb.Append('2');
                    break;
                case '\u00B3':
                    sb.Append('3');
                    break;
                case '\u00B9':
                    sb.Append('1');
                    break;
                case >= '\uFF01' and <= '\uFF5E':
                    sb.Append((char)(c - 0xFEE0));
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}
