using System;
using System.Collections.Generic;

namespace Nexus.Service.Lighting.Mappings;

/// <summary>
/// The first-party ARGB accessories, authored here rather than carried in the
/// generated catalog: that file is derived from third-party plugin data, and
/// nothing in it describes our own products. Counts come from Nexus 2's
/// LEDCountMapForControlBox (the Smart Hub LED Layout tab), the only source
/// validated against these products on hardware.
///
/// The Smart Hub's ports and a motherboard ARGB header are the same problem -
/// the wire cannot say what is plugged into it - so both pickers read this one
/// list and a chain built on either surface means the same thing.
/// </summary>
public static class HyteChainArtifacts
{
    /// <summary>A fixed-count accessory: the product decides its LED count, the user only picks it.</summary>
    public sealed class Product
    {
        public Product(string key, string name, int ledCount, int fanCount, string type, int[]? squareRingStarts = null)
        {
            Key = key;
            Name = name;
            LedCount = ledCount;
            FanCount = fanCount;
            Type = type;
            SquareRingStarts = squareRingStarts ?? Array.Empty<int>();
        }

        /// <summary>Virtual product key, in the same <c>product:</c> space as the catalogued rows.</summary>
        public string Key { get; }
        /// <summary>Product name. A proper noun - never localized.</summary>
        public string Name { get; }
        public int LedCount { get; }
        /// <summary>Fans the accessory is; 0 lays it out as a plain strip.</summary>
        public int FanCount { get; }
        /// <summary>Picker category, matching the catalog's vocabulary.</summary>
        public string Type { get; }
        /// <summary>Concentric square rings the LEDs form, outermost first; 0 when the product is a fan or strip.</summary>
        public int SquareRings => SquareRingStarts.Count;
        /// <summary>Per square ring, outermost first, the cell its first wired LED sits in, counted from the bottom-left cell in wiring order.</summary>
        public IReadOnlyList<int> SquareRingStarts { get; }
    }

    public const string Brand = "HYTE";

    public static readonly IReadOnlyList<Product> All = new[]
    {
        new Product("product:hyte-fr12", "FR12", 33, 1, "Fan"),
        // 68 across 3 fans does not divide; the rings split it 23/23/22.
        new Product("product:hyte-fr12-trio", "FR12 Trio", 68, 3, "Fan"),
        new Product("product:hyte-ln80", "LN80", 45, 0, "AIO"),
        // Ring starts measured on hardware; they differ from the board drawing's numbering.
        new Product("product:hyte-r80-se", "R80 SE", 32, 0, "AIO", squareRingStarts: new[] { 2, 0 }),
        new Product("product:hyte-y50-solo", "Y50 Solo Fan", 8, 1, "Fan"),
        new Product("product:hyte-y50-trio", "Y50 Trio Fan", 24, 3, "Fan"),
    };

    /// <summary>Ring radius in UV space, matching <see cref="GenericChainArtifacts"/>'s single fan.</summary>
    private const float RingRadius = 0.42f;

    /// <summary>Half the side of the outermost square ring in UV space.</summary>
    private const float SquareHalfSide = 0.45f;

    /// <summary>
    /// Each inner square ring's size relative to the ring around it, the
    /// R80 SE's inner-to-outer LED pitch estimated from its board drawing.
    /// </summary>
    private const float SquareRingStep = 0.7f;

    public static Product? Find(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return null;
        foreach (var p in All)
        {
            if (string.Equals(p.Key, key, StringComparison.Ordinal))
                return p;
        }
        return null;
    }

