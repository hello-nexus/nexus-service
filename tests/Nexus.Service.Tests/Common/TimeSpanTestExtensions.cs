using System;

namespace Nexus.Service.Tests;

/// <summary>Reads like the DateTimeOffset arithmetic the monotonic-clock fixtures replaced.</summary>
internal static class TimeSpanTestExtensions
{
    public static TimeSpan AddMilliseconds(this TimeSpan t, double ms) => t + TimeSpan.FromMilliseconds(ms);

    public static TimeSpan AddSeconds(this TimeSpan t, double s) => t + TimeSpan.FromSeconds(s);

    public static TimeSpan AddMinutes(this TimeSpan t, double m) => t + TimeSpan.FromMinutes(m);

    public static TimeSpan AddHours(this TimeSpan t, double h) => t + TimeSpan.FromHours(h);
}
