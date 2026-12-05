using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexus.Service.Persistence;

/// <summary>
/// Reads an integer property of a persisted file without letting one bad number fail the whole document. A fractional
/// value is rounded to the nearest integer (halves away from zero) and a value outside the type's range is clamped to
/// the nearest bound. A converter sees neither the property it fills nor the raw text around it, so it cannot keep the
/// property default or write the original number back; rounding recovers what the writer meant, and is the same result
/// a user would get by retyping the value. Registered once on <see cref="Serialization.PersistenceJsonContext"/>, so it
/// covers every integer property, nullable, list element and dictionary value reachable from a persisted root.
/// Anything that is not a JSON number still throws, as the built-in converter does.
/// </summary>
public abstract class TolerantIntegerConverter<T> : JsonConverter<T>
    where T : IBinaryInteger<T>, IMinMaxValue<T>
{
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.Number)
        {
            throw new JsonException($"Expected a number for {typeof(T).Name}, found {reader.TokenType}.");
        }
        if (reader.TryGetDecimal(out var number))
        {
            return T.CreateSaturating(decimal.Round(number, 0, MidpointRounding.AwayFromZero));
        }
        // Beyond decimal range (an exponent form such as 1e300): only the sign decides which bound.
        var first = reader.HasValueSequence ? reader.ValueSequence.FirstSpan[0] : reader.ValueSpan[0];
        return first == (byte)'-' ? T.MinValue : T.MaxValue;
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        if (T.IsNegative(value))
        {
            writer.WriteNumberValue(long.CreateTruncating(value));
        }
        else
        {
            writer.WriteNumberValue(ulong.CreateTruncating(value));
        }
    }

    // Dictionary<int, ...> keys go through the property-name overloads, which a custom converter must supply.
    public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        T.Parse(reader.GetString()!, NumberStyles.Integer, CultureInfo.InvariantCulture);

    public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.ToString(null, CultureInfo.InvariantCulture));
}

public sealed class TolerantSByteConverter : TolerantIntegerConverter<sbyte>;
public sealed class TolerantByteConverter : TolerantIntegerConverter<byte>;
public sealed class TolerantInt16Converter : TolerantIntegerConverter<short>;
public sealed class TolerantUInt16Converter : TolerantIntegerConverter<ushort>;
public sealed class TolerantInt32Converter : TolerantIntegerConverter<int>;
public sealed class TolerantUInt32Converter : TolerantIntegerConverter<uint>;
public sealed class TolerantInt64Converter : TolerantIntegerConverter<long>;
public sealed class TolerantUInt64Converter : TolerantIntegerConverter<ulong>;
