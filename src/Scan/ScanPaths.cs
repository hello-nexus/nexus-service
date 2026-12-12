using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Scan;

/// <summary>Windows path handling on strings, so grouping behaves the same on every host that runs the tests.</summary>
public static class ScanPaths
{
    private static readonly string[] ScriptExtensions = { ".bat", ".cmd", ".ps1", ".vbs", ".js", ".wsf" };
    private static readonly string[] CommandExtensions = { ".exe", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".wsf", ".msc", ".lnk", ".com", ".cpl" };
    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe",
    };

    private static readonly HashSet<string> GenericSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "program files", "program files (x86)", "progra~1", "progra~2", "%userprofile%", "appdata", "local", "roaming",
        "programdata", "common files", "programs", "users",
    };

    private static readonly HashSet<string> MultiProductVendors = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "nvidia corporation", "nvidia", "google", "razer", "epic games", "adobe", "intel", "amd", "corsair",
        "logitech", "asus", "msi", "gigabyte", "hp", "dell", "lenovo", "samsung",
    };

    private static readonly HashSet<string> GenericFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "games", "game", "apps", "app", "tools", "programs", "software", "bin", "downloads", "desktop", "documents", "temp", "tmp", "portable",
    };

    /// <summary>Per-user variables resolve from the signed-in user's profile, never from the service account; other variables use the machine environment.</summary>
    public static string ExpandForUser(string? value, string? profile)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }
        var text = value;
        if (!string.IsNullOrEmpty(profile))
        {
            var root = profile.TrimEnd('\\');
            text = text.Replace("%USERPROFILE%", root, StringComparison.OrdinalIgnoreCase)
                .Replace("%APPDATA%", root + @"\AppData\Roaming", StringComparison.OrdinalIgnoreCase)
                .Replace("%LOCALAPPDATA%", root + @"\AppData\Local", StringComparison.OrdinalIgnoreCase)
                .Replace("%TEMP%", root + @"\AppData\Local\Temp", StringComparison.OrdinalIgnoreCase)
                .Replace("%TMP%", root + @"\AppData\Local\Temp", StringComparison.OrdinalIgnoreCase);
        }
        return Environment.ExpandEnvironmentVariables(text);
    }

    /// <summary>A drive root or a folder everything lands in: never a sign that a process belongs to one product.</summary>
    public static bool IsGenericFolder(string? dir)
    {
        var d = (dir ?? "").Replace('/', '\\').TrimEnd('\\');
        if (d.Length == 0 || (d.Length == 2 && d[1] == ':'))
        {
            return true;
        }
        var parts = d.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var meaningful = parts.Length > 0 && parts[0].Length == 2 && parts[0][1] == ':' ? parts.Skip(1).ToArray() : parts;
        return meaningful.Length <= 1 && (meaningful.Length == 0 || GenericFolders.Contains(meaningful[0]));
    }

    public static string FileName(string? path)
    {
        var p = (path ?? "").TrimEnd('\\', '/');
        var cut = p.LastIndexOfAny(new[] { '\\', '/' });
        return cut >= 0 ? p[(cut + 1)..] : p;
    }

    public static string Directory(string? path)
    {
        var p = (path ?? "").TrimEnd('\\', '/');
        var cut = p.LastIndexOfAny(new[] { '\\', '/' });
        return cut > 0 ? p[..cut] : "";
    }

    public static bool IsRooted(string? path) =>
        path is { Length: > 2 } && ((char.IsLetter(path[0]) && path[1] == ':') || path.StartsWith(@"\\", StringComparison.Ordinal));

    public static bool IsUnder(string? path, string? root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root))
        {
            return false;
        }
        var p = path.Replace('/', '\\');
        var r = root.Replace('/', '\\').TrimEnd('\\') + "\\";
        return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsScript(string? path)
    {
        var name = FileName(path);
        foreach (var ext in ScriptExtensions)
        {
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsInterpreter(string? path) => Interpreters.Contains(FileName(path));

    /// <summary>The program a command line runs, dropping quotes and arguments.</summary>
    public static (string Target, string Arguments) SplitCommand(string? command)
    {
        var value = (command ?? "").Trim();
        if (value.Length == 0)
        {
            return ("", "");
        }
        if (value[0] == '"')
        {
            var end = value.IndexOf('"', 1);
            return end > 0 ? (value[1..end], value[(end + 1)..].Trim()) : (value.Trim('"'), "");
        }
        var best = -1;
        foreach (var ext in CommandExtensions)
        {
            var at = value.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            while (at >= 0)
            {
                var after = at + ext.Length;
                if (after == value.Length || value[after] == ' ')
                {
                    if (best < 0 || after < best)
                    {
                        best = after;
                    }
                    break;
                }
                at = value.IndexOf(ext, after, StringComparison.OrdinalIgnoreCase);
            }
        }
        if (best >= 0)
        {
            return (value[..best], value[best..].Trim());
        }
        var space = value.IndexOf(' ');
        return space < 0 ? (value, "") : (value[..space], value[(space + 1)..].Trim());
    }

    /// <summary>The file a command effectively runs: the script behind an interpreter, else the program itself; null when an interpreter runs inline code.</summary>
    public static string? EffectiveTarget(string? command, string? arguments = null)
    {
        var (target, args) = SplitCommand(command);
        if (!string.IsNullOrEmpty(arguments))
        {
            args = (args + " " + arguments).Trim();
        }
        if (target.Length == 0)
        {
            return null;
        }
        if (!IsInterpreter(target))
        {
            return target;
        }
        foreach (var token in args.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = token.Trim('"', '\'');
            if (IsRooted(t) && IsScript(t))
            {
                return t;
            }
        }
        var quoted = 0;
        while ((quoted = args.IndexOf('"', quoted)) >= 0)
        {
            var close = args.IndexOf('"', quoted + 1);
            if (close < 0)
            {
                break;
            }
            var t = args[(quoted + 1)..close];
            if (IsRooted(t) && IsScript(t))
            {
                return t;
            }
            quoted = close + 1;
        }
        return null;
    }

    /// <summary>The path a service ImagePath names, with the kernel-style prefixes resolved.</summary>
    public static string ServiceExe(string? imagePath, string windowsDir)
    {
        var (target, _) = SplitCommand(imagePath);
        if (target.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            target = target[4..];
        }
        if (target.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            target = windowsDir.TrimEnd('\\') + "\\" + target[12..];
        }
        else if (target.StartsWith("system32\\", StringComparison.OrdinalIgnoreCase))
        {
            target = windowsDir.TrimEnd('\\') + "\\" + target;
        }
        return target;
    }

    /// <summary>The vendor-level folder an executable lives under, used to tie services, tasks and processes to an installed product.</summary>
    public static string FolderKey(string? dir)
    {
        var path = (dir ?? "").Replace('/', '\\');
        if (path.Length >= 2 && path[1] == ':')
        {
            path = path[2..];
        }
        var segs = new List<string>(path.Split('\\', StringSplitOptions.RemoveEmptyEntries));
        if (segs.Count == 0)
        {
            return "";
        }
        var low = segs.ConvertAll(s => s.ToLowerInvariant());
        var windowsApps = low.IndexOf("windowsapps");
        if (windowsApps >= 0)
        {
            return windowsApps + 1 < low.Count ? low[windowsApps + 1].Split('_')[0] : "";
        }
        if (low[0] == "windows")
        {
            return "#windows";
        }
        var steam = low.IndexOf("steamapps");
        if (steam >= 0 && steam + 2 < low.Count && low[steam + 1] == "common")
        {
            return low[steam + 2];
        }
        if (low[0] == "users" && segs.Count > 1)
        {
            segs.RemoveRange(0, 2);
        }
        segs = segs.FindAll(s => !GenericSegments.Contains(s));
        if (segs.Count == 0)
        {
            return "";
        }
        if (MultiProductVendors.Contains(segs[0]) && segs.Count > 1 && !segs[1].Contains('.'))
        {
            return (segs[0] + " " + segs[1]).ToLowerInvariant();
        }
        var first = segs[0].ToLowerInvariant();
        if (first == "tools" || first.EndsWith(".bat", StringComparison.Ordinal) || first.EndsWith(".cmd", StringComparison.Ordinal) || first.EndsWith(".exe", StringComparison.Ordinal))
        {
            return "";
        }
        return first;
    }
}
