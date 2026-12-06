using System.Globalization;
using System.Numerics;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Writing;
using HeroParser.Internal;
using Xunit;

namespace HeroParser.Tests.FixedWidths;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class FixedWidthFieldFormatterTests
{
    private sealed class CustomFormattable(string formatted) : ISpanFormattable
    {
        public string ToString(string? format, IFormatProvider? formatProvider) => $"{formatted}:{format}";

        public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            string value = string.Concat(formatted, ":", format);
            if (value.AsSpan().TryCopyTo(destination))
            {
                charsWritten = value.Length;
                return true;
            }
            charsWritten = 0;
            return false;
        }
    }

    [Fact]
    public void WriteAligned_PadsLeftRightCenterAndNone()
    {
        var formatter = new FixedWidthFieldFormatter(FixedWidthWriteOptions.Default);
        Span<char> dest = stackalloc char[6];

        formatter.WriteAligned(dest, "abc", FieldAlignment.Left, '_');
        Assert.Equal("abc___", dest.ToString());

        formatter.WriteAligned(dest, "abc", FieldAlignment.Right, '0');
        Assert.Equal("000abc", dest.ToString());

        formatter.WriteAligned(dest, "ab", FieldAlignment.Center, '.');
        Assert.Equal("..ab..", dest.ToString());

        formatter.WriteAligned(dest, "abc", FieldAlignment.Center, '.');
        Assert.Equal(".abc..", dest.ToString());

        formatter.WriteAligned(dest, "xy", FieldAlignment.None, ' ');
        Assert.Equal("xy    ", dest.ToString());
    }

    [Fact]
    public void WriteAligned_TruncateAndThrowOverflowBehavior()
    {
        var truncateFormatter = new FixedWidthFieldFormatter(new FixedWidthWriteOptions
        {
            OverflowBehavior = OverflowBehavior.Truncate
        });
        Span<char> dest = stackalloc char[4];

        truncateFormatter.WriteAligned(dest, "abcdef", FieldAlignment.Left, ' ');
        Assert.Equal("abcd", dest.ToString());

        truncateFormatter.WriteAligned(dest, "abcdef", FieldAlignment.Right, ' ');
        Assert.Equal("cdef", dest.ToString());

        var throwFormatter = new FixedWidthFieldFormatter(new FixedWidthWriteOptions
        {
            OverflowBehavior = OverflowBehavior.Throw
        });
        Span<char> exact = stackalloc char[4];
        throwFormatter.WriteAligned(exact, "abcd", FieldAlignment.Left, ' ');
        Assert.Equal("abcd", exact.ToString());

        var ex = Assert.Throws<FixedWidthException>(() =>
        {
            Span<char> narrow = stackalloc char[3];
            throwFormatter.WriteAligned(narrow, "abcd", FieldAlignment.Left, ' ');
        });
        Assert.Equal(FixedWidthErrorCode.FieldOverflow, ex.ErrorCode);
    }

    [Fact]
    public void TryFormatValue_FormatsPrimitivesDatesBinaryUriAndFallbacks()
    {
        var options = new FixedWidthWriteOptions
        {
            Culture = CultureInfo.GetCultureInfo("de-DE"),
            NumberFormat = "N2",
            DateTimeFormat = "yyyy-MM-dd HH:mm",
            DateOnlyFormat = "yyyyMMdd",
            TimeOnlyFormat = "HHmmss",
            TimeSpanFormat = "c"
        };
        var formatter = new FixedWidthFieldFormatter(options);
        Span<char> buffer = stackalloc char[128];

        Assert.True(formatter.TryFormatValue(1234.5m, buffer, null, out int decLen));
        Assert.Equal("1.234,50", buffer[..decLen].ToString());

        Assert.True(formatter.TryFormatValue(true, buffer, null, out int boolLen));
        Assert.Equal("True", buffer[..boolLen].ToString());

        var dt = new DateTime(2026, 5, 6, 7, 8, 9);
        Assert.True(formatter.TryFormatValue(dt, buffer, null, out int dtLen));
        Assert.Equal("2026-05-06 07:08", buffer[..dtLen].ToString());

        Assert.True(formatter.TryFormatValue(new DateOnly(2026, 5, 6), buffer, null, out int dLen));
        Assert.Equal("20260506", buffer[..dLen].ToString());

        Assert.True(formatter.TryFormatValue(new TimeOnly(7, 8, 9), buffer, null, out int tLen));
        Assert.Equal("070809", buffer[..tLen].ToString());

        Assert.True(formatter.TryFormatValue(TimeSpan.FromHours(1.5), buffer, null, out int tsLen));
        Assert.Equal("01:30:00", buffer[..tsLen].ToString());

        Assert.True(formatter.TryFormatValue(new Uri("https://example.com/a"), buffer, null, out int uriLen));
        Assert.Equal("https://example.com/a", buffer[..uriLen].ToString());

        Assert.True(formatter.TryFormatValue(Array.Empty<byte>(), buffer, null, out int emptyBytesLen));
        Assert.Equal(Utf8SpanParser.EMPTY_BASE64_TOKEN, buffer[..emptyBytesLen].ToString());

        Assert.True(formatter.TryFormatValue(new byte[] { 1, 2, 3 }, buffer, null, out int bytesLen));
        Assert.Equal("AQID", buffer[..bytesLen].ToString());

        var guid = Guid.Parse("12345678-1234-1234-1234-123456789abc");
        Assert.True(formatter.TryFormatValue(guid, buffer, "N", out int guidLen));
        Assert.Equal("12345678123412341234123456789abc", buffer[..guidLen].ToString());

        Assert.True(formatter.TryFormatValue((Half)2.5f, buffer, "F1", out int halfLen));
        Assert.Equal("2,5", buffer[..halfLen].ToString());

        Assert.True(formatter.TryFormatValue(BigInteger.Parse("12345678901234567890"), buffer, null, out int biLen));
        Assert.Equal("12.345.678.901.234.567.890,00", buffer[..biLen].ToString());

        Assert.True(formatter.TryFormatValue(new CustomFormattable("val"), buffer, "X", out int customLen));
        Assert.Equal("val:X", buffer[..customLen].ToString());
    }

    [Fact]
    public void TryFormatValue_SmallBufferFallsBackCleanlyToFormatValueToString()
    {
        var options = new FixedWidthWriteOptions
        {
            Culture = CultureInfo.InvariantCulture,
            NumberFormat = "D6",
            DateOnlyFormat = "yyyy-MM-dd"
        };
        var formatter = new FixedWidthFieldFormatter(options);
        Span<char> tiny = stackalloc char[2];

        Assert.False(formatter.TryFormatValue(42, tiny, null, out int written));
        Assert.Equal(0, written);
        Assert.Equal("000042", formatter.FormatValueToString(42, null));

        Assert.False(formatter.TryFormatValue(new DateOnly(2026, 12, 6), tiny, null, out _));
        Assert.Equal("2026-12-06", formatter.FormatValueToString(new DateOnly(2026, 12, 6), null));

        Assert.Equal(Utf8SpanParser.EMPTY_BASE64_TOKEN, formatter.FormatValueToString(Array.Empty<byte>(), null));
        Assert.Equal("AQID", formatter.FormatValueToString(new byte[] { 1, 2, 3 }, null));
        Assert.Equal("https://hero.dev/x", formatter.FormatValueToString(new Uri("https://hero.dev/x"), null));
    }
}
