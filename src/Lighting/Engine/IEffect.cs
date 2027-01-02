using System;

namespace Nexus.Service.Lighting.Engine;

public interface IEffect : IDisposable
{
    string Name { get; }
    void RenderFrame(CanvasBuffer canvas, double tickMs);
}

/// <summary>An effect that paints a stand-in until its source delivers; the engine does not count that frame as its settled look.</summary>
public interface IContentPendingEffect
{
    bool ContentPending { get; }
}
