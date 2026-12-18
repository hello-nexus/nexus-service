using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Nexus.Service.Platform.Linux;

namespace Nexus.Service.Platform.Clipboard.History;

/// <summary>
/// Linux clipboard through <c>wl-paste</c>/<c>wl-copy</c> (Wayland) or <c>xclip</c> (X11).
/// The service is a root daemon, so every tool is spawned as the session user
/// (<see cref="LinuxSession.WrapSpawnAsSessionUser"/>) inside that user's display.
/// Wayland changes arrive from <c>wl-paste --watch</c>; X11 has no cheap
/// notification without a native extension, so the CLIPBOARD selection is polled.
/// Missing tools or no session: <see cref="IsSupported"/> is false, nothing throws.
/// </summary>
internal sealed class LinuxClipboardSurface : IClipboardSurface
{
    internal const int X11PollMs = 1000;
    private const int ToolTimeoutMs = 4000;
    private const int MaxTextBytes = 16 * 1024 * 1024;
    private const int MaxImageReadBytes = 64 * 1024 * 1024;
    private const int PollFingerprintBytes = 256 * 1024;
    private const int MaxStampBytes = 64;
    private const int PollPrefixBytes = 4096;
    private const int WatchFailuresBeforeGivingUp = 3;
    private const string KdePasswordHint = "x-kde-passwordManagerHint";
    private const string GnomeCopiedFiles = "x-special/gnome-copied-files";

    private enum Backend { None, Wayland, X11 }

    private readonly CancellationTokenSource _cts = new();
    private Thread? _watcher;
    private Backend _backend = Backend.None;
    private long _checkedAt;
    private volatile bool _watchBroken;

    public bool IsSupported => !_watchBroken && Resolve() != Backend.None;

    public void Start(Action changed)
    {
        if (_watcher is not null || !OperatingSystem.IsLinux())
        {
            return;
        }
        _watcher = new Thread(() => WatchLoop(changed)) { IsBackground = true, Name = "clipboard-history-watch" };
        _watcher.Start();
    }

    public long ChangeToken() => -1;

    private Backend Resolve()
    {
        if (!OperatingSystem.IsLinux())
        {
            return Backend.None;
        }
        var now = Environment.TickCount64;
        // A positive answer sticks; a negative one is rechecked (the session user may log in later).
        if (_backend != Backend.None || now - Volatile.Read(ref _checkedAt) < 10_000)
        {
            return _backend;
        }
        Volatile.Write(ref _checkedAt, now);
        _backend = Detect();
        return _backend;
    }

