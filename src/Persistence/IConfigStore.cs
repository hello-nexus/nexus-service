namespace Nexus.Service.Persistence;

/// <summary>
/// Single source of truth for persisted user settings. Implementation is JsonConfigStore by default.
/// All controllers should call into this rather than reading/writing files themselves.
///
/// Reads are cheap (in-memory cache after first load). Writes are atomic via tmp+rename
/// and schedule an atomic disk write. Call FlushNow() when shutdown needs the
/// latest in-memory state on disk immediately.
/// </summary>
public interface IConfigStore
{
    /// <summary>Load (or return cached) settings document.</summary>
    NexusSettings Load();

    /// <summary>
    /// Atomically read-modify-write the settings document.
    /// The mutator runs against a snapshot under a lock; the resulting document is queued for persistence.
    /// </summary>
    void Update(System.Action<NexusSettings> mutator);

    /// <summary>
    /// Like <see cref="Update"/>, but the mutator returns whether it changed anything: false leaves the document
    /// untouched and raises nothing, and the check and the write happen under one lock. A mutator that returns
    /// false must not have mutated. The default raises OnChanged either way; stores with a lock override it.
    /// </summary>
    bool TryUpdate(System.Func<NexusSettings, bool> mutator)
    {
        var changed = false;
        Update(s => changed = mutator(s));
        return changed;
    }

    /// <summary>
    /// Runs <paramref name="reader"/> against the settings document without
    /// marking it dirty or raising OnChanged; the reader must not mutate. This
    /// default takes no lock, so a store with concurrent writers overrides it to
    /// read under the lock <see cref="Update"/> holds.
    /// </summary>
    void Read(System.Action<NexusSettings> reader) => reader(Load());

    /// <summary>Force any pending settings write to run now.</summary>
    void FlushNow();

    /// <summary>Like <see cref="FlushNow"/> but reports whether the document is durable; a store whose flush cannot fail keeps this default.</summary>
    bool TryFlushNow()
    {
        FlushNow();
        return true;
    }

    /// <summary>True when the settings file could be neither read nor moved aside: nothing is saved until the next start, so nothing durable may be derived from these settings.</summary>
    bool SavingStopped => false;

    /// <summary>Filesystem path of the active settings file (for diagnostics + tests).</summary>
    string SettingsPath { get; }

    /// <summary>Invalidate the in-memory cache so the next Load() re-reads from disk.</summary>
    void Reload();

    /// <summary>Fired after any Update() persists. Subscribers can react to setting changes.</summary>
    event System.Action? OnChanged;

    /// <summary>Raised under the store's lock on the thread that made the change, so a handler sees that change alone; it must be quick and must not write settings. A store without a lock never raises it.</summary>
    event System.Action<NexusSettings>? OnMutated { add { } remove { } }
}
