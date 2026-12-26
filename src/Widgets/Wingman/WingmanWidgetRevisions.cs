using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Nexus.Service.Models.Widgets;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Widgets.Wingman;

public sealed record WingmanWidgetBackup(string Version, WingmanWidgetSpec Spec, string? ProfileId, List<WingmanWidgetPlacement> Placements);

/// <summary>The current pointer is the only commit point. Backups sit outside the served bundle.</summary>
internal static class WingmanWidgetRevisions
{
    private const string Current = "current";

    public static string Resolve(string folder)
    {
        var pointer = Path.Combine(folder, Current);
        Check(folder, pointer);
        if (!File.Exists(pointer)) return folder; // Original flat install.
        using var stream = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var revision = reader.ReadToEnd();
        if (!Guid.TryParseExact(revision, "N", out _)) throw new IOException("Invalid widget revision.");
        var bundle = Path.Combine(folder, revision);
        Check(bundle, Path.Combine(bundle, "manifest.json"), Path.Combine(bundle, "widget.mjs"));
        return bundle;
    }

    public static bool Exists(string root, string id)
    {
        // A removed bundle may leave an old pointer. Only its live manifest owns the id.
        try
        {
            return File.Exists(Path.Combine(Resolve(Path.Combine(root, id)), "manifest.json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // Never overwrite an unreadable install or a link.
        }
    }

    public static bool HasUndo(AppEntry entry) =>
        Path.GetFileName(entry.RootPath) == entry.Manifest.WingmanRevision && File.Exists(entry.RootPath + ".undo");

    public static WingmanWidgetBackup? Previous(AppEntry entry)
    {
        if (!HasUndo(entry)) return null;
        var path = entry.RootPath + ".undo";
        // An unreadable recovery point cannot be used, but must not pin a healthy install forever.
        try
        {
            Check(Path.GetDirectoryName(entry.RootPath)!, path);
            var saved = JsonSerializer.Deserialize(File.ReadAllText(path), PersistenceJsonContext.Default.WingmanWidgetBackup);
            return saved is { Spec.Code: not null, Version: not null, Placements: not null }
                && saved.Placements.TrueForAll(p => p?.Tiles is { } tiles && tiles.TrueForAll(t => t?.Widget is not null))
                ? saved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static bool Verified(AppEntry entry) =>
        entry.ContentHash is not null && RenderState(entry) == entry.ContentHash;

    private static string? RenderState(AppEntry entry)
    {
        var path = Path.Combine(entry.RootPath, ".working");
        Check(entry.RootPath, path);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public static bool RecordRender(AppEntry entry, bool working, bool capture)
    {
        var state = RenderState(entry);
        // One live tile cannot overrule a failure in a different size. A full render can.
        if (!capture && state == "failed") return false;
        var next = working ? entry.ContentHash! : "failed";
        if (state == next) return true;
        var path = Path.Combine(entry.RootPath, ".working");
        Check(AtomicJsonFile.TempPathFor(path));
        AtomicJsonFile.Write(path, next);
        return true;
    }

    public static void Publish(string root, AppManifest manifest, string code, WingmanWidgetBackup? undo)
    {
        var folder = Path.Combine(root, manifest.Id);
        var revision = manifest.WingmanRevision!;
        var bundle = Path.Combine(folder, revision);
        var pointer = Path.Combine(folder, Current);
        Check(root, folder, pointer, AtomicJsonFile.TempPathFor(pointer), bundle, bundle + ".undo");
        Directory.CreateDirectory(bundle);
        try
        {
            AtomicJsonFile.Write(Path.Combine(bundle, "widget.mjs"), code);
            AtomicJsonFile.Write(Path.Combine(bundle, "manifest.json"), JsonSerializer.Serialize(manifest, AppJsonContext.Default.AppManifest));
            if (undo is not null)
            {
                AtomicJsonFile.Write(bundle + ".undo", JsonSerializer.Serialize(undo, PersistenceJsonContext.Default.WingmanWidgetBackup));
            }
            AtomicJsonFile.Write(pointer, revision);
        }
        catch
        {
            Retire(bundle);
            throw;
        }
    }

    public static void Delete(string root, string id)
    {
        var folder = Path.Combine(root, id);
        Check(root, folder);
        var retired = Path.Combine(root, ".removed-" + Guid.NewGuid().ToString("N"));
        Directory.Move(folder, retired);
        RetireRemoved(root);
    }

    // Only after the registry scan has released readers of the old path.
    public static void RetirePrevious(string root, string id, string current)
    {
        RetireRemoved(root);
        var folder = Path.Combine(root, id);
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(folder))
            {
                var name = Path.GetFileName(dir);
                if (name != current && Guid.TryParseExact(name, "N", out _)) Retire(dir);
            }
            foreach (var backup in Directory.EnumerateFiles(folder, "*.undo"))
            {
                var name = Path.GetFileNameWithoutExtension(backup);
                if (name != current && Guid.TryParseExact(name, "N", out _)) File.Delete(backup);
            }
            File.Delete(Path.Combine(folder, "manifest.json"));
            File.Delete(Path.Combine(folder, "widget.mjs"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void RetireRemoved(string root)
    {
        const string prefix = ".removed-";
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, prefix + "*"))
            {
                if (Guid.TryParseExact(Path.GetFileName(dir)[prefix.Length..], "N", out _)) Retire(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Retire(string path)
    {
        try
        {
            File.Delete(path + ".undo");
            if (!WingmanWidgetStore.IsReparsePoint(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Check(params string[] paths)
    {
        foreach (var path in paths)
        {
            if (WingmanWidgetStore.IsReparsePoint(path)) throw new IOException("Refusing a link in the widget folder.");
        }
    }
}
