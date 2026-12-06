using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines.Reading;
using HeroParser.Validation;
using Xunit;

namespace HeroParser.Tests.JsonLines;

[Trait("Category", "Unit")]
public class JsonlReadValidationContractTests
{
    private sealed class SampleValidatedRecord
    {
        private string? secretNote;

        [JsonPropertyName("req_count")]
        [Validate(NotNull = true)]
        public int RequiredCount { get; set; }

        [JsonPropertyName("score")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals)]
        [Validate(RangeMin = 0, RangeMax = 100)]
        public double Score { get; set; }

        [JsonPropertyName("secret_note")]
        [Validate(MinLength = 3)]
        public string? SecretNote { set => secretNote = value; }

        public string? PeekSecretNote() => secretNote;
    }

    [Fact]
    public void Resolve_CollectsRequiredAndSetterOnlyPayloadRules()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var typeInfo = options.GetTypeInfo(typeof(SampleValidatedRecord));

        JsonlReadValidationContract contract = default(JsonlReadValidationContractBuilder).Resolve(typeInfo);

        Assert.Null(contract.UnenforceableRuleError);
        Assert.Single(contract.RequiredFields);
        Assert.Equal("req_count", contract.RequiredFields[0].JsonName);
        Assert.Equal(2, contract.ValueRules.Length);
        var payloadRule = Assert.Single(contract.PayloadValueRules);
        Assert.Equal("secret_note", payloadRule.JsonName);
    }

    [Fact]
    public void ReadNumericWithHandling_ParsesQuotedAndNamedFloats()
    {
        var builder = default(JsonlReadValidationContractBuilder);

        var intReader = new Utf8JsonReader(Encoding.UTF8.GetBytes("\"42\""));
        Assert.True(intReader.Read());
        Assert.Equal(42, builder.ReadNumericWithHandling(ref intReader, typeof(int), JsonNumberHandling.AllowReadingFromString));

        var nanReader = new Utf8JsonReader(Encoding.UTF8.GetBytes("\"NaN\""));
        Assert.True(nanReader.Read());
        double nanVal = Assert.IsType<double>(builder.ReadNumericWithHandling(
            ref nanReader,
            typeof(double),
            JsonNumberHandling.AllowNamedFloatingPointLiterals));
        Assert.True(double.IsNaN(nanVal));

        var infReader = new Utf8JsonReader(Encoding.UTF8.GetBytes("\"-Infinity\""));
        Assert.True(infReader.Read());
        float infVal = Assert.IsType<float>(builder.ReadNumericWithHandling(
            ref infReader,
            typeof(float),
            JsonNumberHandling.AllowNamedFloatingPointLiterals));
        Assert.True(float.IsNegativeInfinity(infVal));
    }

    [Fact]
    public void ValidateDeserialized_UsesExtractedContractForPayloadOnlyRules()
    {
        var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var typeInfo = options.GetTypeInfo(typeof(SampleValidatedRecord));
        byte[] badPayload = Encoding.UTF8.GetBytes("""{"req_count":1,"score":50,"secret_note":"ab"}""");
        var record = JsonSerializer.Deserialize<SampleValidatedRecord>(badPayload, options);
        Assert.Equal("ab", record!.PeekSecretNote());

        var ex = Assert.Throws<ValidationException>(() =>
            JsonlReadContractValidator.Instance.ValidateDeserialized(record, badPayload, typeInfo, validator: null, rowNumber: 1));
        Assert.Contains("SecretNote", ex.Message, StringComparison.Ordinal);
    }
}
