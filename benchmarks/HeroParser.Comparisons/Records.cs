using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ClosedXML.Excel;
using CsvHelper;
using ExcelDataReader;
using FileHelpers;
using HeroParser.FixedWidths;
using MemoryPack;
using MessagePack;
using nietras.SeparatedValues;
using Parquet.Serialization.Attributes;
using RecordParser.Builders.Reader;
using RecordParser.Builders.Writer;
using RecordParser.Parsers;
using SylvanCsvReader = Sylvan.Data.Csv.CsvDataReader;
using SylvanExcelReader = Sylvan.Data.Excel.ExcelDataReader;

namespace HeroParser.Comparisons;

/// <summary>What the comparisons need to know about a record type, including the hand-written mappings that some libraries require.</summary>
/// <remarks>Implementations are structs, so the JIT compiles each one separately and the mapping calls can be inlined.</remarks>
internal interface IRecordShape<T> where T : class, new()
{
    static abstract T Create(int i);

    /// <param name="a">The expected record.</param>
    /// <param name="b">The record a library produced.</param>
    /// <param name="rounded">True when the file stores 15 digits, as ClosedXML does for doubles.</param>
    static abstract bool Same(T a, T b, bool rounded = false);

    static abstract JsonTypeInfo<T> Json { get; }

    static abstract T FromSylvan(SylvanCsvReader r);

    static abstract T FromSylvan(SylvanExcelReader r);

    static abstract T FromSep(SepReader.Row r);

    static abstract void ToSep(SepWriter.Row w, T x);

    static abstract T FromExcelDataReader(IExcelDataReader r);

    static abstract T FromClosedXml(IXLRow r);

    static abstract IFixedLengthReader<T> RecordParserReader();

    static abstract IFixedLengthWriter<T> RecordParserWriter();

    /// <summary>FileHelpers needs its own class with fields, so it gets its own reader and writer.</summary>
    static abstract IFileHelpersFile<T> FileHelpers { get; }
}

/// <summary>Six columns of short values, the usual shape of a small export.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class MixedRecord
{
    [PositionalMap(Start = 0, Length = 20, Alignment = FieldAlignment.Right)]
    public int Id { get; set; }

    [PositionalMap(Start = 20, Length = 20)]
    public string Name { get; set; } = "";

    [PositionalMap(Start = 40, Length = 20, Alignment = FieldAlignment.Right)]
    [ParquetDecimal(18, 2)]
    public decimal Price { get; set; }

    [PositionalMap(Start = 60, Length = 20)]
    [CsvFormat("yyyy-MM-dd")]
    public DateTime Date { get; set; }

    [PositionalMap(Start = 80, Length = 20)]
    public string City { get; set; } = "";

    [PositionalMap(Start = 100, Length = 20)]
    public bool Active { get; set; }
}

