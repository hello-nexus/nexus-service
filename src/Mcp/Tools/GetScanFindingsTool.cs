using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Scan;
using Nexus.Service.Serialization;

namespace Nexus.Service.Mcp.Tools;

/// <summary>Read-only view of the last Wingman Scan: what each installed app, service, task and startup item is.</summary>
public sealed class GetScanFindingsTool : IMcpTool
{
    private const int DefaultLimit = 25;
    private const int MaxLimit = 100;

    private readonly ScanService _scan;

    public GetScanFindingsTool(ScanService scan) => _scan = scan;

    public string Name => "get_scan_findings";
    public string Title => "Scan Findings";

    public string Description =>
        "Returns the last PC scan: installed apps, services, scheduled tasks and startup items with what each is, " +
        "its category, gaming impact, whether it is safe to remove, memory and CPU cost, and whether it is flagged. " +
        "Flagged items come first. Pass 'query' to find one app by name. Use it for what is X on this PC and what can be removed.";

    public McpCapability Capability => McpCapability.History;
    public bool ReadOnly => true;

    public string InputSchemaJson =>
        "{\"type\":\"object\",\"properties\":{" +
        "\"query\":{\"type\":\"string\",\"description\":\"Case-insensitive part of an item or publisher name.\"}," +
        "\"flaggedOnly\":{\"type\":\"boolean\",\"description\":\"Only items flagged for attention.\"}," +
        "\"limit\":{\"type\":\"integer\",\"minimum\":1,\"description\":\"Maximum items to return.\"}" +
        "},\"additionalProperties\":false}";

    public Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct)
    {
        var query = McpArgs.StringArg(args, "query");
        var flaggedOnly = args is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty("flaggedOnly", out var f) && f.ValueKind == JsonValueKind.True;
        var limit = McpArgs.IntArg(args, "limit") is { } requested && requested > 0 ? Math.Min(requested, MaxLimit) : DefaultLimit;

        var findings = _scan.Findings();
        var result = new McpScanFindingsResult { Supported = findings.Supported, LastScanUtcMs = findings.LastScanUtcMs };
        if (!findings.Supported)
        {
            result.Message = "Scanning is not supported on this platform.";
        }
        else if (findings.LastScanUtcMs == 0)
        {
            result.Message = "No scan has run yet. The user starts one from the Scan tab.";
        }

        // Names reach a model, so they are scrubbed like an explain request, and what the user wrote themselves is left out.
        var tokens = _scan.PrivateTokens();
        var present = findings.Items.Where(i => i.Status == "present" && i.LocalClass != ScanLocalClass.Yours).ToList();
        result.Total = present.Count;
        result.Flagged = present.Count(i => i.Flagged);
        result.Items = present
            .Where(i => !flaggedOnly || i.Flagged)
            .Where(i => string.IsNullOrWhiteSpace(query)
                || i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || i.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(limit)
            .Select(i => new McpScanItem
            {
                Name = ScanPrivacy.Scrub(i.Name, tokens),
                Publisher = ScanPrivacy.Scrub(i.Publisher, tokens),
                Status = i.Status,
                Flagged = i.Flagged,
                What = i.Ai is null ? null : ScanPrivacy.Scrub(i.Ai.What, tokens),
                Category = i.Ai?.Category,
                GamingImpact = i.Ai?.GamingImpact,
                SafeToRemove = i.Ai?.SafeToRemove,
                Note = i.Ai is null ? null : ScanPrivacy.Scrub(i.Ai.Note, tokens),
                MemMb = i.MemMb,
                CpuPct7d = i.CpuPct7d,
                InGameCpuPct = i.InGameCpuPct,
                StartsWithWindows = i.StartupEnabled,
                RunsAsSystem = i.RunsAsSystem,
                Unsigned = i.SignState == ScanSignStates.Unsigned,
                Orphan = i.Orphan,
                MissingFile = i.MissingFile,
                UserMark = i.Mark?.Mark,
                LocalClass = i.LocalClass,
            })
            .ToList();
        return Task.FromResult(McpToolExecutionResult.Ok(JsonSerializer.Serialize(result, AppJsonContext.Default.McpScanFindingsResult)));
    }
}
