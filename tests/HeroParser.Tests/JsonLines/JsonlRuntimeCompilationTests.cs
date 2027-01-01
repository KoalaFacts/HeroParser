using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using HeroParser.JsonLines.Writing;
using Xunit;
using JsonlApi = HeroParser.Jsonl;

namespace HeroParser.Tests.JsonLines;

[JsonConverter(typeof(JsonStringEnumConverter<PlainStatus>))]
public enum PlainStatus
{
    Open,
    Closed
}

public class PlainAddress
{
    public string? City { get; set; }
    public int Zip { get; set; }
}

public struct PlainPoint
{
    public double X { get; set; }
    public int? Y { get; set; }
}

/// <summary>A record without generated code, with every kind of member that code compiled at run time handles.</summary>
public class PlainOrder
{
    public int Id { get; set; }
    public string? Note { get; set; } = "initial";
    public decimal Price { get; set; }
    public DateTime At { get; set; }
    public DateOnly Day { get; set; }
    public TimeOnly Time { get; set; }
    public TimeSpan Length { get; set; }
    public Guid Key { get; set; }
    public ParityKind Kind { get; set; }
    public PlainStatus Status { get; set; }
    public int? Count { get; set; } = 7;
    public PlainStatus? OldStatus { get; set; }
    public PlainAddress? Address { get; set; }
    public PlainPoint Point { get; set; }
    public PlainPoint? OldPoint { get; set; }
    public List<int>? Numbers { get; set; }
    public PlainAddress?[]? Addresses { get; set; }
    public IReadOnlyList<string>? Tags { get; set; }
    public Dictionary<string, decimal>? Prices { get; set; }
    public Uri? Link { get; set; }

    [JsonPropertyName("full \"name\"")]
    public string? Name { get; set; }