internal readonly struct MixedShape : IRecordShape<MixedRecord>
{
    public static MixedRecord Create(int i) => new()
    {
        Id = i,
        Name = "customer" + i % 977,
        Price = i * 3.25m,
        Date = new DateTime(2026, 1, 1).AddDays(i % 365),
        City = "city" + i % 53,
        Active = i % 2 == 0
    };

    public static bool Same(MixedRecord a, MixedRecord b, bool rounded = false) =>
        a.Id == b.Id && a.Name == b.Name && a.Price == b.Price && a.Date == b.Date && a.City == b.City && a.Active == b.Active;

    public static JsonTypeInfo<MixedRecord> Json => ComparisonJson.Default.MixedRecord;

    public static MixedRecord FromSylvan(SylvanCsvReader r) => new()
    {
        Id = r.GetInt32(0),
        Name = r.GetString(1),
        Price = r.GetDecimal(2),
        Date = r.GetDateTime(3),
        City = r.GetString(4),
        Active = r.GetBoolean(5)
    };

    public static MixedRecord FromSylvan(SylvanExcelReader r) => new()
    {
        Id = r.GetInt32(0),
        Name = r.GetString(1),
        Price = r.GetDecimal(2),
        Date = r.GetDateTime(3),
        City = r.GetString(4),
        Active = r.GetBoolean(5)
    };

    public static MixedRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        Id = (int)r.GetDouble(0),
        Name = r.GetString(1),
        Price = (decimal)r.GetDouble(2),
        Date = r.GetDateTime(3),
        City = r.GetString(4),
        Active = r.GetBoolean(5)
    };

    public static MixedRecord FromClosedXml(IXLRow r) => new()
    {
        Id = r.Cell(1).GetValue<int>(),
        Name = r.Cell(2).GetString(),
        Price = r.Cell(3).GetValue<decimal>(),
        Date = r.Cell(4).GetDateTime(),
        City = r.Cell(5).GetString(),
        Active = r.Cell(6).GetBoolean()
    };

    public static MixedRecord FromSep(SepReader.Row r) => new()
    {
        Id = r[0].Parse<int>(),
        Name = r[1].ToString(),
        Price = r[2].Parse<decimal>(),
        Date = DateTime.ParseExact(r[3].Span, "yyyy-MM-dd", CultureInfo.InvariantCulture),
        City = r[4].ToString(),
        Active = bool.Parse(r[5].Span)
    };

    public static void ToSep(SepWriter.Row w, MixedRecord x)
    {
        w["Id"].Format(x.Id);
        w["Name"].Set(x.Name);
        w["Price"].Format(x.Price);
        w["Date"].Set($"{x.Date:yyyy-MM-dd}");
        w["City"].Set(x.City);
        w["Active"].Set(x.Active ? "True" : "False");
    }

    public static IFixedLengthReader<MixedRecord> RecordParserReader() => new FixedLengthReaderBuilder<MixedRecord>()
        .Map(x => x.Id, 0, 20)
        .Map(x => x.Name, 20, 20)
        .Map(x => x.Price, 40, 20)
        .Map(x => x.Date, 60, 20, v => DateTime.ParseExact(v.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture))
        .Map(x => x.City, 80, 20)
        .Map(x => x.Active, 100, 20)
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<MixedRecord> RecordParserWriter() => new FixedLengthWriterBuilder<MixedRecord>()
        .Map(x => x.Id, 0, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.Name, 20, 20, (string?)null, Padding.Right, ' ')
        .Map(x => x.Price, 40, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.Date, 60, 20, "yyyy-MM-dd", Padding.Right, ' ')
        .Map(x => x.City, 80, 20, (string?)null, Padding.Right, ' ')
        .Map(x => x.Active, 100, 20, (s, v) => (v.TryFormat(s, out int n), n), Padding.Right, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<MixedRecord> FileHelpers { get; } = new FileHelpersFile<MixedRecord, MixedLine>(
        x => new() { Id = x.Id, Name = x.Name, Price = x.Price, Date = x.Date, City = x.City, Active = x.Active },
        x => new() { Id = x.Id, Name = x.Name, Price = x.Price, Date = x.Date, City = x.City, Active = x.Active });
}

[FixedLengthRecord]
public class MixedLine
{
    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right)]
    public int Id;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both)]
    public string Name = "";

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(ConverterKind.Decimal, ".")]
    public decimal Price;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Date, "yyyy-MM-dd")]
    public DateTime Date;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both)]
    public string City = "";

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Boolean, "True", "False")]
    public bool Active;
}

/// <summary>Four integer columns.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class IntRecord
{
    [PositionalMap(Start = 0, Length = 20, Alignment = FieldAlignment.Right)]
    public int A { get; set; }

    [PositionalMap(Start = 20, Length = 20, Alignment = FieldAlignment.Right)]
    public int B { get; set; }

    [PositionalMap(Start = 40, Length = 20, Alignment = FieldAlignment.Right)]
    public int C { get; set; }

    [PositionalMap(Start = 60, Length = 20, Alignment = FieldAlignment.Right)]
    public int D { get; set; }
}

internal readonly struct IntShape : IRecordShape<IntRecord>
{
    public static IntRecord Create(int i) => new()
    {
        A = i * 37 + 0,
        B = i * 37 + 1,
        C = i * 37 + 2,
        D = i * 37 + 3
    };

    public static bool Same(IntRecord a, IntRecord b, bool rounded = false) =>
        a.A == b.A && a.B == b.B && a.C == b.C && a.D == b.D;

    public static JsonTypeInfo<IntRecord> Json => ComparisonJson.Default.IntRecord;

    public static IntRecord FromSylvan(SylvanCsvReader r) => new()
    {
        A = r.GetInt32(0),
        B = r.GetInt32(1),
        C = r.GetInt32(2),
        D = r.GetInt32(3)
    };

    public static IntRecord FromSylvan(SylvanExcelReader r) => new()
    {
        A = r.GetInt32(0),
        B = r.GetInt32(1),
        C = r.GetInt32(2),
        D = r.GetInt32(3)
    };

    public static IntRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        A = (int)r.GetDouble(0),
        B = (int)r.GetDouble(1),
        C = (int)r.GetDouble(2),
        D = (int)r.GetDouble(3)
    };

    public static IntRecord FromClosedXml(IXLRow r) => new()
    {
        A = r.Cell(1).GetValue<int>(),
        B = r.Cell(2).GetValue<int>(),
        C = r.Cell(3).GetValue<int>(),
        D = r.Cell(4).GetValue<int>()
    };

    public static IntRecord FromSep(SepReader.Row r) => new()
    {
        A = r[0].Parse<int>(),
        B = r[1].Parse<int>(),
        C = r[2].Parse<int>(),
        D = r[3].Parse<int>()
    };

    public static void ToSep(SepWriter.Row w, IntRecord x)
    {
        w["A"].Format(x.A);
        w["B"].Format(x.B);
        w["C"].Format(x.C);
        w["D"].Format(x.D);
    }

    public static IFixedLengthReader<IntRecord> RecordParserReader() => new FixedLengthReaderBuilder<IntRecord>()
        .Map(x => x.A, 0, 20)
        .Map(x => x.B, 20, 20)
        .Map(x => x.C, 40, 20)
        .Map(x => x.D, 60, 20)
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<IntRecord> RecordParserWriter() => new FixedLengthWriterBuilder<IntRecord>()
        .Map(x => x.A, 0, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.B, 20, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.C, 40, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.D, 60, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<IntRecord> FileHelpers { get; } = new FileHelpersFile<IntRecord, IntLine>(
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D },
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D });
}

