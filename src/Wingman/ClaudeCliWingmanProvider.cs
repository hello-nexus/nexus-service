using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Mcp;
using Nexus.Service.Persistence;

namespace Nexus.Service.Wingman;

/// <summary>
/// LOCAL TESTING ONLY. Runs a Wingman job through the installed Claude Code CLI
/// on the developer's own subscription, pointed at Nexus's MCP listener. Never
/// ships: it relies on a personal login and a locally installed CLI.
/// Isolation: empty temp cwd, no built-in tools, no user/project/local
/// settings, no slash commands or skills, only the Nexus MCP server.
/// </summary>
public sealed class ClaudeCliWingmanProvider : IWingmanProvider
{
    public const string ProviderId = "claude-cli";
    private const string ServerName = "nexus";
    private const double MaxBudgetUsd = 0.50;
    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CliLookupTtl = TimeSpan.FromSeconds(60);

    private readonly McpServerHost _host;
    private readonly McpToolRegistry _registry;
    private readonly IConfigStore _store;
    private readonly string? _cliOverride;
    private readonly object _cliLock = new();
    private string? _cachedCli;
    private DateTime _cliCheckedAt = DateTime.MinValue;

    public ClaudeCliWingmanProvider(McpServerHost host, McpToolRegistry registry, IConfigStore store, string? cliPath = null)
    {
        _host = host;
        _registry = registry;
        _store = store;
        _cliOverride = cliPath;
    }

    public string Id => ProviderId;
    public string Label => "Claude CLI (local testing)";
    public bool IsAvailable => _host.Running && ResolveCli() is { } cli && !IsCmdShim(cli);
    public string DefaultModel => "claude-haiku-5-5";

    /// <summary>Stands in for Wingman Cloud in local testing, so the widget authoring tools are advertised.</summary>
    public bool SupportsAuthoring => true;

    public IReadOnlyList<WingmanModelDto> Models { get; } = new[]
    {
        new WingmanModelDto { Id = "claude-haiku-5-5", Label = "Haiku 5.5" },
        new WingmanModelDto { Id = "claude-sonnet-5-5", Label = "Sonnet 5.5" },
        new WingmanModelDto { Id = "claude-opus-5-5", Label = "Opus 5.5" },
    };

