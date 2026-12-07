using System.Data;
using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace HeroParser.JsonLines.Writing;

/// <summary>
/// Writes individual CLR cell values to a <see cref="Utf8JsonWriter"/> for JSONL <see cref="IDataReader"/> export.
/// </summary>
internal readonly struct JsonlDataReaderValueWriter
{
    internal void WriteChar(Utf8JsonWriter writer, char value)
    {
        Span<char> chars = [value];
        writer.WriteStringValue(chars);
    }

    internal void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null or DBNull:
                writer.WriteNullValue();
                break;

            case string s:
                writer.WriteStringValue(s);
                break;

            case bool b:
                writer.WriteBooleanValue(b);
                break;

            case byte by:
                writer.WriteNumberValue(by);
                break;

            case sbyte sb:
                writer.WriteNumberValue(sb);
                break;

            case short sh:
                writer.WriteNumberValue(sh);
                break;

            case ushort ush:
                writer.WriteNumberValue(ush);
                break;

            case int i:
                writer.WriteNumberValue(i);
                break;

            case uint ui:
                writer.WriteNumberValue(ui);
                break;

            case long l:
                writer.WriteNumberValue(l);
                break;

            case ulong ul:
                writer.WriteNumberValue(ul);
                break;

            case float f:
                if (float.IsFinite(f))
                    writer.WriteNumberValue(f);
                else
                    writer.WriteNullValue();
                break;

            case double d:
                if (double.IsFinite(d))
                    writer.WriteNumberValue(d);
                else
                    writer.WriteNullValue();
                break;

            case decimal dec:
                writer.WriteNumberValue(dec);
                break;

            case DateTime dt:
                writer.WriteStringValue(dt);
                break;

            case DateTimeOffset dto:
                writer.WriteStringValue(dto);
                break;

            case DateOnly dOnly:
                WriteSpanFormattableString(writer, dOnly, "yyyy-MM-dd");
                break;

            case TimeOnly tOnly:
                WriteSpanFormattableString(writer, tOnly, "HH:mm:ss.FFFFFFF");
                break;

            case Guid guid:
                writer.WriteStringValue(guid);
                break;

            case TimeSpan ts:
                WriteSpanFormattableString(writer, ts, "c");
                break;

            case char ch:
                WriteChar(writer, ch);
                break;

            case Half half:
                if (Half.IsFinite(half))
                    writer.WriteNumberValue((double)half);
                else
                    writer.WriteNullValue();
                break;

            case Int128 i128:
                WriteSpanFormattableRaw(writer, i128);
                break;

            case UInt128 u128:
                WriteSpanFormattableRaw(writer, u128);
                break;

            case BigInteger bi:
                WriteSpanFormattableRaw(writer, bi);
                break;

            case Uri uri:
                writer.WriteStringValue(uri.OriginalString);
                break;

            case byte[] bytes:
                writer.WriteBase64StringValue(bytes);
                break;

            case float[] floats:
                writer.WriteStartArray();
                for (int i = 0; i < floats.Length; i++)
                {
                    if (float.IsFinite(floats[i]))
                        writer.WriteNumberValue(floats[i]);
                    else
                        writer.WriteNullValue();
                }
                writer.WriteEndArray();
                break;

            case ISpanFormattable spanFormattable:
                WriteSpanFormattableString(writer, spanFormattable, format: null);
                break;

            case IFormattable formattable:
                writer.WriteStringValue(formattable.ToString(null, CultureInfo.InvariantCulture));
                break;

            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    private static void WriteSpanFormattableString<TValue>(Utf8JsonWriter writer, TValue value, string? format)
        where TValue : ISpanFormattable
    {
        Span<char> tmp = stackalloc char[128];
        if (value.TryFormat(tmp, out int written, format, CultureInfo.InvariantCulture))
            writer.WriteStringValue(tmp[..written]);
        else
            writer.WriteStringValue(((IFormattable)value).ToString(format, CultureInfo.InvariantCulture));
    }

    private static void WriteSpanFormattableRaw<TValue>(Utf8JsonWriter writer, TValue value)
        where TValue : ISpanFormattable
    {
        Span<char> tmp = stackalloc char[128];
        if (value.TryFormat(tmp, out int written, format: null, CultureInfo.InvariantCulture))
            writer.WriteRawValue(tmp[..written], skipInputValidation: true);
        else
            writer.WriteRawValue(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture), skipInputValidation: true);
    }
}
