using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using HeroParser.JsonLines.Writing;
using Xunit;
using JsonlApi = HeroParser.Jsonl;

namespace HeroParser.Tests.JsonLines;

/// <summary>Unusual types for which code compiled at run time has to give the serializer's result.</summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class JsonlRuntimeCompilationEdgeTests
{
    private static JsonTypeInfo<T> Compile<T>(params JsonConverter[] converters)
        => Compile<T>(new JsonSerializerOptions(), converters);

    private static JsonTypeInfo<T> Compile<T>(JsonSerializerOptions options, params JsonConverter[] converters)
    {
        foreach (JsonConverter converter in converters)
            options.Converters.Add(converter);
        options.MakeReadOnly(populateMissingResolver: true);
        var typeInfo = (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
        JsonlSerializerBinder<T>.Create(typeInfo)?.EnsureCompiled();
        JsonlGeneratedWriter<T>.Create(typeInfo)?.EnsureCompiled();
        return typeInfo;
    }

    private static void AssertWritesLikeSerializer<T>(T record, JsonTypeInfo<T> typeInfo)
        => Assert.Equal(JsonSerializer.Serialize(record, typeInfo), JsonlApi.WriteToText([record], typeInfo));

    private static T ReadOne<T>(string line, JsonTypeInfo<T> typeInfo)
        => Assert.Single(JsonlApi.DeserializeRecords(line, typeInfo).ToList());

    private sealed class FilledRecord
    {
        public int A { get; set; }

        [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
        public List<int> Numbers { get; } = [9];
    }

    [Fact]
    public void Read_CollectionWithoutSetter_IsFilled()
        => Assert.Equal([9, 1, 2], ReadOne("{\"A\":1,\"Numbers\":[1,2]}", Compile<FilledRecord>()).Numbers);

    private sealed class NoneConverter : JsonConverter<string>
    {
        public override bool HandleNull => true;

        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
            => writer.WriteStringValue(value ?? "none");
    }

    private sealed class NullRecord
    {
        public int A { get; set; }
        public int B { get; set; }
        public int C { get; set; }
        public string? Text { get; set; }
        public List<string?> Texts { get; set; } = [null, "some"];
        public Dictionary<string, string?> Named { get; set; } = new() { ["x"] = null };
    }

    [Fact]
    public void Write_ConverterThatHandlesNull_IsAsked()
    {
        JsonTypeInfo<NullRecord> typeInfo = Compile<NullRecord>(new NoneConverter());

        AssertWritesLikeSerializer(new NullRecord(), typeInfo);
        Assert.Contains("\"Text\":\"none\",\"Texts\":[\"none\",\"some\"]", JsonlApi.WriteToText([new NullRecord()], typeInfo));
    }

    private class ConditionBase
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public virtual string? Text { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public virtual int Number { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public virtual string? Always { get; set; }
    }

    private sealed class ConditionRecord : ConditionBase
    {
        public override string? Text { get; set; }
        public override int Number { get; set; }
        public override string? Always { get; set; }
    }

    [Theory]
    [InlineData(JsonIgnoreCondition.Never)]
    [InlineData(JsonIgnoreCondition.WhenWritingNull)]
    public void Write_OverriddenProperty_DoesNotInheritItsCondition(JsonIgnoreCondition condition)
        => AssertWritesLikeSerializer(new ConditionRecord(), Compile<ConditionRecord>(new JsonSerializerOptions { DefaultIgnoreCondition = condition }));

    private sealed class OddList : List<int>, IEnumerable<int>
    {
        IEnumerator<int> IEnumerable<int>.GetEnumerator() => Enumerable.Repeat(42, 1).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => Enumerable.Repeat(42, 1).GetEnumerator();
    }

    private sealed class SequenceRecord
    {
        public IEnumerable<int>? Sequence { get; set; }
        public IReadOnlyList<int>? Items { get; set; }
        public List<int>? List { get; set; }
    }

    [Fact]
    public void Write_ListWithItsOwnEnumerator_UsesIt()
    {
        OddList odd = [1, 2];

        AssertWritesLikeSerializer(new SequenceRecord { Sequence = odd, Items = odd, List = odd }, Compile<SequenceRecord>());
    }

    private sealed class TimeRecord
    {
        public TimeOnly Time { get; set; }
    }

    [Theory]
    [InlineData("-0:00:00")]
    [InlineData("-0:00:00.0000000")]
    [InlineData("24:00:00")]
    public void Read_InvalidTimeOfDay_Fails(string time)
        => Assert.Throws<JsonlException>(() => ReadOne($"{{\"Time\":\"{time}\"}}", Compile<TimeRecord>()));

    private sealed class KeyConverter : JsonConverter<string>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);

        public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => "r_" + reader.GetString();

        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WritePropertyName("w_" + value);
    }

    private sealed class KeyRecord
    {
        public int A { get; set; }
        public int B { get; set; }
        public Dictionary<string, int> Named { get; set; } = new() { ["k"] = 1 };
    }

    [Fact]
    public void DictionaryKeys_GoThroughTheirConverter()
    {
        JsonTypeInfo<KeyRecord> typeInfo = Compile<KeyRecord>(new KeyConverter());

        AssertWritesLikeSerializer(new KeyRecord(), typeInfo);
        Assert.Equal("r_k", Assert.Single(ReadOne("{\"Named\":{\"k\":1}}", typeInfo).Named.Keys));
    }

    [JsonDerivedType(typeof(DerivedShape), "derived")]
    private class Shape
    {
        public int Sides { get; set; }
    }

    private sealed class DerivedShape : Shape;

    private sealed class ShapeRecord
    {
        public int A { get; set; }
        public int B { get; set; }
        public int C { get; set; }
        public int D { get; set; }
        public Shape? Shape { get; set; } = new DerivedShape();
        public object? Any { get; set; } = new DerivedShape();
    }

    [Fact]
    public void Write_PolymorphicMembers_GivesTheSerializersBytes()
        => AssertWritesLikeSerializer(new ShapeRecord(), Compile<ShapeRecord>());

    private readonly record struct Odd(int Value);

    private sealed class OddConverter(string behavior) : JsonConverter<Odd>
    {
        public override Odd Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new(reader.GetInt32());

        public override void Write(Utf8JsonWriter writer, Odd value, JsonSerializerOptions options)
        {
            if (behavior is not ("nothing" or "comment"))
                writer.WriteNumberValue(value.Value);
            if (behavior == "twice")
                writer.WriteNumberValue(value.Value);
            else if (behavior == "comment")
                writer.WriteCommentValue("c");
            else if (behavior == "member")
                writer.WriteNumber("x", 2);
            else if (behavior == "name")
                writer.WritePropertyName("x");
            else if (behavior == "restart")
            {
                writer.WriteEndObject();
                writer.WriteStartObject();
            }
        }
    }

    private sealed class OddRecord
    {
        public int A { get; set; }
        public int B { get; set; }
        public int C { get; set; }
        public Odd Value { get; set; }
    }

    private sealed class OddItemsRecord
    {
        public int A { get; set; }
        public int B { get; set; }
        public List<Odd> Values { get; set; } = [new(1), new(2)];
        public Dictionary<string, Odd> Named { get; set; } = new() { ["k"] = new(3) };
    }

    [Theory]
    [InlineData("once")]
    [InlineData("twice")]
    [InlineData("nothing")]
    [InlineData("comment")]
    [InlineData("member")]
    [InlineData("name")]
    [InlineData("restart")]
    public void Write_FaultyConverter_IsHandledAsBySerializer(string behavior)
    {
        AssertSameWithoutCompiling(new OddRecord { Value = new(5) }, behavior);
        AssertSameWithoutCompiling(new OddItemsRecord(), behavior);
    }

    private static void AssertSameWithoutCompiling<T>(T record, string behavior)
    {
        // Metadata without compiled code: too few records have used it.
        var reference = new JsonSerializerOptions { Converters = { new OddConverter(behavior) } };
        reference.MakeReadOnly(populateMissingResolver: true);

        Assert.Equal(
            WriteOrFail(record, (JsonTypeInfo<T>)reference.GetTypeInfo(typeof(T))),
            WriteOrFail(record, Compile<T>(new OddConverter(behavior))));
    }

    private static string WriteOrFail<T>(T record, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return JsonlApi.WriteToText([record], typeInfo);
        }
        catch (JsonlException ex)
        {
            return ex.Message;
        }
    }

    private sealed class SetterOrderRecord(int id)
    {
        public int Id { get; } = id;

        [JsonIgnore]
        public string Calls { get; private set; } = "";

        public int A { get => 0; set => Calls += "A" + value; }
        public int B { get => 0; set => Calls += "B" + value; }
    }

    [Fact]
    public void Read_ConstructorAndSettersWithCode_KeepsTheOrderOfTheLine()
        => Assert.Equal("B2A3A4", ReadOne("{\"Id\":1,\"B\":2,\"A\":3,\"A\":4}", Compile<SetterOrderRecord>()).Calls);
}
