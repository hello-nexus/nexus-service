using System;
using System.Text;

namespace Nexus.Service.Widgets.Wingman;

/// <summary>Id namespace for widgets Wingman authors. The prefix keeps them from colliding with, or shadowing, a Marketplace or bundled app.</summary>
public static class WingmanWidgetIds
{
    public const string Prefix = "local.wingman.";
    public const int MaxSlugLength = 40;

    public static bool IsWingmanId(string? id) =>
        id is not null && id.StartsWith(Prefix, StringComparison.Ordinal) && AppIds.IsValid(id);

    public static string MakeId(string slug) => Prefix + slug;

    /// <summary>Lowercase ASCII letters, digits and single hyphens, starting with a letter. Null when nothing usable remains.</summary>
    public static string? Slugify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder();
        var pendingHyphen = false;
        foreach (var raw in text.Trim().ToLowerInvariant())
        {
            if (raw is >= 'a' and <= 'z' || (raw is >= '0' and <= '9' && sb.Length > 0))
            {
                if (pendingHyphen && sb.Length > 0) sb.Append('-');
                pendingHyphen = false;
                sb.Append(raw);
            }
            else if (sb.Length > 0)
            {
                pendingHyphen = true;
            }
            if (sb.Length >= MaxSlugLength) break;
        }
        var slug = sb.ToString().TrimEnd('-');
        return slug.Length == 0 ? null : slug;
    }

    /// <summary>The slug part of a Wingman id.</summary>
    public static string SlugOf(string id) => id[Prefix.Length..];
}
