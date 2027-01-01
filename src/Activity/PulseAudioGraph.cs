using System;
using System.Collections.Generic;
using System.Linq;

namespace Nexus.Service.Activity;

/// <summary>A sink or source from <c>pactl list sinks|sources</c>.</summary>
/// <param name="MonitorSource">A sink's monitor source name.</param>
/// <param name="MonitorOfSink">The sink a monitor source taps; null for a real input.</param>
internal sealed record PulseNode(string Name, string Description, string? MonitorSource, string? MonitorOfSink);

/// <summary>The source Music Reactive capture records from.</summary>
/// <param name="Source">pulse source name passed to <c>ffmpeg -f pulse -i</c>.</param>
/// <param name="FallbackReason">Set when the pick could not be honoured.</param>
internal readonly record struct PulseCaptureTarget(string Source, bool Input, string Label, string? FallbackReason);

/// <summary>Parsing and source selection over <c>pactl</c> output (run under LC_ALL=C).</summary>
internal static class PulseAudioGraph
{
    /// <summary>Server-side alias for the default sink's monitor (PulseAudio and pipewire-pulse).</summary>
    public const string DefaultMonitor = "@DEFAULT_MONITOR@";
    public const string DefaultSource = "@DEFAULT_SOURCE@";

    public static (string? DefaultSink, string? DefaultSource) ParseInfo(string info)
    {
        string? sink = null, source = null;
        foreach (var raw in info.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Default Sink:", StringComparison.Ordinal))
            {
                sink = Blank(line["Default Sink:".Length..]);
            }
            else if (line.StartsWith("Default Source:", StringComparison.Ordinal))
            {
                source = Blank(line["Default Source:".Length..]);
            }
        }
        return (sink, source);
    }

    /// <summary>Blocks start at an unindented <c>Sink #N</c> / <c>Source #N</c> line; a block without a Name is dropped.</summary>
    public static List<PulseNode> ParseList(string text)
    {
        var nodes = new List<PulseNode>();
        string? name = null, description = null, monitorSource = null, monitorOf = null;
        void Flush()
        {
            if (name is not null)
            {
                nodes.Add(new PulseNode(name, string.IsNullOrEmpty(description) ? name : description, monitorSource, monitorOf));
            }
            name = description = monitorSource = monitorOf = null;
        }
        foreach (var raw in text.Split('\n'))
        {
            if (raw.StartsWith("Sink #", StringComparison.Ordinal) || raw.StartsWith("Source #", StringComparison.Ordinal))
            {
                Flush();
                continue;
            }
            var line = raw.Trim();
            if (name is null && line.StartsWith("Name:", StringComparison.Ordinal))
            {
                name = Blank(line["Name:".Length..]);
            }
            else if (description is null && line.StartsWith("Description:", StringComparison.Ordinal))
            {
                description = line["Description:".Length..].Trim();
            }
            else if (line.StartsWith("Monitor Source:", StringComparison.Ordinal))
            {
                monitorSource = Blank(line["Monitor Source:".Length..]);
            }
            else if (line.StartsWith("Monitor of Sink:", StringComparison.Ordinal))
            {
                monitorOf = Blank(line["Monitor of Sink:".Length..]);
            }
        }
        Flush();
        return nodes;
    }

    /// <summary>
    /// True for a <c>pactl subscribe</c> line that can move the capture target: a
    /// default change ("on server") or a sink/source appearing or vanishing.
    /// Stream events (sink-input, source-output) fire for every playing app and
    /// for this capture itself, so they are ignored.
    /// </summary>
    public static bool IsGraphEvent(string line)
    {
        if (line.Contains(" on server", StringComparison.Ordinal))
        {
            return line.Contains("'change'", StringComparison.Ordinal);
        }
        var device = line.Contains(" on sink #", StringComparison.Ordinal) || line.Contains(" on source #", StringComparison.Ordinal);
        return device && (line.Contains("'new'", StringComparison.Ordinal) || line.Contains("'remove'", StringComparison.Ordinal));
    }

    /// <summary>
    /// The source to record, following the Windows rules: an output pick taps
    /// that sink's monitor while it exists, otherwise the default sink's; an
    /// input pick records that source, otherwise the default source, otherwise
    /// the default output when there is no input at all.
    /// </summary>
    public static PulseCaptureTarget Resolve(
        bool wantInput, string pickedId, string? defaultSink, string? defaultSource,
        IReadOnlyList<PulseNode> sinks, IReadOnlyList<PulseNode> sources)
    {
        if (wantInput)
        {
            var picked = pickedId.Length > 0 ? sources.FirstOrDefault(n => n.Name == pickedId) : null;
            if (picked is not null)
            {
                return new(picked.Name, true, picked.Description, null);
            }
            var missing = pickedId.Length > 0 ? $"picked input {pickedId} is not connected" : null;
            var fallback = sources.FirstOrDefault(n => n.Name == defaultSource)
                ?? sources.FirstOrDefault(n => n.MonitorOfSink is null);
            if (fallback is not null)
            {
                return new(fallback.Name, true, fallback.Description, missing);
            }
            var output = ResolveOutput("", defaultSink, sinks);
            return output with { FallbackReason = "no input device; listening to the default output" };
        }
        return ResolveOutput(pickedId, defaultSink, sinks);
    }

    private static PulseCaptureTarget ResolveOutput(string pickedId, string? defaultSink, IReadOnlyList<PulseNode> sinks)
    {
        var picked = pickedId.Length > 0 ? sinks.FirstOrDefault(n => n.Name == pickedId) : null;
        var missing = pickedId.Length > 0 && picked is null ? $"picked output {pickedId} is not connected" : null;
        var sink = picked ?? sinks.FirstOrDefault(n => n.Name == defaultSink) ?? sinks.FirstOrDefault();
        if (sink is null)
        {
            return new(DefaultMonitor, false, "default output", missing);
        }
        return new(sink.MonitorSource ?? sink.Name + ".monitor", false, sink.Description, missing);
    }

    /// <summary>Target without pactl: the server resolves the aliases at connect time.</summary>
    public static PulseCaptureTarget Unlisted(bool wantInput)
        => wantInput ? new(DefaultSource, true, "default input", null) : new(DefaultMonitor, false, "default output", null);

    private static string? Blank(string value)
    {
        var t = value.Trim();
        return t.Length == 0 || t == "n/a" ? null : t;
    }
}
