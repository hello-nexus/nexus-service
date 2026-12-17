using Nexus.Service.Lighting.CustomEffects;

namespace Nexus.Service.Mcp.Tools;

/// <summary>What create_lighting_effect returns when called without a source. Tests compile every example through the real validator.</summary>
internal static class LightingEffectGuide
{
    internal const string Beacon =
        "uniform float u_firstHue; // hint_range(0.0, 1.0, 0.01) = 0.0\n" +
        "uniform float u_firstSat; // hint_range(0.0, 1.0, 0.01) = 1.0\n" +
        "uniform float u_firstVal; // hint_range(0.0, 1.0, 0.01) = 1.0\n" +
        "uniform float u_secondHue; // hint_range(0.0, 1.0, 0.01) = 0.62\n" +
        "uniform float u_secondSat; // hint_range(0.0, 1.0, 0.01) = 1.0\n" +
        "uniform float u_secondVal; // hint_range(0.0, 1.0, 0.01) = 1.0\n" +
        "void main() {\n" +
        "  vec2 p = uvCentered();\n" +
        "  float t = mod(u_time, 3600.0) * u_speed;\n" +
        "  float a = atan(p.y, p.x) + t * 4.0;\n" +
        "  float lobe = pow(abs(cos(a)), 4.0);\n" +
        "  vec3 col = mix(hsv2rgb(vec3(u_secondHue, u_secondSat, u_secondVal)), hsv2rgb(vec3(u_firstHue, u_firstSat, u_firstVal)), step(0.0, cos(a)));\n" +
        "  fragColor = vec4(finalize(col * lobe, 0.0), 1.0);\n" +
        "}\n";

    internal const string Sweep =
        "uniform float u_bandHue; // hint_range(0.0, 1.0, 0.01) = 0.0\n" +
        "uniform float u_bandSat; // hint_range(0.0, 1.0, 0.01) = 1.0\n" +
        "uniform float u_bandVal; // hint_range(0.0, 1.0, 0.01) = 1.0\n" +
        "uniform float u_width; // hint_range(0.05, 1.0, 0.01) = 0.3\n" +
        "void main() {\n" +
        "  vec2 p = uvCentered();\n" +
        "  float t = mod(u_time, 3600.0) * u_speed;\n" +
        "  float d = abs(fract(p.x * 0.25 + 0.5 - t * 0.25) - 0.5) * 2.0;\n" +
        "  float band = smoothstep(u_width, 0.0, d);\n" +
        "  fragColor = vec4(finalize(hsv2rgb(vec3(u_bandHue, u_bandSat, u_bandVal)) * band, 0.0), 1.0);\n" +
        "}\n";

    internal const string Rings =
        "uniform float u_ringHue; // hint_range(0.0, 1.0, 0.01) = 0.5\n" +
        "uniform float u_ringSat; // hint_range(0.0, 1.0, 0.01) = 1.0\n" +
        "uniform float u_ringVal; // hint_range(0.0, 1.0, 0.01) = 1.0\n" +
        "void main() {\n" +
        "  vec2 p = uvCentered();\n" +
        "  float t = mod(u_time, 3600.0) * u_speed;\n" +
        "  float v = 0.0;\n" +
        "  for (int i = 0; i < 4; i++) {\n" +
        "    float r = fract(t * 0.2 + float(i) * 0.25);\n" +
        "    v += smoothstep(0.08, 0.0, abs(length(p) - r * 1.6)) * (1.0 - r);\n" +
        "  }\n" +
        "  fragColor = vec4(finalize(hsv2rgb(vec3(u_ringHue, u_ringSat, u_ringVal)) * v, 0.0), 1.0);\n" +
        "}\n";