    public async Task<WingmanJobResult> RunAsync(WingmanJob job, CancellationToken ct)
    {
        var cli = ResolveCli();
        if (cli is null)
        {
            return new WingmanJobResult { Error = "The claude CLI was not found on PATH." };
        }
        if (IsCmdShim(cli))
        {
            return new WingmanJobResult { Error = "Only the native claude executable can be launched; a claude.cmd shim is refused. Install the native claude.exe." };
        }

        string? workDir = null;
        Process? proc = null;
        try
        {
            if (!_host.Running)
            {
                return new WingmanJobResult { Error = "The MCP listener is not running. Turn Wingman on first." };
            }
            var settings = _store.Load().AiIntegration;
            workDir = Directory.CreateTempSubdirectory("nexus-wingman-").FullName;
            var mcpPath = Path.Combine(workDir, "mcp.json");
            File.WriteAllText(mcpPath, BuildMcpConfig(_host.BoundPort ?? settings.Port, settings.Token, job.AuthoringToken));
            var systemPromptPath = Path.Combine(workDir, "system-prompt.txt");
            File.WriteAllText(systemPromptPath, job.SystemPrompt, new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(mcpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.SetUnixFileMode(systemPromptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var psi = new ProcessStartInfo(cli)
            {
                WorkingDirectory = workDir,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                // The default pipe encoding on Windows is the console code page, which garbles non-ASCII questions.
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (ResolveConfigDir() is { } configDir)
            {
                psi.Environment["CLAUDE_CONFIG_DIR"] = configDir;
            }
            foreach (var arg in BuildArgs(job, mcpPath, systemPromptPath, (job.AdvertisedTools ?? _registry.Tools.ToList()).Select(t => t.Name)))
            {
                psi.ArgumentList.Add(arg);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(JobTimeout);
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the claude CLI.");
            // Drain both pipes before writing stdin so a CLI that exits early (not logged in) still yields its stderr.
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            var lines = new List<string>();
            var stdoutTask = ReadLinesAsync(proc.StandardOutput, lines, cts.Token);
            try
            {
                await proc.StandardInput.WriteAsync(BuildPrompt(job).AsMemory(), cts.Token).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            catch (IOException)
            {
                // The CLI closed stdin already; its exit code and stderr below carry the reason.
            }
            try
            {
                await stdoutTask.ConfigureAwait(false);
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    // The finally below kills the CLI process tree. Tool calls it already made stay listed.
                    WingmanJobResult partial;
                    lock (lines)
                    {
                        partial = ClaudeStreamParser.Parse(lines.ToArray());
                    }
                    return new WingmanJobResult { Actions = partial.Actions, Usage = partial.Usage, Stopped = true };
                }
                return new WingmanJobResult { Error = "The claude CLI timed out." };
            }

            var result = ClaudeStreamParser.Parse(lines);
            if ((result.Error is null || result.Error == ClaudeStreamParser.NoResultError) && string.IsNullOrEmpty(result.Answer) && proc.ExitCode != 0)
            {
                var err = (await stderrTask.ConfigureAwait(false)).Trim();
                result.Error = $"The claude CLI exited with code {proc.ExitCode}. {Truncate(err, 300)}".Trim();
            }
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WingmanJobResult { Error = $"The claude CLI failed: {ex.Message}" };
        }
        finally
        {
            // Every exit path ends the CLI, including a read failure that is not a cancellation.
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception)
                {
                }
                proc.Dispose();
            }
            if (workDir is not null)
            {
                try { Directory.Delete(workDir, recursive: true); } catch (Exception) { }
            }
        }
    }

    private static async Task ReadLinesAsync(StreamReader reader, List<string> lines, CancellationToken ct)
    {
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            lock (lines)
            {
                lines.Add(line);
            }
        }
    }

    /// <summary>The prompt goes on stdin (see <see cref="BuildPrompt"/>): as an argument a one-word question
    /// such as "update" would run a CLI subcommand and a leading dash would parse as an option.</summary>
    internal static IReadOnlyList<string> BuildArgs(WingmanJob job, string mcpConfigPath, string systemPromptPath, IEnumerable<string> toolNames)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--model", job.Model,
            "--effort", job.Effort,
            "--system-prompt-file", systemPromptPath,
            "--mcp-config", mcpConfigPath,
            "--strict-mcp-config",
            "--tools", "",
            "--setting-sources", "",
            "--disable-slash-commands",
            "--no-session-persistence",
            "--permission-mode", "dontAsk",
            "--permission-prompts", "none",
            "--max-budget-usd", MaxBudgetUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            "--allowedTools", string.Join(' ', toolNames.Select(n => $"mcp__{ServerName}__{n}")),
        };
        return args;
    }

    internal static string BuildPrompt(WingmanJob job)
    {
        if (job.History.Count == 0)
        {
            return job.RequestText;
        }
        var sb = new StringBuilder("Earlier in this conversation:\n");
        foreach (var turn in job.History)
        {
            sb.Append("User: ").Append(turn.Question).Append('\n').Append("Wingman: ").Append(turn.Answer).Append("\n\n");
        }
        return sb.Append("Current request:\n").Append(job.RequestText).ToString();
    }

