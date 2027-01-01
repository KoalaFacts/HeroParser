using System.Buffers;
using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using HeroParser.FixedWidths;
using MemoryPack;
using MiniExcelLib.Core;
using MiniExcelLib.OpenXml;
using MessagePack;
using nietras.SeparatedValues;
using Parquet.Serialization;
using RecordParser.Extensions;
using Sylvan.Data;
using CsvHelperOptions = CsvHelper.CsvReaderOptions;
using CsvHelperReader = CsvHelper.CsvReader;
using CsvHelperWriter = CsvHelper.CsvWriter;
using CsvHelperWriterOptions = CsvHelper.CsvWriterOptions;
using SpanJsonSerializer = SpanJson.JsonSerializer.Generic.Utf8;
using SylvanCsv = Sylvan.Data.Csv;
using SylvanExcel = Sylvan.Data.Excel;

namespace HeroParser.Comparisons;

internal sealed class CsvComparison<T, TShape> : RecordComparison<T, TShape>
    where T : class, new()
    where TShape : struct, IRecordShape<T>
{
    private static readonly CsvHelperOptions csvHelperRead = new() { Separator = ',', FormatProvider = CultureInfo.InvariantCulture };
    private static readonly CsvHelperWriterOptions csvHelperWrite = new() { Separator = ',', FormatProvider = CultureInfo.InvariantCulture };
    private static readonly SylvanCsv.CsvDataReaderOptions sylvanRead = new() { Delimiter = ',' };
    private static readonly SylvanCsv.CsvDataWriterOptions sylvanWrite = new() { DateTimeFormat = "yyyy-MM-dd" };

    protected override IReadOnlyList<Contender> Prepare()
    {
        foreach (var (who, write) in new (string, Action)[] { ("HeroParser", WriteHeroParser), ("Sylvan", WriteSylvan), ("Sep", WriteSep), ("HeroParser async", () => WriteHeroParserAsync().GetAwaiter().GetResult()), ("Sylvan async", () => WriteSylvanAsync().GetAwaiter().GetResult()), ("CsvHelper async", () => WriteCsvHelperAsync().GetAwaiter().GetResult()), ("CsvHelper", WriteCsvHelper) })
        {
            Data = Written(write);
            var records = new List<T>();
            foreach (var record in Csv.Read<T>().FromStream(Input()))
                records.Add(record);
            Check($"{who} CSV writer", records);
        }
        foreach (var (who, read) in new (string, Action)[] { ("HeroParser", ReadHeroParser), ("Sylvan", ReadSylvan), ("Sep", ReadSep), ("CsvHelper", ReadCsvHelper) })
            CheckLast($"{who} CSV reader", read);
        File.WriteAllBytes(DataFile, Data);
        foreach (var (who, read) in new (string, Func<Task>)[] { ("HeroParser", ReadHeroParserAsync), ("Sylvan", ReadSylvanAsync), ("Sep", ReadSepAsync), ("CsvHelper", ReadCsvHelperAsync) })
            CheckLast($"{who} CSV async reader", () => read().GetAwaiter().GetResult());

        return
        [
            new("read", "HeroParser", ReadHeroParser),
            new("read", "CsvHelper", ReadCsvHelper),
            new("read", "Sylvan", ReadSylvan),
            new("read", "Sep", ReadSep),
            new("read file async", "HeroParser", () => ReadHeroParserAsync().GetAwaiter().GetResult()),
            new("read file async", "CsvHelper", () => ReadCsvHelperAsync().GetAwaiter().GetResult()),
            new("read file async", "Sylvan", () => ReadSylvanAsync().GetAwaiter().GetResult()),
            new("read file async", "Sep", () => ReadSepAsync().GetAwaiter().GetResult()),
            new("write async", "HeroParser", () => WriteHeroParserAsync().GetAwaiter().GetResult()),
            new("write async", "CsvHelper", () => WriteCsvHelperAsync().GetAwaiter().GetResult()),
            new("write async", "Sylvan", () => WriteSylvanAsync().GetAwaiter().GetResult()),
            new("write", "HeroParser", WriteHeroParser),
            new("write", "CsvHelper", WriteCsvHelper),
            new("write", "Sylvan", WriteSylvan),
            new("write", "Sep", WriteSep),
        ];
    }

    private void ReadHeroParser()
    {
        foreach (var record in Csv.Read<T>().FromStream(Input()))
            Consume(record);
    }

    private void ReadCsvHelper()
    {
        using var reader = CsvHelperReader.Create(Input(), csvHelperRead);
        Consume(reader.GetRecords<T>());
    }

    private void ReadSylvan()
    {
        using var text = new StreamReader(Input());
        using var reader = SylvanCsv.CsvDataReader.Create(text, sylvanRead);
        while (reader.Read())
            Consume(TShape.FromSylvan(reader));
    }

    private void ReadSep()
    {
        using var reader = Sep.New(',').Reader().From(Input());
        foreach (var row in reader)
            Consume(TShape.FromSep(row));
    }

    private async Task ReadHeroParserAsync()
    {
        await foreach (var record in Csv.Read<T>().FromFileAsync(DataFile))
            Consume(record);
    }

    private async Task ReadCsvHelperAsync()
    {
        await using var file = OpenDataFile();
        using var reader = CsvHelperReader.Create(file, csvHelperRead);
        await foreach (var record in reader.GetRecordsAsync<T>())
            Consume(record);
    }

    private async Task ReadSylvanAsync()
    {
        await using var file = OpenDataFile();
        using var text = new StreamReader(file);
        await using var reader = await SylvanCsv.CsvDataReader.CreateAsync(text, sylvanRead);
        while (await reader.ReadAsync())
            Consume(TShape.FromSylvan(reader));
    }

    private async Task ReadSepAsync()
    {
        using var reader = await Sep.New(',').Reader().FromFileAsync(DataFile);
        await foreach (var row in reader)
            Consume(TShape.FromSep(row));
    }

    private Task WriteHeroParserAsync() =>
        Csv.Write<T>().WithDateTimeFormat("yyyy-MM-dd").ToStreamAsync(ResetOutput(), Records, leaveOpen: true).AsTask();

    private async Task WriteCsvHelperAsync()
    {
        await using var writer = CsvHelperWriter.Create(ResetOutput(), csvHelperWrite, true);
        await writer.WriteRecordsAsync(Records);
    }

    private async Task WriteSylvanAsync()
    {
        await using var text = new StreamWriter(ResetOutput(), leaveOpen: true);
        await using var writer = SylvanCsv.CsvDataWriter.Create(text, sylvanWrite);
        await writer.WriteAsync(Records.AsDataReader());
    }

    private void WriteHeroParser() =>
        Csv.Write<T>().WithDateTimeFormat("yyyy-MM-dd").ToStream(ResetOutput(), Records, leaveOpen: true);

    private void WriteCsvHelper()
    {
        using var writer = CsvHelperWriter.Create(ResetOutput(), csvHelperWrite, true);
        writer.WriteRecords(Records);
    }

    private void WriteSylvan()
    {
        using var text = new StreamWriter(ResetOutput(), leaveOpen: true);
        using var writer = SylvanCsv.CsvDataWriter.Create(text, sylvanWrite);
        writer.Write(Records.AsDataReader());
    }

    private void WriteSep()
    {
        using var writer = Sep.New(',').Writer().To(ResetOutput(), leaveOpen: true);
        foreach (var record in Records)
        {
            using var row = writer.NewRow();
            TShape.ToSep(row, record);
        }
    }
}

