using System.Globalization;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Mapping;
using HeroParser.JsonLines.Reading;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Records;
using System.IO.Pipelines;
using System.Text;

namespace HeroParser.Benchmarks;

[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, iterationCount: 5, warmupCount: 3)]
public class CsvPipeReaderBenchmarks
{
    private byte[] csvUtf8 = null!;
    private CsvReadOptions options = null!;

    [Params(10_000, 100_000)]
    public int Rows { get; set; }

    [Params(4, 8)]
    public int Columns { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        csvUtf8 = Encoding.UTF8.GetBytes(GenerateCsv(Rows, Columns));
        options = new CsvReadOptions
        {
            MaxColumnCount = Columns + 4,
            MaxRowCount = Rows + 100
        };
    }

    [Benchmark(Baseline = true)]
    public int ParseFromByteSpan()
    {
        using var reader = Csv.ReadFromByteSpan(csvUtf8, options);
        int total = 0;
        foreach (var row in reader)
        {
            total += row.ColumnCount;
        }
        return total;
    }

    [Benchmark]
    public async Task<int> ParseFromPipeReader()
    {
        using var stream = new MemoryStream(csvUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        int total = 0;
        await foreach (var row in Csv.ReadFromPipeReaderAsync(reader, options))
        {
            total += row.ColumnCount;
        }

        return total;
    }

    [Benchmark]
    public async Task<int> ParseFromPipeReader_BlockBatch()
    {
        using var stream = new MemoryStream(csvUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        int total = 0;
        await foreach (var block in Csv.ReadFromPipeReaderBlocksAsync(reader, options))
        {
            foreach (var row in block.Span)
                total += row.ColumnCount;
        }

        return total;
    }

    [Benchmark]
    public async Task<int> ParseFromPipeSequenceReader()
    {
        using var stream = new MemoryStream(csvUtf8, writable: false);
        var pipeReader = PipeReader.Create(stream);
        await using var reader = Csv.CreatePipeSequenceReader(pipeReader, options);

        int total = 0;
        while (await reader.MoveNextAsync())
        {
            total += reader.Current.ColumnCount;
        }

        return total;
    }

    [Benchmark]
    public async Task<int> ParseFromPipeSequenceReader_Batch()
    {
        using var stream = new MemoryStream(csvUtf8, writable: false);
        var pipeReader = PipeReader.Create(stream);
        await using var reader = Csv.CreatePipeSequenceReader(pipeReader, options);

        int total = 0;
        while (await reader.MoveNextAsync())
        {
            foreach (var row in reader.CurrentBatch)
            {
                total += row.ColumnCount;
            }
        }

        return total;
    }

    private static string GenerateCsv(int rows, int columns)
    {
        var sb = new StringBuilder();
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < columns; c++)
            {
                if (c > 0)
                {
                    sb.Append(',');
                }

                sb.Append($"val{r}_{c}");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }
}

[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, iterationCount: 5, warmupCount: 3)]
public class CsvTypedPipeReaderBenchmarks
{
    private string csvData = null!;
    private byte[] csvUtf8 = null!;
    private CsvReadOptions parserOptions = null!;
    private CsvRecordOptions recordOptions = null!;

    [Params(10_000, 100_000)]
    public int Rows { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        csvData = GenerateTypedCsv(Rows);
        csvUtf8 = Encoding.UTF8.GetBytes(csvData);
        parserOptions = new CsvReadOptions
        {
            MaxColumnCount = 4,
            MaxRowCount = Rows + 100
        };
        recordOptions = new CsvRecordOptions
        {
            HasHeaderRow = true
        };
    }

    [Benchmark(Baseline = true)]
    public int BindFromText()
    {
        using var reader = Csv.DeserializeRecords<CsvTypedPipeRecord>(csvData, recordOptions, parserOptions);
        int total = 0;
        foreach (var record in reader)
        {
            total += record.Age + record.Name.Length;
        }

        return total;
    }

