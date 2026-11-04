using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Nexus.Service.Wingman;

/// <summary>The system prompt (resent on every request, so kept short) and the
/// assembly of recent stream history into prior turns.</summary>
public static class WingmanPrompt
{
    public const int MaxContextExchanges = 10;
    public const int ContextCharBudget = 6000;
    private const int MaxAnswerCharsInContext = 800;

    public const int MaxOptions = 4;
    public const int MaxPromptChars = 1200;
    private const int MaxLabelChars = 40;
    private const int MaxOptionPromptChars = 300;
    private const string OptionsOpen = "<options>";
    private const string OptionsClose = "</options>";

    public const string System =
        "You are Wingman, the PC agent built into Nexus. Diagnose from monitoring history and diagnostics, " +
        "then fix with your tools. You may change cooling, lighting and profiles directly without asking. " +
        "One job per request. Read before you write; use only tool results, never invent values. " +
        "Reply in 1 to 3 short sentences: no preamble, do not restate the question, no lists unless needed. " +
        "Say what you changed. If you cannot do something or a tool is refused, say so plainly. " +
        "Instead of asking an open question, end with up to 4 choices on the last line, exactly: " +
        "<options>[{\"label\":\"Show temps\",\"prompt\":\"Show current temperatures\"}]</options> " +
        "Labels max 4 words; prompt is the request sent if tapped. Omit the block if no choices fit.";

    /// <summary>Splits a trailing options block off an answer. A malformed block is
    /// still removed from the answer and yields no options.</summary>
    public static (string Answer, List<WingmanOption> Options) ExtractOptions(string answer)
    {
        var options = new List<WingmanOption>();
        var end = answer.LastIndexOf(OptionsClose, StringComparison.Ordinal);
        var start = end < 0 ? -1 : answer.LastIndexOf(OptionsOpen, end, StringComparison.Ordinal);
        if (start < 0 || answer[(end + OptionsClose.Length)..].Trim().Length > 0)
        {
            return (answer, options);
        }
        var json = answer[(start + OptionsOpen.Length)..end];
        var stripped = answer[..start].TrimEnd();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (stripped, options);
            }
            var parsed = new List<WingmanOption>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("label", out var l) || l.ValueKind != JsonValueKind.String
                    || !item.TryGetProperty("prompt", out var p) || p.ValueKind != JsonValueKind.String)
                {
                    return (stripped, options);
                }
                var label = l.GetString()!.Trim();
                var prompt = p.GetString()!.Trim();
                if (label.Length == 0 || prompt.Length == 0)
                {
                    return (stripped, options);
                }
                parsed.Add(new WingmanOption
                {
                    Label = label.Length > MaxLabelChars ? label[..MaxLabelChars] : label,
                    Prompt = prompt.Length > MaxOptionPromptChars ? prompt[..MaxOptionPromptChars] : prompt,
                });
            }
            options = parsed.Take(MaxOptions).ToList();
        }
        catch (JsonException)
        {
        }
        return (stripped, options);
    }

    /// <summary>Newest exchanges that fit the count and character budgets,
    /// returned oldest first. Failed exchanges carry no answer and are skipped.</summary>
    public static List<WingmanTurn> BuildContext(IReadOnlyList<WingmanExchange> recentOldestFirst)
    {
        var picked = new List<WingmanTurn>();
        var used = 0;
        for (var i = recentOldestFirst.Count - 1; i >= 0 && picked.Count < MaxContextExchanges; i--)
        {
            var ex = recentOldestFirst[i];
            if (ex.Error is not null || string.IsNullOrWhiteSpace(ex.Answer))
            {
                continue;
            }
            var turn = new WingmanTurn(ex.Question, Describe(ex));
            var size = turn.Question.Length + turn.Answer.Length;
            if (used + size > ContextCharBudget && picked.Count > 0)
            {
                break;
            }
            used += size;
            picked.Add(turn);
        }
        picked.Reverse();
        return picked;
    }

    private static string Describe(WingmanExchange ex)
    {
        var answer = ex.Answer.Length > MaxAnswerCharsInContext ? ex.Answer[..MaxAnswerCharsInContext] : ex.Answer;
        if (ex.Actions.Count == 0)
        {
            return answer;
        }
        var sb = new StringBuilder(answer).Append("\n[actions: ");
        for (var i = 0; i < ex.Actions.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }
            sb.Append(ex.Actions[i].Tool).Append(ex.Actions[i].Ok ? " ok" : " failed");
        }
        return sb.Append(']').ToString();
    }
}

/// <summary>One prior question and Wingman's answer, handed to a provider as context.</summary>
public readonly record struct WingmanTurn(string Question, string Answer);