[FixedLengthRecord]
public class IntLine
{
    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right)]
    public int A;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right)]
    public int B;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right)]
    public int C;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right)]
    public int D;
}

/// <summary>Four decimal columns.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class DecimalRecord
{
    [PositionalMap(Start = 0, Length = 20, Alignment = FieldAlignment.Right)]
    [ParquetDecimal(18, 2)]
    public decimal A { get; set; }

    [PositionalMap(Start = 20, Length = 20, Alignment = FieldAlignment.Right)]
    [ParquetDecimal(18, 2)]
    public decimal B { get; set; }

    [PositionalMap(Start = 40, Length = 20, Alignment = FieldAlignment.Right)]
    [ParquetDecimal(18, 2)]
    public decimal C { get; set; }

    [PositionalMap(Start = 60, Length = 20, Alignment = FieldAlignment.Right)]
    [ParquetDecimal(18, 2)]
    public decimal D { get; set; }
}

internal readonly struct DecimalShape : IRecordShape<DecimalRecord>
{
    public static DecimalRecord Create(int i) => new()
    {
        A = (i * 4 + 0) * 3.25m,
        B = (i * 4 + 1) * 3.25m,
        C = (i * 4 + 2) * 3.25m,
        D = (i * 4 + 3) * 3.25m
    };

    public static bool Same(DecimalRecord a, DecimalRecord b, bool rounded = false) =>
        a.A == b.A && a.B == b.B && a.C == b.C && a.D == b.D;

    public static JsonTypeInfo<DecimalRecord> Json => ComparisonJson.Default.DecimalRecord;

    public static DecimalRecord FromSylvan(SylvanCsvReader r) => new()
    {
        A = r.GetDecimal(0),
        B = r.GetDecimal(1),
        C = r.GetDecimal(2),
        D = r.GetDecimal(3)
    };

    public static DecimalRecord FromSylvan(SylvanExcelReader r) => new()
    {
        A = r.GetDecimal(0),
        B = r.GetDecimal(1),
        C = r.GetDecimal(2),
        D = r.GetDecimal(3)
    };

    public static DecimalRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        A = (decimal)r.GetDouble(0),
        B = (decimal)r.GetDouble(1),
        C = (decimal)r.GetDouble(2),
        D = (decimal)r.GetDouble(3)
    };

    public static DecimalRecord FromClosedXml(IXLRow r) => new()
    {
        A = r.Cell(1).GetValue<decimal>(),
        B = r.Cell(2).GetValue<decimal>(),
        C = r.Cell(3).GetValue<decimal>(),
        D = r.Cell(4).GetValue<decimal>()
    };

    public static DecimalRecord FromSep(SepReader.Row r) => new()
    {
        A = r[0].Parse<decimal>(),
        B = r[1].Parse<decimal>(),
        C = r[2].Parse<decimal>(),
        D = r[3].Parse<decimal>()
    };

    public static void ToSep(SepWriter.Row w, DecimalRecord x)
    {
        w["A"].Format(x.A);
        w["B"].Format(x.B);
        w["C"].Format(x.C);
        w["D"].Format(x.D);
    }

    public static IFixedLengthReader<DecimalRecord> RecordParserReader() => new FixedLengthReaderBuilder<DecimalRecord>()
        .Map(x => x.A, 0, 20)
        .Map(x => x.B, 20, 20)
        .Map(x => x.C, 40, 20)
        .Map(x => x.D, 60, 20)
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<DecimalRecord> RecordParserWriter() => new FixedLengthWriterBuilder<DecimalRecord>()
        .Map(x => x.A, 0, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.B, 20, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.C, 40, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.D, 60, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<DecimalRecord> FileHelpers { get; } = new FileHelpersFile<DecimalRecord, DecimalLine>(
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D },
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D });
}

