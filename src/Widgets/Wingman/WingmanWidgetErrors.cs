using System;
using System.Collections.Generic;
using System.Linq;
using Nexus.Service.Models.Widgets;

namespace Nexus.Service.Widgets.Wingman;

/// <summary>The last few load and runtime errors per Wingman widget, held in memory for the model to read back and fix its own code.</summary>
public sealed class WingmanWidgetErrors
{
    public const int PerWidget = 5;
    public const int MaxMessageChars = 1000;

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal) { "boot-error", "worker-error", "unhandled-rejection", "callback-error", "log-error" };

    private readonly object _gate = new();
    private readonly Dictionary<string, List<WingmanWidgetErrorEntry>> _byApp = new(StringComparer.Ordinal);

    public static bool IsKnownKind(string kind) => Kinds.Contains(kind);

    /// <summary>Returns false for a report that names no known kind or carries no message.</summary>
    public bool Add(string appId, WingmanWidgetErrorReport report)
    {
        if (!Kinds.Contains(report.Kind) || string.IsNullOrWhiteSpace(report.Message)) return false;
        var message = report.Message.Length > MaxMessageChars ? report.Message[..MaxMessageChars] : report.Message;
        var entry = new WingmanWidgetErrorEntry
        {
            Kind = report.Kind,
            Message = message,
            Line = report.Line,
            Column = report.Column,
            Version = report.Version is { Length: <= 32 } v ? v : null,
            At = DateTimeOffset.UtcNow.ToString("O"),
        };
        lock (_gate)
        {
            if (!_byApp.TryGetValue(appId, out var list))
            {
                list = new List<WingmanWidgetErrorEntry>();
                _byApp[appId] = list;
            }
            // The same failure repeats on every remount; keep one copy.
            if (list.Count > 0 && list[^1].Kind == entry.Kind && list[^1].Message == entry.Message && list[^1].Line == entry.Line) return true;
            list.Add(entry);
            if (list.Count > PerWidget) list.RemoveAt(0);
        }
        return true;
    }

    public IReadOnlyList<WingmanWidgetErrorEntry> Get(string appId)
    {
        lock (_gate)
        {
            return _byApp.TryGetValue(appId, out var list) ? list.ToList() : new List<WingmanWidgetErrorEntry>();
        }
    }

    public int Count(string appId)
    {
        lock (_gate)
        {
            return _byApp.TryGetValue(appId, out var list) ? list.Count : 0;
        }
    }

    /// <summary>An update starts a fresh run, so the old version's errors no longer apply.</summary>
    public void Clear(string appId)
    {
        lock (_gate)
        {
            _byApp.Remove(appId);
        }
    }
}
