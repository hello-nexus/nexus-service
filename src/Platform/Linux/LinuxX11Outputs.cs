using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace Nexus.Service.Platform.Linux;

/// <summary>
/// X11 output geometry from <c>xrandr --query</c>, for placing a panel kiosk on
/// the monitor it belongs to. Wayland gives a client no way to choose an output
/// (hence <see cref="LinuxKWinPanelPlacement"/> on KDE); on X11 a plain
/// <c>--window-position</c> does it under any window manager.
/// </summary>
internal static class LinuxX11Outputs
{
    internal readonly record struct Output(string Name, int Width, int Height, int X, int Y);

    /// <summary>Long to short side from which an output can be the Y70. Kiosk placement
    /// asks it of portrait outputs only, as the KWin script does; <see cref="IsY70Shape"/>
    /// asks it both ways round and rules out 32:9.</summary>
    private const double Y70MinAspect = 3.0;

    /// <summary>Connector name inside a <c>/displays</c> id, which is
    /// <c>{Mfg}{Product:X4}-{connector}</c> with a readable EDID and bare
    /// <c>{connector}</c> without. Connector names carry their own dashes
    /// (<c>HDMI-A-1</c>), so only an exact-shape prefix is dropped.</summary>
    internal static string ConnectorFromDisplayId(string? displayId)
    {
        if (string.IsNullOrEmpty(displayId))
            return "";
        var dash = displayId.IndexOf('-');
        if (dash != 7)
            return displayId;
        for (var i = 0; i < 3; i++)
        {
            if (displayId[i] is < 'A' or > 'Z')
                return displayId;
        }
        for (var i = 3; i < 7; i++)
        {
            if (!Uri.IsHexDigit(displayId[i]))
                return displayId;
        }
        return displayId[(dash + 1)..];
    }