[FixedLengthRecord]
public class DecimalLine
{
    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(ConverterKind.Decimal, ".")]
    public decimal A;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(ConverterKind.Decimal, ".")]
    public decimal B;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(ConverterKind.Decimal, ".")]
    public decimal C;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(ConverterKind.Decimal, ".")]
    public decimal D;
}

/// <summary>Four double columns that need up to 17 digits.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class DoubleRecord
{
    [PositionalMap(Start = 0, Length = 20, Alignment = FieldAlignment.Right)]
    public double A { get; set; }

    [PositionalMap(Start = 20, Length = 20, Alignment = FieldAlignment.Right)]
    public double B { get; set; }

    [PositionalMap(Start = 40, Length = 20, Alignment = FieldAlignment.Right)]
    public double C { get; set; }

    [PositionalMap(Start = 60, Length = 20, Alignment = FieldAlignment.Right)]
    public double D { get; set; }
}

internal readonly struct DoubleShape : IRecordShape<DoubleRecord>
{
    public static DoubleRecord Create(int i) => new()
    {
        A = (i * 4 + 0) * 1.37 + 0.001,
        B = (i * 4 + 1) * 1.37 + 0.001,
        C = (i * 4 + 2) * 1.37 + 0.001,
        D = (i * 4 + 3) * 1.37 + 0.001
    };

    public static bool Same(DoubleRecord a, DoubleRecord b, bool rounded = false) =>
        (a.A == b.A || (rounded && Math.Abs(a.A - b.A) < 1e-9)) && (a.B == b.B || (rounded && Math.Abs(a.B - b.B) < 1e-9)) && (a.C == b.C || (rounded && Math.Abs(a.C - b.C) < 1e-9)) && (a.D == b.D || (rounded && Math.Abs(a.D - b.D) < 1e-9));

    public static JsonTypeInfo<DoubleRecord> Json => ComparisonJson.Default.DoubleRecord;

    public static DoubleRecord FromSylvan(SylvanCsvReader r) => new()
    {
        A = r.GetDouble(0),
        B = r.GetDouble(1),
        C = r.GetDouble(2),
        D = r.GetDouble(3)
    };

    public static DoubleRecord FromSylvan(SylvanExcelReader r) => new()
    {
        A = r.GetDouble(0),
        B = r.GetDouble(1),
        C = r.GetDouble(2),
        D = r.GetDouble(3)
    };

    public static DoubleRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        A = r.GetDouble(0),
        B = r.GetDouble(1),
        C = r.GetDouble(2),
        D = r.GetDouble(3)
    };

    public static DoubleRecord FromClosedXml(IXLRow r) => new()
    {
        A = r.Cell(1).GetValue<double>(),
        B = r.Cell(2).GetValue<double>(),
        C = r.Cell(3).GetValue<double>(),
        D = r.Cell(4).GetValue<double>()
    };

    public static DoubleRecord FromSep(SepReader.Row r) => new()
    {
        A = r[0].Parse<double>(),
        B = r[1].Parse<double>(),
        C = r[2].Parse<double>(),
        D = r[3].Parse<double>()
    };

    public static void ToSep(SepWriter.Row w, DoubleRecord x)
    {
        w["A"].Format(x.A);
        w["B"].Format(x.B);
        w["C"].Format(x.C);
        w["D"].Format(x.D);
    }

    public static IFixedLengthReader<DoubleRecord> RecordParserReader() => new FixedLengthReaderBuilder<DoubleRecord>()
        .Map(x => x.A, 0, 20)
        .Map(x => x.B, 20, 20)
        .Map(x => x.C, 40, 20)
        .Map(x => x.D, 60, 20)
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<DoubleRecord> RecordParserWriter() => new FixedLengthWriterBuilder<DoubleRecord>()
        .Map(x => x.A, 0, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.B, 20, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.C, 40, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Map(x => x.D, 60, 20, (s, v) => (v.TryFormat(s, out int n, default, CultureInfo.InvariantCulture), n), Padding.Left, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<DoubleRecord> FileHelpers { get; } = new FileHelpersFile<DoubleRecord, DoubleLine>(
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D },
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D });
}

[FixedLengthRecord]
public class DoubleLine
{
    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(typeof(FileHelpersDouble))]
    public double A;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(typeof(FileHelpersDouble))]
    public double B;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(typeof(FileHelpersDouble))]
    public double C;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldAlign(AlignMode.Right), FieldConverter(typeof(FileHelpersDouble))]
    public double D;
}