internal sealed class FixedWidthComparison<T, TShape> : RecordComparison<T, TShape>
    where T : class, new()
    where TShape : struct, IRecordShape<T>
{
    private static readonly FixedLengthReaderOptions<T> parallel = new() { Parser = TShape.RecordParserReader().Parse };
    private static readonly FixedLengthReaderOptions<T> sequential = new() { Parser = TShape.RecordParserReader().Parse, ParallelismOptions = new() { Enabled = false } };
    private static readonly ParallelismOptions parallelWrite = new() { Enabled = true, EnsureOriginalOrdering = true };
    private static readonly ParallelismOptions sequentialWrite = new() { Enabled = false };
    private readonly RecordParser.Parsers.IFixedLengthWriter<T> writer = TShape.RecordParserWriter();

    private Action<TextWriter> fileHelpersWrite = _ => { };

    protected override IReadOnlyList<Contender> Prepare()
    {
        fileHelpersWrite = TShape.FileHelpers.PrepareWrite(Records);
        foreach (var (who, write) in new (string, Action)[] { ("RecordParser", WriteRecordParser), ("RecordParser (all cores)", WriteRecordParserParallel), ("FileHelpers", WriteFileHelpers), ("HeroParser", WriteHeroParser) })
        {
            Data = Written(write);
            Check($"{who} fixed-width writer", [.. FixedWidth.Read<T>().FromStream(Input())]);
        }
        CheckLast("RecordParser fixed-width reader", ReadRecordParser);
        CheckLast("FileHelpers fixed-width reader", ReadFileHelpers);

        return
        [
            new("read", "HeroParser", ReadHeroParser),
            new("read", "RecordParser", ReadRecordParser),
            new("read", "RecordParser (all cores)", ReadRecordParserParallel),
            new("read", "FileHelpers", ReadFileHelpers),
            new("write", "HeroParser", WriteHeroParser),
            new("write", "RecordParser", WriteRecordParser),
            new("write", "RecordParser (all cores)", WriteRecordParserParallel),
            new("write", "FileHelpers", WriteFileHelpers),
        ];
    }

    private void ReadHeroParser()
    {
        foreach (var record in FixedWidth.Read<T>().FromStream(Input()))
            Consume(record);
    }

    private void ReadRecordParser()
    {
        using var text = new StreamReader(Input());
        Consume(text.ReadRecords(sequential));
    }

    private void ReadRecordParserParallel()
    {
        using var text = new StreamReader(Input());
        Consume(text.ReadRecords(parallel));
    }

    private void WriteHeroParser() =>
        FixedWidth.Write<T>().WithDateTimeFormat("yyyy-MM-dd").WithNewLine("\n").ToStream(ResetOutput(), Records, leaveOpen: true);

    private void WriteRecordParser()
    {
        using var text = new StreamWriter(ResetOutput(), leaveOpen: true) { NewLine = "\n" };
        text.WriteRecords(Records, writer.TryFormat, sequentialWrite);
    }

    private void WriteRecordParserParallel()
    {
        using var text = new StreamWriter(ResetOutput(), leaveOpen: true) { NewLine = "\n" };
        text.WriteRecords(Records, writer.TryFormat, parallelWrite);
    }

    private void ReadFileHelpers()
    {
        using var text = new StreamReader(Input());
        TShape.FileHelpers.Read(text, Consume);
    }

    private void WriteFileHelpers()
    {
        using var text = new StreamWriter(ResetOutput(), leaveOpen: true) { NewLine = "\n" };
        fileHelpersWrite(text);
    }
}

