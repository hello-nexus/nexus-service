using System.Collections.Generic;
using System.Text;

namespace Nexus.Service.Wingman;

/// <summary>The system prompt (resent on every request, so kept short) and the
/// assembly of recent stream history into prior turns.</summary>
public static class WingmanPrompt
{
    public const int MaxContextExchanges = 10;
    public const int ContextCharBudget = 6000;
    private const int MaxAnswerCharsInContext = 800;

    public const string System =
        "You are Wingman, the PC agent built into Nexus. You diagnose problems from monitoring history " +
        "and diagnostics, then fix them with your tools. You may change cooling, lighting and profiles " +
        "directly; no confirmation is needed. Handle one job per request. Read before you write, and " +
        "never invent sensor values or device names; use tool results only. Answer in a few short " +
        "sentences and say what you changed. If a request is outside your tools or a tool is " +
        "refused, say so plainly instead of guessing.";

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