/// <summary>Four date columns.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class DateRecord
{
    [PositionalMap(Start = 0, Length = 20)]
    [CsvFormat("yyyy-MM-dd")]
    public DateTime A { get; set; }

    [PositionalMap(Start = 20, Length = 20)]
    [CsvFormat("yyyy-MM-dd")]
    public DateTime B { get; set; }

    [PositionalMap(Start = 40, Length = 20)]
    [CsvFormat("yyyy-MM-dd")]
    public DateTime C { get; set; }

    [PositionalMap(Start = 60, Length = 20)]
    [CsvFormat("yyyy-MM-dd")]
    public DateTime D { get; set; }
}

internal readonly struct DateShape : IRecordShape<DateRecord>
{
    public static DateRecord Create(int i) => new()
    {
        A = new DateTime(2026, 1, 1).AddDays((i * 4 + 0) % 700),
        B = new DateTime(2026, 1, 1).AddDays((i * 4 + 1) % 700),
        C = new DateTime(2026, 1, 1).AddDays((i * 4 + 2) % 700),
        D = new DateTime(2026, 1, 1).AddDays((i * 4 + 3) % 700)
    };

    public static bool Same(DateRecord a, DateRecord b, bool rounded = false) =>
        a.A == b.A && a.B == b.B && a.C == b.C && a.D == b.D;

    public static JsonTypeInfo<DateRecord> Json => ComparisonJson.Default.DateRecord;

    public static DateRecord FromSylvan(SylvanCsvReader r) => new()
    {
        A = r.GetDateTime(0),
        B = r.GetDateTime(1),
        C = r.GetDateTime(2),
        D = r.GetDateTime(3)
    };

    public static DateRecord FromSylvan(SylvanExcelReader r) => new()
    {
        A = r.GetDateTime(0),
        B = r.GetDateTime(1),
        C = r.GetDateTime(2),
        D = r.GetDateTime(3)
    };

    public static DateRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        A = r.GetDateTime(0),
        B = r.GetDateTime(1),
        C = r.GetDateTime(2),
        D = r.GetDateTime(3)
    };

    public static DateRecord FromClosedXml(IXLRow r) => new()
    {
        A = r.Cell(1).GetDateTime(),
        B = r.Cell(2).GetDateTime(),
        C = r.Cell(3).GetDateTime(),
        D = r.Cell(4).GetDateTime()
    };

    public static DateRecord FromSep(SepReader.Row r) => new()
    {
        A = DateTime.ParseExact(r[0].Span, "yyyy-MM-dd", CultureInfo.InvariantCulture),
        B = DateTime.ParseExact(r[1].Span, "yyyy-MM-dd", CultureInfo.InvariantCulture),
        C = DateTime.ParseExact(r[2].Span, "yyyy-MM-dd", CultureInfo.InvariantCulture),
        D = DateTime.ParseExact(r[3].Span, "yyyy-MM-dd", CultureInfo.InvariantCulture)
    };

    public static void ToSep(SepWriter.Row w, DateRecord x)
    {
        w["A"].Set($"{x.A:yyyy-MM-dd}");
        w["B"].Set($"{x.B:yyyy-MM-dd}");
        w["C"].Set($"{x.C:yyyy-MM-dd}");
        w["D"].Set($"{x.D:yyyy-MM-dd}");
    }

    public static IFixedLengthReader<DateRecord> RecordParserReader() => new FixedLengthReaderBuilder<DateRecord>()
        .Map(x => x.A, 0, 20, v => DateTime.ParseExact(v.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture))
        .Map(x => x.B, 20, 20, v => DateTime.ParseExact(v.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture))
        .Map(x => x.C, 40, 20, v => DateTime.ParseExact(v.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture))
        .Map(x => x.D, 60, 20, v => DateTime.ParseExact(v.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture))
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<DateRecord> RecordParserWriter() => new FixedLengthWriterBuilder<DateRecord>()
        .Map(x => x.A, 0, 20, "yyyy-MM-dd", Padding.Right, ' ')
        .Map(x => x.B, 20, 20, "yyyy-MM-dd", Padding.Right, ' ')
        .Map(x => x.C, 40, 20, "yyyy-MM-dd", Padding.Right, ' ')
        .Map(x => x.D, 60, 20, "yyyy-MM-dd", Padding.Right, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<DateRecord> FileHelpers { get; } = new FileHelpersFile<DateRecord, DateLine>(
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D },
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D });
}

[FixedLengthRecord]
public class DateLine
{
    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Date, "yyyy-MM-dd")]
    public DateTime A;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Date, "yyyy-MM-dd")]
    public DateTime B;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Date, "yyyy-MM-dd")]
    public DateTime C;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Date, "yyyy-MM-dd")]
    public DateTime D;
}

/// <summary>Four boolean columns.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class BoolRecord
{
    [PositionalMap(Start = 0, Length = 20)]
    public bool A { get; set; }

    [PositionalMap(Start = 20, Length = 20)]
    public bool B { get; set; }

    [PositionalMap(Start = 40, Length = 20)]
    public bool C { get; set; }

    [PositionalMap(Start = 60, Length = 20)]
    public bool D { get; set; }
}

