using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace Nexus.Service.Assist.Session;

/// <summary>
/// The page and browser-local UI state both dashboards share. The customer's Nexus reports through
/// local routes and the service pushes ui_nav / ui_state frames to the rep; the rep's frames arrive on
/// the sealed session and reach the customer through the status poll.
/// </summary>
public sealed class AssistViewingState
{
    public const int MaxPathChars = 512;
    public const int MaxKeyChars = 256;
    public const int MaxValueChars = 64 * 1024;
    public const int MaxKeys = 256;
    private const int MaxSnapshotBytes = 192 * 1024;

    private readonly object _lock = new();
    private string? _path;
    private string _origin = "";
    private long _seq;
    private readonly Dictionary<string, string> _customerUi = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _repUi = new(StringComparer.Ordinal);
    private long _repUiSeq;
    private long _toRepSeq;
    private long _lastRepFrameSeq;
    private Action<byte[]>? _sendToRep;

    /// <summary>Set by the coordinator; delivers a sealed frame to the rep while a session is active.</summary>
    public void AttachSender(Action<byte[]> sendToRep) => Volatile.Write(ref _sendToRep, sendToRep);

    public string? Path { get { lock (_lock) return _path; } }

    public (string? Path, long Seq, string Origin) Current { get { lock (_lock) return (_path, _seq, _origin); } }

    /// <summary>Every key the rep changed this session (null = removed) and a sequence that bumps on each change.</summary>
    public (Dictionary<string, string?> Ui, long Seq) RepUi
    {
        get { lock (_lock) return (new Dictionary<string, string?>(_repUi, StringComparer.Ordinal), _repUiSeq); }
    }

    public static bool IsSafePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathChars || path[0] != '/')
            return false;
        foreach (var c in path)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))
                return false;
        }
        return true;
    }

    public static bool IsValidKey(string? key) => key is { Length: > 0 and <= MaxKeyChars } && !HasControl(key);

    private static bool HasControl(string s)
    {
        foreach (var c in s)
        {
            if (char.IsControl(c))
                return true;
        }
        return false;
    }

    public void SetFromCustomer(string path)
    {
        byte[]? frame = null;
        lock (_lock)
        {
            if (!SetLocked(path, "customer"))
                return;
            frame = NavFrameLocked();
        }
        Send(frame);
    }

    public void SetFromRep(string path)
    {
        lock (_lock) SetLocked(path, "rep");
    }

    private bool SetLocked(string path, string origin)
    {
        if (string.Equals(_path, path, StringComparison.Ordinal))
            return false;
        _path = path;
        _origin = origin;
        _seq++;
        return true;
    }

    public void ApplyCustomerSnapshot(IReadOnlyDictionary<string, string> snapshot)
    {
        byte[]? frame;
        lock (_lock)
        {
            _customerUi.Clear();
            foreach (var (k, v) in snapshot)
                _customerUi[k] = v;
            frame = SnapshotFrameLocked();
        }
        Send(frame);
    }

    public void ApplyCustomerChanges(IReadOnlyDictionary<string, string?> changes)
    {
        var frames = new List<byte[]>(changes.Count);
        lock (_lock)
        {
            foreach (var (k, v) in changes)
            {
                if (v is null) _customerUi.Remove(k);
                else _customerUi[k] = v;
                frames.Add(KeyFrameLocked(k, v));
            }
        }
        foreach (var f in frames)
            Send(f);
    }

    public void ApplyRepChange(string key, string? value)
    {
        lock (_lock)
        {
            _repUi[key] = value;
            if (value is null) _customerUi.Remove(key);
            else _customerUi[key] = value;
            _repUiSeq++;
        }
    }

    /// <summary>
    /// Called for every rep ui frame. A sequence at or below the last one means a new rep dashboard
    /// (first frame or a reload), which gets the customer's page and full UI state. Returns true when
    /// the customer's page was sent, so the rep's own startup page must not override it.
    /// </summary>
    public bool NoteRepFrame(long seq)
    {
        byte[]? snapshot = null, nav = null;
        lock (_lock)
        {
            var fresh = seq <= _lastRepFrameSeq || _lastRepFrameSeq == 0;
            _lastRepFrameSeq = seq;
            if (!fresh)
                return false;
            if (_customerUi.Count > 0)
                snapshot = SnapshotFrameLocked();
            if (_path is not null && _origin == "customer")
                nav = NavFrameLocked();
        }
        Send(snapshot);
        Send(nav);
        return nav is not null;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _path = null;
            _origin = "";
            _customerUi.Clear();
            _repUi.Clear();
            _lastRepFrameSeq = 0;
        }
        Volatile.Write(ref _ping, null);
    }

    /// <summary>Forwards one opaque co-browse chunk from the customer's page to the rep as a cb frame.</summary>
    public void SendCobrowse(string chunk)
    {
        var buffer = new ArrayBufferWriter<byte>(chunk.Length + 32);
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("t", "cb");
            w.WriteString("d", chunk);
            w.WriteEndObject();
        }
        Send(buffer.WrittenSpan.ToArray());
    }

    private void Send(byte[]? frame)
    {
        if (frame is not null)
            Volatile.Read(ref _sendToRep)?.Invoke(frame);
    }

    private byte[] NavFrameLocked() => Build(w =>
    {
        w.WriteString("t", "ui_nav");
        w.WriteString("route", _path);
        w.WriteString("from", "customer");
        w.WriteNumber("seq", ++_toRepSeq);
    });

    private byte[] KeyFrameLocked(string key, string? value) => Build(w =>
    {
        w.WriteString("t", "ui_state");
        w.WriteString("key", key);
        if (value is null) w.WriteNull("value");
        else w.WriteString("value", value);
        w.WriteString("from", "customer");
        w.WriteNumber("seq", ++_toRepSeq);
    });

    private byte[]? SnapshotFrameLocked()
    {
        var frame = Build(w =>
        {
            w.WriteString("t", "ui_state");
            w.WriteStartObject("snapshot");
            foreach (var (k, v) in _customerUi)
                w.WriteString(k, v);
            w.WriteEndObject();
            w.WriteString("from", "customer");
            w.WriteNumber("seq", ++_toRepSeq);
        });
        return frame.Length <= MaxSnapshotBytes ? frame : null;
    }

    private static byte[] Build(Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private AssistPing? _ping;
    private long _pingSeq;

    /// <summary>The rep's latest ping, or null once it is older than <paramref name="maxAge"/>.</summary>
    public AssistPing? RecentPing(TimeSpan maxAge)
    {
        var ping = Volatile.Read(ref _ping);
        return ping is not null && DateTime.UtcNow - ping.AtUtc <= maxAge ? ping : null;
    }

    public void Ping(string target, double x, double y) =>
        Volatile.Write(ref _ping, new AssistPing(Interlocked.Increment(ref _pingSeq), target, x, y, DateTime.UtcNow));
}

public sealed record AssistPing(long Seq, string Target, double X, double Y, DateTime AtUtc);
