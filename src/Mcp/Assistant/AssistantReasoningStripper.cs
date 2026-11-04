using System.Text.RegularExpressions;

namespace Nexus.Service.Mcp.Assistant;

/// <summary>Strips Qwen3.5's <c>&lt;think&gt;...&lt;/think&gt;</c> reasoning block from a
/// final answer before it reaches the user. Also strips a trailing
/// unterminated <c>&lt;think&gt;</c> with no closing tag, which a
/// timeout-cut response leaves behind.</summary>
internal static partial class AssistantReasoningStripper
{
    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlock();

    [GeneratedRegex(@"<think>.*$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex UnterminatedThinkBlock();

    public static string Strip(string content)
    {
        var stripped = ThinkBlock().Replace(content, "");
        stripped = UnterminatedThinkBlock().Replace(stripped, "");
        return stripped.Trim();
    }
}
