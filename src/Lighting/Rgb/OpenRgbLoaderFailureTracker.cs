using System;
using System.Threading;

namespace Nexus.Service.Lighting.Rgb;

/// <summary>
/// Spots an OpenRGB exit that is a deterministic Windows loader failure, which no
/// respawn can cure, and gives up after a few consecutive ones. A normal exit or
/// crash is not tracked, so the manager's regular backoff restart is unchanged.
/// </summary>
internal sealed class OpenRgbLoaderFailureTracker
{
    internal const int MaxConsecutive = 3;

    private int _consecutive;
    private int _givenUp;

    public bool GivenUp => Volatile.Read(ref _givenUp) != 0;

    /// <summary>Names the NTSTATUS when <paramref name="exitCode"/> is a loader failure that repeats on every launch.</summary>
    public static bool IsLoaderFailure(int exitCode, out string name)
    {
        switch (unchecked((uint)exitCode))
        {
            case 0xC000007B:
                name = "STATUS_INVALID_IMAGE_FORMAT";
                return true;
            case 0xC0000135:
                name = "STATUS_DLL_NOT_FOUND";
                return true;
            case 0xC0000139:
                name = "STATUS_ENTRYPOINT_NOT_FOUND";
                return true;
            case 0xC0000142:
                name = "STATUS_DLL_INIT_FAILED";
                return true;
            default:
                name = string.Empty;
                return false;
        }
    }

    /// <summary>Records one exit. Returns true when the manager should stop respawning.</summary>
    public bool RecordExit(int exitCode)
    {
        if (!IsLoaderFailure(exitCode, out _))
        {
            Interlocked.Exchange(ref _consecutive, 0);
            return GivenUp;
        }

        if (Interlocked.Increment(ref _consecutive) >= MaxConsecutive)
        {
            Volatile.Write(ref _givenUp, 1);
        }
        return GivenUp;
    }

    /// <summary>The first loader failure of a run of them, the one worth a full log line.</summary>
    public bool IsFirstInRun => Volatile.Read(ref _consecutive) == 1;

    public void Reset()
    {
        Interlocked.Exchange(ref _consecutive, 0);
        Volatile.Write(ref _givenUp, 0);
    }
}
