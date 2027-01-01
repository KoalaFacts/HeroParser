using System.Globalization;
using System.Runtime.CompilerServices;

namespace HeroParser.JsonLines.Writing.Binders;

public ref partial struct JsonlLineWriter
{
    private const int MAX_INTEGER_LENGTH = 20;
    private const int MAX_DECIMAL_LENGTH = 31;
    private const int MAX_DOUBLE_LENGTH = 32;
    private const int MAX_DATE_LENGTH = 35;
    private const int GUID_LENGTH = 38;

    /// <summary>Writes <c>null</c>.</summary>
    public void WriteNull() => WriteToken("null"u8);

    /// <summary>Writes a boolean.</summary>
    /// <param name="value">The value.</param>
    public void WriteBoolean(bool value)
    {
        if (value)
            WriteToken("true"u8);
        else
            WriteToken("false"u8);
    }

    /// <summary>Writes a signed integer.</summary>
    /// <param name="value">The value.</param>
    public void WriteInteger(long value) => WriteFormatted(value, MAX_INTEGER_LENGTH);

    /// <summary>Writes an unsigned integer.</summary>
    /// <param name="value">The value.</param>
    public void WriteInteger(ulong value) => WriteFormatted(value, MAX_INTEGER_LENGTH);

    /// <summary>Writes a decimal with its scale.</summary>
    /// <param name="value">The value.</param>
    public void WriteDecimal(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        ulong mantissa = ((ulong)(uint)bits[1] << 32) | (uint)bits[0];
        int scale = (bits[3] >> 16) & 0xFF;
        if (bits[2] != 0 || mantissa == 0 || scale == 0)
        {
            WriteFormatted(value, MAX_DECIMAL_LENGTH);
            return;
        }

        if (free.Length - written < MAX_DECIMAL_LENGTH)
            Grow(MAX_DECIMAL_LENGTH);
        Span<byte> target = free.Slice(written, MAX_DECIMAL_LENGTH);
        int position = 0;
        if (bits[3] < 0)
            target[position++] = (byte)'-';

        // Written from the end into the digits' final place: "0.05" has as many digits as the scale plus one.
        int digits = Math.Max(CountDigits(mantissa), scale + 1);
        int end = position + digits + 1;
        int point = end - scale - 1;
        for (int i = end - 1; i > point; i--)
            (mantissa, target[i]) = DivideByTen(mantissa);
        target[point] = (byte)'.';
        for (int i = point - 1; i >= position; i--)
            (mantissa, target[i]) = DivideByTen(mantissa);
        written += end;
    }

    /// <summary>Writes a double.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="false"/> for infinity and NaN, which JSON cannot hold.</returns>
    public bool TryWriteDouble(double value)
    {
        if (!double.IsFinite(value))
            return false;
        WriteFormatted(value, MAX_DOUBLE_LENGTH);
        return true;
    }

    /// <summary>Writes a float.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="false"/> for infinity and NaN, which JSON cannot hold.</returns>
    public bool TryWriteSingle(float value)
    {
        if (!float.IsFinite(value))
            return false;
        WriteFormatted(value, MAX_DOUBLE_LENGTH);
        return true;
    }

    /// <summary>Writes an array of floats or <c>null</c>.</summary>
    /// <param name="values">The values.</param>
    /// <returns><see langword="false"/> when a value is infinity or NaN.</returns>
    public bool TryWriteSingleArray(float[]? values)
    {
        if (values is null)
        {
            WriteNull();
            return true;
        }

        WriteToken("["u8);
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0)
                WriteToken(","u8);
            if (!TryWriteSingle(values[i]))
                return false;
        }
        WriteToken("]"u8);
        return true;
    }

    /// <summary>Writes an ISO 8601 date and time.</summary>
    /// <param name="value">The value.</param>
    public void WriteDateTime(DateTime value)
    {
        if (value.Kind == DateTimeKind.Local)
        {
            WriteDateWithOffset(value, TimeZoneInfo.Local.GetUtcOffset(value));
            return;
        }
        Span<byte> target = ReserveDate();
        int length = FormatDateAndTime(value, target);
        if (value.Kind == DateTimeKind.Utc)
            target[length++] = (byte)'Z';
        target[length++] = (byte)'"';
        written += length;
    }

    /// <summary>Writes an ISO 8601 date and time with its offset.</summary>
    /// <param name="value">The value.</param>
    public void WriteDateTimeOffset(DateTimeOffset value) => WriteDateWithOffset(value.DateTime, value.Offset);

    private void WriteDateWithOffset(DateTime value, TimeSpan offset)
    {
        Span<byte> target = ReserveDate();
        int length = FormatDateAndTime(value, target);
        int minutes = (int)(offset.Ticks / TimeSpan.TicksPerMinute);
        target[length] = minutes < 0 ? (byte)'-' : (byte)'+';
        minutes = Math.Abs(minutes);
        WriteTwoDigits(target, length + 1, minutes / 60);
        target[length + 3] = (byte)':';
        WriteTwoDigits(target, length + 4, minutes % 60);
        target[length + 6] = (byte)'"';
        written += length + 7;
    }

    /// <summary>Writes a GUID.</summary>
    /// <param name="value">The value.</param>
    public void WriteGuid(Guid value) => WriteQuoted(value, GUID_LENGTH, "D");

    /// <summary>Writes an ISO 8601 date.</summary>
    /// <param name="value">The value.</param>
    public void WriteDateOnly(DateOnly value)
    {
        if (!usesDefaultEncoder)
        {
            WriteEncoded(value, "O");
            return;
        }
        value.Deconstruct(out int year, out int month, out int day);
        Span<byte> target = ReserveDate();
        target[0] = (byte)'"';
        WriteDate(target, year, month, day);
        target[11] = (byte)'"';
        written += 12;
    }

    /// <summary>Writes a time of day.</summary>
    /// <param name="value">The value.</param>
    public void WriteTimeOnly(TimeOnly value) => WriteTimeSpan(value.ToTimeSpan());

    /// <summary>Writes a time interval.</summary>
    /// <param name="value">The value.</param>
    public void WriteTimeSpan(TimeSpan value) => WriteEncoded(value, "c");

    /// <summary>Writes a value that the serializer passes to the encoder like any other text.</summary>
    private void WriteEncoded<TValue>(TValue value, string format)
        where TValue : IUtf8SpanFormattable
    {
        if (usesDefaultEncoder)
        {
            WriteQuoted(value, MAX_DATE_LENGTH, format);
            return;
        }
        Span<byte> text = stackalloc byte[MAX_DATE_LENGTH];
        value.TryFormat(text, out int length, format, CultureInfo.InvariantCulture);
        WriteEncoded(text[..length]);
    }

    private void WriteQuoted<TValue>(TValue value, int maxLength, string format)
        where TValue : IUtf8SpanFormattable
    {
        WriteToken("\""u8);
        WriteFormatted(value, maxLength, format);
        WriteToken("\""u8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> ReserveDate()
    {
        if (free.Length - written < MAX_DATE_LENGTH)
            Grow(MAX_DATE_LENGTH);
        return free.Slice(written, MAX_DATE_LENGTH);
    }

    /// <summary>Formats the opening quote, date and time, with as many decimals of a second as needed.</summary>
    private static int FormatDateAndTime(DateTime value, Span<byte> target)
    {
        DateOnly.FromDateTime(value).Deconstruct(out int year, out int month, out int day);
        long ticks = value.TimeOfDay.Ticks;
        int seconds = (int)(ticks / TimeSpan.TicksPerSecond);
        int fraction = (int)(ticks % TimeSpan.TicksPerSecond);

        target[0] = (byte)'"';
        WriteDate(target, year, month, day);
        target[11] = (byte)'T';
        WriteTwoDigits(target, 12, seconds / 3600);
        target[14] = (byte)':';
        WriteTwoDigits(target, 15, seconds / 60 % 60);
        target[17] = (byte)':';
        WriteTwoDigits(target, 18, seconds % 60);
        if (fraction == 0)
            return 20;

        target[20] = (byte)'.';
        int decimals = 7;
        while (fraction % 10 == 0)
        {
            fraction /= 10;
            decimals--;
        }
        for (int i = 20 + decimals; i > 20; i--)
        {
            target[i] = (byte)('0' + (fraction % 10));
            fraction /= 10;
        }
        return 21 + decimals;
    }

    /// <summary>Formats <c>yyyy-MM-dd</c> after the opening quote.</summary>
    private static void WriteDate(Span<byte> target, int year, int month, int day)
    {
        WriteTwoDigits(target, 1, year / 100);
        WriteTwoDigits(target, 3, year % 100);
        target[5] = (byte)'-';
        WriteTwoDigits(target, 6, month);
        target[8] = (byte)'-';
        WriteTwoDigits(target, 9, day);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteTwoDigits(Span<byte> target, int index, int value)
    {
        int tens = value / 10;
        target[index] = (byte)('0' + tens);
        target[index + 1] = (byte)('0' + value - (tens * 10));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (ulong Quotient, byte Digit) DivideByTen(ulong value)
    {
        ulong quotient = value / 10;
        return (quotient, (byte)('0' + (int)(value - (quotient * 10))));
    }

    private static int CountDigits(ulong value)
    {
        int digits = 1;
        while (value >= 10)
        {
            value /= 10;
            digits++;
        }
        return digits;
    }
}
