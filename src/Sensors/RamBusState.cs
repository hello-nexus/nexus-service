using System;
using System.Threading;

namespace Nexus.Service.Sensors;

/// <summary>What the sensor library knows about the RAM bus, for the RGB side: only Windows builds have a sensor library to connect here, elsewhere the bus never reads as stuck.</summary>
public sealed class RamBusState
{
    public static RamBusState Shared { get; } = new();

    private Func<bool> _stuck = static () => false;
    private Action _recheck = static () => { };
    private long _recoveries;

    /// <summary>True while every read on the RAM bus times out. Never saved: each run finds out again.</summary>
    public bool Stuck => Volatile.Read(ref _stuck)();

    /// <summary>Rises after a stuck bus answered and the sensor library's RAM scan ended; <see cref="Stuck"/> is already false by then.</summary>
    public long Recoveries => Interlocked.Read(ref _recoveries);

    /// <summary>Raised after <see cref="Recoveries"/> rose, on the sensor library's thread.</summary>
    public event Action? Recovered;

    public void Connect(Func<bool> stuck, Action recheck)
    {
        Volatile.Write(ref _recheck, recheck);
        Volatile.Write(ref _stuck, stuck);
    }

    public void ReportRecovered()
    {
        Interlocked.Increment(ref _recoveries);
        Recovered?.Invoke();
    }

    /// <summary>What the bus was like before the sensor library's RAM group is rebuilt.</summary>
    internal readonly record struct Mark(bool Stuck, long Recoveries);

    internal Mark Capture() => new(Stuck, Recoveries);

    /// <summary>Counts a stuck verdict that a rebuild dropped as a recovery: the closed group reports none, and the RAM detectors would stay off.</summary>
    internal void ReportIfDropped(Mark before)
    {
        if (before.Stuck && !Stuck && Recoveries == before.Recoveries)
        {
            ReportRecovered();
        }
    }

    /// <summary>Checks a stuck bus again now; does nothing when it is not stuck, which includes RAM reads being off.</summary>
    public void RequestRecheck()
    {
        if (Stuck)
        {
            Volatile.Read(ref _recheck)();
        }
    }
}