    [JsonPropertyOrder(-1)]
    public int First { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Optional { get; set; }

    [JsonIgnore]
    public int Ignored { get; set; }

    public int Twice => Id * 2;
}

public record PlainPosition(int Id, string? Name, decimal Price = 1.5m)
{
    public string? Extra { get; set; } = "none";
}

public class PlainRequired
{
    public required int Id { get; set; }
    public string? Note { get; init; } = "none";
}

public class PlainRuleRecord
{
    [Validate(RangeMin = 0, RangeMax = 100)]
    public int Score { get; set; }
}

public class PlainThrowing
{
    public int Id
    {
        get;
        set => field = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }
}

[JsonSerializable(typeof(PlainOrder))]
[JsonSerializable(typeof(PlainPosition))]
[JsonSerializable(typeof(PlainRequired))]
internal partial class PlainContext : JsonSerializerContext;

/// <summary>
/// Records without <see cref="GenerateBinderAttribute"/> are read and written by code compiled at run time once they are
/// used often enough. These tests compile it at once and hold it to the serializer's values, bytes and failures.
/// </summary>
[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public class JsonlRuntimeCompilationTests
{
    private const int RECORD_COUNT = 300;

    private static readonly string[] texts = ["", "a", "O'Brien & <b>\"x\"</b>", "中文", "line\nbreak\\", "\ud800 lone", "exactly16chars!!"];

    private static readonly string[] values =
    [
        "null", "1", "-1", "1.5", "true", "\"x\"", "\"Closed\"", "\"closed\"", "{}", "[]", "[1,2]", "[1,]", "{\"City\":\"a\",\"Zip\":1,\"x\":[{}]}",
        "[{\"Zip\":1},null]", "{\"X\":1.5,\"Y\":null}", "{\"a\":1,\"a\":2}", "\"2024-02-29\"", "\"2024-02-30\"", "\"10:11:12\"", "\"-1.10:11:12\"",
        "\"2024-02-29T10:11:12Z\"", "\"0f8fad5b-d9cb-469f-a165-70867728950e\"", "[\"a\",\"b\"]", "\"http://a.b\"", "[[1]]", "tru"
    ];

    public static TheoryData<string> OptionNames => ["default", "snake", "web", "relaxed", "stringEnum", "ignoreNull", "ignoreDefault", "disallow"];

    private static JsonSerializerOptions CreateOptions(string name)
    {
        var options = new JsonSerializerOptions(name == "web" ? JsonSerializerDefaults.Web : JsonSerializerDefaults.General);
        if (name == "snake")
            options.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        else if (name == "relaxed")
            options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        else if (name == "stringEnum")
            options.Converters.Add(new JsonStringEnumConverter());
        else if (name == "ignoreNull")
            options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        else if (name == "ignoreDefault")
            options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault;
        else if (name == "disallow")
            options.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        return options;
    }

    /// <summary>Gets metadata from reflection for which the reader and the writer are compiled already.</summary>
    private static JsonTypeInfo<T> CompileFor<T>(JsonSerializerOptions options)
    {
        options.TypeInfoResolver = new DefaultJsonTypeInfoResolver();
        options.MakeReadOnly();
        return Compile((JsonTypeInfo<T>)options.GetTypeInfo(typeof(T)));
    }

    private static JsonTypeInfo<T> Compile<T>(JsonTypeInfo<T> typeInfo)
    {
        Assert.True(JsonlSerializerBinder<T>.Create(typeInfo)!.EnsureCompiled());
        Assert.True(JsonlGeneratedWriter<T>.Create(typeInfo)!.EnsureCompiled());
        return typeInfo;
    }

    private static PlainOrder CreateOrder(Random random)
    {
        bool coin() => random.Next(2) == 0;
        string text() => texts[random.Next(texts.Length)];
        PlainAddress? address() => coin() ? null : new PlainAddress { City = text(), Zip = random.Next(-9, 9) };
        PlainPoint point() => new() { X = random.Next(100) / 8.0, Y = coin() ? null : random.Next(9) };

        return new PlainOrder
        {
            Id = random.Next(-5, 5),
            Note = coin() ? null : text(),
            Price = random.Next(1000) / 100m,
            At = new DateTime(random.NextInt64(DateTime.MaxValue.Ticks), DateTimeKind.Utc),
            Day = new DateOnly(2024, 1, 1).AddDays(random.Next(-700_000, 700_000)),
            Time = new TimeOnly(random.NextInt64(TimeOnly.MaxValue.Ticks)),
            Length = new TimeSpan(random.NextInt64(long.MinValue, long.MaxValue)),
            Key = new Guid(random.Next(), 1, 2, 3, 4, 5, 6, 7, 8, 9, 10),
            Kind = (ParityKind)random.Next(-1, 4),
            Status = (PlainStatus)random.Next(3),
            Count = coin() ? null : random.Next(3),
            OldStatus = coin() ? null : PlainStatus.Closed,
            Address = address(),
            Point = point(),
            OldPoint = coin() ? null : point(),
            Numbers = coin() ? null : [.. Enumerable.Range(0, random.Next(30))],
            Addresses = coin() ? null : [address(), address()],
            Tags = coin() ? null : coin() ? [text(), "b"] : new List<string> { "c" },
            Prices = coin() ? null : new() { [text()] = 1.50m, ["b"] = random.Next(9) },
            Link = coin() ? null : new Uri("http://example.com/?a=b&c"),
            Name = text(),
            First = random.Next(3),
            Optional = coin() ? null : text(),
            Ignored = 3
        };
    }

    private static string Describe<T>(T value) => JsonSerializer.Serialize(value);

    [Theory]
    [MemberData(nameof(OptionNames))]
    public void Write_GivesTheSerializersBytes(string optionName)
    {
        var typeInfo = CompileFor<PlainOrder>(CreateOptions(optionName));
        var random = new Random(1);
        PlainOrder[] records = [.. Enumerable.Range(0, RECORD_COUNT).Select(_ => CreateOrder(random))];

        string text = JsonlApi.WriteToText(records, typeInfo, new JsonlWriteOptions { SerializerOptions = typeInfo.Options });

        Assert.Equal(string.Join('\n', records.Select(r => JsonSerializer.Serialize(r, typeInfo))), text);
    }

    [Theory]
    [MemberData(nameof(OptionNames))]
    public void Read_GivesTheSerializersRecordOrFails(string optionName)
    {
        var typeInfo = CompileFor<PlainOrder>(CreateOptions(optionName));
        string[] names = [.. typeInfo.Properties.Select(p => JsonSerializer.Serialize(p.Name)), "\"other\"", "\"id\"", "\"\\u0049d\""];
        var random = new Random(2);
        for (int i = 0; i < RECORD_COUNT; i++)
        {
            var complete = JsonNode.Parse(JsonSerializer.Serialize(CreateOrder(random), typeInfo))!.AsObject();
            string[] shuffled = [.. complete.Select(p => p.Key)];
            random.Shuffle(shuffled);
            AssertReadsLikeSerializer(complete.ToJsonString(), typeInfo);
            AssertReadsLikeSerializer(new JsonObject(shuffled.Skip(2).Select(key => KeyValuePair.Create(key, complete[key]?.DeepClone()))).ToJsonString(), typeInfo);

            for (int j = 0; j < 10; j++)
            {
                string pair() => names[random.Next(names.Length)] + (random.Next(3) == 0 ? " : " : ":") + values[random.Next(values.Length)];
                AssertReadsLikeSerializer("{" + string.Join(random.Next(3) == 0 ? " , " : ",", Enumerable.Range(0, random.Next(4)).Select(_ => pair())) + "}", typeInfo);
            }
        }
    }

    private static void AssertReadsLikeSerializer<T>(string line, JsonTypeInfo<T> typeInfo)
        => SerializerTimeout.Retry(() => CompareWithSerializer(line, typeInfo));

    private static void CompareWithSerializer<T>(string line, JsonTypeInfo<T> typeInfo)
    {
        T? expected;
        try
        {
            expected = JsonSerializer.Deserialize(line, typeInfo);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            var actual = Assert.Throws<JsonlException>(() => JsonlApi.DeserializeRecords(line, typeInfo).ToList());
            if (SerializerTimeout.IsCauseOf(actual))
                throw actual;
            Assert.Equal(ex.GetType(), actual.InnerException!.GetType());
            return;
        }
        Assert.Equal(Describe(expected), Describe(Assert.Single(JsonlApi.DeserializeRecords(line, typeInfo))));
    }

    [Fact]
    public void SourceGeneratedMetadata_GivesTheSameResults()
    {
#if NET9_0_OR_GREATER
        var typeInfo = Compile(PlainContext.Default.PlainOrder);
#else
        // Without a link from the metadata to the members, the serializer keeps doing the work.
        var typeInfo = PlainContext.Default.PlainOrder;
#endif
        var random = new Random(3);
        for (int i = 0; i < RECORD_COUNT; i++)
        {
            PlainOrder record = CreateOrder(random);
            string line = JsonSerializer.Serialize(record, typeInfo);

            Assert.Equal(line, JsonlApi.WriteToText([record], typeInfo));
            AssertReadsLikeSerializer(line, typeInfo);
        }
    }

    [Theory]
    [InlineData("{\"Id\":1,\"Name\":\"a\",\"Price\":2.50}")]
    [InlineData("{\"Extra\":\"x\",\"Price\":2,\"Name\":null,\"Id\":1}")]
    [InlineData("{\"Id\":1,\"Name\":\"a\"}")]
    [InlineData("{\"Id\":1,\"Id\":2,\"Price\":1,\"Extra\":\"a\",\"Extra\":null}")]
    [InlineData("{\"Price\":null}")]
    [InlineData("{}")]
    public void Read_ConstructorParameters(string line)
    {
        var typeInfo = (JsonTypeInfo<PlainPosition>)JsonSerializerOptions.Default.GetTypeInfo(typeof(PlainPosition));
#if NET9_0_OR_GREATER
        typeInfo = CompileFor<PlainPosition>(new JsonSerializerOptions());
#endif

        AssertReadsLikeSerializer(line, typeInfo);
        AssertReadsLikeSerializer(line, PlainContext.Default.PlainPosition);
    }

    [Theory]
    [InlineData("{\"Id\":1,\"Note\":\"a\"}")]
    [InlineData("{\"Id\":1}")]
    [InlineData("{\"Note\":\"a\"}")]
    public void Read_RequiredMembers(string line)
        => AssertReadsLikeSerializer(line, CompileFor<PlainRequired>(new JsonSerializerOptions()));

    [Fact]
    public void Read_ThrowingSetter_ReportsTheSerializersError()
        => AssertReadsLikeSerializer("{\"Id\":-1}", CompileFor<PlainThrowing>(new JsonSerializerOptions()));

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void Rules_AreEnforcedInBothDirections(int score, bool isValid)
    {
        var typeInfo = CompileFor<PlainRuleRecord>(new JsonSerializerOptions());

        var readError = Record.Exception(() => JsonlApi.DeserializeRecords($"{{\"Score\":{score}}}", typeInfo).ToList());
        var writeError = Record.Exception(() => JsonlApi.WriteToText([new PlainRuleRecord { Score = score }], typeInfo));

        Assert.Equal(isValid, readError is null);
        Assert.Equal(isValid, writeError is null);
    }

    [Fact]
    public void ManyRecords_AreReadTheSameBeforeAndAfterCompiling()
    {
        const int COUNT = JsonlRuntimeCompilation<object>.RECORDS_BEFORE_COMPILING * 3;
        var records = Enumerable.Range(0, COUNT).Select(i => new PlainAddress { City = "city" + (i % 50), Zip = i }).ToArray();

        string text = JsonlApi.WriteToText(records);
        var read = JsonlApi.DeserializeRecords<PlainAddress>(text).ToList();

        Assert.Equal(string.Join('\n', records.Select(r => JsonSerializer.Serialize(r))), text);
        Assert.Equal(records.Select(r => (r.City, r.Zip)), read.Select(r => (r.City, r.Zip)));
    }

    [Fact]
    public void Compilation_StartsOnlyAfterEnoughRecords()
    {
        using var started = new ManualResetEventSlim();
        var compilation = new JsonlRuntimeCompilation<object>(() =>
        {
            started.Set();
            return new object();
        });

        for (int i = 1; i < JsonlRuntimeCompilation<object>.RECORDS_BEFORE_COMPILING; i++)
            Assert.Null(compilation.CountRecord());
        Assert.False(started.IsSet);

        compilation.CountRecord();
        Assert.True(started.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.True(SpinWait.SpinUntil(() => compilation.CountRecord() is not null, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void Compilation_ThatFails_LeavesTheWorkToTheSerializer()
    {
        var compilation = new JsonlRuntimeCompilation<object>(() => throw new NotSupportedException());

        Assert.Null(compilation.Compile());
        Assert.Null(compilation.CountRecord());
    }
}
