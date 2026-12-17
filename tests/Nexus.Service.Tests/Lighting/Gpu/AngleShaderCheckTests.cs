#if WINDOWS
using Nexus.Service.Lighting.Engine.Gpu;
using Xunit;

namespace Nexus.Service.Tests.Lighting.Gpu;

/// <summary>The save-time preview compiler check: bundled ANGLE on the WARP device, as on a PC that renders through WGL.</summary>
public class AngleShaderCheckTests
{
    private const string Head = "#version 330 core\nout vec4 fragColor;\nuniform float u_time;\n";

    [AngleFact]
    public void A_portable_source_passes()
    {
        Assert.Null(AngleShaderCheck.Check(Head + "void main() { fragColor = vec4(fract(u_time * 0.5)); }\n"));
    }

    [AngleFact]
    public void Implicit_int_to_float_math_that_desktop_gl_takes_is_refused_with_the_compiler_log()
    {
        var log = AngleShaderCheck.Check(Head + "void main() {\n  int n = 2;\n  float y = u_time * n;\n  fragColor = vec4(y);\n}\n");

        Assert.NotNull(log);
        Assert.Contains("0:6:", log);
    }

    [AngleFact]
    public void An_integer_literal_passes_after_the_same_widening_the_renderer_and_preview_retry_with()
    {
        Assert.Null(AngleShaderCheck.Check(Head + "void main() { float y = pow(u_time, 2) * 3; fragColor = vec4(y); }\n"));
    }

    [AngleFact]
    public void A_reserved_word_saved_before_the_save_check_compiles_after_the_rename()
    {
        Assert.Null(AngleShaderCheck.Check(Head + "void main() { vec3 patch = vec3(0.5); fragColor = vec4(mix(patch, vec3(1.0), 0.5), 1.0); }\n"));
    }

    [AngleFact]
    public void The_save_check_runs_it_on_a_desktop_gl_context()
    {
        using var gpu = new GpuContext(16, 16) { BackendOverride = GpuBackend.Wgl };
        Assert.False(gpu.IsEs);

        Assert.NotNull(ShaderEffect.ValidateFragment(gpu, Head + "void main() { int n = 2; float y = u_time * n; fragColor = vec4(y); }\n"));
        Assert.Null(ShaderEffect.ValidateFragment(gpu, Head + "void main() { fragColor = vec4(u_time); }\n"));
    }

    [AngleFact]
    public void The_save_check_stays_off_a_pc_whose_renderer_is_angle()
    {
        using var gpu = new GpuContext(16, 16) { BackendOverride = GpuBackend.Angle };

        Assert.Null(ShaderEffect.ValidateFragment(gpu, Head + "void main() { int n = 2; float y = u_time * n; fragColor = vec4(y); }\n"));
    }
}

/// <summary>A Fact that reports Skipped where the build carries no ANGLE (Windows arm64).</summary>
public sealed class AngleFactAttribute : FactAttribute
{
    public AngleFactAttribute()
    {
        if (!GpuBackend.AngleAvailable()) Skip = "no bundled ANGLE in this build";
    }
}
#endif
