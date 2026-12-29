using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nexus.Service.Models.Clipboard;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// Clipboard history owned by this process: watches the surface, keeps the
/// in-memory store, re-copies on request. History content is never written to
/// disk and never logged.
/// </summary>
internal sealed class LocalClipboardHistory : IClipboardHistory, IDisposable
{
    internal const int PreviewChars = 2000;
    internal const int MaxStoredPaths = 5000;
    internal const int MaxListedFiles = 100;

    private readonly IClipboardSurface _surface;
    private readonly ClipboardHistoryStore _store;
    private readonly Func<string, bool> _pathExists;
    // Serializes capture against re-copy so the own-write token is recorded before the watcher can read it.
    private readonly object _gate = new();
    private long _lastToken = -1;
    private readonly Action<bool>? _savePaused;
    private volatile bool _paused;
    private bool _awaitingPausedValue;
    private bool _started;
    private bool _surfaceStarted;

    public LocalClipboardHistory(IClipboardSurface surface, ClipboardHistoryStore? store = null, Func<string, bool>? pathExists = null,
        Func<bool>? loadPaused = null, Action<bool>? savePaused = null, bool awaitPausedValue = false)
    {
        _surface = surface;
        _store = store ?? new ClipboardHistoryStore();
        _pathExists = pathExists ?? (p => File.Exists(p) || Directory.Exists(p));
        // Only the paused flag outlives the process; the history itself stays in memory.
        _paused = loadPaused?.Invoke() ?? false;
        // A process that does not own the persisted flag (the Windows helper) captures nothing, not even the
        // initial read, until its owner sends the value.
        _awaitingPausedValue = awaitPausedValue;
        _paused |= awaitPausedValue;
        _savePaused = savePaused;
    }

    /// <summary>A history whose paused flag is read from and written to the settings document.</summary>
    internal static LocalClipboardHistory WithPersistedPause(IClipboardSurface surface, Persistence.IConfigStore config)
        => new(surface,
            loadPaused: () => config.Load().ClipboardHistoryPaused,
            savePaused: paused => config.Update(s => s.ClipboardHistoryPaused = paused));

    public event Action? Changed;

