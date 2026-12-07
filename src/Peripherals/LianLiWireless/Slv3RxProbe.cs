using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Nexus.Service.Peripherals.LianLiWireless;

internal enum Slv3ProbeDrain
{
    /// <summary>No override: the shipped behavior (hourly A/B, or off while half-reads run).</summary>
    Default,
    On,
    Off,
    Hourly,
}

/// <summary>Parsed probe switch. Tokens, separated by space, comma or semicolon: drain=on|off|hourly, halfread=N, count, reacquire, resetevery=S.</summary>
internal readonly record struct Slv3ProbeConfig(Slv3ProbeDrain Drain, int HalfReadEvery, bool Count, bool Reacquire, int ResetEverySec)
{
    internal const int MaxHalfReadEvery = 100_000;
    internal const int MaxResetEverySec = 3_600;

    internal static Slv3ProbeConfig Off => default;

    internal bool Any => Drain != Slv3ProbeDrain.Default || HalfReadEvery > 0 || Count || Reacquire;

    internal static Slv3ProbeConfig Parse(string? text)
    {
        var config = Off;
        if (string.IsNullOrWhiteSpace(text))
        {
            return config;
        }
        foreach (var raw in text.Split([' ', ',', ';', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = raw.IndexOf('=');
            var key = (eq < 0 ? raw : raw[..eq]).Trim().ToLowerInvariant();
            var value = eq < 0 ? "" : raw[(eq + 1)..].Trim().ToLowerInvariant();
            switch (key)
            {
                case "drain":
                    config = config with
                    {
                        Drain = value switch
                        {
                            "on" => Slv3ProbeDrain.On,
                            "off" => Slv3ProbeDrain.Off,
                            "hourly" => Slv3ProbeDrain.Hourly,
                            _ => Slv3ProbeDrain.Default,
                        },
                    };
                    break;
                case "halfread":
                    config = config with { HalfReadEvery = ParseClamped(value, MaxHalfReadEvery) };
                    break;
                case "count":
                    config = config with { Count = true };
                    break;
                case "reacquire":
                    config = config with { Reacquire = true };
                    break;
                case "resetevery":
                    config = config with { ResetEverySec = ParseClamped(value, MaxResetEverySec) };
                    break;
            }
        }
        return config;
    }

    private static int ParseClamped(string value, int max) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Min(n, max) : 0;

    public override string ToString() =>
        $"drain={Drain.ToString().ToLowerInvariant()} halfread={HalfReadEvery} count={Count} reacquire={Reacquire} resetevery={ResetEverySec}";
}

/// <summary>What the RX transport does for one device-list poll.</summary>
internal readonly record struct Slv3PollPlan(long Poll, bool HalfRead, bool? ForcedDrain, bool Count);

/// <summary>
/// Dev-tools-only diagnostics for the receiver "deaf spell" investigation: half-reads (leave the rest of a
/// device-list page on the dongle), leftover counting during a spell, reset-to-first-clean-page timing, and
/// a forced drain arm. Inert unless a DEV_TOOLS build finds a switch: the file named by NEXUS_SLV3_PROBE_FILE
/// (re-read every couple of seconds, so phases change without a restart) or else NEXUS_SLV3_PROBE.
/// </summary>
internal sealed class Slv3RxProbe
{
    internal const long RefreshMs = 2_000;
    internal const int MaxLeftoverPackets = 64;
    private const long CountSummaryMs = 60_000;

    internal static readonly Slv3RxProbe Shared = new(ReadSwitchFromEnvironment, () => Environment.TickCount64, Nexus.Service.Platform.ServiceLog.Info);

    private readonly Func<string?> _source;
    private readonly Func<long> _nowMs;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private Slv3ProbeConfig _config;
    private string? _lastText;
    private long _nextReadMs;
    private long _poll;
    private long _resetStartMs = -1;
    private long _nextResetMs;
    private long _countPeriodStartMs = -1;
    private int _countPolls, _countWithExtra, _countMaxExtra;

    internal Slv3RxProbe(Func<string?> source, Func<long> nowMs, Action<string> log)
    {
        _source = source;
        _nowMs = nowMs;
        _log = log;
    }

    private static string? ReadSwitchFromEnvironment()
    {
#if DEV_TOOLS
        var path = Environment.GetEnvironmentVariable("NEXUS_SLV3_PROBE_FILE");
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (IOException)
            {
                return null;
            }
        }
        return Environment.GetEnvironmentVariable("NEXUS_SLV3_PROBE");
#else
        return null;
#endif
    }

    internal Slv3ProbeConfig Current
    {
        get
        {
            string? changed = null;
            Slv3ProbeConfig config;
            lock (_gate)
            {
                var now = _nowMs();
                if (now >= _nextReadMs)
                {
                    _nextReadMs = now + RefreshMs;
                    var text = _source();
                    if (text != _lastText)
                    {
                        _lastText = text;
                        _config = Slv3ProbeConfig.Parse(text);
                        changed = $"[slv3-probe] config {_config}";
                    }
                }
                config = _config;
            }
            if (changed != null)
            {
                _log(changed);
            }
            return config;
        }
    }

    internal static bool IsHalfReadPoll(int every, long poll) => every > 0 && poll > 0 && poll % every == 0;

    /// <summary>Whether the poll's drain runs: an explicit arm wins, half-reads imply off, else the shipped A/B.</summary>
    internal static bool? ForcedDrain(Slv3ProbeConfig config, DateTime utcNow) => config.Drain switch
    {
        Slv3ProbeDrain.On => true,
        Slv3ProbeDrain.Off => false,
        Slv3ProbeDrain.Hourly => utcNow.Hour % 2 == 0,
        _ => config.HalfReadEvery > 0 ? false : null,
    };

    /// <summary>A half-read poll stops after the first packet when it is a normal page (not a leading 00).</summary>
    internal static bool StopAfterFirstPacket(bool halfRead, int offset, byte firstByte) => halfRead && offset == 0 && firstByte != 0;

    /// <summary>Called on each RX device-list write; numbers the poll and decides its probe behavior.</summary>
    internal Slv3PollPlan PlanPoll(DateTime utcNow)
    {
        var config = Current;
        long poll;
        lock (_gate)
        {
            poll = ++_poll;
        }
        return new Slv3PollPlan(poll, IsHalfReadPoll(config.HalfReadEvery, poll), ForcedDrain(config, utcNow), config.Count);
    }

    internal void NoteHalfRead(long poll) => _log($"[slv3-probe] half-read poll={poll}");

    /// <summary>
    /// Mode B: reads leftovers until the pipe is empty (the caller set the short timeout), logging the count and
    /// record shape immediately when any exist and as a per-minute summary otherwise.
    /// </summary>
    internal int CountLeftovers(long poll, byte[] firstPacket, Func<byte[]?> tryReadNext)
    {
        var extras = new List<byte[]>();
        while (extras.Count < MaxLeftoverPackets && tryReadNext() is { } packet)
        {
            extras.Add(packet);
        }
        string? line = null;
        string? summary = null;
        lock (_gate)
        {
            var now = _nowMs();
            if (_countPeriodStartMs < 0)
            {
                _countPeriodStartMs = now;
            }
            _countPolls++;
            if (extras.Count > 0)
            {
                _countWithExtra++;
                _countMaxExtra = Math.Max(_countMaxExtra, extras.Count);
                line = $"[slv3-probe] count poll={poll} first={Shape(firstPacket)} extra={extras.Count}{(extras.Count >= MaxLeftoverPackets ? "+" : "")} next={Shape(extras[0])}";
            }
            if (now - _countPeriodStartMs >= CountSummaryMs)
            {
                summary = $"[slv3-probe] count summary zeroPolls={_countPolls} withExtra={_countWithExtra} maxExtra={_countMaxExtra} in {now - _countPeriodStartMs} ms";
                _countPolls = _countWithExtra = _countMaxExtra = 0;
                _countPeriodStartMs = now;
            }
        }
        if (line != null)
        {
            _log(line);
        }
        if (summary != null)
        {
            _log(summary);
        }
        return extras.Count;
    }

    private static string Shape(byte[] packet)
    {
        var allZero = true;
        foreach (var b in packet)
        {
            if (b != 0)
            {
                allZero = false;
                break;
            }
        }
        var sb = new StringBuilder(allZero ? "zero:" : "data:");
        sb.Append(Convert.ToHexString(packet.AsSpan(0, Math.Min(8, packet.Length))));
        return sb.ToString();
    }

    /// <summary>Mode C: true when a periodic probe reset is due (reacquire on, resetevery set).</summary>
    internal bool ResetDue()
    {
        var config = Current;
        if (!config.Reacquire || config.ResetEverySec <= 0)
        {
            return false;
        }
        lock (_gate)
        {
            var now = _nowMs();
            if (_resetStartMs >= 0 || now < _nextResetMs)
            {
                return false;
            }
            _nextResetMs = now + config.ResetEverySec * 1000L;
            return true;
        }
    }

    /// <summary>Mode C: call when any RX recovery starts; the clock runs to the first clean page.</summary>
    internal void NoteResetStart(long nowMs, string context)
    {
        if (!Current.Reacquire)
        {
            return;
        }
        lock (_gate)
        {
            _resetStartMs = nowMs;
        }
        _log($"[slv3-probe] reacquire reset start {context}");
    }

    internal bool ResetPending
    {
        get
        {
            lock (_gate)
            {
                return _resetStartMs >= 0;
            }
        }
    }

    /// <summary>Mode C: call on each full, valid page; logs the elapsed time once per reset.</summary>
    internal void NoteCleanPage(long nowMs, string context)
    {
        long started;
        lock (_gate)
        {
            started = _resetStartMs;
            _resetStartMs = -1;
        }
        if (started >= 0)
        {
            _log($"[slv3-probe] reacquire first clean page after {nowMs - started} ms {context}");
        }
    }
}
