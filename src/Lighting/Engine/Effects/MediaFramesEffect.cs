using System;
using System.IO;

namespace Nexus.Service.Lighting.Engine.Effects;

/// <summary>
/// Renders a media item imported through MediaLibrary: a raw RGB24 byte
/// sequence stored at {itemDir}/frames.bin, with per-frame size known from
/// the item's Width/Height and playback rate from its Fps. Static items
/// (1 frame) display the single frame forever. The frame shown is a pure
/// function of the render tick, the immutable frame data and the loop anchor
/// fixed when the effect is built, so a future tick renders the same frame the
/// live loop shows at that tick and playback speed is independent of engine fps.
/// </summary>
public sealed class MediaFramesEffect : IClockOnlyEffect
{
    public string Name => "media";
    private readonly byte[] _frames;
    private readonly int _frameWidth;
    private readonly int _frameHeight;
    private readonly int _frameCount;
    private readonly double _frameDurationMs;
    private readonly PostProcessState _postProcess;
    private readonly double _anchorMs;

    public MediaFramesEffect(string framesBinPath, int width, int height, int fps, PostProcessState? postProcess = null, double? anchorMs = null)
        : this(File.Exists(framesBinPath) ? File.ReadAllBytes(framesBinPath) : Array.Empty<byte>(), width, height, fps, postProcess, anchorMs)
    {
    }

    /// <summary>
    /// Plays frames already loaded by the caller (not copied). The loop starts at frame zero at
    /// <paramref name="anchorMs"/> (Unix ms, the engine clock), by default the moment of construction.
    /// </summary>
    public MediaFramesEffect(byte[] frames, int width, int height, int fps, PostProcessState? postProcess = null, double? anchorMs = null)
    {
        _anchorMs = anchorMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _frameWidth = Math.Max(1, width);
        _frameHeight = Math.Max(1, height);
        _frames = frames;
        var perFrame = _frameWidth * _frameHeight * 3;
        _frameCount = perFrame > 0 ? _frames.Length / perFrame : 0;
        _frameDurationMs = fps > 0 ? 1000.0 / fps : 0;
        _postProcess = postProcess ?? new PostProcessState();
    }

    public void RenderFrame(CanvasBuffer canvas, double tickMs)
    {
        if (_frameCount == 0)
        { canvas.Fill(30, 30, 40); return; }

        var offset = FrameIndexAt(tickMs) * _frameWidth * _frameHeight * 3;
        var perFrame = _frameWidth * _frameHeight * 3;
        if (_frameWidth == canvas.Width && _frameHeight == canvas.Height)
        {
            canvas.WriteFromRgb(new ReadOnlySpan<byte>(_frames, offset, perFrame));
            canvas.ApplyFlip(_postProcess.FlipX, _postProcess.FlipY);
            canvas.ApplyPostProcess(_postProcess);
            return;
        }

        for (int y = 0; y < canvas.Height; y++)
        {
            var sy = y * _frameHeight / canvas.Height;
            sy = Math.Clamp(sy, 0, _frameHeight - 1);
            for (int x = 0; x < canvas.Width; x++)
            {
                var sx = x * _frameWidth / canvas.Width;
                sx = Math.Clamp(sx, 0, _frameWidth - 1);
                var srcOff = offset + (sy * _frameWidth + sx) * 3;
                canvas.SetPixel(x, y, _frames[srcOff], _frames[srcOff + 1], _frames[srcOff + 2]);
            }
        }
        canvas.ApplyFlip(_postProcess.FlipX, _postProcess.FlipY);
        canvas.ApplyPostProcess(_postProcess);
    }

    /// <summary>True when the item loops through more than one frame at a positive rate.</summary>
    public bool IsAnimated => _frameCount > 1 && _frameDurationMs > 0;

    /// <summary>Loop position at <paramref name="tickMs"/>; a tick before the anchor shows the first frame.</summary>
    public int FrameIndexAt(double tickMs)
    {
        if (_frameCount <= 1 || _frameDurationMs <= 0 || tickMs <= _anchorMs)
        {
            return 0;
        }
        return (int)((long)Math.Floor((tickMs - _anchorMs) / _frameDurationMs) % _frameCount);
    }

    /// <summary>Hash of the live post-process settings, which the engine folds into the look-ahead signature because the state is mutated in place.</summary>
    public int ParamsSignature => HashCode.Combine(
        _postProcess.Hue, _postProcess.Colorize, _postProcess.Saturation, _postProcess.Contrast, _postProcess.FlipX, _postProcess.FlipY);

    public void Dispose() { }
}