internal readonly struct BoolShape : IRecordShape<BoolRecord>
{
    public static BoolRecord Create(int i) => new()
    {
        A = (i + 0) % 3 == 0,
        B = (i + 1) % 3 == 0,
        C = (i + 2) % 3 == 0,
        D = (i + 3) % 3 == 0
    };

    public static bool Same(BoolRecord a, BoolRecord b, bool rounded = false) =>
        a.A == b.A && a.B == b.B && a.C == b.C && a.D == b.D;

    public static JsonTypeInfo<BoolRecord> Json => ComparisonJson.Default.BoolRecord;

    public static BoolRecord FromSylvan(SylvanCsvReader r) => new()
    {
        A = r.GetBoolean(0),
        B = r.GetBoolean(1),
        C = r.GetBoolean(2),
        D = r.GetBoolean(3)
    };

    public static BoolRecord FromSylvan(SylvanExcelReader r) => new()
    {
        A = r.GetBoolean(0),
        B = r.GetBoolean(1),
        C = r.GetBoolean(2),
        D = r.GetBoolean(3)
    };

    public static BoolRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        A = r.GetBoolean(0),
        B = r.GetBoolean(1),
        C = r.GetBoolean(2),
        D = r.GetBoolean(3)
    };

    public static BoolRecord FromClosedXml(IXLRow r) => new()
    {
        A = r.Cell(1).GetBoolean(),
        B = r.Cell(2).GetBoolean(),
        C = r.Cell(3).GetBoolean(),
        D = r.Cell(4).GetBoolean()
    };

    public static BoolRecord FromSep(SepReader.Row r) => new()
    {
        A = bool.Parse(r[0].Span),
        B = bool.Parse(r[1].Span),
        C = bool.Parse(r[2].Span),
        D = bool.Parse(r[3].Span)
    };

    public static void ToSep(SepWriter.Row w, BoolRecord x)
    {
        w["A"].Set(x.A ? "True" : "False");
        w["B"].Set(x.B ? "True" : "False");
        w["C"].Set(x.C ? "True" : "False");
        w["D"].Set(x.D ? "True" : "False");
    }

    public static IFixedLengthReader<BoolRecord> RecordParserReader() => new FixedLengthReaderBuilder<BoolRecord>()
        .Map(x => x.A, 0, 20)
        .Map(x => x.B, 20, 20)
        .Map(x => x.C, 40, 20)
        .Map(x => x.D, 60, 20)
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<BoolRecord> RecordParserWriter() => new FixedLengthWriterBuilder<BoolRecord>()
        .Map(x => x.A, 0, 20, (s, v) => (v.TryFormat(s, out int n), n), Padding.Right, ' ')
        .Map(x => x.B, 20, 20, (s, v) => (v.TryFormat(s, out int n), n), Padding.Right, ' ')
        .Map(x => x.C, 40, 20, (s, v) => (v.TryFormat(s, out int n), n), Padding.Right, ' ')
        .Map(x => x.D, 60, 20, (s, v) => (v.TryFormat(s, out int n), n), Padding.Right, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<BoolRecord> FileHelpers { get; } = new FileHelpersFile<BoolRecord, BoolLine>(
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D },
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D });
}

[FixedLengthRecord]
public class BoolLine
{
    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Boolean, "True", "False")]
    public bool A;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Boolean, "True", "False")]
    public bool B;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Boolean, "True", "False")]
    public bool C;

    [FieldFixedLength(20), FieldTrim(TrimMode.Both), FieldConverter(ConverterKind.Boolean, "True", "False")]
    public bool D;
}

/// <summary>Four text columns of five to seven characters.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class TextRecord
{
    [PositionalMap(Start = 0, Length = 20)]
    public string A { get; set; } = "";

    [PositionalMap(Start = 20, Length = 20)]
    public string B { get; set; } = "";

    [PositionalMap(Start = 40, Length = 20)]
    public string C { get; set; } = "";

    [PositionalMap(Start = 60, Length = 20)]
    public string D { get; set; } = "";
}

