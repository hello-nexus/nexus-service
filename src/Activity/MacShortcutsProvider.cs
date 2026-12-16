using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Nexus.Service.Models.Activity;

namespace Nexus.Service.Activity;

/// <summary>
/// Real macOS shortcuts provider.
/// - GetAll() enumerates /Applications, /System/Applications (+ Utilities),
///   and ~/Applications for .app bundles
/// - GetById() also accepts a fully-qualified .app path as its own id, so an
///   app outside those folders (Recent Apps reports the focused app's bundle
///   path) still launches, resolves an icon, and matches by display name
/// - GetIcon() renders the bundle icon through the shared MacAppIconExtractor
///   (NSWorkspace, so Assets.car-only bundles resolve too)
/// - Launch() shells out to `open -a`
/// </summary>
public sealed class MacShortcutsProvider : IShortcutsProvider
{
    // GetById, GetIcon, and ResolveProcessName all route through GetAll, and a
    // rebuild spawns one plutil per installed .app. Same TTL the Windows
    // provider uses for the same reason.
    private static readonly TimeSpan AppListCacheTtl = TimeSpan.FromMinutes(5);

    private List<Shortcut>? _appCache;
    private DateTime _appCacheExpiry;
    private readonly object _appLock = new();
    // Bundle-path ids synthesized by GetById; cleared with each app-list rebuild so an in-place app update is picked up.
    private readonly ConcurrentDictionary<string, Shortcut> _bundleCache = new(StringComparer.Ordinal);

    private const int ShortcutIconSizePts = 128;
    private static readonly TimeSpan IconCacheTtl = TimeSpan.FromHours(1);
    private readonly Dictionary<string, (byte[] Data, DateTime Expiry)> _iconCache = new();
    private readonly object _iconLock = new();
    private readonly MacAppIconExtractor _iconExtractor;

    public MacShortcutsProvider(MacAppIconExtractor iconExtractor)
    {
        _iconExtractor = iconExtractor;
    }

    public IReadOnlyList<Shortcut> GetAll()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return Array.Empty<Shortcut>();
        }

        lock (_appLock)
        {
            if (_appCache is not null && _appCacheExpiry > DateTime.UtcNow)
            {
                return _appCache;
            }
        }

        var apps = new List<Shortcut>();
        var searchDirs = new[]
        {
            "/Applications",
            "/System/Applications",
            "/System/Applications/Utilities",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications"),
        };

        foreach (var dir in searchDirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            try
            {
                foreach (var appPath in Directory.GetDirectories(dir, "*.app", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileNameWithoutExtension(appPath);
                    var info = ReadInfoPlist(appPath);
                    apps.Add(new Shortcut
                    {
                        Id = info.BundleId ?? name,
                        Name = name,
                        Path = appPath,
                        ProcessName = info.DisplayName ?? name,
                    });
                }
            }
            catch { /* access denied, etc. */ }
        }

        var ordered = apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
        lock (_appLock)
        {
            _appCache = ordered;
            _appCacheExpiry = DateTime.UtcNow + AppListCacheTtl;
        }
        _bundleCache.Clear();
        return ordered;
    }

    public Shortcut? GetById(string targetId)
    {
        var known = GetAll().FirstOrDefault(s =>
            string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.Name, targetId, StringComparison.OrdinalIgnoreCase));
        if (known is not null)
        {
            return known;
        }
        if (_bundleCache.TryGetValue(targetId, out var cached))
        {
            return cached;
        }
        // Nothing else accepts a caller path, so it must be a fully-qualified
        // .app that exists.
        if (!IsBundlePath(targetId))
        {
            return null;
        }
        var name = Path.GetFileNameWithoutExtension(targetId);
        var info = ReadInfoPlist(targetId);
        var synthesized = new Shortcut
        {
            Id = targetId,
            Name = name,
            Path = targetId,
            ProcessName = info.DisplayName ?? name,
        };
        _bundleCache[targetId] = synthesized;
        return synthesized;
    }

    private static bool IsBundlePath(string path) =>
        Path.GetExtension(path).Equals(".app", StringComparison.OrdinalIgnoreCase)
        && Path.IsPathFullyQualified(path)
        && Directory.Exists(path);

    public byte[] GetIcon(string targetId)
    {
        lock (_iconLock)
        {
            if (_iconCache.TryGetValue(targetId, out var cached) && cached.Expiry > DateTime.UtcNow)
            {
                return cached.Data;
            }
        }

        var path = GetById(targetId)?.Path;
        if (path is null)
        {
            return Array.Empty<byte>();
        }

        // NSWorkspace badges a symlinked bundle as a Finder alias (Safari lives in the cryptex), so extract from the resolved target.
        try { path = new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        // A null (extractor timeout) is not cached, so a transient stall does
        // not pin an empty icon for the whole TTL. The smaller proposed size
        // keeps the TTL cache and the physical deck's per-key downscale at
        // list-icon weight rather than full app-icon reps.
        var extracted = _iconExtractor.ExtractPng(path, ShortcutIconSizePts);
        if (extracted is { Length: > 0 })
        {
            lock (_iconLock)
            { _iconCache[targetId] = (extracted, DateTime.UtcNow + IconCacheTtl); }
            return extracted;
        }
        return Array.Empty<byte>();
    }

    // MacScreenTimeProvider reports LSDisplayName, which resolves to
    // CFBundleDisplayName ?? CFBundleName ?? the .app file name - "Visual
    // Studio Code.app" reports "Code", so the file name alone is wrong.
    public string ResolveProcessName(string targetId) => GetById(targetId)?.ProcessName ?? "";

    public bool Launch(string targetId)
    {
        var shortcut = GetById(targetId);
        if (shortcut is null)
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/open",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-a");
            psi.ArgumentList.Add(shortcut.Path);

            using var proc = Nexus.Service.Platform.ShellLauncher.Default.Start(psi);
            proc?.WaitForExit(3000);
            return proc?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Bundle id and the name LSDisplayName reports, from one plutil
    /// run - a spawn per key would be three per app across the whole list.</summary>
    private static (string? BundleId, string? DisplayName) ReadInfoPlist(string appPath)
    {
        try
        {
            var plistPath = Path.Combine(appPath, "Contents", "Info.plist");
            if (!File.Exists(plistPath))
            {
                return (null, null);
            }

            var psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/plutil",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-convert");
            psi.ArgumentList.Add("json");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add("-");
            psi.ArgumentList.Add(plistPath);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (null, null);
            }

            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(2000);
            if (output.Length == 0)
            {
                return (null, null);
            }

            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var root = doc.RootElement;
            return (ReadString(root, "CFBundleIdentifier"),
                ReadString(root, "CFBundleDisplayName") ?? ReadString(root, "CFBundleName"));
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? ReadString(System.Text.Json.JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var value) || value.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            return null;
        }
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
