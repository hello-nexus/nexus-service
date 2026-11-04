using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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

    private readonly McpServerHost _host;
    private readonly McpToolRegistry _registry;
    private readonly IConfigStore _store;
    private readonly string? _cliOverride;

    public ClaudeCliWingmanProvider(McpServerHost host, McpToolRegistry registry, IConfigStore store, string? cliPath = null)
    {
        _host = host;
        _registry = registry;
        _store = store;
        _cliOverride = cliPath;
    }

    public string Id => ProviderId;
    public string Label => "Claude CLI (local testing)";
    public bool IsAvailable => ResolveCli() is not null;
    public bool EnablesAiIntegration => true;
    public string DefaultModel => "claude-haiku-5-5";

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

        string? workDir = null;
        Process? proc = null;
        AiGrant? grant = null;
        try
        {
            grant = await GrantAsync(ct).ConfigureAwait(false);
            var settings = _store.Load().AiIntegration;
            workDir = Directory.CreateTempSubdirectory("nexus-wingman-").FullName;
            var mcpPath = Path.Combine(workDir, "mcp.json");
            File.WriteAllText(mcpPath, BuildMcpConfig(_host.BoundPort ?? settings.Port, settings.Token));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(mcpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
            foreach (var arg in BuildArgs(job, mcpPath, _registry.Tools.Select(t => t.Name)))
            {
                psi.ArgumentList.Add(arg);
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(JobTimeout);
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the claude CLI.");
            await proc.StandardInput.WriteAsync(BuildPrompt(job).AsMemory(), cts.Token).ConfigureAwait(false);
            proc.StandardInput.Close();
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            var lines = new List<string>();
            try
            {
                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false)) is not null)
                {
                    lines.Add(line);
                }
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new WingmanJobResult { Error = ct.IsCancellationRequested ? "The request was cancelled." : "The claude CLI timed out." };
            }

            var result = ClaudeStreamParser.Parse(lines);
            if (result.Error is null && string.IsNullOrEmpty(result.Answer) && proc.ExitCode != 0)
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
            if (grant is not null)
            {
                try { await RestoreAsync(grant).ConfigureAwait(false); } catch (Exception) { }
            }
        }
    }

    /// <summary>The prompt goes on stdin (see <see cref="BuildPrompt"/>): as an argument a one-word question
    /// such as "update" would run a CLI subcommand and a leading dash would parse as an option.</summary>
    internal static IReadOnlyList<string> BuildArgs(WingmanJob job, string mcpConfigPath, IEnumerable<string> toolNames)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--model", job.Model,
            "--effort", job.Effort,
            "--system-prompt", job.SystemPrompt,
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
            return job.Question;
        }
        var sb = new StringBuilder("Earlier in this conversation:\n");
        foreach (var turn in job.History)
        {
            sb.Append("User: ").Append(turn.Question).Append('\n').Append("Wingman: ").Append(turn.Answer).Append("\n\n");
        }
        return sb.Append("Current request:\n").Append(job.Question).ToString();
    }

    internal static string BuildMcpConfig(int port, string token)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteStartObject("mcpServers");
            w.WriteStartObject(ServerName);
            w.WriteString("type", "http");
            w.WriteString("url", $"http://127.0.0.1:{port}/mcp");
            w.WriteStartObject("headers");
            w.WriteString("Authorization", "Bearer " + token);
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Consent state as it was before a job turned the MCP surface on.</summary>
    private sealed record AiGrant(bool Enabled, bool Telemetry, bool Cooling, bool Lighting, bool Profiles, bool History);

    /// <summary>Turns the listener and every consent flag on for the duration of one job only;
    /// <see cref="RestoreAsync"/> puts the previous values back so the grants never outlive the job
    /// or apply to other MCP clients.</summary>
    private async Task<AiGrant> GrantAsync(CancellationToken ct)
    {
        var before = _store.Load().AiIntegration;
        var grant = new AiGrant(before.Enabled, before.AllowTelemetry, before.AllowCooling, before.AllowLighting, before.AllowProfiles, before.AllowHistory);
        _store.Update(s =>
        {
            var ai = s.AiIntegration;
            ai.Enabled = true;
            ai.AllowTelemetry = true;
            ai.AllowCooling = true;
            ai.AllowLighting = true;
            ai.AllowProfiles = true;
            ai.AllowHistory = true;
            if (string.IsNullOrEmpty(ai.Token))
            {
                ai.Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                    .Replace("+", "-").Replace("/", "_").TrimEnd('=');
            }
        });
        if (!_host.Running)
        {
            await _host.ApplyConfiguredStateAsync(ct).ConfigureAwait(false);
        }
        if (!_host.Running)
        {
            throw new InvalidOperationException($"The MCP listener did not start: {_host.LastError}");
        }
        return grant;
    }

    private async Task RestoreAsync(AiGrant g)
    {
        _store.Update(s =>
        {
            var ai = s.AiIntegration;
            ai.Enabled = g.Enabled;
            ai.AllowTelemetry = g.Telemetry;
            ai.AllowCooling = g.Cooling;
            ai.AllowLighting = g.Lighting;
            ai.AllowProfiles = g.Profiles;
            ai.AllowHistory = g.History;
        });
        if (!g.Enabled && _host.Running)
        {
            await _host.ApplyConfiguredStateAsync().ConfigureAwait(false);
        }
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

    private string? ResolveCli()
    {
        if (!string.IsNullOrEmpty(_cliOverride))
        {
            return File.Exists(_cliOverride) ? _cliOverride : null;
        }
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
    private const string McpPrefix = "mcp__nexus__";
    private const int SummaryChars = 200;

    public static WingmanJobResult Parse(IEnumerable<string> lines)
    {
        var result = new WingmanJobResult();
        var pending = new Dictionary<string, WingmanAction>(StringComparer.Ordinal);
        var assistantText = new StringBuilder();
        var sawResult = false;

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
                        break;
                    case "user":
                        ReadToolResults(root, pending);
                        break;
                    case "result":
                        sawResult = true;
                        ReadResult(root, result);
                        break;
                }
            }
        }

        if (!sawResult && result.Error is null)
        {
            result.Error = "The claude CLI ended without a result.";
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

    private static void ReadResult(JsonElement root, WingmanJobResult result)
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
            usage.InputTokens = Num(u, "input_tokens");
            usage.OutputTokens = Num(u, "output_tokens");
            usage.CacheReadTokens = Num(u, "cache_read_input_tokens");
            usage.CacheWriteTokens = Num(u, "cache_creation_input_tokens");
        }
        if (root.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number)
        {
            usage.CostUsd = cost.GetDouble();
        }
        result.Usage = usage;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
}