    /// <summary>The artifact for a first-party key, or null when the key is not one of ours.</summary>
    public static MappingArtifact? Build(string key)
    {
        var product = Find(key);
        if (product is null)
            return null;

        var isFan = product.FanCount > 0;
        var isRings = product.SquareRings > 0;
        var leds = new List<MappingLed>(product.LedCount);
        if (isRings)
        {
            AddSquareRings(leds, product.LedCount, product.SquareRingStarts);
        }
        else if (isFan)
        {
            // Fans side by side along u, each its own ring. LEDs split as
            // evenly as the count allows, remainder to the earlier fans.
            var baseCount = product.LedCount / product.FanCount;
            var remainder = product.LedCount % product.FanCount;
            var i = 0;
            for (int f = 0; f < product.FanCount; f++)
            {
                var n = baseCount + (f < remainder ? 1 : 0);
                var centerU = (f + 0.5f) / product.FanCount;
                for (int k = 0; k < n; k++)
                {
                    // From 12 o'clock, clockwise. The products do not document
                    // where index 0 sits; a wrong guess is correctable in the
                    // LED map editor, and the count is what has to be right.
                    var angle = -MathF.PI / 2 + 2 * MathF.PI * k / n;
                    var u = centerU + (RingRadius / product.FanCount) * MathF.Cos(angle);
                    var v = 0.5f + RingRadius * MathF.Sin(angle);
                    leds.Add(new MappingLed { I = i, U = Round(u), V = Round(v) });
                    i++;
                }
            }
        }
        else
        {
            for (int i = 0; i < product.LedCount; i++)
            {
                leds.Add(new MappingLed
                {
                    I = i,
                    U = Round((i + 0.5f) / product.LedCount),
                    V = 0.5f,
                });
            }
        }

        return new MappingArtifact
        {
            SchemaVersion = MappingSchema.Version,
            Name = product.Name,
            Description = isRings
                ? $"{Brand} {product.Name}: {product.LedCount} LEDs in {product.SquareRings} square rings."
                : isFan
                    ? $"{Brand} {product.Name}: {product.LedCount} LEDs across {product.FanCount} fan(s)."
                    : $"{Brand} {product.Name}: {product.LedCount} LEDs.",
            Device = new MappingDeviceInfo
            {
                Key = product.Key,
                Match = new MappingDeviceMatch
                {
                    NameHint = $"{Brand} {product.Name}",
                    VendorHint = Brand,
                    ZoneSignature = new List<MappingZoneSignature>
                    {
                        // A single-fan ring is a plane; a strip and a
                        // side-by-side trio are declared linear so the
                        // registry's collapse check does not reject them.
                        new() { Type = isRings || (isFan && product.FanCount == 1) ? 2 : 1, DefaultLeds = product.LedCount },
                    },
                },
            },
            Zones =
            {
                new MappingZone
                {
                    ZoneIndex = 0,
                    LedCount = product.LedCount,
                    AspectRatio = isRings ? 1f : isFan ? product.FanCount : Math.Max(1f, product.LedCount),
                    Leds = leds,
                },
            },
        };
    }

    /// <summary>
    /// Concentric square rings on one center, outermost first, the LEDs split
    /// evenly between rings and between each ring's four sides. A ring's cells
    /// run from the bottom-left one of its bottom side right, up the right
    /// side, left across the top and down the left side; its wire starts at
    /// the cell <paramref name="starts"/> names and follows that order. LEDs
    /// sit at the centers of equal cells along each side, so the rounded
    /// corners carry none. The count must divide by four per ring.
    /// </summary>
    private static void AddSquareRings(List<MappingLed> leds, int ledCount, IReadOnlyList<int> starts)
    {
        var rings = starts.Count;
        var perRing = ledCount / rings;
        var perSide = perRing / 4;
        var half = SquareHalfSide;
        var i = 0;
        for (int r = 0; r < rings; r++)
        {
            for (int w = 0; w < perRing; w++)
            {
                var cell = (w + starts[r]) % perRing;
                // Distance along the side from its starting corner.
                var along = -half + 2 * half * (cell % perSide + 0.5f) / perSide;
                var (u, v) = (cell / perSide) switch
                {
                    0 => (along, half),   // bottom, left to right
                    1 => (half, -along),  // right, bottom to top
                    2 => (-along, -half), // top, right to left
                    _ => (-half, along),  // left, top to bottom
                };
                leds.Add(new MappingLed { I = i, U = Round(0.5f + u), V = Round(0.5f + v) });
                i++;
            }
            half *= SquareRingStep;
        }
    }

    // 5 decimals matches the packed catalog, so an authored artifact hashes
    // the same way a catalogued one does.
    // Scale then round: the digits overload rounds exactly and flips near-ties, changing registered hashes.
    private static float Round(float value) => MathF.Round(value * 100000f) / 100000f;
}
