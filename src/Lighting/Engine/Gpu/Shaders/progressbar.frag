uniform float u_aHue;   // hint_range(0.0, 1.0, 0.01) = 0.55
uniform float u_aSat;   // hint_range(0.0, 1.0, 0.01) = 1.0
uniform float u_aVal;   // hint_range(0.0, 1.0, 0.01) = 1.0
uniform float u_bHue;   // hint_range(0.0, 1.0, 0.01) = 0.0
uniform float u_bSat;   // hint_range(0.0, 1.0, 0.01) = 1.0
uniform float u_bVal;   // hint_range(0.0, 1.0, 0.01) = 0.0
uniform float u_softness;  // hint_range(0.0, 0.5, 0.01) = 0.05  width of the bar's soft edge
uniform float u_hold;      // hint_range(0.0, 10.0, 0.1) = 1.0  seconds the bar stays full, at any non-zero speed
uniform float u_drain;     // hint_range(0.25, 8.0, 0.05) = 3.0  drain speed relative to the fill
uniform float u_direction; // hint_range(0.0, 1.0, 1.0) = 0.0  0 fills left to right, 1 right to left
uniform float u_drainSame; // hint_range(0.0, 1.0, 1.0) = 0.0  when on, drains the way it filled instead of back toward the start

// A loading bar: the fill color sweeps in from one side, holds full, then drains
// and repeats. The cycle runs in fill-lengths: 1 to fill, the hold, then 1 / drain to empty.
void main() {
    float x = uv01().x;
    // A negative speed mirrors the bar instead of running time backwards.
    bool flip = (u_direction > 0.5) != (u_speed < 0.0);
    x = flip ? 1.0 - x : x;
    float rate = abs(u_speed) * 0.25;
    float holdLen = u_hold * rate;
    float drain = max(u_drain, 0.01);
    float cycle = 1.0 + holdLen + 1.0 / drain;
    // The half-fill offset puts speed 0 mid-fill, so a frozen frame (Static
    // mode) shows both colors.
    float c = mod(u_time * rate + 0.5, cycle);
    // A zero-width edge would make smoothstep undefined (edge0 == edge1).
    float w = max(u_softness, 0.001);
    float f;
    if (c < 1.0) {
        // The edge overruns the far end by its own width, so the soft band
        // has fully left the frame when the hold starts.
        float e = c * (1.0 + w);
        f = 1.0 - smoothstep(e - w, e, x);
    } else if (c < 1.0 + holdLen) {
        f = 1.0;
    } else {
        float d = clamp((c - 1.0 - holdLen) * drain, 0.0, 1.0);
        if (u_drainSame < 0.5) {
            // The trailing edge retreats toward the start and ends past it.
            float g = (1.0 - d) * (1.0 + w);
            f = 1.0 - smoothstep(g - w, g, x);
        } else {
            // The start side empties first, the edge ending past the far end.
            float h = -w + d * (1.0 + 2.0 * w);
            f = smoothstep(h - w, h, x);
        }
    }
    vec3 fill = hsv2rgb(vec3(u_aHue, u_aSat, u_aVal));
    vec3 back = hsv2rgb(vec3(u_bHue, u_bSat, u_bVal));
    // tonemap, not finalize: the slots own the color, so the global tint is off.
    fragColor = vec4(gainOut(tonemap(mix(back, fill, f))), 1.0);
}

float outGain() { return 1.90; }
