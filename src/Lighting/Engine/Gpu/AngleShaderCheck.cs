#if WINDOWS
using System;
using System.Collections.Generic;
using System.Threading;
using Silk.NET.OpenGL;

namespace Nexus.Service.Lighting.Engine.Gpu;

/// <summary>
/// Compiles a fragment the way the effect preview does (ANGLE, GLSL ES 3.00) on a throwaway context on the
/// WARP software device, so the GPU and the running renderer are untouched. EGL contexts are per thread,
/// so each check runs on its own short-lived thread.
/// </summary>
internal static class AngleShaderCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly object Gate = new();
    private const int MaxCached = 64;
    // Source hash -> compile log, or null when it links. Under Gate.
    private static readonly Dictionary<string, string?> Results = new(StringComparer.Ordinal);
    private static Thread? _running;

    /// <summary>The compile or link log, or null when the source links or the check could not run (logged).</summary>
    public static string? Check(string fragSource)
    {
        var hash = Nexus.Service.Lighting.CustomEffects.CustomEffectStore.HashFrag(fragSource);
        lock (Gate)
        {
            if (Results.TryGetValue(hash, out var cached))
            {
                return cached;
            }
            // A check that outlived its timeout still holds a context; starting another would stack threads.
            if (_running is { IsAlive: true })
            {
                GpuContext.Log("[gpu] preview compiler check still busy; the save was not checked against it");
                return null;
            }
            string? error = null;
            var ran = false;
            var thread = new Thread(() => error = CheckOnThisThread(fragSource, out ran))
            {
                IsBackground = true,
                Name = "angle-shader-check",
            };
            _running = thread;
            thread.Start();
            if (!thread.Join(Timeout))
            {
                GpuContext.Log("[gpu] preview compiler check did not finish; the save was not checked against it");
                return null;
            }
            _running = null;
            if (!ran)
            {
                return null;
            }
            if (Results.Count >= MaxCached)
            {
                Results.Clear();
            }
            Results[hash] = error;
            return error;
        }
    }

    private static string? CheckOnThisThread(string fragSource, out bool ran)
    {
        ran = false;
        AngleHandles handles = default;
        try
        {
            handles = AngleContext.CreateAndMakeCurrent(AngleTarget.WarpTarget, 1, 1);
            using var gl = GL.GetApi(new AngleNativeContext());
            var error = ShaderEffect.BuildEs(gl, fragSource);
            // ANGLE always logs a real compile error; an empty log means the context failed under the compile.
            if (error is not null && string.IsNullOrWhiteSpace(error))
            {
                GpuContext.Log("[gpu] preview compiler check failed without a log; the save was not checked against it");
                return null;
            }
            ran = true;
            return error;
        }
        catch (Exception ex)
        {
            GpuContext.Log($"[gpu] preview compiler check unavailable ({ex.Message}); the save was not checked against it");
            return null;
        }
        finally
        {
            if (handles.Created)
            {
                AngleContext.Destroy(handles, terminate: false);
            }
        }
    }
}
#endif