    /// <summary>Starts watching and seeds the history with whatever is on the clipboard now.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started || !_surface.IsSupported)
            {
                return;
            }
            _started = true;
        }
        try
        {
            _surface.Start(OnSurfaceChanged);
            // The initial read happens exactly once, after the listener exists: here when the paused value is
            // already known, otherwise in SetPausedAsync when it arrives (which sees the surface started).
            bool seed;
            lock (_gate)
            {
                _surfaceStarted = true;
                seed = !_awaitingPausedValue;
            }
            if (seed)
            {
                OnSurfaceChanged();
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] start failed: {ex.GetType().Name}");
        }
    }

    internal void OnSurfaceChanged()
    {
        var added = false;
        lock (_gate)
        {
            if (_paused)
            {
                return;
            }
            var token = _surface.ChangeToken();
            // A token equal to the last one seen is either a repeat notification or the change our own re-copy made.
            if (token >= 0 && token == _lastToken)
            {
                return;
            }
            _lastToken = token;
            var content = _surface.Read();
            if (content is not null)
            {
                _store.Add(content);
                added = true;
            }
        }
        if (added)
        {
            Changed?.Invoke();
        }
    }

    public Task<ClipboardHistoryPayload> GetAsync() => Task.FromResult(BuildPayload());

    public Task<byte[]?> GetThumbnailAsync(string id)
        => Task.FromResult(_store.TryGet(id, out var e) && e.Content is ImageContent img ? img.Thumbnail : null);

    public Task<ClipboardHistoryOutcome> CopyAsync(string id)
    {
        ClipboardHistoryOutcome outcome;
        lock (_gate)
        {
            outcome = CopyLocked(id);
        }
        if (outcome.Ok)
        {
            Changed?.Invoke();
        }
        return Task.FromResult(outcome);
    }

    private ClipboardHistoryOutcome CopyLocked(string id)
    {
        if (!_surface.IsSupported)
        {
            return Fail(ClipboardHistoryErrors.Unsupported, "Clipboard history is not available on this system.", 501);
        }
        if (!_store.TryGet(id, out var entry))
        {
            return Fail(ClipboardHistoryErrors.NotFound, "That clipboard item is no longer in the history.", 404);
        }
        var content = entry.Content;
        if (content is TextContent { Truncated: true })
        {
            return Fail(ClipboardHistoryErrors.TooLarge, "This text is too large to copy again.", 409);
        }
        if (content is ImageContent { TooLarge: true })
        {
            return Fail(ClipboardHistoryErrors.TooLarge, "This image is too large to copy again.", 409);
        }
        if (content is FilesContent files)
        {
            var existing = files.Paths.Where(_pathExists).ToList();
            if (existing.Count == 0)
            {
                return Fail(ClipboardHistoryErrors.MissingFiles, "None of the copied files exist anymore.", 409);
            }
            // The restored list is always a copy, even when the source was a cut.
            content = new FilesContent(existing, false);
        }
        var token = _surface.Write(content);
        if (token < 0)
        {
            return Fail(ClipboardHistoryErrors.Failed, "The clipboard could not be written.", 500);
        }
        _lastToken = token;
        _store.Touch(id);
        return new ClipboardHistoryOutcome(BuildPayload());
    }

    public Task<ClipboardHistoryOutcome> RemoveAsync(string id)
    {
        var removed = _store.Remove(id);
        if (removed)
        {
            Changed?.Invoke();
        }
        return Task.FromResult(new ClipboardHistoryOutcome(BuildPayload()));
    }

    public Task<ClipboardHistoryOutcome> ClearAsync()
    {
        _store.Clear();
        Changed?.Invoke();
        return Task.FromResult(new ClipboardHistoryOutcome(BuildPayload()));
    }

    public Task<ClipboardHistoryOutcome> SetPausedAsync(bool paused)
    {
        var seed = false;
        var changed = false;
        lock (_gate)
        {
            if (_awaitingPausedValue)
            {
                _awaitingPausedValue = false;
                _paused = paused;
                seed = !paused && _surfaceStarted;
                changed = true;
            }
            else if (_paused != paused)
            {
                _paused = paused;
                _savePaused?.Invoke(paused);
                changed = true;
            }
        }
        if (seed)
        {
            // The deferred initial read: only now is the history allowed to look at the clipboard.
            OnSurfaceChanged();
        }
        if (changed)
        {
            Changed?.Invoke();
        }
        return Task.FromResult(new ClipboardHistoryOutcome(BuildPayload()));
    }

    internal ClipboardHistoryPayload BuildPayload()
    {
        var payload = new ClipboardHistoryPayload { Supported = _surface.IsSupported, Paused = _paused };
        if (!payload.Supported)
        {
            return payload;
        }
        foreach (var entry in _store.Snapshot())
        {
            payload.Items.Add(ToItem(entry));
        }
        return payload;
    }

    private ClipboardHistoryItem ToItem(ClipboardEntry entry)
    {
        var item = new ClipboardHistoryItem
        {
            Id = entry.Id,
            CopiedAt = entry.CopiedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
        };
        switch (entry.Content)
        {
            case TextContent t:
                item.Kind = "text";
                item.Text = t.Text.Length > PreviewChars ? PreviewOf(t.Text) : t.Text;
                item.CharCount = t.OriginalLength;
                item.Truncated = t.Truncated;
                item.Available = !t.Truncated;
                break;
            case ImageContent i:
                item.Kind = "image";
                item.Image = new ClipboardImageInfo { Width = i.Width, Height = i.Height, TooLarge = i.TooLarge };
                item.Available = !i.TooLarge;
                break;
            case FilesContent f:
                item.Kind = "files";
                item.Files = f.Paths.Take(MaxListedFiles).Select(p => new ClipboardFileInfo
                {
                    Name = FileName(p),
                    Path = p,
                    Exists = _pathExists(p),
                }).ToList();
                item.Available = item.Files.Any(x => x.Exists) || f.Paths.Skip(MaxListedFiles).Any(_pathExists);
                break;
        }
        return item;
    }

    private static string PreviewOf(string text)
    {
        var cut = PreviewChars;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }
        return text[..cut];
    }

    internal static string FileName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var name = Path.GetFileName(trimmed);
        return name.Length == 0 ? path : name;
    }

    private ClipboardHistoryOutcome Fail(string error, string msg, int status)
        => new(BuildPayload(), error, msg, status);

    public void Dispose() => _surface.Dispose();
}
