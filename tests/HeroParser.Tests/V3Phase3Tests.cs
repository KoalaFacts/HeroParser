using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Reading;
using HeroParser.JsonLines.Writing;
using HeroParser.Mapping;
using HeroParser.SeparatedValues.Core;
using HeroParser.Validation;
using Xunit;

namespace HeroParser.Tests;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed partial class V3Phase3Tests
{
    public sealed class AotItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    [JsonSerializable(typeof(AotItem))]
    internal sealed partial class AotItemJsonContext : JsonSerializerContext;

    public sealed class MappedCsvItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    public sealed class PlainValidatedItem
    {
        [Validate(NotEmpty = true)]
        public string Name { get; set; } = "";
    }

    [Fact]
    public void JsonlAotBuilders_HaveNoRequiresAttributes_AndValidateNulls()
    {
        Assert.Throws<ArgumentNullException>(() => Jsonl.Read<AotItem>(null!));
        Assert.Throws<ArgumentNullException>(() => Jsonl.Write<AotItem>(null!));

        foreach (Type type in new[] { typeof(JsonlAotRecordReaderBuilder<AotItem>), typeof(JsonlAotWriterBuilder<AotItem>) })
        {
            MethodInfo[] methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
            foreach (MethodInfo method in methods)
            {
                Assert.Null(method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
                Assert.Null(method.GetCustomAttribute<RequiresDynamicCodeAttribute>());
            }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlAotRecordReaderBuilder_SupportsOptionsBeforeAndAfterWithTypeInfo_AcrossAllTerminals()
    {
        var ct = TestContext.Current.CancellationToken;
        var typeInfo = AotItemJsonContext.Default.AotItem;
        const string jsonl = """
            {"Id":1,"Name":"One"}

            {"Id":2,"Name":"Two"}
            {"Id":3,"Name":"Three"}
            """;

        // 1. Direct entry Jsonl.Read(typeInfo)
        List<AotItem> direct = [.. Jsonl.Read(typeInfo).SkipRows(1).WithMaxRows(2).FromText(jsonl)];
        Assert.Equal(2, direct.Count);
        Assert.Equal("Two", direct[0].Name);
        Assert.Equal("Three", direct[1].Name);

        // 2. Options configured BEFORE WithTypeInfo propagate to JsonlAotRecordReaderBuilder<T>
        JsonlAotRecordReaderBuilder<AotItem> aotReader = Jsonl.Read<AotItem>()
            .SkipEmptyLines(true)
            .SkipRows(1)
            .WithMaxRows(2)
            .WithTypeInfo(typeInfo);
        Assert.IsType<JsonlAotRecordReaderBuilder<AotItem>>(aotReader);

        List<AotItem> fromText = [.. aotReader.FromText(jsonl)];
        Assert.Equal(2, fromText.Count);
        Assert.Equal(2, fromText[0].Id);

        // MaxRowCount limit configured before WithTypeInfo enforces DoS cap
        Assert.Throws<JsonlException>(() =>
            Jsonl.Read<AotItem>().SkipRows(1).WithMaxRows(1).WithTypeInfo(typeInfo).FromText(jsonl).ToList());

        string tempFile = Path.Combine(Path.GetTempPath(), $"hero-v3p3-{Guid.NewGuid():N}.jsonl");
        try
        {
            await File.WriteAllTextAsync(tempFile, jsonl, Encoding.UTF8, ct);

            // 3. FromFile + FromFileAsync
            List<AotItem> fromFile;
            using (var fileReader = Jsonl.Read(typeInfo).SkipRows(1).WithMaxRows(2).FromFile(tempFile))
            {
                fromFile = [.. fileReader];
            }
            Assert.Equal(2, fromFile.Count);

            List<AotItem> fromFileAsync = [];
            await foreach (AotItem item in Jsonl.Read(typeInfo).SkipRows(1).WithMaxRows(2).FromFileAsync(tempFile, ct))
            {
                fromFileAsync.Add(item);
            }
            Assert.Equal(2, fromFileAsync.Count);

            // 4. FromStream + FromStreamAsync + leaveOpen
            byte[] utf8 = Encoding.UTF8.GetBytes(jsonl);
            using var msSync = new MemoryStream(utf8, writable: false);
            using (var streamReader = Jsonl.Read(typeInfo).WithMaxRows(3).FromStream(msSync, leaveOpen: true))
            {
                Assert.Equal(3, streamReader.Count());
            }
            Assert.True(msSync.CanRead);

            using var msAsync = new MemoryStream(utf8, writable: false);
            List<AotItem> streamAsync = [];
            await foreach (AotItem item in Jsonl.Read(typeInfo).WithValidationMode(ValidationMode.Lenient).FromStreamAsync(msAsync, leaveOpen: true, ct))
            {
                streamAsync.Add(item);
            }
            Assert.Equal(3, streamAsync.Count);
            Assert.True(msAsync.CanRead);

            // 5. FromPipeReaderAsync
            using var msPipe = new MemoryStream(utf8, writable: false);
            var pipe = PipeReader.Create(msPipe);
            List<AotItem> pipeItems = [];
            await foreach (AotItem item in Jsonl.Read(typeInfo).SkipRows(2).FromPipeReaderAsync(pipe, ct))
            {
                pipeItems.Add(item);
            }
            Assert.Single(pipeItems);
            Assert.Equal(3, pipeItems[0].Id);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlAotWriterBuilder_SupportsOptionsBeforeAndAfterWithTypeInfo_AcrossAllTerminals()
    {
        var ct = TestContext.Current.CancellationToken;
        var typeInfo = AotItemJsonContext.Default.AotItem;
        AotItem[] items =
        [
            new() { Id = 1, Name = "Alpha" },
            new() { Id = 2, Name = "Beta" }
        ];

        static async IAsyncEnumerable<AotItem> AsAsync(
            AotItem[] source,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
        {
            await Task.Yield();
            foreach (AotItem item in source)
            {
                token.ThrowIfCancellationRequested();
                yield return item;
            }
        }

        // 1. Direct entry Jsonl.Write(typeInfo)
        string textDirect = Jsonl.Write(typeInfo).WithNewLine("\r\n").WithFinalNewline().ToText(items);
        Assert.Equal("{\"Id\":1,\"Name\":\"Alpha\"}\r\n{\"Id\":2,\"Name\":\"Beta\"}\r\n", textDirect);

        // 2. Options configured BEFORE WithTypeInfo propagate to JsonlAotWriterBuilder<T>
        JsonlAotWriterBuilder<AotItem> aotWriter = Jsonl.Write<AotItem>()
            .WithFinalNewline(true)
            .WithTypeInfo(typeInfo)
            .WithMaxRows(2);
        Assert.IsType<JsonlAotWriterBuilder<AotItem>>(aotWriter);

        // 3. ToStream + ToStreamAsync (IEnumerable and IAsyncEnumerable)
        using var ms = new MemoryStream();
        aotWriter.ToStream(ms, items, leaveOpen: true);
        Assert.True(ms.CanRead);
        Assert.Contains("\"Beta\"", Encoding.UTF8.GetString(ms.ToArray()), StringComparison.Ordinal);

        using var msAsyncEnum = new MemoryStream();
        await Jsonl.Write(typeInfo).ToStreamAsync(msAsyncEnum, items, leaveOpen: true, ct);
        Assert.True(msAsyncEnum.CanRead);

        using var msAsyncSeq = new MemoryStream();
        await Jsonl.Write(typeInfo).ToStreamAsync(msAsyncSeq, AsAsync(items, ct), leaveOpen: true, ct);
        Assert.Contains("\"Alpha\"", Encoding.UTF8.GetString(msAsyncSeq.ToArray()), StringComparison.Ordinal);

        // 4. ToFile + ToFileAsync (IEnumerable and IAsyncEnumerable)
        string file1 = Path.Combine(Path.GetTempPath(), $"hero-v3p3-w1-{Guid.NewGuid():N}.jsonl");
        string file2 = Path.Combine(Path.GetTempPath(), $"hero-v3p3-w2-{Guid.NewGuid():N}.jsonl");
        string file3 = Path.Combine(Path.GetTempPath(), $"hero-v3p3-w3-{Guid.NewGuid():N}.jsonl");
        try
        {
            Jsonl.Write(typeInfo).ToFile(file1, items);
            await Jsonl.Write(typeInfo).ToFileAsync(file2, items, ct);
            await Jsonl.Write(typeInfo).ToFileAsync(file3, AsAsync(items, ct), ct);

            string expected = File.ReadAllText(file1);
            Assert.Equal(expected, File.ReadAllText(file2));
            Assert.Equal(expected, File.ReadAllText(file3));
        }
        finally
        {
            foreach (string f in new[] { file1, file2, file3 })
            {
                if (File.Exists(f)) File.Delete(f);
            }
        }
    }

    [Fact]
    public void CsvOutByteArrayRemoval_UnifiesFileStreamAndSpanApis_WithAndWithoutMaps()
    {
        const string csv = "ColId,ColName\r\n10,Alice\r\n20,Bob\r\n";
        byte[] bomPrefixedUtf8 = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(csv)];
        byte[] utf16Bom = [0xFF, 0xFE, (byte)'a', 0x00];

        var map = new TabularMap<MappedCsvItem>()
            .Map(r => r.Id, c => c.Name("ColId"))
            .Map(r => r.Name, c => c.Name("ColName"));

        string tempFile = Path.Combine(Path.GetTempPath(), $"hero-v3p3-csv-{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllBytes(tempFile, bomPrefixedUtf8);

            // 1. Static row readers without out byte[] + UTF-8 BOM stripped
            using (var staticFile = Csv.ReadFromFile(tempFile))
            {
                Assert.True(staticFile.MoveNext());
                Assert.Equal("ColId", staticFile.Current.GetString(0));
            }

            using (var staticMs = new MemoryStream(bomPrefixedUtf8, writable: false))
            using (var staticStream = Csv.ReadFromStream(staticMs, leaveOpen: true))
            {
                Assert.True(staticStream.MoveNext());
                Assert.Equal("ColId", staticStream.Current.GetString(0));
                Assert.True(staticMs.CanRead);
            }

            // 2. Non-generic CsvRowReaderBuilder without out byte[] + FromUtf8Span
            using (var rowFile = Csv.Read().FromFile(tempFile))
            {
                Assert.True(rowFile.MoveNext());
                Assert.Equal("ColId", rowFile.Current.GetString(0));
            }

            using (var rowSpan = Csv.Read().FromUtf8Span(bomPrefixedUtf8))
            {
                Assert.True(rowSpan.MoveNext());
                Assert.Equal("ColId", rowSpan.Current.GetString(0));
            }

            // 3. Generic CsvRecordReaderBuilder<T> unified FromFile/FromStream WITH fluent TabularMap<T>
            List<MappedCsvItem> mappedFromFile = [.. Csv.Read<MappedCsvItem>().WithMap(map).FromFile(tempFile)];
            Assert.Equal(2, mappedFromFile.Count);
            Assert.Equal(10, mappedFromFile[0].Id);
            Assert.Equal("Bob", mappedFromFile[1].Name);

            using (var mappedMs = new MemoryStream(bomPrefixedUtf8, writable: false))
            {
                List<MappedCsvItem> mappedFromStream = [.. Csv.Read<MappedCsvItem>().WithMap(map).FromStream(mappedMs, leaveOpen: true)];
                Assert.Equal(2, mappedFromStream.Count);
                Assert.True(mappedMs.CanRead);
            }

            // 4. Generic CsvRecordReaderBuilder<T> unified FromFile/FromStream WITHOUT fluent map (generated binder)
            string binderCsv = "Id,Name\r\n10,Alice\r\n20,Bob\r\n";
            File.WriteAllText(tempFile, binderCsv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            List<CsvRecordReaderTests_GeneratedRow> generatedFromFile = [.. Csv.Read<CsvRecordReaderTests_GeneratedRow>().FromFile(tempFile)];
            Assert.Equal(2, generatedFromFile.Count);
            Assert.Equal("Alice", generatedFromFile[0].Name);

            using (var genMs = new MemoryStream(Encoding.UTF8.GetBytes(binderCsv), writable: false))
            {
                List<CsvRecordReaderTests_GeneratedRow> generatedFromStream = [.. Csv.Read<CsvRecordReaderTests_GeneratedRow>().FromStream(genMs, leaveOpen: true)];
                Assert.Equal(2, generatedFromStream.Count);
                Assert.True(genMs.CanRead);
            }

            // 5. FromUtf8Span on CsvRecordReaderBuilder<T> works for generated types and rejects fluent maps
            List<CsvRecordReaderTests_GeneratedRow> generatedFromSpan = [.. Csv.Read<CsvRecordReaderTests_GeneratedRow>().FromUtf8Span(Encoding.UTF8.GetBytes(binderCsv))];
            Assert.Equal(2, generatedFromSpan.Count);
            Assert.Throws<NotSupportedException>(() => Csv.Read<MappedCsvItem>().WithMap(map).FromUtf8Span(Encoding.UTF8.GetBytes(csv)));

            // 6. UTF-16 BOM rejected cleanly on buffered stream/file paths
            using var utf16Ms = new MemoryStream(utf16Bom, writable: false);
            Assert.Throws<CsvException>(() => Csv.ReadFromStream(utf16Ms));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task JsonlRecordReaderBuilder_FreshJsonSerializerOptions_EnforcesValidationOnAsyncReflectionReads()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] invalidJsonl = Encoding.UTF8.GetBytes("{\"Name\":\"\"}\n");
        using var ms = new MemoryStream(invalidJsonl, writable: false);

        var ex = await Assert.ThrowsAsync<ValidationException>(async () =>
        {
            await foreach (var _ in Jsonl.Read<PlainValidatedItem>()
                .WithJsonOptions(new JsonSerializerOptions())
                .FromStreamAsync(ms, leaveOpen: true, cancellationToken: ct))
            {
            }
        });

        Assert.Contains(ex.Errors, error => error.PropertyName == nameof(PlainValidatedItem.Name) && error.Rule == "NotEmpty");
    }
}

[GenerateBinder]
public sealed class CsvRecordReaderTests_GeneratedRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}
