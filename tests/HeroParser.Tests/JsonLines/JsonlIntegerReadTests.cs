using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HeroParser.JsonLines;
using Xunit;
using JsonlApi = HeroParser.Jsonl;

namespace HeroParser.Tests.JsonLines;

[GenerateBinder]
public class IntegerRecord
{
    public long A { get; set; }
    public int? B { get; set; }
    public byte C { get; set; }
}

[JsonSerializable(typeof(IntegerRecord))]
internal partial class IntegerContext : JsonSerializerContext;

/// <summary>Digits are read eight bytes at a time, so numbers of every length are tried at every distance from the end.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class JsonlIntegerReadTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(",\"B\":7")]
    [InlineData(",\"x\":[1,2]")]
    [InlineData(",\"B\":null,\"C\":255")]
    public void Read_NumberOfEveryLength_EqualsSerializer(string rest)
    {
        foreach (string digits in new[] { "1234567890123456789012", "9999999999999999999999", "1000000000000000000000", "0000" })
        {
            for (int length = 1; length <= digits.Length; length++)
            {
                AssertReadsLikeSerializer($"{{\"A\":{digits[..length]}{rest}}}");
                AssertReadsLikeSerializer($"{{\"A\":-{digits[..length]}{rest}}}");
            }
        }
    }

    [Theory]
    [InlineData("{\"A\":}")]
    [InlineData("{\"A\":-}")]
    [InlineData("{\"A\":1")]
    [InlineData("{\"A\":12345678")]
    [InlineData("{\"A\":1:}")]
    [InlineData("{\"A\":1/2}")]
    [InlineData("{\"A\":1\u00e9}")]
    [InlineData("{\"A\":1.5}")]
    [InlineData("{\"A\":1e3}")]
    [InlineData("{\"A\":12345678.0}")]
    [InlineData("{\"A\":1,}")]
    [InlineData("{\"A\":1}}")]
    [InlineData("{\"A\":1} ")]
    [InlineData("{\"A\":1}x")]
    [InlineData("}")]
    [InlineData("{}")]
    [InlineData("{\"C\":256}")]
    [InlineData("{\"B\":2147483648}")]
    [InlineData("{\"A\":9223372036854775807,\"B\":-2147483648}")]
    [InlineData("{\"A\":-9223372036854775808}")]
    [InlineData("{\"C\":3,\"B\":2,\"A\":1}")]
    [InlineData("{\"A\":1,\"C\":3}")]
    [InlineData("{\"A\":1,\"A\":2,\"B\":3}")]
    [InlineData("{\"x\":1,\"A\":2,\"B\":null,\"y\":\"z\",\"C\":4}")]
    public void Read_UnusualLine_EqualsSerializer(string line) => AssertReadsLikeSerializer(line);

    private static void AssertReadsLikeSerializer(string line)
    {
        string expected = Describe(() => JsonSerializer.Deserialize(line, IntegerContext.Default.IntegerRecord)!);
        Assert.Equal(expected, Describe(() => Assert.Single(JsonlApi.DeserializeRecords(line, IntegerContext.Default.IntegerRecord))));
    }

    private static string Describe(Func<IntegerRecord> read)
    {
        try
        {
            IntegerRecord record = read();
            return string.Create(CultureInfo.InvariantCulture, $"{record.A} {record.B} {record.C}");
        }
        catch (Exception ex) when (ex is JsonException or JsonlException)
        {
            return "failed";
        }
    }
}