internal sealed class HtbComparison<T, TShape> : RecordComparison<T, TShape>
    where T : class, new()
    where TShape : struct, IRecordShape<T>
{
    private byte[] memoryPack = [];
    private byte[] messagePack = [];
    private byte[] parquet = [];

    protected override IReadOnlyList<Contender> Prepare()
    {
        Data = Htb.WriteToBytes(Records);
        memoryPack = MemoryPackSerializer.Serialize(Records);
        messagePack = MessagePackSerializer.Serialize(Records);
        parquet = Written(WriteParquet);
        CheckLast("Parquet.Net", ReadParquet);
        Check("HTB", [.. Htb.Read<T>().FromStream(Input())]);
        Check("MemoryPack", MemoryPackSerializer.Deserialize<T[]>(memoryPack)!);
        Check("MessagePack", MessagePackSerializer.Deserialize<T[]>(messagePack));

        return
        [
            new("read", "HeroParser", () => { foreach (var record in Htb.Read<T>().FromStream(Input())) Consume(record); }),
            new("read", "MemoryPack", () => Consume(MemoryPackSerializer.Deserialize<T[]>(memoryPack)!)),
            new("read", "MessagePack", () => Consume(MessagePackSerializer.Deserialize<T[]>(messagePack))),
            new("write", "HeroParser", () => Htb.WriteToBytes(Records)),
            new("write", "MemoryPack", () => MemoryPackSerializer.Serialize(Records)),
            new("write", "MessagePack", () => MessagePackSerializer.Serialize(Records)),
            // A compressed column format: it does more work and makes smaller files.
            new("read", "Parquet.Net", ReadParquet),
            new("write", "Parquet.Net", WriteParquet),
        ];
    }

    private void ReadParquet()
    {
        using var input = new MemoryStream(parquet, writable: false);
        Consume(ParquetSerializer.DeserializeAsync<T>(input).GetAwaiter().GetResult().Data);
    }

    private void WriteParquet() => ParquetSerializer.SerializeAsync(Records, ResetOutput()).GetAwaiter().GetResult();
}

