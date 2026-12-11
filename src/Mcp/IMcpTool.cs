using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nexus.Service.Mcp;

/// <summary>
/// One MCP tool. <see cref="McpToolRegistry"/> discovers every implementation
/// registered in DI (multi-registered IMcpTool), serves them from tools/list,
/// and dispatches tools/call by <see cref="Name"/>.
/// </summary>
public interface IMcpTool
{
    /// <summary>Wire name, e.g. "get_system_overview". Stable - an MCP client may pin it.</summary>
    string Name { get; }

    /// <summary>Short human-readable title for client UIs.</summary>
    string Title { get; }

    /// <summary>Explains what the tool returns AND when to call it, so a model
    /// can choose between tools without trial and error.</summary>
    string Description { get; }

    /// <summary>Consent domain this tool belongs to; gates every call live against
    /// the matching AiIntegrationSettings.Allow* flag.</summary>
    McpCapability Capability { get; }

    /// <summary>Whether the call is allowed under the live consent settings. Defaults to the
    /// <see cref="Capability"/> flag; a tool whose fields span two domains overrides it and
    /// checks each field itself.</summary>
    bool IsAllowed(Nexus.Service.Persistence.AiIntegrationSettings settings) => Capability.IsAllowed(settings);

    /// <summary>Toggle name(s) a consent refusal tells the caller to enable.</summary>
    string ConsentLabel => Capability.ToggleLabel();

    /// <summary>True for a tool that only reads state. Drives the wire
    /// annotations (readOnlyHint / destructiveHint) and whether the call is audited.</summary>
    bool ReadOnly { get; }

    /// <summary>Whether this call lands in the audit trail. Defaults to every non-read-only tool; a tool that
    /// bundles reads with writes overrides it so a read is not logged as a change.</summary>
    bool IsAudited(JsonElement? args) => !ReadOnly;

    /// <summary>Raw JSON Schema (object type) describing the tool's arguments.
    /// Written verbatim onto the wire - must be valid JSON on its own.</summary>
    string InputSchemaJson { get; }

    /// <summary>
    /// Runs the tool. <paramref name="args"/> is the parsed "arguments" object
    /// from tools/call, or null when the call omitted it. Input-validation
    /// failures (bad enum value, unknown id) are reported via
    /// <see cref="McpToolExecutionResult.Error"/>, not by throwing - a thrown
    /// exception surfaces as an internal error to the caller instead of an
    /// actionable tool result.
    /// </summary>
    Task<McpToolExecutionResult> ExecuteAsync(JsonElement? args, CancellationToken ct);

    /// <summary>The arguments as recorded in the audit trail. A tool that takes bulky payloads overrides
    /// this so the history database and the console log hold a summary, not the payload.</summary>
    string AuditArgsJson(JsonElement? args) => args is { } a ? a.GetRawText() : "{}";
}

/// <summary>An image content block that follows the text in a tool result.</summary>
public sealed record McpImage(string MimeType, byte[] Data);

/// <summary>Result of running an <see cref="IMcpTool"/>: the text that becomes
/// the tool result's content[0].text, whether it represents a tool-level error,
/// and any images sent as further content blocks.</summary>
public readonly record struct McpToolExecutionResult(string Text, bool IsError, IReadOnlyList<McpImage>? Images = null)
{
    public static McpToolExecutionResult Ok(string text) => new(text, false);
    public static McpToolExecutionResult Ok(string text, IReadOnlyList<McpImage> images) => new(text, false, images);
    public static McpToolExecutionResult Error(string text) => new(text, true);
}