    [Benchmark]
    public async Task<int> BindFromPipeReader_Static()
    {
        using var stream = new MemoryStream(csvUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        int total = 0;
        await foreach (var record in Csv.DeserializeRecordsAsync<CsvTypedPipeRecord>(reader, recordOptions, parserOptions))
        {
            total += record.Age + record.Name.Length;
        }

        return total;
    }

    [Benchmark]
    public async Task<int> BindFromPipeReader_Builder()
    {
        using var stream = new MemoryStream(csvUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        int total = 0;
        await foreach (var record in Csv.Read<CsvTypedPipeRecord>()
            .WithMaxRows(Rows + 100)
            .FromPipeReaderAsync(reader))
        {
            total += record.Age + record.Name.Length;
        }

        return total;
    }

    private static string GenerateTypedCsv(int rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Name,Age");
        for (int i = 1; i <= rows; i++)
        {
            sb.Append("Name");
            sb.Append(i);
            sb.Append(',');
            sb.Append(i % 100);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    [GenerateBinder]
    public sealed class CsvTypedPipeRecord
    {
        public string Name { get; set; } = string.Empty;

        public int Age { get; set; }
    }
}

[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, iterationCount: 5, warmupCount: 3)]
public class FixedWidthPipeReaderBenchmarks
{
    private byte[] fixedWidthUtf8 = null!;
    private FixedWidthReadOptions options = null!;

    [Params(10_000, 100_000)]
    public int Rows { get; set; }

    [Params(4, 8)]
    public int Fields { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        fixedWidthUtf8 = Encoding.UTF8.GetBytes(GenerateFixedWidthData(Rows, Fields));
        options = new FixedWidthReadOptions
        {
            MaxRecordCount = Rows + 100
        };
    }

    [Benchmark(Baseline = true)]
    public int ParseFromUtf8ByteSpan()
    {
        int total = 0;
        foreach (var row in FixedWidth.ReadFromUtf8ByteSpan(fixedWidthUtf8, options))
        {
            total += row.GetField(0, 10).Length;
        }
        return total;
    }

    [Benchmark]
    public async Task<int> ParseFromPipeReader()
    {
        using var stream = new MemoryStream(fixedWidthUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        int total = 0;
        await foreach (var row in FixedWidth.ReadFromPipeReaderAsync(reader, options))
        {
            total += row.GetField(0, 10).Length;
        }

        return total;
    }

    private static string GenerateFixedWidthData(int rows, int fields)
    {
        var sb = new StringBuilder();
        for (int r = 0; r < rows; r++)
        {
            for (int f = 0; f < fields; f++)
            {
                AppendFixedWidth(sb, $"F{f}_{r}", 10);
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void AppendFixedWidth(StringBuilder sb, string value, int width)
    {
        if (value.Length >= width)
        {
            sb.Append(value, 0, width);
            return;
        }

        sb.Append(value);
        sb.Append(' ', width - value.Length);
    }
}

[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, iterationCount: 5, warmupCount: 3)]
public class FixedWidthTypedPipeReaderBenchmarks
{
    private string fixedWidthData = null!;
    private byte[] fixedWidthUtf8 = null!;
    private FixedWidthReadOptions options = null!;
    private TypedPipeMappedRecordMap map = null!;

    [Params(10_000, 100_000)]
    public int Rows { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        fixedWidthData = GenerateTypedData(Rows);
        fixedWidthUtf8 = Encoding.UTF8.GetBytes(fixedWidthData);
        options = new FixedWidthReadOptions
        {
            MaxRecordCount = Rows + 100
        };
        map = new TypedPipeMappedRecordMap();
        ValidateFixtureRows();
    }

    [Benchmark(Baseline = true)]
    public long BindFromText_SourceGenerated()
    {
        long total = 0;
        foreach (var record in FixedWidth.Read<TypedPipeRecord>().FromText(fixedWidthData))
        {
            total += record.Id + record.Name.Length;
        }
        return total;
    }

    [Benchmark]
    public async Task<long> BindFromPipeReader_Static()
    {
        using var stream = new MemoryStream(fixedWidthUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        long total = 0;
        await foreach (var record in FixedWidth.DeserializeRecordsAsync<TypedPipeRecord>(reader, options))
        {
            total += record.Id + record.Name.Length;
        }

        return total;
    }

    [Benchmark]
    public async Task<long> BindFromPipeReader_Builder()
    {
        using var stream = new MemoryStream(fixedWidthUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        long total = 0;
        await foreach (var record in FixedWidth.Read<TypedPipeRecord>()
            .WithMaxRows(Rows + 100)
            .FromPipeReaderAsync(reader))
        {
            total += record.Id + record.Name.Length;
        }

        return total;
    }

    [Benchmark]
    public async Task<long> BindFromPipeReader_BuilderWithMap()
    {
        using var stream = new MemoryStream(fixedWidthUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        long total = 0;
        await foreach (var record in FixedWidth.Read<TypedPipeMappedRecord>()
            .WithMaxRows(Rows + 100)
            .WithMap(map)
            .FromPipeReaderAsync(reader))
        {
            total += record.Id + record.Name.Length;
        }

        return total;
    }

    private void ValidateFixtureRows()
    {
        // Every ID must remain inside its six-character slot. D4 was only a
        // minimum width: 10000+ pushed digits into the following Name field,
        // corrupting a large majority of the 100,000-row benchmark fixture.
        int count = 0;
        foreach (var record in FixedWidth.Read<TypedPipeRecord>().FromText(fixedWidthData))
        {
            count++;
            if (count > Rows || record.Id != count ||
                !string.Equals(record.Name, $"N{count:D6}", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Fixed-width benchmark fixture mismatch at row {count}; expected complete ID and Name.");
            }
        }

        if (count != Rows)
            throw new InvalidOperationException($"Fixed-width benchmark fixture had {count} rows, expected {Rows}.");
    }

    private static string GenerateTypedData(int rows)
    {
        var sb = new StringBuilder();
        for (int i = 1; i <= rows; i++)
        {
            sb.Append($"{i:D6}");
            AppendFixedWidth(sb, $"N{i:D6}", 7);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void AppendFixedWidth(StringBuilder sb, string value, int width)
    {
        if (value.Length >= width)
        {
            sb.Append(value, 0, width);
            return;
        }

        sb.Append(value);
        sb.Append(' ', width - value.Length);
    }

    [GenerateBinder]
    public class TypedPipeRecord
    {
        [PositionalMap(Start = 0, Length = 6, Alignment = FieldAlignment.Right, PadChar = '0')]
        public int Id { get; set; }

        [PositionalMap(Start = 6, Length = 7)]
        public string Name { get; set; } = string.Empty;
    }

    public class TypedPipeMappedRecord
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public class TypedPipeMappedRecordMap : FixedWidthMap<TypedPipeMappedRecord>
    {
        public TypedPipeMappedRecordMap()
        {
            Map(x => x.Id, c => c.Start(0).Length(6).PadChar('0').Alignment(FieldAlignment.Right));
            Map(x => x.Name, c => c.Start(6).Length(7));
        }
    }
}

[MemoryDiagnoser]
[SimpleJob(RunStrategy.Throughput, iterationCount: 5, warmupCount: 3)]
public class JsonlPipeReaderBenchmarks
{
    private byte[] jsonlUtf8 = null!;
    private JsonlReadOptions options = null!;
    private long expectedPayloadBytes;

    [Params(10_000, 100_000)]
    public int Rows { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var sb = new StringBuilder(Rows * 72);
        long bytes = 0;
        for (int i = 0; i < Rows; i++)
        {
            string line = string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"id\":{i},\"name\":\"customer-{i}\",\"amount\":{i * 1.5m},\"active\":{(i % 2 == 0 ? "true" : "false")}}}");
            sb.Append(line).Append('\n');
            bytes += Encoding.UTF8.GetByteCount(line);
        }

        jsonlUtf8 = Encoding.UTF8.GetBytes(sb.ToString());
        expectedPayloadBytes = bytes;
        options = new JsonlReadOptions
        {
            MaxRowCount = Rows + 100
        };

        if (ParseFromStream() != expectedPayloadBytes)
        {
            throw new InvalidOperationException("JSONL pipe benchmark fixture byte count mismatch.");
        }
    }

    [Benchmark(Baseline = true)]
    public long ParseFromStream()
    {
        using var stream = new MemoryStream(jsonlUtf8, writable: false);
        using var reader = new JsonlLineReader(stream, options, leaveOpen: true);

        long total = 0;
        while (reader.TryReadLine(out var line, out _))
        {
            total += line.Length;
        }

        return total;
    }

    [Benchmark]
    public async Task<long> ParseFromPipeReader()
    {
        using var stream = new MemoryStream(jsonlUtf8, writable: false);
        var reader = PipeReader.Create(stream);

        long total = 0;
        await foreach (var line in Jsonl.ReadLinesAsync(reader, options))
        {
            total += line.Utf8.Length;
        }

        return total;
    }
}