internal sealed class JsonlComparison<T, TShape> : RecordComparison<T, TShape>
    where T : class, new()
    where TShape : struct, IRecordShape<T>
{
    protected override IReadOnlyList<Contender> Prepare()
    {
        foreach (var (who, write) in new (string, Action)[] { ("HeroParser", WriteHeroParser), ("SpanJson", WriteSpanJson), ("System.Text.Json", WriteSystemTextJson) })
        {
            Data = Written(write);
            Check($"{who} JSONL writer", [.. Jsonl.Read<T>().FromStream(Input())]);
        }
        foreach (var (who, read) in new (string, Action)[] { ("SpanJson", ReadSpanJson), ("System.Text.Json", ReadSystemTextJson) })
            CheckLast($"{who} JSONL reader", read);
        File.WriteAllBytes(DataFile, Data);
        foreach (var (who, read) in new (string, Func<Task>)[] { ("HeroParser", ReadHeroParserAsync), ("SpanJson", ReadSpanJsonAsync), ("System.Text.Json", ReadSystemTextJsonAsync) })
            CheckLast($"{who} JSONL async reader", () => read().GetAwaiter().GetResult());

        return
        [
            new("read", "HeroParser", ReadHeroParser),
            new("read", "SpanJson", ReadSpanJson),
            new("read", "System.Text.Json", ReadSystemTextJson),
            new("read file async", "HeroParser", () => ReadHeroParserAsync().GetAwaiter().GetResult()),
            new("read file async", "SpanJson", () => ReadSpanJsonAsync().GetAwaiter().GetResult()),
            new("read file async", "System.Text.Json", () => ReadSystemTextJsonAsync().GetAwaiter().GetResult()),
            new("write", "HeroParser", WriteHeroParser),
            new("write", "SpanJson", WriteSpanJson),
            new("write", "System.Text.Json", WriteSystemTextJson),
        ];
    }

    private void ReadHeroParser()
    {
        foreach (var record in Jsonl.Read<T>().FromStream(Input()))
            Consume(record);
    }

    // SpanJson and System.Text.Json parse one value at a time, so the lines are split for them.
    private void ReadSpanJson()
    {
        foreach (var line in Lines(Data))
            Consume(SpanJsonSerializer.Deserialize<T>(Data.AsSpan(line)));
    }

    private void ReadSystemTextJson()
    {
        foreach (var line in Lines(Data))
            Consume(JsonSerializer.Deserialize(Data.AsSpan(line), TShape.Json)!);
    }

    private async Task ReadHeroParserAsync()
    {
        await foreach (var record in Jsonl.Read<T>().FromFileAsync(DataFile))
            Consume(record);
    }

    private async Task ReadSpanJsonAsync()
    {
        byte[] data = await File.ReadAllBytesAsync(DataFile);
        foreach (var line in Lines(data))
            Consume(SpanJsonSerializer.Deserialize<T>(data.AsSpan(line)));
    }

    private async Task ReadSystemTextJsonAsync()
    {
        await using var file = OpenDataFile();
        await foreach (var record in JsonSerializer.DeserializeAsyncEnumerable(file, TShape.Json, topLevelValues: true))
            Consume(record!);
    }

    private void WriteHeroParser() => Jsonl.Write<T>().ToStream(ResetOutput(), Records, TShape.Json, leaveOpen: true);

    private void WriteSpanJson()
    {
        var output = ResetOutput();
        foreach (var record in Records)
        {
            var line = SpanJsonSerializer.SerializeToArrayPool(record);
            output.Write(line);
            ArrayPool<byte>.Shared.Return(line.Array!);
            output.WriteByte((byte)'\n');
        }
    }

    private void WriteSystemTextJson()
    {
        var output = ResetOutput();
        foreach (var record in Records)
        {
            JsonSerializer.Serialize(output, record, TShape.Json);
            output.WriteByte((byte)'\n');
        }
    }
}

