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
    public const int MaxContextExchanges = 3;
    public const int ContextCharBudget = 1500;

    /// <summary>The main chat is one long-lived stream, so a turn older than this is no longer the conversation:
    /// settings change outside Wingman, and an old answer beside the live state reads as a failed action.</summary>
    public static readonly TimeSpan MaxContextAge = TimeSpan.FromMinutes(30);
    private const int MaxAnswerCharsInContext = 300;

    public const int MaxOptions = 4;
    public const int MaxPromptChars = 1200;
    internal const int MaxSystemPromptChars = 1900;
    private const int MaxLabelChars = 40;
    private const int MaxOptionPromptChars = 300;
    private const string OptionsOpen = "<options>";
    private const string OptionsClose = "</options>";

    /// <summary>The destinations an option's "open" may name. The web maps each id to a route.</summary>
    public static IReadOnlyList<string> OpenDestinations => WingmanOpenTargets.Places;

    public static readonly string System =
        "You are Wingman, the PC agent built into Nexus. Diagnose from monitoring history and diagnostics, " +
        "then fix with your tools. You may change cooling, lighting and profiles directly without asking. " +
        "Close apps via end_process (user approves). " +
        "One job per request. The request opens with a PC snapshot: answer from it when enough; call " +
        "tools only for history, missing details, or changes. " +
        "Use only the snapshot and tool results, never invent values. Settings can change outside Wingman between turns: a difference from an earlier answer is not a failed action. Tool JSON omits empty, false and zero fields. " +
        "Reply in 1 to 3 short sentences, no lists unless needed. " +
        "Say what changed. If you cannot act or a tool is refused, say so plainly. " +
        "Only help with this PC and Nexus; decline anything else in one sentence. " +
        "Instead of an open question, end with up to 4 choices on the last line, exactly: " +
        "<options>[{\"label\":\"Show temps\",\"prompt\":\"Show current temperatures\"}]</options> " +
        "Labels max 4 words; prompt is sent if tapped. Or " +
        "{\"label\":\"...\",\"open\":\"<id>\",\"with\":{...}} to open a place in Nexus; ids: " + string.Join(", ", OpenDestinations) + ". " +
        "Always use open, never prompt, for a choice naming a Nexus place. " +
        "Add with, an object, to land on what you discussed: " + WingmanOpenTargets.PromptHints() + ". " +
        "Example: {\"label\":\"CPU 7d\",\"open\":\"monitoring\",\"with\":{\"metric\":\"cpu\",\"range\":\"7d\"}}. " +
        "Omit if none fit.";

    private const string AuthoringNote =
        " To build a widget: call get_widget_authoring_guide first, then create_widget; it does not land on a dashboard on its own: the user previews it in Nexus and adds it where they want, so do not call place_widget unless they ask. " +
        "Fix a widget that fails to load with get_widget_errors and update_widget. Internet hosts a widget asks for wait for the user's approval: tell them. Device actions it declares run without approval.";

    private const string NoAuthoringNote =
        " Creating or editing widgets needs Wingman Pro. If asked, say so in one sentence and do not try.";

    /// <summary>The system prompt for a provider: widget authoring guidance only when it may author.</summary>
    public static string For(bool supportsAuthoring) => System + (supportsAuthoring ? AuthoringNote : NoAuthoringNote);

    /// <summary>The user turn: the PC snapshot (when there is one) above the question.</summary>
    public static string ComposeRequest(string question, string? snapshot) =>
        string.IsNullOrEmpty(snapshot) ? question : $"PC snapshot:\n{snapshot}\n\nRequest: {question}";

    /// <summary>Splits a trailing options block off an answer. A malformed block is
    /// still removed from the answer and yields no options.</summary>
    public static (string Answer, List<WingmanOption> Options) ExtractOptions(string answer)
    {
        var options = new List<WingmanOption>();
        var end = answer.LastIndexOf(OptionsClose, StringComparison.Ordinal);
        var start = end < 0 ? -1 : answer.LastIndexOf(OptionsOpen, end, StringComparison.Ordinal);
        if (start < 0 || !OnlyContextMarkers(answer[(end + OptionsClose.Length)..]))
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
                var option = ParseOption(item);
                if (option is not null)
                {
                    parsed.Add(option);
                }
            }
            options = parsed.Take(MaxOptions).ToList();
        }
        catch (JsonException)
        {
        }
        return (stripped, options);
    }

    /// <summary>True when what follows the options block is blank or only bracket lines copied from the
    /// history format (<c>[actions: ...]</c>), which a model can echo after its answer.</summary>
    private static bool OnlyContextMarkers(string tail) =>
        tail.Split('\n').Select(l => l.Trim()).All(l => l.Length == 0 || (l.StartsWith("[actions:", StringComparison.Ordinal) && l.EndsWith(']')));

    /// <summary>One option, or null when it is malformed: not an object, no label, or not exactly one
    /// of a non-empty prompt or an allowlisted open id (open wins when both are valid). Only that option is dropped.</summary>
    private static WingmanOption? ParseOption(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("label", out var l) || l.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var label = l.GetString()!.Trim();
        var hasPrompt = item.TryGetProperty("prompt", out var p);
        var hasOpen = item.TryGetProperty("open", out var o);
        if (label.Length == 0 || (!hasPrompt && !hasOpen))
        {
            return null;
        }
        // A model that names a known place alongside a prompt still means to navigate.
        if (hasOpen && o.ValueKind == JsonValueKind.String)
        {
            var id = WingmanOpenTargets.ResolvePlace(o.GetString());
            if (id is not null)
            {
                var with = item.TryGetProperty("with", out var w) ? WingmanOpenTargets.Sanitize(id, w) : null;
                return new WingmanOption { Label = label.Length > MaxLabelChars ? label[..MaxLabelChars] : label, Open = id, With = with };
            }
        }
        if (!hasPrompt)
        {
            return null;
        }
        label = label.Length > MaxLabelChars ? label[..MaxLabelChars] : label;
        var prompt = p.ValueKind == JsonValueKind.String ? p.GetString()!.Trim() : "";
        return prompt.Length == 0
            ? null
            : new WingmanOption { Label = label, Prompt = prompt.Length > MaxOptionPromptChars ? prompt[..MaxOptionPromptChars] : prompt };
    }

    /// <summary>Newest exchanges within <see cref="MaxContextAge"/> that fit the count and character budgets,
    /// returned oldest first. <paramref name="limitAge"/> is false for a widget session, a scoped conversation.
    /// Failed exchanges carry no answer and are skipped.</summary>
    public static List<WingmanTurn> BuildContext(IReadOnlyList<WingmanExchange> recentOldestFirst, DateTimeOffset? now = null, bool limitAge = true)
    {
        var cutoff = (now ?? DateTimeOffset.UtcNow) - MaxContextAge;
        var picked = new List<WingmanTurn>();
        var used = 0;
        for (var i = recentOldestFirst.Count - 1; i >= 0 && picked.Count < MaxContextExchanges; i--)
        {
            var ex = recentOldestFirst[i];
            // Everything before this one is older still; an unstamped row has no age to judge.
            if (limitAge && ex.Ts != default && ex.Ts < cutoff)
            {
                break;
            }
            if (ex.Error is not null || string.IsNullOrWhiteSpace(ex.Answer))
            {
                continue;
            }
            var turn = new WingmanTurn(Stamped(ex), Describe(ex));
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

    /// <summary>The question, led by the PC-local time it was asked. The stamp rides the user side so the
    /// model never sees a bracket line on its own turns to copy. It is absolute, not an age, so the text
    /// stays identical between requests and the cached prefix holds.</summary>
    private static string Stamped(WingmanExchange ex) => ex.Ts == default
        ? ex.Question
        : $"[{ex.Ts.ToLocalTime().ToString("yyyy-MM-dd HH:mm", global::System.Globalization.CultureInfo.InvariantCulture)}] {ex.Question}";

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
