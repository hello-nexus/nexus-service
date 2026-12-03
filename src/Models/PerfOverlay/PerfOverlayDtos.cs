namespace Nexus.Service.Models.PerfOverlay;

/// <summary>GET /overlay/perf: one tick of the performance overlay, polled by nexus-overlay at the configured interval.</summary>
public sealed class PerfOverlayFeedResponse
{
    /// <summary>The Settings live-preview lease is active.</summary>
    public bool Preview { get; set; }
    /// <summary>The focused window's exe resolves to an installed game.</summary>
    public bool Game { get; set; }
    public PerfOverlayDeviceDto? Gpu { get; set; }
    public PerfOverlayDeviceDto? Cpu { get; set; }
    public PerfOverlayRamDto? Ram { get; set; }
    /// <summary>Null while the focused app presents no frames.</summary>
    public PerfOverlayFpsDto? Fps { get; set; }
}

/// <summary>One CPU or GPU row. A null reading has no sensor on this machine.</summary>
public sealed class PerfOverlayDeviceDto
{
    public double? TempC { get; set; }
    /// <summary>"ok" | "warn" | "critical".</summary>
    public string TempLevel { get; set; } = PerfOverlayLevels.Ok;
    public double? LoadPct { get; set; }
    public double? ClockMhz { get; set; }
    public double? PowerW { get; set; }
}

public sealed class PerfOverlayRamDto
{
    public double? UsedMb { get; set; }
    /// <summary>"ok" | "warn" | "critical", from the memory load.</summary>
    public string Level { get; set; } = PerfOverlayLevels.Ok;
}

public sealed class PerfOverlayFpsDto
{
    public double Fps { get; set; }
    public double FrameMs { get; set; }
    public double? AvgFps { get; set; }
    public double? Low1Fps { get; set; }
    public double? MedianMs { get; set; }
    /// <summary>Graphics API of the presents when known (D3D12, Vulkan, ...); null labels the row FPS.</summary>
    public string? Api { get; set; }
    /// <summary>Newest present-to-present intervals in ms, oldest first.</summary>
    public float[] FrameTimesMs { get; set; } = System.Array.Empty<float>();
}

public static class PerfOverlayLevels
{
    public const string Ok = "ok";
    public const string Warn = "warn";
    public const string Critical = "critical";
}

/// <summary>The perfOverlay block of GET /overlay/state.</summary>
public sealed class PerfOverlayStateDto
{
    public bool Enabled { get; set; }
    public bool Preview { get; set; }
    public bool Hidden { get; set; }
    public string Show { get; set; } = "games";
    public string Corner { get; set; } = "top-left";
    public string DisplayId { get; set; } = "";
    public int ScalePercent { get; set; } = 100;
    public bool ShowGpu { get; set; } = true;
    public bool ShowCpu { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowFps { get; set; } = true;
    public bool ShowFrametime { get; set; } = true;
    public bool ShowClock { get; set; } = true;
    public bool ShowPower { get; set; } = true;
    public bool Plate { get; set; }
    public bool HideFromCapture { get; set; }
    public int IntervalMs { get; set; } = 500;
}

/// <summary>GET /perf-overlay: the stored settings plus what this machine supports and what the host reported.</summary>
public sealed class PerfOverlaySettingsResponse
{
    public bool Supported { get; set; }
    public bool CaptureExclusionSupported { get; set; }
    /// <summary>"" until the host reports, then "ok" | "in-use" | "failed".</summary>
    public string HotkeyStatus { get; set; } = "";
    public bool Enabled { get; set; }
    public bool Hidden { get; set; }
    public string Show { get; set; } = "games";
    public string Corner { get; set; } = "top-left";
    public string DisplayId { get; set; } = "";
    public int ScalePercent { get; set; } = 100;
    public bool ShowGpu { get; set; } = true;
    public bool ShowCpu { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowFps { get; set; } = true;
    public bool ShowFrametime { get; set; } = true;
    public bool ShowClock { get; set; } = true;
    public bool ShowPower { get; set; } = true;
    public bool Plate { get; set; }
    public bool HideFromCapture { get; set; }
    public int IntervalMs { get; set; } = 500;
}

/// <summary>POST /perf-overlay: only the fields present change.</summary>
public sealed class PerfOverlaySettingsPatch
{
    public bool? Enabled { get; set; }
    public bool? Hidden { get; set; }
    public string? Show { get; set; }
    public string? Corner { get; set; }
    public string? DisplayId { get; set; }
    public int? ScalePercent { get; set; }
    public bool? ShowGpu { get; set; }
    public bool? ShowCpu { get; set; }
    public bool? ShowRam { get; set; }
    public bool? ShowFps { get; set; }
    public bool? ShowFrametime { get; set; }
    public bool? ShowClock { get; set; }
    public bool? ShowPower { get; set; }
    public bool? Plate { get; set; }
    public bool? HideFromCapture { get; set; }
    public int? IntervalMs { get; set; }
}

/// <summary>POST /perf-overlay/preview: renew (true) or end (false) the live-preview lease.</summary>
public sealed class PerfOverlayPreviewBody
{
    public bool Active { get; set; }
}

/// <summary>POST /overlay/perf/hidden: the host's show/hide shortcut fired.</summary>
public sealed class PerfOverlayHiddenBody
{
    public bool Hidden { get; set; }
}