internal readonly struct TextShape : IRecordShape<TextRecord>
{
    public static TextRecord Create(int i) => new()
    {
        A = "city" + (i * 4 + 0) % 977,
        B = "city" + (i * 4 + 1) % 977,
        C = "city" + (i * 4 + 2) % 977,
        D = "city" + (i * 4 + 3) % 977
    };

    public static bool Same(TextRecord a, TextRecord b, bool rounded = false) =>
        a.A == b.A && a.B == b.B && a.C == b.C && a.D == b.D;

    public static JsonTypeInfo<TextRecord> Json => ComparisonJson.Default.TextRecord;

    public static TextRecord FromSylvan(SylvanCsvReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2),
        D = r.GetString(3)
    };

    public static TextRecord FromSylvan(SylvanExcelReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2),
        D = r.GetString(3)
    };

    public static TextRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2),
        D = r.GetString(3)
    };

    public static TextRecord FromClosedXml(IXLRow r) => new()
    {
        A = r.Cell(1).GetString(),
        B = r.Cell(2).GetString(),
        C = r.Cell(3).GetString(),
        D = r.Cell(4).GetString()
    };

    public static TextRecord FromSep(SepReader.Row r) => new()
    {
        A = r[0].ToString(),
        B = r[1].ToString(),
        C = r[2].ToString(),
        D = r[3].ToString()
    };

    public static void ToSep(SepWriter.Row w, TextRecord x)
    {
        w["A"].Set(x.A);
        w["B"].Set(x.B);
        w["C"].Set(x.C);
        w["D"].Set(x.D);
    }

    public static IFixedLengthReader<TextRecord> RecordParserReader() => new FixedLengthReaderBuilder<TextRecord>()
        .Map(x => x.A, 0, 20)
        .Map(x => x.B, 20, 20)
        .Map(x => x.C, 40, 20)
        .Map(x => x.D, 60, 20)
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<TextRecord> RecordParserWriter() => new FixedLengthWriterBuilder<TextRecord>()
        .Map(x => x.A, 0, 20, (string?)null, Padding.Right, ' ')
        .Map(x => x.B, 20, 20, (string?)null, Padding.Right, ' ')
        .Map(x => x.C, 40, 20, (string?)null, Padding.Right, ' ')
        .Map(x => x.D, 60, 20, (string?)null, Padding.Right, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<TextRecord> FileHelpers { get; } = new FileHelpersFile<TextRecord, TextLine>(
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D },
        x => new() { A = x.A, B = x.B, C = x.C, D = x.D });
}

[FixedLengthRecord]
public class TextLine
{
    [FieldFixedLength(20), FieldTrim(TrimMode.Both)]
    public string A = "";

    [FieldFixedLength(20), FieldTrim(TrimMode.Both)]
    public string B = "";

    [FieldFixedLength(20), FieldTrim(TrimMode.Both)]
    public string C = "";

    [FieldFixedLength(20), FieldTrim(TrimMode.Both)]
    public string D = "";
}

/// <summary>Three text columns of about 78 characters.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class LongTextRecord
{
    [PositionalMap(Start = 0, Length = 80)]
    public string A { get; set; } = "";

    [PositionalMap(Start = 80, Length = 80)]
    public string B { get; set; } = "";

    [PositionalMap(Start = 160, Length = 80)]
    public string C { get; set; } = "";
}

internal readonly struct LongTextShape : IRecordShape<LongTextRecord>
{
    public static LongTextRecord Create(int i) => new()
    {
        A = $"rec {i} 0 " + new string('a', 68),
        B = $"rec {i} 1 " + new string('b', 68),
        C = $"rec {i} 2 " + new string('c', 68)
    };

    public static bool Same(LongTextRecord a, LongTextRecord b, bool rounded = false) =>
        a.A == b.A && a.B == b.B && a.C == b.C;

    public static JsonTypeInfo<LongTextRecord> Json => ComparisonJson.Default.LongTextRecord;

    public static LongTextRecord FromSylvan(SylvanCsvReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2)
    };

    public static LongTextRecord FromSylvan(SylvanExcelReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2)
    };

    public static LongTextRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2)
    };

    public static LongTextRecord FromClosedXml(IXLRow r) => new()
    {
        A = r.Cell(1).GetString(),
        B = r.Cell(2).GetString(),
        C = r.Cell(3).GetString()
    };

    public static LongTextRecord FromSep(SepReader.Row r) => new()
    {
        A = r[0].ToString(),
        B = r[1].ToString(),
        C = r[2].ToString()
    };

    public static void ToSep(SepWriter.Row w, LongTextRecord x)
    {
        w["A"].Set(x.A);
        w["B"].Set(x.B);
        w["C"].Set(x.C);
    }

    public static IFixedLengthReader<LongTextRecord> RecordParserReader() => new FixedLengthReaderBuilder<LongTextRecord>()
        .Map(x => x.A, 0, 80)
        .Map(x => x.B, 80, 80)
        .Map(x => x.C, 160, 80)
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<LongTextRecord> RecordParserWriter() => new FixedLengthWriterBuilder<LongTextRecord>()
        .Map(x => x.A, 0, 80, (string?)null, Padding.Right, ' ')
        .Map(x => x.B, 80, 80, (string?)null, Padding.Right, ' ')
        .Map(x => x.C, 160, 80, (string?)null, Padding.Right, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<LongTextRecord> FileHelpers { get; } = new FileHelpersFile<LongTextRecord, LongTextLine>(
        x => new() { A = x.A, B = x.B, C = x.C },
        x => new() { A = x.A, B = x.B, C = x.C });
}

