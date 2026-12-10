namespace Nexus.Service.Peripherals.LianLiWireless;

/// <summary>Experiment switch for the idx-0 wedge investigation: how the writer treats a chain in recovery.</summary>
public enum Slv3WedgeMode
{
    /// <summary>Current behavior.</summary>
    Off,
    /// <summary>A recovering chain's Recovery windows send their first pass only, and live frames to it are held.</summary>
    Late,
    /// <summary>A recovering chain gets no live frames and one Recovery window per <see cref="Slv3WedgeModeSetting.ProbeIntervalMs"/> from the start of recovery.</summary>
    Probe,
}

internal static class Slv3WedgeModeSetting
{
    internal const string EnvName = "NEXUS_SLV3_WEDGE_MODE";
    internal const double ProbeIntervalMs = 30_000;

    /// <summary>Read once at startup; an unset or unknown value is <see cref="Slv3WedgeMode.Off"/>.</summary>
    internal static readonly Slv3WedgeMode Current = Parse(Environment.GetEnvironmentVariable(EnvName));

    internal static Slv3WedgeMode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "late" => Slv3WedgeMode.Late,
        "probe" => Slv3WedgeMode.Probe,
        _ => Slv3WedgeMode.Off,
    };

    internal static string Name(Slv3WedgeMode mode) => mode switch
    {
        Slv3WedgeMode.Late => "late",
        Slv3WedgeMode.Probe => "probe",
        _ => "off",
    };
}
