using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;

namespace Nexus.Service.Widgets;

/// <summary>A document exists but could not be opened, or could not be kept aside before a write; the file is left as it is and the request can be retried.</summary>
public sealed class AppDataUnreadableException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Per-(profile,app,key) JSON document store behind <c>/apps-api/data</c>, one file per document under <c>app-data/profiles/&lt;profileId&gt;/&lt;appId&gt;/</c>.
/// Every public method validates its ids itself, so an id read from a file or the cloud cannot walk paths; one lock per (profile,app) serialises mutations.
/// </summary>
public sealed class AppDataStore
{
    public const int MaxDataBytes = 256 * 1024;
    public const int MaxKeysPerApp = 16;

    /// <summary>Cap on the compact UTF-8 JSON size of a profile's appData bundle in a cloud backup; the api measures the same way.</summary>
    public const int MaxBundleBytes = 384 * 1024;

    private const string ProfilesFolder = "profiles";

    private readonly ConcurrentDictionary<string, object> _appLocks = new(StringComparer.Ordinal);
    private readonly Func<string> _rootProvider;
    private readonly Func<string> _activeProfileProvider;

    /// <summary>Fires (profileId, appId, key) after a mutation actually changes what a reader of that document would see - a successful Put, Import, Delete, or a bundle apply.</summary>
    public event Action<string, string, string>? DocumentChanged;

    /// <summary>Fires (profileId) when every running app instance must reload its data: the active profile changed, or a restore/import wrote into the active profile.</summary>
    public event Action<string>? ResetRequested;

    public AppDataStore(Func<string> activeProfileProvider)
        : this(() => Path.Combine(NexusDataPaths.NexusRoot(), "app-data"), activeProfileProvider)
    {
    }

    /// <summary>Test seam: an explicit root instead of the machine's real data directory.</summary>
    internal AppDataStore(Func<string> rootProvider, Func<string> activeProfileProvider)
    {
        _rootProvider = rootProvider;
        _activeProfileProvider = activeProfileProvider;
    }

    public string ActiveProfileId => _activeProfileProvider();

    private string RootDir => _rootProvider();
    private string ProfilesDir => Path.Combine(RootDir, ProfilesFolder);
    private string ProfileDir(string profileId) => Path.Combine(ProfilesDir, profileId);
    private string AppDir(string profileId, string appId) => Path.Combine(ProfileDir(profileId), appId);
    private string FilePath(string profileId, string appId, string key) => Path.Combine(AppDir(profileId, appId), key + ".json");
    // Outside profiles/, so no replace, delete, archive or export of a profile reaches the copies.
    private string KeptPath(string profileId, string appId, string key) => Path.Combine(RootDir, ".kept", profileId, appId, key + ".json");

    private const string MovedSuffix = ".json.moved";

    /// <summary>Present while a save moved aside has not been written again; the cloud backup keeps the cloud's copy of that key meanwhile.</summary>
    private string MovedMarker(string profileId, string appId, string key) => Path.Combine(RootDir, ".kept", profileId, appId, key + MovedSuffix);

    private object AppLock(string profileId, string appId) => _appLocks.GetOrAdd(profileId + "/" + appId, static _ => new object());

