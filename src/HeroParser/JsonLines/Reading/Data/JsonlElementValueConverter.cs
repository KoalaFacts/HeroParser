using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;

namespace HeroParser.JsonLines.Reading.Data;

/// <summary>
/// Navigates JSON paths and coerces <see cref="JsonElement"/> values into typed CLR column values for <see cref="JsonlDataReader"/>.
/// </summary>
internal readonly struct JsonlElementValueConverter
{
    internal bool IsSupportedColumnType(Type type)
    {
        Type underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying == typeof(string)
            || underlying == typeof(object)
            || underlying == typeof(bool)
            || underlying == typeof(byte)
            || underlying == typeof(sbyte)
            || underlying == typeof(short)
            || underlying == typeof(ushort)
            || underlying == typeof(int)
            || underlying == typeof(uint)
            || underlying == typeof(long)
            || underlying == typeof(ulong)
            || underlying == typeof(float)
            || underlying == typeof(double)
            || underlying == typeof(decimal)
            || underlying == typeof(char)
            || underlying == typeof(DateTime)
            || underlying == typeof(DateTimeOffset)
            || underlying == typeof(DateOnly)
            || underlying == typeof(TimeOnly)
            || underlying == typeof(TimeSpan)
            || underlying == typeof(Guid)
            || underlying == typeof(byte[]);
    }

    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields)]
    internal Type ResolveFieldType(Type type)
    {
        Type underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying == typeof(string)) return typeof(string);
        if (underlying == typeof(object)) return typeof(object);
        if (underlying == typeof(bool)) return typeof(bool);
        if (underlying == typeof(byte)) return typeof(byte);
        if (underlying == typeof(sbyte)) return typeof(sbyte);
        if (underlying == typeof(short)) return typeof(short);
        if (underlying == typeof(ushort)) return typeof(ushort);
        if (underlying == typeof(int)) return typeof(int);
        if (underlying == typeof(uint)) return typeof(uint);
        if (underlying == typeof(long)) return typeof(long);
        if (underlying == typeof(ulong)) return typeof(ulong);
        if (underlying == typeof(float)) return typeof(float);
        if (underlying == typeof(double)) return typeof(double);
        if (underlying == typeof(decimal)) return typeof(decimal);
        if (underlying == typeof(char)) return typeof(char);
        if (underlying == typeof(DateTime)) return typeof(DateTime);
        if (underlying == typeof(DateTimeOffset)) return typeof(DateTimeOffset);
        if (underlying == typeof(DateOnly)) return typeof(DateOnly);
        if (underlying == typeof(TimeOnly)) return typeof(TimeOnly);
        if (underlying == typeof(TimeSpan)) return typeof(TimeSpan);
        if (underlying == typeof(Guid)) return typeof(Guid);
        if (underlying == typeof(byte[])) return typeof(byte[]);
        return typeof(object);
    }

    internal bool TryNavigate(JsonElement root, string path, out JsonElement value)
    {
        value = root;
        ReadOnlySpan<char> remaining = path.AsSpan();

        while (!remaining.IsEmpty)
        {
            if (remaining[0] == '[')
            {
                int close = remaining.IndexOf(']');
                if (close < 0) { value = default; return false; }
                if (value.ValueKind != JsonValueKind.Array) { value = default; return false; }
                if (!int.TryParse(remaining[1..close], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                {
                    value = default;
                    return false;
                }
                int len = value.GetArrayLength();
                if (idx < 0 || idx >= len) { value = default; return false; }
                value = value[idx];
                remaining = remaining[(close + 1)..];
                if (!remaining.IsEmpty && remaining[0] == '.') remaining = remaining[1..];
                continue;
            }

            int nextSep = -1;
            for (int i = 0; i < remaining.Length; i++)
            {
                if (remaining[i] is '.' or '[') { nextSep = i; break; }
            }
            ReadOnlySpan<char> segment = nextSep < 0 ? remaining : remaining[..nextSep];
            if (value.ValueKind != JsonValueKind.Object) { value = default; return false; }
            if (!value.TryGetProperty(segment, out JsonElement next)) { value = default; return false; }
            value = next;
            if (nextSep < 0) return true;
            remaining = remaining[nextSep] == '.' ? remaining[(nextSep + 1)..] : remaining[nextSep..];
        }
        return true;
    }

    internal object ConvertValue(JsonElement value, Type targetType)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return DBNull.Value;

        Type underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (underlying == typeof(string))
            return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

        if (underlying == typeof(object))
        {
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => ConvertObjectNumber(value),
                _ => value.GetRawText()
            };
        }

        try
        {
            if (underlying == typeof(bool))
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : DBNull.Value;
            if (underlying == typeof(byte)) return value.GetByte();
            if (underlying == typeof(sbyte)) return value.GetSByte();
            if (underlying == typeof(short)) return value.GetInt16();
            if (underlying == typeof(ushort)) return value.GetUInt16();
            if (underlying == typeof(int)) return value.GetInt32();
            if (underlying == typeof(uint)) return value.GetUInt32();
            if (underlying == typeof(long)) return value.GetInt64();
            if (underlying == typeof(ulong)) return value.GetUInt64();
            if (underlying == typeof(float)) return value.GetSingle();
            if (underlying == typeof(double)) return value.GetDouble();
            if (underlying == typeof(decimal)) return value.GetDecimal();
            if (underlying == typeof(char))
                return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 1 } s ? s[0] : DBNull.Value;
            if (underlying == typeof(DateTime)) return value.GetDateTime();
            if (underlying == typeof(DateTimeOffset)) return value.GetDateTimeOffset();
            if (underlying == typeof(DateOnly))
                return value.ValueKind == JsonValueKind.String && DateOnly.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly dOnly) ? dOnly : DBNull.Value;
            if (underlying == typeof(TimeOnly))
                return value.ValueKind == JsonValueKind.String && TimeOnly.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly tOnly) ? tOnly : DBNull.Value;
            if (underlying == typeof(TimeSpan))
                return value.ValueKind == JsonValueKind.String && TimeSpan.TryParse(value.GetString(), CultureInfo.InvariantCulture, out TimeSpan ts) ? ts : DBNull.Value;
            if (underlying == typeof(Guid)) return value.GetGuid();
            if (underlying == typeof(byte[]))
                return value.ValueKind == JsonValueKind.String ? value.GetBytesFromBase64() : DBNull.Value;
        }
        catch (InvalidOperationException)
        {
            return DBNull.Value;
        }
        catch (FormatException)
        {
            return DBNull.Value;
        }
        catch (OverflowException)
        {
            return DBNull.Value;
        }

        return DBNull.Value;
    }

    internal object ConvertObjectNumber(JsonElement value)
    {
        if (value.TryGetInt64(out long l))
            return l;

        string rawText = value.GetRawText();
        return TryGetExactDecimal(value, rawText, out decimal dec) ? dec : rawText;
    }

    internal bool TryGetExactDecimal(JsonElement value, string rawText, out decimal result)
    {
        if (!value.TryGetDecimal(out result))
            return false;

        ReadOnlySpan<char> text = rawText.AsSpan();
        int i = 0;
        bool rawNeg = false;
        if (i < text.Length && text[i] is '-' or '+')
        {
            rawNeg = text[i] == '-';
            i++;
        }

        UInt128 rawMantissa = 0;
        int sigDigits = 0;
        int fracDigits = 0;
        int trailingZeros = 0;
        bool seenDot = false;
        bool seenNonZero = false;

        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '.')
            {
                if (seenDot)
                    return false;
                seenDot = true;
                continue;
            }

            if (c is 'E' or 'e')
                break;

            if ((uint)(c - '0') > 9)
                return false;

            if (seenDot)
                fracDigits++;

            if (c == '0')
            {
                if (seenNonZero)
                    trailingZeros++;
            }
            else
            {
                sigDigits += trailingZeros + 1;
                if (sigDigits > 29)
                    return false;

                while (trailingZeros > 0)
                {
                    rawMantissa *= 10;
                    trailingZeros--;
                }

                rawMantissa = (rawMantissa * 10) + (uint)(c - '0');
                seenNonZero = true;
            }
        }

        if (rawMantissa == 0)
            return result == 0m;

        int exp = 0;
        if (i < text.Length && text[i] is 'E' or 'e')
        {
            i++;
            if (!int.TryParse(text[i..], NumberStyles.Integer, CultureInfo.InvariantCulture, out exp))
                return false;
        }

        long exp10 = (long)exp - fracDigits + trailingZeros;
        if (exp10 < -28)
            return false;

        Span<int> bits = stackalloc int[4];
        decimal.GetBits(result, bits);
        UInt128 mMantissa = new((uint)bits[2], ((ulong)(uint)bits[1] << 32) | (uint)bits[0]);
        if (mMantissa == 0)
            return false;

        bool mNeg = bits[3] < 0;
        long mExp10 = -((bits[3] >> 16) & 0x7F);
        while (mMantissa % 10 == 0)
        {
            mMantissa /= 10;
            mExp10++;
        }

        return rawNeg == mNeg && rawMantissa == mMantissa && exp10 == mExp10;
    }
}
