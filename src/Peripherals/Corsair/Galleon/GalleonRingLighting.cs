using System;
using System.Threading;
using Nexus.Service.Peripherals.Hyte.Np50;

namespace Nexus.Service.Peripherals.Corsair.Galleon;

/// <summary>
/// Galleon 100 SD dial ring state shared by the two writers of the same ring
/// LEDs: the Stream Deck worker (0x24 ring pixels) and the dial LampArray
/// frame writer. The deck worker publishes the connected Galleon deck's mode,
/// sleep and per-ring level meter holds; the frame writer publishes the engine
/// color of each ring and the LampArray open/close epoch.
/// </summary>
public sealed class GalleonRingLighting
{
    public const string Lighting = "lighting";
    public const string Adjusting = "adjusting";
    public const string Off = "off";

    private readonly object _gate = new();
    private RgbColor[] _colors = Array.Empty<RgbColor>();
    private bool _hasColors;
    private string? _mode;
    private bool[] _held = Array.Empty<bool>();
    private volatile bool _deckAsleep;
    private int _resendRequested;
    private int _epoch;

    /// <summary>The persisted value as a mode; anything unknown (or missing) reads as <see cref="Lighting"/>.</summary>
    public static string Normalize(string? value) => value is Adjusting or Off ? value : Lighting;

    /// <summary>A PATCH value, or null when it is not one of the modes.</summary>
    public static string? Parse(string? value) => value is Lighting or Adjusting or Off ? value : null;

    /// <summary>Mode of the Galleon deck the Nexus Stream Deck driver has open; null when none is open.</summary>
    public string? DeckMode
    {
        get { lock (_gate) return _mode; }
        set { lock (_gate) _mode = value; }
    }

    /// <summary>The dial LampArray is wanted while the driver runs the deck: the engine color in Lighting, held black in Adjusting and Off so the firmware default cannot show.</summary>
    public bool WantsLampArray => DeckMode is Lighting or Adjusting or Off;

    /// <summary>The Galleon deck is asleep: the LampArray writer holds the lamps black in every mode.</summary>
    public bool DeckAsleep
    {
        get => _deckAsleep;
        set => _deckAsleep = value;
    }

    /// <summary>
    /// Serialises a meter hold against a LampArray write: the writer applies the holds and writes under it, and
    /// <see cref="SetRingHeld"/> takes it, so a frame read before a hold began lands before the 0x24 meter.
    /// </summary>
    public object WriteGate { get; } = new();

    /// <summary>A level meter is on this ring through 0x24; the LampArray writer keeps that ring's lamps at their last written value meanwhile.</summary>
    public void SetRingHeld(int ring, int rings, bool held)
    {
        lock (WriteGate)
        {
            if (_held.Length != rings) _held = new bool[Math.Max(rings, 0)];
            if (ring >= 0 && ring < _held.Length) _held[ring] = held;
        }
    }

    public void ClearHolds()
    {
        lock (WriteGate) Array.Clear(_held);
    }

    public bool AnyRingHeld
    {
        get { lock (WriteGate) return Array.IndexOf(_held, true) >= 0; }
    }

    /// <summary>Whether a lamp belongs to a held ring (same split as <see cref="TryGetRingColor"/>; a lamp that maps to no ring is held while any ring is). Caller holds <see cref="WriteGate"/>.</summary>
    public bool IsLampHeldLocked(int lamp, int lamps)
    {
        var rings = _held.Length;
        if (rings == 0) return false;
        if (lamps >= rings && lamps % rings == 0) return _held[lamp / (lamps / rings)];
        return Array.IndexOf(_held, true) >= 0;
    }

    /// <summary>Bumped on every LampArray open, close and release to hardware; part of the 0x24 ring cache key so those transitions re-send the ring.</summary>
    public int Epoch => Volatile.Read(ref _epoch);

    public void BumpEpoch() => Interlocked.Increment(ref _epoch);

    /// <summary>Asks the LampArray writer to re-send its frame even though it is unchanged (after every 0x24 repaint of a ring's idle content).</summary>
    public void RequestResend() => Volatile.Write(ref _resendRequested, 1);

    public bool TakeResendRequest() => Interlocked.Exchange(ref _resendRequested, 0) == 1;

    /// <summary>The engine colors of the dial lamps in lamp order, from the last composed frame.</summary>
    public void PublishColors(ReadOnlySpan<RgbColor> lamps)
    {
        lock (_gate)
        {
            if (_colors.Length != lamps.Length) _colors = new RgbColor[lamps.Length];
            lamps.CopyTo(_colors);
            _hasColors = lamps.Length > 0;
        }
    }

    public void ClearColors()
    {
        lock (_gate) _hasColors = false;
    }

    /// <summary>The engine color of one ring: the first lamp of its equal share of the lamps in lamp order; a single lamp serves every ring.</summary>
    public bool TryGetRingColor(int ring, int rings, out RgbColor color)
    {
        lock (_gate)
        {
            color = default;
            var n = _colors.Length;
            if (!_hasColors || rings < 1 || ring < 0 || ring >= rings) return false;
            if (n == 1) { color = _colors[0]; return true; }
            if (n < rings || n % rings != 0) return false;
            color = _colors[ring * (n / rings)];
            return true;
        }
    }
}