    /// <summary>Connected outputs from <c>xrandr --query</c>. The geometry token is
    /// post-rotation (<c>1100x3840+3440+0</c> for a rotated panel), which is what a
    /// window position needs; unmapped outputs carry no token and are skipped.</summary>
    internal static List<Output> Parse(string xrandrQuery)
    {
        var outputs = new List<Output>();
        foreach (var raw in xrandrQuery.Split('\n'))
        {
            // Mode lines are indented; output lines start at column 0.
            if (raw.Length == 0 || char.IsWhiteSpace(raw[0]))
                continue;
            var fields = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || !string.Equals(fields[1], "connected", StringComparison.Ordinal))
                continue;
            foreach (var field in fields)
            {
                if (TryParseGeometry(field, out var geometry))
                {
                    outputs.Add(new Output(fields[0], geometry.Width, geometry.Height, geometry.X, geometry.Y));
                    break;
                }
            }
        }
        return outputs;
    }

    // "1920x1080+0+0", never negative: X screen coordinates start at the origin.
    private static bool TryParseGeometry(string field, out (int Width, int Height, int X, int Y) geometry)
    {
        geometry = default;
        var x = field.IndexOf('x');
        var plus1 = field.IndexOf('+');
        if (x <= 0 || plus1 <= x)
            return false;
        var plus2 = field.IndexOf('+', plus1 + 1);
        if (plus2 < 0)
            return false;
        return int.TryParse(field[..x], NumberStyles.None, CultureInfo.InvariantCulture, out geometry.Width)
            && int.TryParse(field[(x + 1)..plus1], NumberStyles.None, CultureInfo.InvariantCulture, out geometry.Height)
            && int.TryParse(field[(plus1 + 1)..plus2], NumberStyles.None, CultureInfo.InvariantCulture, out geometry.X)
            && int.TryParse(field[(plus2 + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out geometry.Y);
    }

    /// <summary>The output to place a kiosk on: the named connector, else - for the
    /// Y70 only - the portrait strip. A promoted monitor gets no shape fallback,
    /// since guessing the wrong desktop screen is worse than leaving it placed.</summary>
    internal static Output? Select(IReadOnlyList<Output> outputs, string connector, bool allowPortraitFallback)
    {
        foreach (var output in outputs)
        {
            if (string.Equals(output.Name, connector, StringComparison.OrdinalIgnoreCase))
                return output;
        }
        if (!allowPortraitFallback)
            return null;
        foreach (var output in outputs)
        {
            if (output.Height > output.Width && output.Height / (double)output.Width >= Y70MinAspect)
                return output;
        }
        return null;
    }

    /// <summary>
    /// The Y70's elongated shape, whichever way it is rotated. Exactly 32:9 is
    /// something else: an ultrawide desktop monitor or a Xeneon Edge.
    /// </summary>
    internal static bool IsY70Shape(Output output)
    {
        var aspect = (double)Math.Max(output.Width, output.Height) / Math.Min(output.Width, output.Height);
        return aspect >= Y70MinAspect && Math.Abs(aspect - 32.0 / 9.0) > 0.01;
    }

    /// <summary>The X screen all outputs share, from <c>Screen 0: ... current 5580 x 4809, ...</c>.</summary>
    internal static (int Width, int Height)? ParseScreenSize(string xrandrQuery)
    {
        const string marker = "current ";
        var start = xrandrQuery.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += marker.Length;
        var end = xrandrQuery.IndexOf(',', start);
        if (end < 0)
            return null;
        var size = xrandrQuery[start..end].Split(" x ");
        return size.Length == 2
            && int.TryParse(size[0], NumberStyles.None, CultureInfo.InvariantCulture, out var width) && width > 0
            && int.TryParse(size[1], NumberStyles.None, CultureInfo.InvariantCulture, out var height) && height > 0
            ? (width, height) : null;
    }

    /// <summary>"left", "right", "inverted" or "normal" for an output; xrandr prints the word after the geometry and omits "normal".</summary>
    internal static string ParseRotation(string xrandrQuery, string outputName)
    {
        foreach (var line in xrandrQuery.Split('\n'))
        {
            if (!line.StartsWith(outputName + " connected", StringComparison.Ordinal))
                continue;
            // The parenthesis lists the supported rotations, not the current one.
            var current = line.Split('(')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return Array.Find(current, f => f is "left" or "right" or "inverted") ?? "normal";
        }
        return "normal";
    }

    private static bool _unavailableLogged;

    /// <summary>Query xrandr as the session user and pick the output for
    /// <paramref name="connector"/>. Null on Wayland, without xrandr, or on no match;
    /// the caller then leaves placement to the window manager.</summary>
    public static Output? Find(string connector, bool allowPortraitFallback)
    {
        if (!IsX11Session)
            return null;
        if (Run("xrandr", "--query") is not { } query)
        {
            LogUnavailableOnce();
            return null;
        }
        return Select(Parse(query), connector, allowPortraitFallback);
    }

    /// <summary>True when the user's session is X11. A --user install inherits DISPLAY instead of adopting a session.</summary>
    internal static bool IsX11Session
        => IsX11(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"), LinuxSession.SessionDisplay, Environment.GetEnvironmentVariable("DISPLAY"));

    // XWayland sets DISPLAY too, so a Wayland display rules X11 out.
    internal static bool IsX11(string? waylandDisplay, string? sessionDisplay, string? display)
        => string.IsNullOrEmpty(waylandDisplay) && (sessionDisplay is not null || !string.IsNullOrEmpty(display));

    /// <summary>Stdout of an X11 tool run as the session user, or null when it is missing, fails or times out.</summary>
    internal static string? Run(string tool, params string[] toolArgs) => Run(QueryTimeoutMs, tool, toolArgs);

    internal static string? Run(int timeoutMs, string tool, string[] toolArgs)
    {
        var command = $"{tool} {string.Join(' ', toolArgs)}";
        try
        {
            // stderr is inherited, not piped: nothing drains it here, and a driver
            // that warns on every query would fill the pipe and block the child.
            var psi = new ProcessStartInfo
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            // The daemon holds neither the session uid nor its display env.
            var (file, args) = LinuxSession.WrapSpawnAsSessionUser(tool, new List<string>(toolArgs));
            psi.FileName = file;
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            LinuxSession.ApplySessionDisplayEnv(psi);
            // The output is parsed: a localized decimal comma would break it.
            psi.Environment["LC_ALL"] = "C";
            using var proc = Process.Start(psi);
            if (proc is null)
                return null;
            // Read concurrently: a ReadToEnd ahead of the bounded wait never returns for a hung child.
            var stdout = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs) || !stdout.Wait(timeoutMs))
            {
                Console.Error.WriteLine($"[x11] {command} timed out after {timeoutMs} ms");
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            if (proc.ExitCode == 0)
                return stdout.Result;
            if (proc.ExitCode != CommandNotFound)
                Console.Error.WriteLine($"[x11] {command} exited {proc.ExitCode}");
            else if (MissingLogged.TryAdd(tool, true))
                Console.Error.WriteLine($"[x11] {tool} is not installed, or could not be started as the session user");
        }
        catch (Exception ex)
        {
            // Also a missing tool, when no session-user wrapper stands in between.
            Console.Error.WriteLine($"[x11] {command} failed: {ex.Message}");
        }
        return null;
    }

    private static void LogUnavailableOnce()
    {
        if (_unavailableLogged)
            return;
        _unavailableLogged = true;
        Console.Error.WriteLine(
            "[panel-kiosk] xrandr unavailable, letting the window manager place the kiosk");
    }

    private const int QueryTimeoutMs = 5000;
    // What setpriv exits with when it cannot start the wrapped tool.
    private const int CommandNotFound = 127;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> MissingLogged = new();
}