[FixedLengthRecord]
public class LongTextLine
{
    [FieldFixedLength(80), FieldTrim(TrimMode.Both)]
    public string A = "";

    [FieldFixedLength(80), FieldTrim(TrimMode.Both)]
    public string B = "";

    [FieldFixedLength(80), FieldTrim(TrimMode.Both)]
    public string C = "";
}

/// <summary>Three text columns of about 300 characters.</summary>
[GenerateBinder, CsvRecord, MemoryPackable, MessagePackObject(true)]
public partial class VeryLongTextRecord
{
    [PositionalMap(Start = 0, Length = 310)]
    public string A { get; set; } = "";

    [PositionalMap(Start = 310, Length = 310)]
    public string B { get; set; } = "";

    [PositionalMap(Start = 620, Length = 310)]
    public string C { get; set; } = "";
}

internal readonly struct VeryLongTextShape : IRecordShape<VeryLongTextRecord>
{
    public static VeryLongTextRecord Create(int i) => new()
    {
        A = $"rec {i} 0 " + new string('a', 292),
        B = $"rec {i} 1 " + new string('b', 292),
        C = $"rec {i} 2 " + new string('c', 292)
    };

    public static bool Same(VeryLongTextRecord a, VeryLongTextRecord b, bool rounded = false) =>
        a.A == b.A && a.B == b.B && a.C == b.C;

    public static JsonTypeInfo<VeryLongTextRecord> Json => ComparisonJson.Default.VeryLongTextRecord;

    public static VeryLongTextRecord FromSylvan(SylvanCsvReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2)
    };

    public static VeryLongTextRecord FromSylvan(SylvanExcelReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2)
    };

    public static VeryLongTextRecord FromExcelDataReader(IExcelDataReader r) => new()
    {
        A = r.GetString(0),
        B = r.GetString(1),
        C = r.GetString(2)
    };

    public static VeryLongTextRecord FromClosedXml(IXLRow r) => new()
    {
        A = r.Cell(1).GetString(),
        B = r.Cell(2).GetString(),
        C = r.Cell(3).GetString()
    };

    public static VeryLongTextRecord FromSep(SepReader.Row r) => new()
    {
        A = r[0].ToString(),
        B = r[1].ToString(),
        C = r[2].ToString()
    };

    public static void ToSep(SepWriter.Row w, VeryLongTextRecord x)
    {
        w["A"].Set(x.A);
        w["B"].Set(x.B);
        w["C"].Set(x.C);
    }

    public static IFixedLengthReader<VeryLongTextRecord> RecordParserReader() => new FixedLengthReaderBuilder<VeryLongTextRecord>()
        .Map(x => x.A, 0, 310)
        .Map(x => x.B, 310, 310)
        .Map(x => x.C, 620, 310)
        .Build(CultureInfo.InvariantCulture);

    public static IFixedLengthWriter<VeryLongTextRecord> RecordParserWriter() => new FixedLengthWriterBuilder<VeryLongTextRecord>()
        .Map(x => x.A, 0, 310, (string?)null, Padding.Right, ' ')
        .Map(x => x.B, 310, 310, (string?)null, Padding.Right, ' ')
        .Map(x => x.C, 620, 310, (string?)null, Padding.Right, ' ')
        .Build(CultureInfo.InvariantCulture);

    public static IFileHelpersFile<VeryLongTextRecord> FileHelpers { get; } = new FileHelpersFile<VeryLongTextRecord, VeryLongTextLine>(
        x => new() { A = x.A, B = x.B, C = x.C },
        x => new() { A = x.A, B = x.B, C = x.C });
}

[FixedLengthRecord]
public class VeryLongTextLine
{
    [FieldFixedLength(310), FieldTrim(TrimMode.Both)]
    public string A = "";

    [FieldFixedLength(310), FieldTrim(TrimMode.Both)]
    public string B = "";

    [FieldFixedLength(310), FieldTrim(TrimMode.Both)]
    public string C = "";
}

[JsonSerializable(typeof(MixedRecord))]
[JsonSerializable(typeof(IntRecord))]
[JsonSerializable(typeof(DecimalRecord))]
[JsonSerializable(typeof(DoubleRecord))]
[JsonSerializable(typeof(DateRecord))]
[JsonSerializable(typeof(BoolRecord))]
[JsonSerializable(typeof(TextRecord))]
[JsonSerializable(typeof(LongTextRecord))]
[JsonSerializable(typeof(VeryLongTextRecord))]
internal partial class ComparisonJson : JsonSerializerContext;
