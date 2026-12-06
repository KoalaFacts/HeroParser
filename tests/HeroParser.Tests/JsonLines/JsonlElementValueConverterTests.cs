using System.Text.Json;
using HeroParser.JsonLines.Reading.Data;
using Xunit;

namespace HeroParser.Tests.JsonLines;

[Trait("Category", "Unit")]
public class JsonlElementValueConverterTests
{
    private readonly JsonlElementValueConverter converter = default;

    [Theory]
    [InlineData(typeof(string), true)]
    [InlineData(typeof(int), true)]
    [InlineData(typeof(int?), true)]
    [InlineData(typeof(decimal), true)]
    [InlineData(typeof(DateTimeOffset), true)]
    [InlineData(typeof(DateOnly), true)]
    [InlineData(typeof(TimeOnly), true)]
    [InlineData(typeof(Guid), true)]
    [InlineData(typeof(byte[]), true)]
    [InlineData(typeof(Uri), false)]
    [InlineData(typeof(Stream), false)]
    public void IsSupportedColumnType_MatchesExpectedTypes(Type type, bool expected)
    {
        Assert.Equal(expected, converter.IsSupportedColumnType(type));
    }

    [Theory]
    [InlineData(typeof(int?), typeof(int))]
    [InlineData(typeof(DateTimeOffset?), typeof(DateTimeOffset))]
    [InlineData(typeof(byte[]), typeof(byte[]))]
    [InlineData(typeof(Uri), typeof(object))]
    public void ResolveFieldType_UnwrapsNullableAndFallsBackToObject(Type input, Type expected)
    {
        Assert.Equal(expected, converter.ResolveFieldType(input));
    }

    [Fact]
    public void TryNavigate_NavigatesNestedObjectsAndArrays()
    {
        using var doc = JsonDocument.Parse("""
            {
              "user": { "name": "Ada" },
              "messages": [
                { "content": "first" },
                { "content": "second" }
              ]
            }
            """);

        Assert.True(converter.TryNavigate(doc.RootElement, "user.name", out var nameEl));
        Assert.Equal("Ada", nameEl.GetString());

        Assert.True(converter.TryNavigate(doc.RootElement, "messages[1].content", out var msgEl));
        Assert.Equal("second", msgEl.GetString());

        Assert.False(converter.TryNavigate(doc.RootElement, "messages[99].content", out _));
        Assert.False(converter.TryNavigate(doc.RootElement, "messages[-1].content", out _));
        Assert.False(converter.TryNavigate(doc.RootElement, "user.missing", out _));
    }

    [Fact]
    public void ConvertValue_CoercesPrimitivesTemporalsBytesAndObjects()
    {
        using var doc = JsonDocument.Parse("""
            {
              "flag": true,
              "num": 42,
              "exactDec": 123.45,
              "sciNum": 1e30,
              "dt": "2026-01-15T10:20:30Z",
              "dateOnly": "2026-01-15",
              "timeOnly": "10:20:30",
              "span": "01:02:03",
              "id": "a1b2c3d4-e5f6-4789-abcd-ef0123456789",
              "bytes": "AQID",
              "nil": null
            }
            """);

        var root = doc.RootElement;
        Assert.Equal(true, converter.ConvertValue(root.GetProperty("flag"), typeof(bool)));
        Assert.Equal(42, converter.ConvertValue(root.GetProperty("num"), typeof(int)));
        Assert.Equal(123.45m, converter.ConvertValue(root.GetProperty("exactDec"), typeof(decimal)));
        Assert.Equal(123.45m, converter.ConvertValue(root.GetProperty("exactDec"), typeof(object)));
        Assert.Equal("1e30", converter.ConvertValue(root.GetProperty("sciNum"), typeof(object)));
        Assert.Equal(new DateOnly(2026, 1, 15), converter.ConvertValue(root.GetProperty("dateOnly"), typeof(DateOnly)));
        Assert.Equal(new TimeOnly(10, 20, 30), converter.ConvertValue(root.GetProperty("timeOnly"), typeof(TimeOnly)));
        Assert.Equal(new TimeSpan(1, 2, 3), converter.ConvertValue(root.GetProperty("span"), typeof(TimeSpan)));
        Assert.Equal(Guid.Parse("a1b2c3d4-e5f6-4789-abcd-ef0123456789"), converter.ConvertValue(root.GetProperty("id"), typeof(Guid)));
        Assert.Equal([1, 2, 3], Assert.IsType<byte[]>(converter.ConvertValue(root.GetProperty("bytes"), typeof(byte[]))));
        Assert.Equal(DBNull.Value, converter.ConvertValue(root.GetProperty("nil"), typeof(string)));
    }
}
