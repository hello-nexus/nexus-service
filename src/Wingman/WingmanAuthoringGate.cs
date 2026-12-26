using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;

namespace Nexus.Service.Wingman;

/// <summary>Open only while one Wingman job on an authoring-capable provider runs. The widget tools are
/// callable only inside that window: in process (no token needed) or over /mcp/wingman with the per-job
/// token in <see cref="JobHeader"/>, so an external MCP client holding the AI Integration token cannot
/// author widgets.</summary>
public sealed class WingmanAuthoringGate
{
    /// <summary>Request header a provider's MCP client sends the job token in.</summary>
    public const string JobHeader = "X-Nexus-Wingman-Job";

    private volatile string? _jobToken;
    private int _rendersUsed;

    // The session pins edit tools to one item even when the model supplies another valid id.
    internal string? TargetKey { get; set; }

    internal bool CanEdit(string key) => TargetKey is null || TargetKey == key;

    internal void BindDraft(string key)
    {
        if (TargetKey is { } draft && WingmanSessionStore.IsDraft(draft)) TargetKey = key;
    }

    public bool Active => _jobToken is not null;

    /// <summary>Opens the gate for one job and returns its token.</summary>
    public string Open()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        var token = Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        Volatile.Write(ref _rendersUsed, 0);
        _jobToken = token;
        return token;
    }

    public void Close()
    {
        _jobToken = null;
        TargetKey = null;
    }

    /// <summary>Takes <paramref name="count"/> renders from this job's budget; false (and nothing taken) when fewer than that remain.</summary>
    public bool TryUseRenders(int count, int max)
    {
        while (true)
        {
            var used = Volatile.Read(ref _rendersUsed);
            if (used + count > max) return false;
            if (Interlocked.CompareExchange(ref _rendersUsed, used + count, used) == used) return true;
        }
    }

    /// <summary>Returns renders that were reserved but not spent, such as ones the renderer could not do.</summary>
    public void RefundRenders(int count)
    {
        while (true)
        {
            var used = Volatile.Read(ref _rendersUsed);
            var next = Math.Max(0, used - count);
            if (Interlocked.CompareExchange(ref _rendersUsed, next, used) == used) return;
        }
    }

    public int RendersUsed => Volatile.Read(ref _rendersUsed);

    public bool Accepts(string? token)
    {
        var current = _jobToken;
        return current is not null && token is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(current), Encoding.UTF8.GetBytes(token));
    }
}

/// <summary>Marks an MCP tool that only Wingman's own scope may list or call, never an external MCP client.</summary>
public interface IWingmanOnlyTool : IMcpTool
{
    /// <summary>Whether an HTTP caller presenting <paramref name="jobToken"/> may see and call the tool.</summary>
    bool AcceptsToken(string? jobToken);
}

/// <summary>
/// A tool that external MCP clients keep calling with its original arguments, while Wingman is advertised and runs a
/// stricter single-typed shape. The registry runs <see cref="ExecuteForWingmanAsync"/> only for a Wingman caller.
/// </summary>
public interface IWingmanSchemaTool : IMcpTool
{
    /// <summary>The input schema advertised on Wingman's own scope and to its providers.</summary>
    string WingmanInputSchemaJson { get; }

    Task<McpToolExecutionResult> ExecuteForWingmanAsync(JsonElement? args, CancellationToken ct);
}

/// <summary>Marks an MCP tool that exists only for a provider with authoring support, and only on the Wingman scope.</summary>
public interface IWingmanAuthoringTool : IMcpTool
{
    bool Active { get; }

    /// <summary>Whether an HTTP caller presenting <paramref name="jobToken"/> may see and call the tool.</summary>
    bool AcceptsToken(string? jobToken);
}