    private static Backend Detect()
    {
        if (LinuxSession.IsRootDaemon && LinuxSession.SessionUid is null)
        {
            return Backend.None;
        }
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) && OnPath("wl-paste") && OnPath("wl-copy"))
        {
            return Backend.Wayland;
        }
        var display = LinuxSession.SessionDisplay ?? Environment.GetEnvironmentVariable("DISPLAY");
        if (!string.IsNullOrEmpty(display) && OnPath("xclip"))
        {
            return Backend.X11;
        }
        return Backend.None;
    }

    private static bool OnPath(string tool)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        return path.Split(':', StringSplitOptions.RemoveEmptyEntries).Any(dir => File.Exists(Path.Combine(dir, tool)));
    }

    // ---- watching ----

    private void WatchLoop(Action changed)
    {
        var failures = 0;
        while (!_cts.IsCancellationRequested)
        {
            var backend = Resolve();
            if (backend == Backend.None)
            {
                Sleep(5000);
                continue;
            }
            if (backend == Backend.X11)
            {
                PollX11(changed);
                return;
            }
            var started = Environment.TickCount64;
            WatchWayland(changed);
            // A compositor without the data-control protocol exits at once, every time.
            failures = Environment.TickCount64 - started < 3000 ? failures + 1 : 0;
            if (failures >= WatchFailuresBeforeGivingUp)
            {
                _watchBroken = true;
                ServiceLog.Warn("[clipboard-history] wl-paste --watch keeps exiting (compositor without data-control?); clipboard history unavailable");
                return;
            }
            Sleep(2000);
        }
    }

    private void WatchWayland(Action changed)
    {
        try
        {
            var (file, args) = LinuxSession.WrapSpawnAsSessionUser("wl-paste", new List<string> { "--watch", "echo", "changed" });
            var psi = NewStartInfo(file, args);
            psi.RedirectStandardOutput = true;
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return;
            }
            using var reg = _cts.Token.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { } });
            while (proc.StandardOutput.ReadLine() is not null)
            {
                try { changed(); }
                catch (Exception ex) { ServiceLog.Warn($"[clipboard-history] change handler failed: {ex.GetType().Name}"); }
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] wl-paste watch failed: {ex.GetType().Name}");
        }
    }

    private void PollX11(Action changed)
    {
        string? last = null;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var fingerprint = X11Fingerprint();
                if (last is not null && fingerprint != last)
                {
                    changed();
                }
                last = fingerprint;
            }
            catch (Exception ex)
            {
                ServiceLog.Warn($"[clipboard-history] x11 poll failed: {ex.GetType().Name}");
            }
            Sleep(X11PollMs);
        }
    }

    // The cheap signal is the target list plus the selection timestamp, so an idle poll reads no
    // payload. A source that does not answer the timestamp target falls back to the head of the
    // preferred payload, kept even when the read is cut at the cap, so a large copy still moves it.
    private string X11Fingerprint()
    {
        var types = ListTypes();
        var stamp = ReadType("TIMESTAMP", MaxStampBytes, allowPartial: true);
        // A timestamp alone is not trusted: some owners answer a constant, so a small content prefix is always folded in.
        var pick = PickRead(types);
        var headBytes = IsUsableStamp(stamp) ? PollPrefixBytes : PollFingerprintBytes;
        var head = pick is null ? null : ReadType(pick.Value.Type, headBytes, allowPartial: true);
        return BuildFingerprint(types, stamp, head);
    }

    /// <summary>A timestamp answer that carries information: short, and not empty or all zero.</summary>
    internal static bool IsUsableStamp(byte[]? stamp)
        => stamp is { Length: > 0 and <= 20 } && stamp.Any(b => b != 0 && b != (byte)'0' && b != (byte)'\n');

    /// <summary>The change signal of one X11 poll: sorted targets, the timestamp when it is usable, and always a hash of the payload prefix.</summary>
    internal static string BuildFingerprint(IEnumerable<string> types, byte[]? stamp, byte[]? head)
    {
        var list = string.Join('|', types.OrderBy(t => t, StringComparer.Ordinal));
        var stampPart = IsUsableStamp(stamp) ? ClipboardHash.Of(stamp!) : "";
        return list + "@" + stampPart + "#" + ClipboardHash.Of(head ?? Array.Empty<byte>());
    }

    private void Sleep(int ms)
    {
        try { _cts.Token.WaitHandle.WaitOne(ms); }
        catch (ObjectDisposedException) { }
    }

    // ---- reading ----

    public ClipboardContent? Read()
    {
        if (!IsSupported)
        {
            return null;
        }
        try
        {
            var types = ListTypes();
            if (types.Count == 0)
            {
                return null;
            }
            if (types.Contains(KdePasswordHint)
                && Encoding.UTF8.GetString(ReadType(KdePasswordHint, 256) ?? Array.Empty<byte>()).Trim().Equals("secret", StringComparison.Ordinal))
            {
                return null;
            }
            var pick = PickRead(types);
            if (pick is null)
            {
                return null;
            }
            var (kind, type) = pick.Value;
            switch (kind)
            {
                case 'f':
                    {
                        var data = ReadType(type, MaxTextBytes);
                        if (data is null)
                        {
                            return null;
                        }
                        var wasCut = false;
                        if (types.Contains(GnomeCopiedFiles))
                        {
                            var head = Encoding.UTF8.GetString(ReadType(GnomeCopiedFiles, 4096) ?? Array.Empty<byte>());
                            wasCut = head.StartsWith("cut", StringComparison.Ordinal);
                        }
                        var paths = ParseUriList(Encoding.UTF8.GetString(data), LocalClipboardHistory.MaxStoredPaths);
                        return paths.Count == 0 ? null : new FilesContent(paths, wasCut);
                    }
                case 't':
                    {
                        var data = ReadType(type, MaxTextBytes);
                        if (data is null || data.Length == 0)
                        {
                            return null;
                        }
                        return TextContent.From(Encoding.UTF8.GetString(data));
                    }
                default:
                    {
                        var data = ReadType(type, MaxImageReadBytes);
                        return data is null ? null : ClipboardImageCodec.FromEncoded(data);
                    }
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] linux read failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Which advertised type to read: files, then text, then a PNG image.</summary>
    internal static (char Kind, string Type)? PickRead(IReadOnlyCollection<string> types)
    {
        if (types.Contains("text/uri-list"))
        {
            return ('f', "text/uri-list");
        }
        foreach (var t in new[] { "text/plain;charset=utf-8", "UTF8_STRING", "text/plain" })
        {
            if (types.Contains(t))
            {
                return ('t', t);
            }
        }
        return types.Contains("image/png") ? ('i', "image/png") : null;
    }

    /// <summary>file:// lines of a text/uri-list to local paths; comments and non-file URIs are ignored.</summary>
    internal static List<string> ParseUriList(string text, int maxPaths)
    {
        var paths = new List<string>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('#') || paths.Count >= maxPaths)
            {
                continue;
            }
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                paths.Add(uri.LocalPath);
            }
        }
        return paths;
    }

    private HashSet<string> ListTypes()
    {
        var backend = Resolve();
        var args = backend == Backend.Wayland
            ? new List<string> { "--list-types" }
            : new List<string> { "-selection", "clipboard", "-t", "TARGETS", "-o" };
        var (exit, output) = RunTool(backend == Backend.Wayland ? "wl-paste" : "xclip", args, 64 * 1024);
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (exit == 0 && output is not null)
        {
            foreach (var line in Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                set.Add(line.Trim());
            }
        }
        return set;
    }

    private byte[]? ReadType(string type, int maxBytes, bool allowPartial = false)
    {
        var backend = Resolve();
        var args = backend == Backend.Wayland
            ? new List<string> { "--no-newline", "--type", type }
            : new List<string> { "-selection", "clipboard", "-t", type, "-o" };
        var (exit, output) = RunTool(backend == Backend.Wayland ? "wl-paste" : "xclip", args, maxBytes, allowPartial);
        return exit == 0 ? output : null;
    }

    // ---- writing ----

    public long Write(ClipboardContent content)
    {
        if (!IsSupported)
        {
            return -1;
        }
        try
        {
            (string? type, byte[]? data) = content switch
            {
                TextContent t => ("text/plain;charset=utf-8", Encoding.UTF8.GetBytes(t.Text)),
                FilesContent f => FilesPayload(f),
                ImageContent { Png: { } png } => ("image/png", png),
                _ => (null, null),
            };
            if (type is null || data is null)
            {
                return -1;
            }
            var backend = Resolve();
            var ok = backend == Backend.Wayland
                ? Spawn("wl-copy", new List<string> { "--type", type }, data)
                : Spawn("xclip", new List<string> { "-selection", "clipboard", "-t", type == "text/plain;charset=utf-8" ? "UTF8_STRING" : type, "-i" }, data);
            // No change counter here: the watcher re-reads our own write and dedupe moves it to the top.
            return ok ? 0 : -1;
        }
        catch (Exception ex)
        {
            ServiceLog.Warn($"[clipboard-history] linux write failed: {ex.GetType().Name}");
            return -1;
        }
    }

    private static (string Type, byte[] Data) FilesPayload(FilesContent f)
    {
        var uris = f.Paths.Select(p => new Uri(p).AbsoluteUri).ToList();
        var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "";
        var gnomeFamily = desktop.Contains("GNOME", StringComparison.OrdinalIgnoreCase)
            || desktop.Contains("Cinnamon", StringComparison.OrdinalIgnoreCase)
            || desktop.Contains("MATE", StringComparison.OrdinalIgnoreCase);
        // Nautilus-family file managers paste only their own list type, and "copy" keeps it a copy.
        return gnomeFamily
            ? (GnomeCopiedFiles, Encoding.UTF8.GetBytes("copy\n" + string.Join('\n', uris)))
            : ("text/uri-list", Encoding.UTF8.GetBytes(string.Join("\r\n", uris) + "\r\n"));
    }

    // ---- process plumbing ----

    private static ProcessStartInfo NewStartInfo(string file, List<string> args)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        LinuxSession.ApplySessionDisplayEnv(psi);
        return psi;
    }

    /// <summary>
    /// Runs a reader tool; stdout is read up to <paramref name="maxBytes"/>. Past the cap the tool is
    /// killed and the read fails, or with <paramref name="allowPartial"/> succeeds with the prefix read.
    /// </summary>
    private static (int Exit, byte[]? Output) RunTool(string tool, List<string> args, int maxBytes, bool allowPartial = false)
    {
        var (file, argv) = LinuxSession.WrapSpawnAsSessionUser(tool, args);
        var psi = NewStartInfo(file, argv);
        psi.RedirectStandardOutput = true;
        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (-1, null);
        }
        using var buffer = new MemoryStream();
        var copy = System.Threading.Tasks.Task.Run(() => CopyCapped(proc.StandardOutput.BaseStream, buffer, maxBytes, allowPartial));
        if (!copy.Wait(ToolTimeoutMs) || copy.Result == CapResult.Overflow)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, null);
        }
        if (copy.Result == CapResult.Truncated)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (0, buffer.ToArray());
        }
        if (!proc.WaitForExit(ToolTimeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, null);
        }
        return (proc.ExitCode, buffer.ToArray());
    }

    internal enum CapResult { Complete, Truncated, Overflow }

    /// <summary>Copies the stream into the buffer up to the cap; past it the buffer keeps the prefix when partial is allowed and the result says it was cut.</summary>
    internal static CapResult CopyCapped(Stream stream, MemoryStream buffer, int maxBytes, bool allowPartial)
    {
        var chunk = new byte[81920];
        int n;
        while ((n = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + n > maxBytes)
            {
                if (!allowPartial)
                {
                    return CapResult.Overflow;
                }
                buffer.Write(chunk, 0, (int)(maxBytes - buffer.Length));
                return CapResult.Truncated;
            }
            buffer.Write(chunk, 0, n);
        }
        return CapResult.Complete;
    }

    /// <summary>
    /// Runs a writer tool (wl-copy, xclip -i). These fork a background server that keeps the
    /// selection alive and would hold stdout open, so only stdin is redirected and only the
    /// foreground exit is awaited.
    /// </summary>
    private static bool Spawn(string tool, List<string> args, byte[] stdin)
    {
        var (file, argv) = LinuxSession.WrapSpawnAsSessionUser(tool, args);
        var psi = NewStartInfo(file, argv);
        psi.RedirectStandardInput = true;
        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return false;
        }
        using (var input = proc.StandardInput.BaseStream)
        {
            input.Write(stdin, 0, stdin.Length);
        }
        if (!proc.WaitForExit(ToolTimeoutMs))
        {
            try { proc.Kill(); } catch { }
            return false;
        }
        return proc.ExitCode == 0;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
