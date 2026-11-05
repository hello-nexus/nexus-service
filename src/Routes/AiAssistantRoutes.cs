using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Nexus.Service.Mcp.Assistant;
using Nexus.Service.Models;
using Nexus.Service.Models.Mcp;
using Nexus.Service.Persistence;
using Nexus.Service.Serialization;
using Nexus.Service.Wingman;

namespace Nexus.Service.Routes;

/// <summary>
/// Local AI assistant surface: managed Ollama runtime install/remove, model
/// pull/remove/select, and the natural-language query loop. Main service host,
/// desktop bearer auth like every other dashboard-only route - not
/// AllowPanel(), so a paired phone session gets 403, not access. Every runtime/
/// model mutation runs against CancellationToken.None, not the request's own
/// token: install and pull are fire-and-forget (a client navigating away must
/// not abort a multi-GB download - progress rides the "aiAssistant" WS topic
/// and GET /ai/assistant/status instead), and remove is still awaited inline
/// but must not be left half-deleted by a disconnecting client either.
/// </summary>
public static class AiAssistantRoutes
{
    public static void MapAiAssistantEndpoints(this WebApplication app)
    {
        app.MapGet("/ai/assistant/status", async (OllamaRuntimeManager runtime, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct) =>
        {
            return Results.Json(await BuildStatusAsync(runtime, store, gpu, ct), AppJsonContext.Default.AssistantStatusResponse);
        });

        app.MapPost("/ai/assistant/runtime/install", async (OllamaRuntimeManager runtime, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct) =>
        {
            _ = runtime.InstallRuntimeAsync(CancellationToken.None);
            return Results.Json(await BuildStatusAsync(runtime, store, gpu, ct), AppJsonContext.Default.AssistantStatusResponse);
        });

        app.MapPost("/ai/assistant/runtime/remove", async (OllamaRuntimeManager runtime, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct) =>
        {
            await runtime.RemoveRuntimeAsync(deleteModels: true, CancellationToken.None);
            return Results.Json(await BuildStatusAsync(runtime, store, gpu, ct), AppJsonContext.Default.AssistantStatusResponse);
        });

        app.MapPost("/ai/assistant/model/pull", async (AssistantModelPullRequest body, OllamaRuntimeManager runtime, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Model))
            {
                return Results.Json(ApiResponse.Fail("'model' is required."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            if (!AssistantModelCatalog.IsKnownModel(body.Model))
            {
                return Results.Json(ApiResponse.Fail("Unknown model."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            if (AssistantModelCatalog.FitsGpu(AssistantModelCatalog.Find(body.Model)!, gpu.LargestGpuMemoryGb()) == false)
            {
                return Results.Json(new AssistantErrorResponse { Error = "needs_more_gpu_memory" }, AppJsonContext.Default.AssistantErrorResponse, statusCode: StatusCodes.Status409Conflict);
            }
            // The runtime is installed first when missing; progress and failures ride GET status (pull, pullError, busy).
            var refusal = runtime.StartPull(body.Model);
            if (refusal is not null)
            {
                return Results.Json(ApiResponse.Fail(refusal), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
            }
            return Results.Json(await BuildStatusAsync(runtime, store, gpu, ct), AppJsonContext.Default.AssistantStatusResponse);
        });

        app.MapPost("/ai/assistant/model/remove", async (AssistantModelRemoveRequest body, OllamaRuntimeManager runtime, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Model))
            {
                return Results.Json(ApiResponse.Fail("'model' is required."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            if (!AssistantModelCatalog.IsKnownModel(body.Model))
            {
                return Results.Json(ApiResponse.Fail("Unknown model."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            var removed = await runtime.RemoveModelAsync(body.Model, CancellationToken.None);
            if (removed && string.Equals(store.Load().AiIntegration.AssistantActiveModel, body.Model, System.StringComparison.Ordinal))
            {
                store.Update(s => s.AiIntegration.AssistantActiveModel = "");
            }
            return Results.Json(await BuildStatusAsync(runtime, store, gpu, ct), AppJsonContext.Default.AssistantStatusResponse);
        });

        app.MapPost("/ai/assistant/model/select", async (AssistantModelSelectRequest body, OllamaRuntimeManager runtime, WingmanService wingman, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Model) || !AssistantModelCatalog.IsKnownModel(body.Model))
            {
                return Results.Json(ApiResponse.Fail("Unknown model."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            // Excludes an ask in flight: switching the model under it would evict what it is using.
            var (acquired, _) = await wingman.TryRunExclusiveAsync(async () =>
            {
                SetActiveModel(store, body.Model);
                // Select does not load, but one model stays resident, so a different loaded model is evicted.
                await runtime.UnloadOtherModelsAsync(body.Model, CancellationToken.None);
                return true;
            });
            return acquired
                ? Results.Json(await BuildStatusAsync(runtime, store, gpu, ct), AppJsonContext.Default.AssistantStatusResponse)
                : BusyResult();
        });

        app.MapPost("/ai/assistant/model/load", async (AssistantModelLoadRequest body, OllamaRuntimeManager runtime, WingmanService wingman, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Model) || !AssistantModelCatalog.IsKnownModel(body.Model))
            {
                return Results.Json(ApiResponse.Fail("Unknown model."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
            }
            // Like pull, the load must not be aborted by a client navigating away mid-evict.
            var (acquired, result) = await wingman.TryRunExclusiveAsync(
                () => runtime.LoadModelAsync(body.Model, CancellationToken.None, onInstalled: () => SetActiveModel(store, body.Model)));
            if (!acquired)
            {
                return BusyResult();
            }
            switch (result)
            {
                case LoadModelResult.NotInstalled:
                    return Results.Json(ApiResponse.Fail("Model is not installed."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status400BadRequest);
                case LoadModelResult.Busy:
                    return BusyResult();
                case LoadModelResult.RuntimeNotRunning:
                    return Results.Json(ApiResponse.Fail("The runtime is not running."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);
                case LoadModelResult.RuntimeUnreachable:
                    return Results.Json(ApiResponse.Fail("The runtime is not answering."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status503ServiceUnavailable);
                case LoadModelResult.Failed:
                    return Results.Json(ApiResponse.Fail("The model could not be loaded."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status500InternalServerError);
                default:
                    return Results.Json(await BuildStatusAsync(runtime, store, gpu, ct), AppJsonContext.Default.AssistantStatusResponse);
            }
        });

        app.MapPost("/ai/assistant/model/unload", async (OllamaRuntimeManager runtime, WingmanService wingman, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct) =>
        {
            var (acquired, _) = await wingman.TryRunExclusiveAsync(async () =>
            {
                await runtime.UnloadAllModelsAsync(CancellationToken.None);
                return true;
            });
            return acquired
                ? Results.Json(await BuildStatusAsync(runtime, store, gpu, ct), AppJsonContext.Default.AssistantStatusResponse)
                : BusyResult();
        });
    }

    private static IResult BusyResult() =>
        Results.Json(ApiResponse.Fail("Another assistant operation is already running."), AppJsonContext.Default.ApiResponse, statusCode: StatusCodes.Status409Conflict);

    // Wingman reads its own WingmanModel first, so the active model must move both.
    private static void SetActiveModel(IConfigStore store, string model) =>
        store.Update(s =>
        {
            s.AiIntegration.AssistantActiveModel = model;
            if (s.AiIntegration.WingmanProvider is "" or "ollama")
            {
                s.AiIntegration.WingmanModel = model;
            }
        });

    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;

    internal static async Task<AssistantStatusResponse> BuildStatusAsync(OllamaRuntimeManager runtime, IConfigStore store, IGpuMemoryProbe gpu, CancellationToken ct)
    {
        var installed = await runtime.ListInstalledModelsAsync(ct);
        var installedDtos = new List<AssistantInstalledModelDto>(installed.Count);
        foreach (var m in installed)
        {
            installedDtos.Add(new AssistantInstalledModelDto { Id = m.Model.Length > 0 ? m.Model : m.Name, SizeBytes = m.Size });
        }

        var gpuMemoryGb = gpu.LargestGpuMemoryGb();
        var recommendedId = AssistantModelCatalog.RecommendedId(gpuMemoryGb);
        var catalog = new List<AssistantCatalogModelDto>(AssistantModelCatalog.Models.Count);
        foreach (var m in AssistantModelCatalog.Models)
        {
            catalog.Add(new AssistantCatalogModelDto
            {
                Id = m.Id,
                Label = m.Label,
                DownloadBytes = m.DownloadBytes,
                RamHint = m.RamHint,
                Recommended = string.Equals(m.Id, recommendedId, System.StringComparison.Ordinal),
                RequiredGpuMemoryGb = m.RequiredGpuMemoryGb,
                FitsGpu = AssistantModelCatalog.FitsGpu(m, gpuMemoryGb),
            });
        }

        var loaded = (await runtime.ListLoadedCatalogModelsAsync(ct)).FirstOrDefault();
        var snap = runtime.GetSnapshot();
        return new AssistantStatusResponse
        {
            RuntimeState = OllamaRuntimeManager.StateWireName(snap.State),
            DownloadProgress = snap.DownloadTotal is { } total && snap.DownloadReceived is { } received
                ? new AssistantDownloadProgressDto { Received = received, Total = total }
                : null,
            InstalledModels = installedDtos,
            ActiveModel = store.Load().AiIntegration.AssistantActiveModel,
            Catalog = catalog,
            GpuMemoryGb = gpuMemoryGb,
            GpuMemoryUsedGb = gpu.LargestGpuMemoryUsedGb(),
            LoadedModel = loaded is null
                ? null
                : new AssistantLoadedModelDto
                {
                    Id = OllamaRuntimeManager.LoadedId(loaded),
                    VramGb = Math.Round(loaded.SizeVram / BytesPerGb, 2),
                    SizeGb = Math.Round(loaded.Size / BytesPerGb, 2),
                },
            Pull = runtime.PullProgress,
            PullError = runtime.PullError,
            Busy = snap.BusyKind is { } kind
                ? new AssistantBusyDto { Kind = kind, Model = snap.BusyModel ?? runtime.QueuedPullModel }
                : runtime.QueuedPullModel is { } queued ? new AssistantBusyDto { Kind = OllamaRuntimeManager.BusyKindPullingModel, Model = queued } : null,
            LastError = snap.LastError,
        };
    }
}