    internal static readonly string Text =
        "create_lighting_effect: write a GLSL fragment shader; it becomes a custom effect the user can pick on the Lighting page.\n" +
        "Use it only when no listed effect fits. Call again with name + source (+ apply:true to run it now). A refused shader returns the error; fix it and resend the same name (it replaces your earlier one).\n\n" +
        "WHAT YOU WRITE: only what follows the header below. Never write #version, or redeclare anything in the header.\n" +
        "Header, already provided: out vec4 fragColor; uniform vec2 u_resolution; uniform float u_time (seconds); " +
        "u_speed (-2..2, default 1, negative runs in reverse; the user's speed slider); u_hue, u_colorize, u_saturation, u_contrast (the user's color controls); " +
        "const float PI; vec2 uvCentered() (x in -aspect..aspect, y -1 top..1 bottom, 0,0 at center); vec3 hsv2rgb(vec3(h, s, v)) with each 0..1; " +
        "vec3 finalize(vec3 col, float hue) applies the user's Saturation and Contrast sliders (pass 0.0 for hue; your own color pickers set the colors, and with one there is no separate Saturation slider).\n" +
        "Write void main() and end it with fragColor = vec4(finalize(col, 0.0), 1.0), where col is your final rgb. Without finalize the Saturation and Contrast sliders do nothing. Black is off.\n\n" +
        "MOTION: t = mod(u_time, 3600.0) * u_speed, then animate with t. If the effect ignores u_speed the speed slider does nothing.\n" +
        "SPACE: the shader draws one 2D image; each LED shows the pixel at its own place on it. Write it as a picture, not per LED. No per-LED index exists.\n" +
        "COLOR: every color comes from a color picker the user sees: a color wheel with saturation and brightness. Declare one as three float uniforms with the same name ending in Hue, Sat and Val, each on its own line with hint_range(0.0, 1.0, 0.01), " +
        "as u_bandHue, u_bandSat and u_bandVal in example 2, and use hsv2rgb(vec3(u_bandHue, u_bandSat, u_bandVal)). Name it after what it colors (u_band shows as Band), " +
        $"at most {CodeEffectRecipe.MaxColors} per effect. Hue runs 0..1 around the wheel: red 0, yellow 0.17, green 0.33, cyan 0.5, blue 0.62, magenta 0.83. " +
        "Set the three defaults to the color the user asked for. No hard-coded color constants (white highlights and black backdrop are fine). " +
        "A request for a color, a color picker or a color wheel always means this picker; declare a hue on its own, which shows a plain slider, only when the user asks for a hue slider.\n" +
        "TURNING A HUE SLIDER INTO A COLOR PICKER: keep the slider's name and add the other two (u_aHue stays, add u_aSat and u_aVal), then use all three in the code. The hue the user already picked is kept.\n" +
        "SLIDERS: any other control is a float uniform on its own line with a range comment: uniform float u_width; // hint_range(0.05, 1.0, 0.01) = 0.3 (min, max, step, default; name starts with u_). " +
        $"Every other uniform with a hint_range becomes a slider on the effect; keep sliders and color pickers together to at most {CodeEffectRecipe.MaxParams} in all (a color picker counts as one; the limit is hard, more is refused), names u_ then a letter then letters, digits or underscores, min below max. Only a single float uniform (not an array or vector) can have a hint_range, each declared alone on its line.\n" +
        "Make every other rate and strength a slider the user can tune, such as strobe rate, intensity and width, instead of a fixed number in the code. u_speed already is the speed slider, so do not add another for overall speed.\n" +
        "SAFETY: no full-field flashing faster than 3 times a second; prefer flashing a part of the picture, and put any strobe rate behind a slider whose default is slow and safe and whose maximum is also at most 3 per second.\n" +
        "EDITING: call create_lighting_effect with only the name of an effect you made to get its current source, sliders and color pickers back, then send the full changed source with that same name.\n\n" +
        "LIMITS (the same checks the Lighting Studio save runs; a violation is refused with its message):\n" +
        $"- ASCII only; header plus source at most {CustomEffectStore.MaxFragBytes} characters; name at most {CustomEffectStore.MaxNameLength} characters; you can keep at most {CreateLightingEffectTool.MaxEffects} effects.\n" +
        "- No # directives (#define, #if, #extension). No while or do. No inout or out parameters. No function prototypes: define a function before you call it.\n" +
        $"- for loops only as for (int i = 0; i < 5; i++) {{ ... }} : integer literal bounds from -{CustomEffectStore.MaxLoopIterations} to {CustomEffectStore.MaxLoopIterations}, braces required, loop variable never assigned in the body, " +
        $"at most {CustomEffectStore.MaxLoopIterations} iterations in total including nested loops, and a loop body may not call a function that itself contains a loop.\n" +
        "- Functions return void, float, vec2, vec3, vec4, mat2, int or bool with plain parameters. No declarations inside a function body.\n" +
        "- No textures or samplers, no double types, no bit functions (OpenGL ES 3.00 only). Keep it cheap: it runs for every pixel on every frame.\n\n" +
        "EXAMPLE 1, spinning red and blue police beacon (two colors, rotates):\n" + Beacon + "\n" +
        "EXAMPLE 2, one-color sweeping band with a width slider:\n" + Sweep + "\n" +
        "EXAMPLE 3, expanding rings with a bounded loop:\n" + Rings;
}
