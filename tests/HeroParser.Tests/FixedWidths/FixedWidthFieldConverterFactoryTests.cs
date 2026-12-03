using System.Globalization;
using System.Numerics;
using HeroParser.FixedWidths.Records.Binding;
using Xunit;
using CustomConverterDictionary = System.Collections.Generic.IReadOnlyDictionary<System.Type, HeroParser.FixedWidths.Records.InternalFixedWidthConverter>;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class FixedWidthFieldConverterFactoryTests
{
    private enum SampleStatus
    {
        Unknown = 0,
        Active = 1,
        Paused = 2
    }

    private readonly struct CustomSpanValue : ISpanParsable<CustomSpanValue>
    {
        public string Raw { get; init; }

        public static CustomSpanValue Parse(ReadOnlySpan<char> s, IFormatProvider? provider)
            => TryParse(s, provider, out var result) ? result : throw new FormatException();

        public static CustomSpanValue Parse(string s, IFormatProvider? provider)
            => Parse(s.AsSpan(), provider);

        public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out CustomSpanValue result)
        {
            if (s.StartsWith("OK:", StringComparison.Ordinal))
            {
                result = new CustomSpanValue { Raw = new string(s[3..]) };
                return true;
            }
            result = default;
            return false;
        }

        public static bool TryParse(string? s, IFormatProvider? provider, out CustomSpanValue result)
            => TryParse(s.AsSpan(), provider, out result);
    }

    [Fact]
    public void CreateConverter_BuiltInNumericsAndPrimitives_ConvertAccurately()
    {
        var factory = new FixedWidthFieldConverterFactory(CultureInfo.InvariantCulture, null);

        Assert.True(factory.CreateConverter(typeof(int), null)("42", out var intVal));
        Assert.Equal(42, intVal);

        Assert.True(factory.CreateConverter(typeof(decimal), null)("123.45", out var decVal));
        Assert.Equal(123.45m, decVal);

        Assert.True(factory.CreateConverter(typeof(Half), null)("1.5", out var halfVal));
        Assert.Equal((Half)1.5, halfVal);

        Assert.True(factory.CreateConverter(typeof(Int128), null)("170141183460469231731687303715884105727", out var i128Val));
        Assert.Equal(Int128.MaxValue, i128Val);

        Assert.True(factory.CreateConverter(typeof(BigInteger), null)("99999999999999999999999999", out var bigVal));
        Assert.Equal(BigInteger.Parse("99999999999999999999999999", CultureInfo.InvariantCulture), bigVal);

        Assert.True(factory.CreateConverter(typeof(Guid), null)("d2719c28-5c4d-4d6e-9c12-1234567890ab", out var guidVal));
        Assert.Equal(Guid.Parse("d2719c28-5c4d-4d6e-9c12-1234567890ab"), guidVal);

        Assert.True(factory.CreateConverter(typeof(Uri), null)("https://example.com/a", out var uriVal));
        Assert.Equal(new Uri("https://example.com/a"), uriVal);

        Assert.True(factory.CreateConverter(typeof(byte[]), null)("AQID", out var bytesVal));
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.IsType<byte[]>(bytesVal));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("Y", true)]
    [InlineData("1", true)]
    [InlineData("false", false)]
    [InlineData("n", false)]
    [InlineData("0", false)]
    public void CreateConverter_BooleanVariants_ParseExpectedValues(string raw, bool expected)
    {
        var factory = new FixedWidthFieldConverterFactory(CultureInfo.InvariantCulture, null);
        var conv = factory.CreateConverter(typeof(bool), null);

        Assert.True(conv(raw, out var value));
        Assert.Equal(expected, value);
    }

    [Fact]
    public void CreateConverter_DateAndEnumWithFormatsAndNullables_BehaveProperly()
    {
        var factory = new FixedWidthFieldConverterFactory(CultureInfo.InvariantCulture, null);

        var dtConv = factory.CreateConverter(typeof(DateTime), "yyyyMMdd");
        Assert.True(dtConv("20260515", out var dt));
        Assert.Equal(new DateTime(2026, 5, 15), dt);

        var nullableInt = factory.CreateConverter(typeof(int?), null);
        Assert.True(nullableInt("   ", out var nullVal));
        Assert.Null(nullVal);
        Assert.True(nullableInt("19", out var parsedVal));
        Assert.Equal(19, parsedVal);
        Assert.False(nullableInt("abc", out _));

        var enumConv = factory.CreateConverter(typeof(SampleStatus), null);
        Assert.True(enumConv("active", out var enumVal));
        Assert.Equal(SampleStatus.Active, enumVal);
    }

    [Fact]
    public void CreateConverter_CustomConverterAndSpanParsable_ResolveCorrectly()
    {
        static bool ScaleInt(ReadOnlySpan<char> span, CultureInfo culture, string? format, out object? result)
        {
            result = int.Parse(span, CultureInfo.InvariantCulture) * 10;
            return true;
        }

        CustomConverterDictionary custom = new Dictionary<Type, HeroParser.FixedWidths.Records.InternalFixedWidthConverter>
        {
            [typeof(int)] = ScaleInt
        };

        var factory = new FixedWidthFieldConverterFactory(CultureInfo.InvariantCulture, custom);
        Assert.True(factory.CreateConverter(typeof(int?), null)("7", out var scaled));
        Assert.Equal(70, scaled);

        var spanConv = factory.CreateConverter(typeof(CustomSpanValue), null);
        Assert.True(spanConv("OK:hello", out var customSpan));
        Assert.Equal("hello", Assert.IsType<CustomSpanValue>(customSpan).Raw);
        Assert.False(spanConv("BAD:hello", out _));
    }
}
