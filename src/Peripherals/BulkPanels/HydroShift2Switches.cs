using System;
using System.IO;
using System.Linq;
using Nexus.Service.Persistence;
using Nexus.Service.Platform;

namespace Nexus.Service.Peripherals.BulkPanels;

/// <summary>
/// Opt-in behaviors of the HydroShift II upload path, each off by default. They are read from
/// <see cref="FileName"/> in the Nexus data root (%ProgramData%\Nexus on Windows): a comma separated list of the letters below.
/// A file with a doubled extension (a hidden-extension rename) is read too. A missing or unreadable file leaves every switch off.
/// <see cref="Watcher"/> re-reads the file when it changes, so a switch can be flipped without restarting.
/// </summary>
/// <param name="TuzLConnect">A: TinyUZ streams declare the largest distance used and never use the length-borrow distance range.</param>
/// <param name="BrightnessSettle">B: a brightness change is uploaded once the value has held still for the settle time.</param>
/// <param name="StillSpacing">C: distinct still uploads are held apart by the still spacing.</param>
/// <param name="StillRepeatSpacing">D: a still is sent again about one and two seconds after its first send started, instead of once soon after.</param>
/// <param name="LcdPacing">E: the LCD stream is paced and held off around ring uploads the way the vendor app does.</param>
/// <param name="LcdStreamOff">F: no LCD frames are sent at all; ring uploads are unaffected.</param>
public readonly record struct HydroShift2Switches(bool TuzLConnect, bool BrightnessSettle, bool StillSpacing, bool StillRepeatSpacing = false, bool LcdPacing = false, bool LcdStreamOff = false)
{
    public const string FileName = "hs2-experiments.txt";

    private sealed class Box(HydroShift2Switches value, string? source)
    {
        public readonly HydroShift2Switches Value = value;
        public readonly string? Source = source;
    }

    private static bool _startupReadFailed;

    private static volatile Box _current = LoadCurrent();

    /// <summary>The switches in force right now; every reader takes it per operation so a reload applies from the next one. Tests replace it.</summary>
    public static HydroShift2Switches Current
    {
        get => _current.Value;
        internal set => _current = new Box(value, null);
    }

    /// <summary>The file <see cref="Current"/> was read from, or null when there was none.</summary>
    public static string? CurrentSource => _current.Source;

    /// <summary>Re-reads the switch file in the Nexus data root when it appears, disappears or is rewritten; polled off the device path.</summary>
    internal static HydroShift2SwitchWatcher Watcher { get; } = new(
        NexusDataPaths.NexusRoot,
        (switches, source) => _current = new Box(switches, source),
        message => ServiceLog.Info(message),
        startupApplied: !_startupReadFailed);

    private static Box LoadCurrent()
    {
        // An unreadable file leaves every switch off, but the watcher must not treat that file state as applied, so it retries on its next poll.
        _startupReadFailed = !TryLoadFromDirectory(NexusDataPaths.NexusRoot(), out var loaded, out var source);
        return new Box(loaded, source);
    }

    /// <summary>Reads <see cref="FileName"/> or its doubled-extension form from <paramref name="directory"/>; both present, neither, or any other name (a renamed backup) leaves every switch off.</summary>
    public static HydroShift2Switches LoadFromDirectory(string directory, out string? source)
    {
        TryLoadFromDirectory(directory, out var switches, out source);
        return switches;
    }

    /// <summary>As <see cref="LoadFromDirectory"/>, but false when the file exists and could not be read, so a caller can keep what it had.</summary>
    internal static bool TryLoadFromDirectory(string directory, out HydroShift2Switches switches, out string? source)
    {
        switches = default;
        source = null;
        try
        {
            var plain = Path.Combine(directory, FileName);
            var doubled = plain + ".txt";
            var hasPlain = File.Exists(plain);
            var hasDoubled = File.Exists(doubled);
            if (hasPlain == hasDoubled)
            {
                return true;
            }
            var path = hasPlain ? plain : doubled;
            switches = Parse(File.ReadAllText(path));
            source = path;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            switches = default;
            source = null;
            return false;
        }
    }

    public static HydroShift2Switches Load(string path)
    {
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    public static HydroShift2Switches Parse(string? value)
    {
        bool a = false, b = false, c = false, d = false, e = false, f = false;
        foreach (var token in (value ?? string.Empty).Split(new[] { ',', ';', ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            // A run of letters such as DF sets each of them; a token with any other character sets none.
            var letters = token.Trim().ToUpperInvariant();
            if (letters.Length == 0 || letters.Any(ch => ch is < 'A' or > 'F'))
            {
                continue;
            }
            foreach (var letter in letters)
            {
                switch (letter)
                {
                    case 'A': a = true; break;
                    case 'B': b = true; break;
                    case 'C': c = true; break;
                    case 'D': d = true; break;
                    case 'E': e = true; break;
                    case 'F': f = true; break;
                }
            }
        }
        return new HydroShift2Switches(a, b, c, d, e, f);
    }

    public override string ToString() => $"A={(TuzLConnect ? "on" : "off")} B={(BrightnessSettle ? "on" : "off")} C={(StillSpacing ? "on" : "off")} D={(StillRepeatSpacing ? "on" : "off")} E={(LcdPacing ? "on" : "off")} F={(LcdStreamOff ? "on" : "off")}";
}

/// <summary>
/// Notices a changed switch file. <see cref="Poll"/> is cheap (a few file stats) and runs on its own timer, never on the device path;
/// a change is applied to <see cref="HydroShift2Switches.Current"/> and logged in the startup line's format.
/// </summary>
internal sealed class HydroShift2SwitchWatcher
{
    private readonly Func<string> _directory;
    private readonly Action<HydroShift2Switches, string?> _apply;
    private readonly Action<string> _log;
    private (bool Plain, long PlainStamp, bool Doubled, long DoubledStamp)? _seen;
    private bool _readFailureLogged;

    /// <summary>The file state at construction is the one the startup read applied, unless that read failed: then nothing is recorded and the first poll reads the file.</summary>
    public HydroShift2SwitchWatcher(Func<string> directory, Action<HydroShift2Switches, string?> apply, Action<string> log, bool startupApplied = true)
    {
        _directory = directory;
        _apply = apply;
        _log = log;
        if (startupApplied)
        {
            TryStamp(out _, out _seen);
        }
    }

    public void Poll()
    {
        if (!TryStamp(out var directory, out var stamp) || _seen == stamp)
        {
            return;
        }
        if (!HydroShift2Switches.TryLoadFromDirectory(directory, out var switches, out var source))
        {
            // The file is held open by a writer; keep the switches in force and try again on the next poll.
            if (!_readFailureLogged)
            {
                _readFailureLogged = true;
                _log($"[{HydroShift2LcdDriver.Id}] upload experiments file could not be read; keeping the current switches and retrying");
            }
            return;
        }
        _readFailureLogged = false;
        _seen = stamp;
        _apply(switches, source);
        _log($"[{HydroShift2LcdDriver.Id}] upload experiments: {switches} (file: {source ?? "none"})");
    }

    private bool TryStamp(out string directory, out (bool Plain, long PlainStamp, bool Doubled, long DoubledStamp)? stamp)
    {
        directory = string.Empty;
        stamp = null;
        try
        {
            directory = _directory();
            var plain = Path.Combine(directory, HydroShift2Switches.FileName);
            var doubled = plain + ".txt";
            var hasPlain = File.Exists(plain);
            var hasDoubled = File.Exists(doubled);
            stamp = (hasPlain, hasPlain ? File.GetLastWriteTimeUtc(plain).Ticks : 0, hasDoubled, hasDoubled ? File.GetLastWriteTimeUtc(doubled).Ticks : 0);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