internal sealed class ExcelComparison<T, TShape> : RecordComparison<T, TShape>
    where T : class, new()
    where TShape : struct, IRecordShape<T>
{
    private static readonly OpenXmlImporter miniExcelRead = MiniExcelLib.MiniExcelV2.Importers.GetOpenXmlImporter();
    private static readonly OpenXmlExporter miniExcelWrite = MiniExcelLib.MiniExcelV2.Exporters.GetOpenXmlExporter();
    private static readonly SylvanExcel.ExcelDataWriterOptions keepOpen = new() { OwnsStream = false };

    protected override IReadOnlyList<Contender> Prepare()
    {
        foreach (var (who, write) in new (string, Action)[] { ("HeroParser", WriteHeroParser), ("Sylvan", WriteSylvan), ("MiniExcel", WriteMiniExcel), ("ClosedXML", WriteClosedXml) })
        {
            Data = Written(write);
            Check($"{who} Excel writer", Excel.Read<T>().FromStream(Input()), rounded: true);
        }

        // ClosedXML wrote the file that is read, so no fast reader reads its own output.
        foreach (var (who, read) in new (string, Action)[] { ("HeroParser", ReadHeroParser), ("Sylvan", ReadSylvan), ("ExcelDataReader", ReadExcelDataReader), ("MiniExcel", ReadMiniExcel), ("ClosedXML", ReadClosedXml) })
            CheckLast($"{who} Excel reader", read, rounded: true);

        return
        [
            new("read", "HeroParser", ReadHeroParser),
            new("read", "Sylvan", ReadSylvan),
            new("read", "ExcelDataReader", ReadExcelDataReader),
            new("read", "MiniExcel", ReadMiniExcel),
            new("read", "ClosedXML", ReadClosedXml),
            new("write", "HeroParser", WriteHeroParser),
            new("write", "Sylvan", WriteSylvan),
            new("write", "MiniExcel", WriteMiniExcel),
            new("write", "ClosedXML", WriteClosedXml),
        ];
    }

    private void ReadHeroParser() => Consume(Excel.Read<T>().FromStream(Input()));

    private void ReadSylvan()
    {
        using var reader = SylvanExcel.ExcelDataReader.Create(Input(), SylvanExcel.ExcelWorkbookType.ExcelXml);
        while (reader.Read())
            Consume(TShape.FromSylvan(reader));
    }

    private void WriteHeroParser() => Excel.Write<T>().ToStream(ResetOutput(), Records, leaveOpen: true);

    private void WriteSylvan()
    {
        using var writer = SylvanExcel.ExcelDataWriter.Create(ResetOutput(), SylvanExcel.ExcelWorkbookType.ExcelXml, keepOpen);
        writer.Write(Records.AsDataReader());
    }

    private void ReadExcelDataReader()
    {
        using var reader = ExcelDataReader.ExcelReaderFactory.CreateOpenXmlReader(Input());
        reader.Read();
        while (reader.Read())
            Consume(TShape.FromExcelDataReader(reader));
    }

    private void ReadMiniExcel() => Consume(miniExcelRead.Query<T>(Input()));

    private void WriteMiniExcel() => miniExcelWrite.Export(ResetOutput(), Records);

    private void ReadClosedXml()
    {
        using var workbook = new XLWorkbook(Input());
        foreach (var row in workbook.Worksheet(1).RowsUsed().Skip(1))
            Consume(TShape.FromClosedXml(row));
    }

    private void WriteClosedXml()
    {
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("Sheet1").Cell(1, 1).InsertTable(Records, false);
        workbook.SaveAs(ResetOutput());
    }
}
