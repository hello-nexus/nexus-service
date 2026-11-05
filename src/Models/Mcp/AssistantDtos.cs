using System.Collections.Generic;

namespace Nexus.Service.Models.Mcp;

/// <summary>Wire shape for GET /ai/assistant/status.</summary>
public sealed class AssistantStatusResponse
{
    /// <summary>"notInstalled" | "downloading" | "installed" | "starting" | "running" | "error".</summary>
    public string RuntimeState { get; set; } = "";
    /// <summary>Live model download progress; absent when no pull is running.</summary>
    public AssistantPullProgressDto? Pull { get; set; }
    /// <summary>Why the last model download or its runtime install failed; absent when none failed.</summary>
    public string? PullError { get; set; }
    public AssistantDownloadProgressDto? DownloadProgress { get; set; }
    public List<AssistantInstalledModelDto> InstalledModels { get; set; } = new();
    public string ActiveModel { get; set; } = "";
    public List<AssistantCatalogModelDto> Catalog { get; set; } = new();
    /// <summary>Dedicated memory of the largest single GPU in GB (75% of RAM on Apple Silicon); null when unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public double? GpuMemoryGb { get; set; }
    /// <summary>Memory in use, all processes, on the same GPU GpuMemoryGb describes; null when unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public double? GpuMemoryUsedGb { get; set; }
    /// <summary>The catalog model currently resident in the managed runtime; null when none or the runtime is down.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public AssistantLoadedModelDto? LoadedModel { get; set; }
    public AssistantBusyDto? Busy { get; set; }
    public string? LastError { get; set; }
}

public sealed class AssistantLoadedModelDto
{
    public string Id { get; set; } = "";
    /// <summary>GPU-resident part of the model, in GB (1024^3 bytes).</summary>
    public double VramGb { get; set; }
    /// <summary>Total loaded size, in GB (1024^3 bytes). Larger than VramGb when part spilled to CPU.</summary>
    public double SizeGb { get; set; }
}

public sealed class AssistantModelLoadRequest
{
    public string Model { get; set; } = "";
}

public sealed class AssistantDownloadProgressDto
{
    public long Received { get; set; }
    public long Total { get; set; }
}

public sealed class AssistantInstalledModelDto
{
    public string Id { get; set; } = "";
    public long SizeBytes { get; set; }
}

public sealed class AssistantCatalogModelDto
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public long DownloadBytes { get; set; }
    public string RamHint { get; set; } = "";
    public bool Recommended { get; set; }
    public int RequiredGpuMemoryGb { get; set; }
    /// <summary>Null when the GPU memory is unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
    public bool? FitsGpu { get; set; }
}

/// <summary>Machine-readable refusal, e.g. { "error": "needs_more_gpu_memory" }.</summary>
public sealed class AssistantErrorResponse
{
    public string Error { get; set; } = "";
}

/// <summary>"installingRuntime" | "removingRuntime" | "pullingModel" | "removingModel" | "loadingModel". Model is set while a download is queued behind a runtime install.</summary>
public sealed class AssistantBusyDto
{
    public string Kind { get; set; } = "";
    public string? Model { get; set; }
}

public sealed class AssistantModelPullRequest
{
    public string Model { get; set; } = "";
}

public sealed class AssistantModelRemoveRequest
{
    public string Model { get; set; } = "";
}

public sealed class AssistantModelSelectRequest
{
    public string Model { get; set; } = "";
}

/// <summary>WS frame for the "aiAssistant" multiplex topic: runtime + download
/// progress and, while a pull is active, its own progress. Subscribers use this
/// for live progress bars; GET /ai/assistant/status remains the canonical
/// resource for everything else.</summary>
public sealed class AssistantProgressFrame
{
    public long Revision { get; set; }
    public string RuntimeState { get; set; } = "";
    public AssistantDownloadProgressDto? DownloadProgress { get; set; }
    public AssistantPullProgressDto? Pull { get; set; }
}

public sealed class AssistantPullProgressDto
{
    public string Model { get; set; } = "";
    public string Status { get; set; } = "";
    public long? Received { get; set; }
    public long? Total { get; set; }
}
