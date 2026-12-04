using System;
using Nexus.Service.Lighting.Engine.Gpu;

namespace Nexus.Service.Lighting.Engine;

/// <summary>A long look-ahead window asked for in short pieces, each only after the previous one completed, so another device's window queued meanwhile is served between pieces instead of behind the whole window.</summary>
internal sealed class ChunkedAhead
{
    /// <summary>One piece is the most frames the LED-window render covers at once.</summary>
    internal const int ChunkFrames = LedWindowShader.MaxFrames;

    private readonly LightingEngine _engine;
    private readonly string[] _ids;
    private readonly long[] _ticks;
    private readonly int _chunk;
    private readonly DeviceFrame[][] _frames;
    private AheadRequest? _current;
    private int _filled;
    private bool _abandoned;

    public ChunkedAhead(LightingEngine engine, string[] ids, long[] ticks, int chunkFrames = ChunkFrames)
    {
        _engine = engine;
        _ids = ids;
        _ticks = ticks;
        _chunk = Math.Max(1, chunkFrames);
        _frames = new DeviceFrame[ticks.Length][];
    }

    /// <summary>Every frame once <see cref="Poll"/> has returned true.</summary>
    public DeviceFrame[][] Frames => _frames;

    public bool Abandoned => _abandoned;

    public void Abandon()
    {
        _abandoned = true;
        _current?.Abandon();
    }

    /// <summary>Collects a finished piece and asks for the next. Null while a piece is pending, true once every frame is in, false when a piece was abandoned or failed.</summary>
    public bool? Poll()
    {
        if (_abandoned)
        {
            return false;
        }
        if (_current is { } current)
        {
            if (!current.Done.IsSet)
            {
                return null;
            }
            if (current.Frames is null)
            {
                return false;
            }
            Array.Copy(current.Frames, 0, _frames, _filled, current.Frames.Length);
            _filled += current.Frames.Length;
            _current = null;
        }
        if (_filled >= _ticks.Length)
        {
            return true;
        }
        var count = Math.Min(_chunk, _ticks.Length - _filled);
        _current = _engine.RequestAhead(_ids, _ticks.AsSpan(_filled, count).ToArray());
        return null;
    }
}