    internal static string BuildMcpConfig(int port, string token, string? authoringToken = null)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteStartObject("mcpServers");
            w.WriteStartObject(ServerName);
            w.WriteString("type", "http");
            w.WriteString("url", $"http://127.0.0.1:{port}{McpServerHost.WingmanScopePath}");
            w.WriteStartObject("headers");
            w.WriteString("Authorization", "Bearer " + token);
            if (authoringToken is not null)
            {
                w.WriteString(WingmanAuthoringGate.JobHeader, authoringToken);
            }
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>The Nexus service runs as LocalSystem, whose profile holds no Claude login. Windows keeps the
    /// login in a file under the config dir, so the child gets a dedicated dir that the tester logs in to once
    /// (a one-time interactive login with CLAUDE_CONFIG_DIR pointing at it). An explicit CLAUDE_CONFIG_DIR on the service wins.</summary>
    internal static string? ResolveConfigDir()
    {
        var explicitDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrEmpty(explicitDir))
        {
            return explicitDir;
        }
        return OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Nexus", "claude-config")
            : null;
    }

    private static bool IsCmdShim(string path) =>
        path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    private string? ResolveCli()
    {
        if (!string.IsNullOrEmpty(_cliOverride))
        {
            return File.Exists(_cliOverride) ? _cliOverride : null;
        }
        lock (_cliLock)
        {
            if (DateTime.UtcNow - _cliCheckedAt >= CliLookupTtl)
            {
                _cachedCli = ScanForCli();
                _cliCheckedAt = DateTime.UtcNow;
            }
            return _cachedCli;
        }
    }

    private static string? ScanForCli()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : new[] { "claude" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            // The cmux terminal shim wraps claude with its own hooks; the real binary is later on PATH.
            if (dir.Contains("cmux-cli-shims", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                {
                    return PreferNativeBinary(candidate);
                }
            }
        }
        return OperatingSystem.IsWindows() ? FindInUserProfiles() : null;
    }

    /// <summary>An npm-installed claude.cmd launches the same native binary that sits beside it; running the
    /// binary directly avoids cmd.exe re-parsing the argument list (empty and quoted arguments).</summary>
    private static string PreferNativeBinary(string candidate)
    {
        if (!candidate.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            return candidate;
        }
        var native = Path.Combine(Path.GetDirectoryName(candidate)!, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
        return File.Exists(native) ? native : candidate;
    }

    /// <summary>LocalSystem has no user PATH, so look where the native installer puts claude.exe for each
    /// local user and take the most recently installed one.</summary>
    private static string? FindInUserProfiles()
    {
        try
        {
            var usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\", "Users");
            return Directory.EnumerateDirectories(usersRoot)
                .Select(d => Path.Combine(d, ".local", "bin", "claude.exe"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Truncate(string s, int max) => s.Length > max ? s[..max] : s;
}

/// <summary>Turns Claude Code's stream-json output into a Wingman job result.</summary>
internal static class ClaudeStreamParser
{
    internal const string NoResultError = "The claude CLI ended without a result.";
    private const string McpPrefix = "mcp__nexus__";
    private const int SummaryChars = 200;

    public static WingmanJobResult Parse(IEnumerable<string> lines)
    {
        var result = new WingmanJobResult();
        var pending = new Dictionary<string, WingmanAction>(StringComparer.Ordinal);
        var assistantText = new StringBuilder();
        var sawResult = false;
        var requests = new Dictionary<string, WingmanUsage>(StringComparer.Ordinal);
        var requestOrder = new List<WingmanUsage>();
        WingmanUsage? reported = null;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line) || line[0] != '{')
            {
                continue;
            }
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }
            using (doc)
            {
                var root = doc.RootElement;
                switch (Str(root, "type"))
                {
                    case "assistant":
                        ReadAssistant(root, pending, result, assistantText);
                        ReadRequestUsage(root, requests, requestOrder);
                        break;
                    case "user":
                        ReadToolResults(root, pending);
                        break;
                    case "result":
                        sawResult = true;
                        reported = ReadResult(root, result);
                        break;
                }
            }
        }

        result.Usage = BuildUsage(requestOrder, reported);
        if (!sawResult && result.Error is null)
        {
            result.Error = NoResultError;
        }
        if (string.IsNullOrEmpty(result.Answer) && result.Error is null)
        {
            result.Answer = assistantText.ToString().Trim();
        }
        return result;
    }

    private static void ReadAssistant(JsonElement root, Dictionary<string, WingmanAction> pending, WingmanJobResult result, StringBuilder text)
    {
        if (!root.TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var block in content.EnumerateArray())
        {
            switch (Str(block, "type"))
            {
                case "text":
                    text.Append(Str(block, "text"));
                    break;
                case "tool_use":
                    var id = Str(block, "id");
                    if (id.Length == 0 || pending.ContainsKey(id))
                    {
                        break;
                    }
                    var name = Str(block, "name");
                    var action = new WingmanAction
                    {
                        Tool = name.StartsWith(McpPrefix, StringComparison.Ordinal) ? name[McpPrefix.Length..] : name,
                        Args = block.TryGetProperty("input", out var input) ? input.Clone() : new WingmanAction().Args,
                        Ts = DateTimeOffset.UtcNow,
                    };
                    pending[id] = action;
                    result.Actions.Add(action);
                    break;
            }
        }
    }

    private static void ReadToolResults(JsonElement root, Dictionary<string, WingmanAction> pending)
    {
        if (!root.TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "type") != "tool_result" || !pending.TryGetValue(Str(block, "tool_use_id"), out var action))
            {
                continue;
            }
            action.Ok = !(block.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True);
            action.Summary = Summarize(block);
        }
    }

    private static string Summarize(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var c))
        {
            return "";
        }
        string raw;
        if (c.ValueKind == JsonValueKind.String)
        {
            raw = c.GetString() ?? "";
        }
        else if (c.ValueKind == JsonValueKind.Array)
        {
            raw = string.Concat(c.EnumerateArray().Select(p => Str(p, "text")));
        }
        else
        {
            raw = "";
        }
        var flat = raw.ReplaceLineEndings(" ").Trim();
        return flat.Length > SummaryChars ? flat[..SummaryChars] : flat;
    }

    private static WingmanUsage ReadResult(JsonElement root, WingmanJobResult result)
    {
        result.Answer = Str(root, "result");
        var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
        if (isError)
        {
            result.Error = result.Answer.Length > 0 ? result.Answer : $"The claude CLI reported {Str(root, "subtype")}.";
            result.Answer = "";
        }
        var usage = new WingmanUsage();
        if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
        {
            FillTokens(usage, u);
        }
        if (root.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number)
        {
            usage.ProviderCostUsd = cost.GetDouble();
        }
        return usage;
    }

    /// <summary>Reads one request's usage from an assistant event. The CLI repeats the same message id once per
    /// content block, so the largest value per field wins and a request is counted once.</summary>
    private static void ReadRequestUsage(JsonElement root, Dictionary<string, WingmanUsage> requests, List<WingmanUsage> order)
    {
        if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object
            || !msg.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        var id = Str(msg, "id");
        if (id.Length == 0)
        {
            return;
        }
        var seen = new WingmanUsage();
        FillTokens(seen, u);
        if (!requests.TryGetValue(id, out var existing))
        {
            requests[id] = seen;
            order.Add(seen);
            return;
        }
        existing.InputTokens = Math.Max(existing.InputTokens, seen.InputTokens);
        existing.OutputTokens = Math.Max(existing.OutputTokens, seen.OutputTokens);
        existing.CacheReadTokens = Math.Max(existing.CacheReadTokens, seen.CacheReadTokens);
        existing.CacheWriteTokens = Math.Max(existing.CacheWriteTokens, seen.CacheWriteTokens);
        existing.CacheWrite1hTokens = Math.Max(existing.CacheWrite1hTokens, seen.CacheWrite1hTokens);
    }

    private static void FillTokens(WingmanUsage usage, JsonElement u)
    {
        usage.InputTokens = Num(u, "input_tokens");
        usage.OutputTokens = Num(u, "output_tokens");
        usage.CacheReadTokens = Num(u, "cache_read_input_tokens");
        usage.CacheWriteTokens = Num(u, "cache_creation_input_tokens");
        if (u.TryGetProperty("cache_creation", out var cc) && cc.ValueKind == JsonValueKind.Object)
        {
            usage.CacheWrite1hTokens = Num(cc, "ephemeral_1h_input_tokens");
            var split = usage.CacheWrite1hTokens + Num(cc, "ephemeral_5m_input_tokens");
            if (split > usage.CacheWriteTokens)
            {
                usage.CacheWriteTokens = split;
            }
        }
    }

    /// <summary>Per-request usage from the assistant events, with the result event's totals as the fallback when
    /// the stream carries none. Streamed assistant events can hold a partial output count, so any output the
    /// result event reports beyond the requests' sum is kept as a separate request.</summary>
    private static WingmanUsage? BuildUsage(List<WingmanUsage> requests, WingmanUsage? reported)
    {
        if (requests.Count == 0)
        {
            return reported;
        }
        var total = new WingmanUsage { Requests = requests, ProviderCostUsd = reported?.ProviderCostUsd };
        if (reported is not null)
        {
            var missing = reported.OutputTokens - requests.Sum(r => r.OutputTokens);
            if (missing > 0)
            {
                // Its own request with no prompt, so the long-prompt tier never reprices output it cannot be tied to.
                requests.Add(new WingmanUsage { OutputTokens = missing });
            }
        }
        foreach (var r in requests)
        {
            total.InputTokens += r.InputTokens;
            total.OutputTokens += r.OutputTokens;
            total.CacheReadTokens += r.CacheReadTokens;
            total.CacheWriteTokens += r.CacheWriteTokens;
            total.CacheWrite1hTokens += r.CacheWrite1hTokens;
        }
        return total;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
}