    /// <summary>A profile id becomes a folder name. Local ids are short hex; a cloud row can carry any string, so only plain id characters pass.</summary>
    public static bool IsValidProfileId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64)
        {
            return false;
        }
        foreach (var c in id)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
            {
                return false;
            }
        }
        return true;
    }

    private static void EnsureValidProfile(string profileId)
    {
        if (!IsValidProfileId(profileId))
        {
            throw new ArgumentException("invalid profile id", nameof(profileId));
        }
    }

    private static void EnsureValid(string profileId, string appId, string key)
    {
        EnsureValidProfile(profileId);
        if (!AppIds.IsValid(appId))
        {
            throw new ArgumentException("invalid app id", nameof(appId));
        }
        if (!AppDataKeys.IsValid(key))
        {
            throw new ArgumentException("invalid key", nameof(key));
        }
    }

    public enum PutOutcome { Ok, Conflict, TooLarge, TooManyKeys }

    public sealed class PutResult
    {
        public required PutOutcome Outcome { get; init; }
        public int Revision { get; init; }
        public string UpdatedAt { get; init; } = "";
        public JsonElement? Data { get; init; }
    }

    /// <summary>Reads the raw persisted file, or null when there is no document. Throws <see cref="AppDataUnreadableException"/> when one exists but cannot be read.</summary>
    public AppDataFile? TryRead(string profileId, string appId, string key)
    {
        EnsureValid(profileId, appId, key);
        lock (AppLock(profileId, appId))
        {
            return TryReadUnlocked(profileId, appId, key);
        }
    }

    /// <summary>Wire-shape read: revision 0 / null data when absent.</summary>
    public (int Revision, string UpdatedAt, JsonElement? Data) Get(string profileId, string appId, string key)
    {
        var doc = TryRead(profileId, appId, key);
        return doc is null ? (0, "", null) : (doc.Revision, doc.UpdatedAt, doc.Data);
    }

    public PutResult Put(string profileId, string appId, string key, int baseRevision, JsonElement data)
    {
        EnsureValid(profileId, appId, key);
        var serializedLength = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(data, PersistenceJsonContext.Default.JsonElement));
        if (serializedLength > MaxDataBytes)
        {
            return new PutResult { Outcome = PutOutcome.TooLarge };
        }

        lock (AppLock(profileId, appId))
        {
            var appDir = AppDir(profileId, appId);
            var path = FilePath(profileId, appId, key);
            var existing = TryReadUnlocked(profileId, appId, key);
            var isNewKey = !File.Exists(path);

            if (isNewKey && CountKeys(appDir) >= MaxKeysPerApp)
            {
                return new PutResult { Outcome = PutOutcome.TooManyKeys };
            }

            var currentRevision = existing?.Revision ?? 0;
            if (baseRevision != currentRevision)
            {
                return new PutResult
                {
                    Outcome = PutOutcome.Conflict,
                    Revision = currentRevision,
                    UpdatedAt = existing?.UpdatedAt ?? "",
                    Data = existing?.Data,
                };
            }

            var now = DateTimeOffset.UtcNow.ToString("o");
            var file = new AppDataFile
            {
                Revision = currentRevision + 1,
                UpdatedAt = now,
                Data = data,
            };
            WriteFile(appDir, path, file);
            ClearMoved(profileId, appId, key);
            DocumentChanged?.Invoke(profileId, appId, key);
            return new PutResult { Outcome = PutOutcome.Ok, Revision = file.Revision, UpdatedAt = now, Data = data };
        }
    }

    /// <summary>
    /// Unconditional write for a restore/import: a revision strictly above
    /// whatever is currently stored, so a running instance's stale-revision
    /// guard still lets the restored document through.
    /// </summary>
    public AppDataFile Import(string profileId, string appId, string key, JsonElement data)
    {
        EnsureValid(profileId, appId, key);
        lock (AppLock(profileId, appId))
        {
            return ImportUnlocked(profileId, appId, key, data);
        }
    }

    private AppDataFile ImportUnlocked(string profileId, string appId, string key, JsonElement data)
    {
        var path = FilePath(profileId, appId, key);
        var existing = TryReadUnlocked(profileId, appId, key);
        var file = new AppDataFile
        {
            Revision = (existing?.Revision ?? 0) + 1,
            UpdatedAt = DateTimeOffset.UtcNow.ToString("o"),
            Data = data,
        };
        WriteFile(AppDir(profileId, appId), path, file);
        ClearMoved(profileId, appId, key);
        DocumentChanged?.Invoke(profileId, appId, key);
        return file;
    }

    public void Delete(string profileId, string appId, string key)
    {
        EnsureValid(profileId, appId, key);
        lock (AppLock(profileId, appId))
        {
            var path = FilePath(profileId, appId, key);
            var existed = File.Exists(path);
            ClearMoved(profileId, appId, key);
            try { SafeJsonFile.Delete(path); } catch { /* already gone */ }
            if (existed)
            {
                DocumentChanged?.Invoke(profileId, appId, key);
            }
        }
    }

    /// <summary>Deletes everything the profile owns. Called when the profile itself is deleted.</summary>
    public void DeleteProfile(string profileId)
    {
        EnsureValidProfile(profileId);
        ClearMovedApps(profileId, null);
        var dir = ProfileDir(profileId);
        if (!Directory.Exists(dir))
        {
            return;
        }
        try
        {
            foreach (var appDir in Directory.EnumerateDirectories(dir).ToList())
            {
                lock (AppLock(profileId, Path.GetFileName(appDir)))
                {
                    try { Directory.Delete(appDir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[app-data] could not delete profile {profileId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Moves every profile folder not in <paramref name="keepProfileIds"/> to
    /// <c>app-data/.archive/&lt;stamp&gt;/&lt;profileId&gt;</c>. For a library
    /// replace (cloud account switch), where profiles disappear without a
    /// user-chosen delete.
    /// </summary>
    public void ArchiveProfilesExcept(IReadOnlyCollection<string> keepProfileIds)
    {
        if (!Directory.Exists(ProfilesDir))
        {
            return;
        }
        var keep = new HashSet<string>(keepProfileIds, StringComparer.Ordinal);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        foreach (var dir in Directory.EnumerateDirectories(ProfilesDir).ToList())
        {
            var id = Path.GetFileName(dir);
            if (keep.Contains(id))
            {
                continue;
            }
            try
            {
                var target = Path.Combine(RootDir, ".archive", stamp, id);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(dir, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[app-data] could not archive profile {id}: {ex.Message}");
            }
        }
    }

    /// <summary>Every app id that has at least one document under the profile, sorted.</summary>
    public List<string> AppIdsFor(string profileId)
    {
        EnsureValidProfile(profileId);
        var dir = ProfileDir(profileId);
        var result = new List<string>();
        if (!Directory.Exists(dir))
        {
            return result;
        }
        foreach (var appDir in Directory.EnumerateDirectories(dir))
        {
            var appId = Path.GetFileName(appDir);
            if (!AppIds.IsValid(appId))
            {
                continue;
            }
            lock (AppLock(profileId, appId))
            {
                try
                {
                    if (StoredKeys(appDir, removeLeftovers: true).Count > 0)
                    {
                        result.Add(appId);
                    }
                }
                catch (DirectoryNotFoundException)
                {
                    // Removed since the listing.
                }
            }
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>
    /// The profile's documents as the shared bundle shape
    /// <c>{ appId: { key: data } }</c>, with revision/updatedAt stripped. Apps
    /// and keys are inserted in ordinal order so a serialization of the result
    /// is stable (the cloud backup hashes it).
    /// </summary>
    public Dictionary<string, Dictionary<string, JsonElement>> ReadProfile(string profileId)
    {
        var result = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        foreach (var appId in AppIdsFor(profileId))
        {
            var docs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            // Same per-app lock as Put, so a backup read cannot make File.Replace fail and the key drop out.
            lock (AppLock(profileId, appId))
            {
                foreach (var key in StoredKeys(AppDir(profileId, appId)))
                {
                    var doc = TryReadUnlocked(profileId, appId, key!);
                    if (doc is not null && IsStorable(doc.Data))
                    {
                        docs[key!] = doc.Data;
                    }
                }
            }
            if (docs.Count > 0)
            {
                result[appId] = docs;
            }
        }
        return result;
    }

    /// <summary>The keys of the profile, by app, whose save was moved aside and not written again since.</summary>
    public Dictionary<string, List<string>> MovedAsideKeys(string profileId)
    {
        EnsureValidProfile(profileId);
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var dir = Path.Combine(RootDir, ".kept", profileId);
        if (!Directory.Exists(dir))
        {
            return result;
        }
        foreach (var keptDir in Directory.EnumerateDirectories(dir))
        {
            var appId = Path.GetFileName(keptDir);
            if (!AppIds.IsValid(appId))
            {
                continue;
            }
            lock (AppLock(profileId, appId))
            {
                var keys = Directory.EnumerateFiles(keptDir, "*" + MovedSuffix)
                    .Select(f => Path.GetFileName(f)[..^MovedSuffix.Length])
                    .Where(k => AppDataKeys.IsValid(k) && !File.Exists(FilePath(profileId, appId, k)))
                    .Order(StringComparer.Ordinal)
                    .ToList();
                if (keys.Count > 0)
                {
                    result[appId] = keys;
                }
            }
        }
        return result;
    }

    private void MarkMoved(string profileId, string appId, string key)
    {
        var marker = MovedMarker(profileId, appId, key);
        // Flushed before the save is deleted, so the delete never survives a power loss without it.
        using (var stream = new FileStream(marker, FileMode.Create, FileAccess.Write))
        {
            stream.Flush(flushToDisk: true);
        }
        if (!OperatingSystem.IsWindows())
        {
            AtomicJsonFile.FsyncDirectoryUnix(Path.GetDirectoryName(marker)!);
        }
    }

    private void ClearMoved(string profileId, string appId, string key)
    {
        try
        {
            File.Delete(MovedMarker(profileId, appId, key));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[app-data] could not clear the moved-aside mark of {appId}/{key}: {ex.Message}");
        }
    }

    /// <summary>Clears the marks of one app, or of every app when <paramref name="appId"/> is null.</summary>
    private void ClearMovedApps(string profileId, string? appId)
    {
        var dir = Path.Combine(RootDir, ".kept", profileId);
        if (appId is not null)
        {
            dir = Path.Combine(dir, appId);
        }
        if (!Directory.Exists(dir))
        {
            return;
        }
        foreach (var marker in Directory.EnumerateFiles(dir, "*" + MovedSuffix, SearchOption.AllDirectories).ToList())
        {
            try
            {
                File.Delete(marker);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[app-data] could not clear {marker}: {ex.Message}");
            }
        }
    }

    /// <summary>Throws <see cref="AppDataUnreadableException"/> when a save of the profile cannot be opened, so a caller can refuse a replace before it writes anything.</summary>
    public void ThrowIfUnreadable(string profileId)
    {
        foreach (var appId in AppIdsFor(profileId))
        {
            lock (AppLock(profileId, appId))
            {
                List<string> keys;
                try
                {
                    keys = StoredKeys(AppDir(profileId, appId));
                }
                catch (DirectoryNotFoundException)
                {
                    // Removed since AppIdsFor listed it.
                    continue;
                }
                foreach (var key in keys)
                {
                    TryReadUnlocked(profileId, appId, key);
                }
            }
        }
    }

    /// <summary>JSON null and absent values never reach disk or the cloud; the api rejects them.</summary>
    public static bool IsStorable(JsonElement data) => data.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    /// <summary>
    /// Replaces the WHOLE profile: apps not in <paramref name="bundle"/> are removed, then each bundled app is replaced as in <see cref="ReplaceApps"/>.
    /// For cloud-wins paths, where leftovers from another account must not survive.
    /// </summary>
    public void ReplaceProfile(string profileId, IReadOnlyDictionary<string, Dictionary<string, JsonElement>>? bundle)
    {
        EnsureValidProfile(profileId);
        var keep = new HashSet<string>(bundle?.Keys ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        var removed = false;
        foreach (var appId in AppIdsFor(profileId))
        {
            if (keep.Contains(appId))
            {
                continue;
            }
            lock (AppLock(profileId, appId))
            {
                var appDir = AppDir(profileId, appId);
                foreach (var key in StoredKeys(appDir))
                {
                    try { SafeJsonFile.Delete(FilePath(profileId, appId, key)); } catch { /* best effort */ }
                    DocumentChanged?.Invoke(profileId, appId, key);
                }
                try { Directory.Delete(appDir, recursive: true); } catch { /* best effort */ }
                ClearMovedApps(profileId, appId);
            }
            removed = true;
        }
        var touched = ReplaceApps(profileId, bundle);
        if (removed && !touched && string.Equals(profileId, ActiveProfileId, StringComparison.Ordinal))
        {
            ResetRequested?.Invoke(profileId);
        }
    }

    /// <summary>
    /// The one apply path for a bundle that arrives from a file or the cloud:
    /// for each app present in <paramref name="bundle"/>, the profile's
    /// documents for that app are replaced (keys absent from the bundle are
    /// deleted); apps not in the bundle are untouched. Invalid app ids / keys,
    /// oversized documents and keys past the per-app cap are dropped rather
    /// than failing the restore. Fires <see cref="ResetRequested"/> when the
    /// target is the active profile and the bundle named at least one app.
    /// </summary>
    public bool ReplaceApps(string profileId, IReadOnlyDictionary<string, Dictionary<string, JsonElement>>? bundle)
    {
        EnsureValidProfile(profileId);
        if (bundle is null)
        {
            return false;
        }
        var touched = false;
        foreach (var (appId, docs) in bundle)
        {
            if (!AppIds.IsValid(appId))
            {
                continue;
            }
            touched = true;
            var accepted = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (key, data) in docs ?? new Dictionary<string, JsonElement>())
            {
                if (accepted.Count >= MaxKeysPerApp)
                {
                    break;
                }
                if (!AppDataKeys.IsValid(key) || !IsStorable(data))
                {
                    continue;
                }
                if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(data, PersistenceJsonContext.Default.JsonElement)) > MaxDataBytes)
                {
                    continue;
                }
                accepted[key] = data;
            }

            lock (AppLock(profileId, appId))
            {
                var appDir = AppDir(profileId, appId);
                if (Directory.Exists(appDir))
                {
                    foreach (var key in StoredKeys(appDir, removeLeftovers: true))
                    {
                        if (accepted.ContainsKey(key))
                        {
                            continue;
                        }
                        try { SafeJsonFile.Delete(FilePath(profileId, appId, key)); } catch { /* best effort */ }
                        DocumentChanged?.Invoke(profileId, appId, key);
                    }
                }
                foreach (var (key, data) in accepted)
                {
                    ImportUnlocked(profileId, appId, key, data);
                }
                ClearMovedApps(profileId, appId);
            }
        }

        if (touched && string.Equals(profileId, ActiveProfileId, StringComparison.Ordinal))
        {
            ResetRequested?.Invoke(profileId);
        }
        return touched;
    }

    /// <summary>Tells every running app instance to reload; the active profile changed under them.</summary>
    public void NotifyReset(string profileId) => ResetRequested?.Invoke(profileId);

    /// <summary>
    /// One-time startup migration from the account-wide layout
    /// (<c>app-data/&lt;appId&gt;/</c>) to the active profile's folder. An app
    /// that already exists there is skipped and its legacy folder is left in
    /// place. Idempotent: once moved, nothing is left at the legacy path.
    /// </summary>
    public void MigrateLegacyLayout()
    {
        var activeId = ActiveProfileId;
        if (!IsValidProfileId(activeId) || !Directory.Exists(RootDir))
        {
            return;
        }
        foreach (var legacy in Directory.EnumerateDirectories(RootDir).ToList())
        {
            var appId = Path.GetFileName(legacy);
            if (!AppIds.IsValid(appId))
            {
                continue;
            }
            var target = AppDir(activeId, appId);
            if (Directory.Exists(target))
            {
                continue;
            }
            try
            {
                Directory.CreateDirectory(ProfileDir(activeId));
                Directory.Move(legacy, target);
            }
            catch (IOException ex)
            {
                Console.Error.WriteLine($"[app-data] could not migrate {appId}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Keys a read finds, sorted: a save, or a complete temp file an interrupted swap left. A last good copy or temp file
    /// with neither belongs to a deleted key; with <paramref name="removeLeftovers"/> (under the app's lock) it is removed.
    /// </summary>
    private static List<string> StoredKeys(string appDir, bool removeLeftovers = false)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(appDir))
        {
            var name = Path.GetFileName(file);
            var key = name.EndsWith(".json", StringComparison.Ordinal) ? name[..^5]
                : name.EndsWith(".json.bak", StringComparison.Ordinal) || name.EndsWith(".json.tmp", StringComparison.Ordinal) ? name[..^9]
                : name.EndsWith(".json.bak.tmp", StringComparison.Ordinal) ? name[..^13]
                : null;
            if (key is not null && AppDataKeys.IsValid(key))
            {
                names.Add(key);
            }
        }
        var keys = new List<string>(names.Count);
        foreach (var key in names)
        {
            var path = Path.Combine(appDir, key + ".json");
            if (SafeJsonFile.Exists(path))
            {
                keys.Add(key);
            }
            else if (removeLeftovers)
            {
                try { SafeJsonFile.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next listing retries */ }
            }
        }
        return keys;
    }

    private static int CountKeys(string appDir) => Directory.Exists(appDir) ? StoredKeys(appDir).Count : 0;

    /// <summary>
    /// Null only when the file is missing, or when its content is not a document and has been moved to its kept copy, which
    /// the load-problem notice names. A file that cannot be opened, or one that cannot be moved aside, throws and stays.
    /// </summary>
    private AppDataFile? TryReadUnlocked(string profileId, string appId, string key)
    {
        var path = FilePath(profileId, appId, key);
        byte[]? raw;
        try
        {
            raw = SafeJsonFile.ReadBytes(path, KeptPath(profileId, appId, key), out _, appId, IsDocument);
            LoggedUnreadable.TryRemove(path, out _);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Unreadable(path, $"could not be opened ({ex.GetType().Name}: {ex.Message})", ex);
        }
        if (raw is null)
        {
            return null;
        }

        string json;
        using (var reader = new StreamReader(new MemoryStream(raw), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            json = reader.ReadToEnd();
        }
        AppDataFile? doc = null;
        try
        {
            doc = JsonSerializer.Deserialize(json, PersistenceJsonContext.Default.AppDataFile);
        }
        catch (Exception)
        {
            // Not a document; kept aside below.
        }
        if (doc is not null && doc.Data.ValueKind != JsonValueKind.Undefined)
        {
            return doc;
        }
        // A repeat read finds the copy it made before. The notice names the copy only once the save is gone, as the app then starts over.
        var kept = LoadProblems.KeepCopy(KeptPath(profileId, appId, key), raw);
        if (kept is null)
        {
            LoadProblems.ReportKept(path, json, [], null, appId);
            throw Unreadable(path, "is not a document and could not be kept aside");
        }
        try
        {
            MarkMoved(profileId, appId, key);
            // Left in place it would hold back every backup and export of the profile, with no way out for an app that never rewrites it.
            SafeJsonFile.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LoadProblems.ReportKept(path, json, [], null, appId);
            throw Unreadable(path, $"is not a document and could not be moved aside ({ex.GetType().Name}: {ex.Message})", ex);
        }
        LoadProblems.ReportKept(path, json, [], kept, appId);
        return null;
    }

    private static bool IsDocument(byte[] content)
    {
        try
        {
            return JsonSerializer.Deserialize(content, PersistenceJsonContext.Default.AppDataFile) is { } doc && doc.Data.ValueKind != JsonValueKind.Undefined;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Once per failure of a file: the SDK retries a 503 for as long as the app is open.
    private static readonly ConcurrentDictionary<string, byte> LoggedUnreadable = new(StringComparer.Ordinal);

    /// <summary>True while a failure of <paramref name="path"/> is logged and not yet cleared by a good read; tests only.</summary>
    internal static bool HasLoggedUnreadable(string path) => LoggedUnreadable.ContainsKey(path);

    private static AppDataUnreadableException Unreadable(string path, string why, Exception? inner = null)
    {
        if (LoggedUnreadable.TryAdd(path, 0))
        {
            Nexus.Service.Platform.ServiceLog.Warn($"[app-data] {path} {why}; it is left as it is, and reads, writes, exports and backups of it fail until it can be read");
        }
        return new AppDataUnreadableException($"{Path.GetFileName(path)} {why}", inner);
    }

    private const int ReplaceRetryDelayMs = 50;

    private static void WriteFile(string appDir, string path, AppDataFile file)
    {
        Directory.CreateDirectory(appDir);
        var json = JsonSerializer.Serialize(file, PersistenceJsonContext.Default.AppDataFile);
        try
        {
            SafeJsonFile.Write(path, json);
        }
        catch (IOException)
        {
            // A foreign handle (scanner, backup tool) has no event to wait on, so back off once, bounded.
            Thread.Sleep(ReplaceRetryDelayMs);
            SafeJsonFile.Write(path, json);
        }
    }
}
