using System;
using System.Collections.Generic;

namespace Nexus.Service.Widgets;

/// <summary>Persisted record of where each user-root app came from; the load gate and the source migration both read it.</summary>
public sealed class AppSourceState
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Set once the first migration pass has recorded every app already in the user root.</summary>
    public bool Seeded { get; set; }

    /// <summary>User-root apps without a verifiable receipt, keyed by app id.</summary>
    public Dictionary<string, AppSourceEntry> Apps { get; set; } = new();

    /// <summary>Apps the migration moved to the side-load root, newest last.</summary>
    public List<AppMovedRecord> Moved { get; set; } = new();

    public bool NoticeDismissed { get; set; }
}

public sealed class AppSourceEntry
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>The installed version this record describes; a different version on disk invalidates it.</summary>
    public string Version { get; set; } = "";

    public string State { get; set; } = AppSourceStates.Pending;

    /// <summary>True when the app was in the user root at the first migration pass.</summary>
    public bool Preexisting { get; set; }

    /// <summary>Passes in which the store positively reported the app id as unknown.</summary>
    public int AbsentSightings { get; set; }

    public DateTimeOffset? LastAbsentAt { get; set; }
}

public static class AppSourceStates
{
    public const string Pending = "pending";
    public const string StoreKnown = "storeKnown";
    public const string BundledCopy = "bundledCopy";
}

public sealed class AppMovedRecord
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTimeOffset MovedAt { get; set; }
}
