using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using Nexus.Service.Platform;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// A throwaway copy of the daemon's config directory for a run with the RAM bus stuck. The daemon writes every setting
/// it holds back to its config whenever it saves one, so a detector turned off for one run must never be in the real one.
/// </summary>
internal static class OpenRgbStuckRunConfig
{
    private const string ConfigFile = "OpenRGB.json";
    private const string BaseFile = "OpenRGB.base.json";
    private const string LogsDir = "logs";
    private const string DetectorsKey = "Detectors";
    private const string LogManagerKey = "LogManager";
    private const string DefaultLogFile = "OpenRGB_#.log";

    internal static string DirFor(string configDir) => Path.TrimEndingDirectorySeparator(configDir) + "-ram-bus-stuck";

    /// <summary>The copy an earlier run left because it could not be brought back, or null.</summary>
    internal static string? LeftoverOf(string configDir) => DirFor(configDir) is var dir && Directory.Exists(dir) ? dir : null;

    /// <summary>Copies the config with the given detectors off. Null when that failed: the daemon then runs on the real config with every detector as saved.</summary>
    internal static string? Create(string configDir, IReadOnlyCollection<string> disabledDetectors)
    {
        var runDir = DirFor(configDir);
        try
        {
            // Left behind only when Retire could not remove it after bringing its settings back.
            if (Directory.Exists(runDir))
            {
                Directory.Delete(runDir, recursive: true);
            }
            CopyNewer(configDir, runDir);
            var source = Path.Combine(configDir, ConfigFile);
            var root = Read(source) ?? throw new InvalidDataException("no readable OpenRGB.json");
            File.Copy(source, Path.Combine(runDir, BaseFile), overwrite: true);
            if (root[DetectorsKey] is not JsonObject detectors)
            {
                root[DetectorsKey] = detectors = new JsonObject();
            }
            Disable(detectors, disabledDetectors);
            KeepLogsIn(root, Path.Combine(configDir, LogsDir));
            File.WriteAllText(Path.Combine(runDir, ConfigFile), root.ToJsonString());
            return runDir;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[openrgb-proc] config copy for a stuck RAM bus failed: {ex.GetType().Name}: {ex.Message}");
            TryDelete(runDir);
            return null;
        }
    }

    /// <summary>Turns detectors off inside a "Detectors" object.</summary>
    internal static void Disable(JsonObject detectors, IReadOnlyCollection<string> names)
    {
        if (detectors["detectors"] is not JsonObject map)
        {
            detectors["detectors"] = map = new JsonObject();
        }
        foreach (var name in names)
        {
            map[name] = false;
        }
    }

    /// <summary>
    /// Brings what the daemon saved during a stuck run back to the real config, except detector settings, and removes the copy.
    /// False when that failed: the copy then stays for the next launch to try again. Only while no daemon runs.
    /// </summary>
    internal static bool Retire(string configDir)
    {
        var runDir = DirFor(configDir);
        if (!Directory.Exists(runDir))
        {
            return true;
        }
        try
        {
            // The base file marks a copy whose settings are not back yet: Create writes it before the daemon can save anything, and it goes first once they are.
            var basePath = Path.Combine(runDir, BaseFile);
            if (File.Exists(basePath))
            {
                MergeSettings(configDir, runDir);
                CopyNewer(runDir, configDir);
                File.Delete(basePath);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[openrgb-proc] bringing back settings from the stuck RAM bus run failed, keeping them for the next start: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        TryDelete(runDir);
        return true;
    }

    // Three-way: a section moves only when the daemon changed it and the real config did not change since the copy.
    private static void MergeSettings(string configDir, string runDir)
    {
        var path = Path.Combine(configDir, ConfigFile);
        if (Read(Path.Combine(runDir, ConfigFile)) is not { } run || Read(Path.Combine(runDir, BaseFile)) is not { } original)
        {
            ServiceLog.Warn("[openrgb-proc] the stuck RAM bus run left no readable settings to bring back");
            return;
        }
        // A real config that is gone starts over from what it was when the copy was made.
        var changed = !File.Exists(path);
        var real = changed ? (JsonObject)original.DeepClone() : Read(path) ?? throw new InvalidDataException("OpenRGB.json is not readable");
        foreach (var (key, value) in run)
        {
            if (key is DetectorsKey or LogManagerKey
                || JsonNode.DeepEquals(value, original[key])
                || !JsonNode.DeepEquals(real[key], original[key]))
            {
                continue;
            }
            real[key] = value?.DeepClone();
            changed = true;
        }
        if (changed)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, real.ToJsonString());
            File.Move(tmp, path, overwrite: true);
        }
    }

    // The daemon opens a relative log name inside its config directory, which this run throws away.
    private static void KeepLogsIn(JsonObject root, string logsDir)
    {
        if (root[LogManagerKey] is not JsonObject logging)
        {
            root[LogManagerKey] = logging = new JsonObject();
        }
        var name = logging["logfile"] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : DefaultLogFile;
        logging["logfile"] = Path.Combine(logsDir, name);
    }

    private static JsonObject? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // Everything but the config itself and the logs; an existing file is replaced only by a newer one.
    private static void CopyNewer(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(from, file);
            if (relative is ConfigFile or BaseFile
                || relative.StartsWith(LogsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var target = Path.Combine(to, relative);
            if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(file))
            {
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // Through a temporary name: a copy cut short would look newer than its source to the next try.
            File.Copy(file, target + ".tmp", overwrite: true);
            File.Move(target + ".tmp", target, overwrite: true);
        }
    }

    private static void TryDelete(string runDir)
    {
        try
        {
            if (Directory.Exists(runDir))
            {
                Directory.Delete(runDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[openrgb-proc] removing the stuck RAM bus config copy failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
