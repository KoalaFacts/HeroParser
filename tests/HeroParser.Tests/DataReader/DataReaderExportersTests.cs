using System.Buffers;
using System.Data;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using HeroParser.Conversion;
using HeroParser.FixedWidths.Writing;
using HeroParser.Htbs;
using HeroParser.Htbs.Records;
using HeroParser.Htbs.Writing;
using HeroParser.JsonLines;
using HeroParser.JsonLines.Writing;
using Xunit;

namespace HeroParser.Tests.DataReader;

[Trait(TestCategories.CATEGORY, TestCategories.UNIT)]
public sealed class DataReaderExportersTests
{
    private sealed class CustomSpanFormattable(string text) : ISpanFormattable
    {
        public string ToString(string? format, IFormatProvider? formatProvider) => text;

        public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            if (text.AsSpan().TryCopyTo(destination))
            {
                charsWritten = text.Length;
                return true;
            }
            charsWritten = 0;
            return false;
        }
    }

    [Fact]
    public void FixedWidthDataReaderReadPlan_HandlesSequentialAndReorderedLayouts()
    {
        var sequential = FixedWidthDataReaderReadPlan.Create([0, -1, 2, 5]);
        Assert.False(sequential.NeedsBufferedRead);
        Assert.Empty(sequential.UniqueOrdinals);
        Assert.Empty(sequential.LayoutToSlot);

        var reordered = FixedWidthDataReaderReadPlan.Create([3, -1, 1, 3, 2]);
        Assert.True(reordered.NeedsBufferedRead);
        Assert.Equal([1, 2, 3], reordered.UniqueOrdinals);
        Assert.Equal([2, -1, 0, 2, 1], reordered.LayoutToSlot);
    }

    [Fact]
    public void FixedWidthDataReaderExporter_ResolveColumnOrdinals_HandlesExactCaseInsensitiveAndAmbiguousColumns()
    {
        using var table = new DataTable();
        table.Columns.Add("Id", typeof(int));
        table.Columns.Add("Code", typeof(string));
        table.Columns.Add("code", typeof(string));
        table.Columns.Add("UniqueName", typeof(string));

        var exporter = new FixedWidthDataReaderExporter();
        FixedWidthFieldDefinition[] validCols =
        [
            new("Id", 4),
            new("uniquename", 8),
            new("Missing", 5)
        ];

        using IDataReader reader1 = table.CreateDataReader();
        Assert.Equal([0, 3, -1], exporter.ResolveColumnOrdinals(reader1, validCols));

        using IDataReader reader2 = table.CreateDataReader();
        FixedWidthFieldDefinition[] ambiguousCols = [new("CODE", 4)];
        Assert.Throws<InvalidOperationException>(() => exporter.ResolveColumnOrdinals(reader2, ambiguousCols));
    }

    [Fact]
    public void HtbDataReaderExporter_MapsTypesAndResolvesSchema()
    {
        Assert.Equal(HtbDataType.Int32, HtbDataReaderExporter.MapDataType(typeof(int)));
        Assert.Equal(HtbDataType.FloatArray, HtbDataReaderExporter.MapDataType(typeof(float[])));
        Assert.Equal(HtbDataType.BigInteger, HtbDataReaderExporter.MapDataType(typeof(BigInteger)));
        Assert.Equal(HtbDataType.DateOnly, HtbDataReaderExporter.MapDataType(typeof(DateOnly)));
        Assert.Equal(HtbDataType.String, HtbDataReaderExporter.MapDataType(typeof(Version)));

        Assert.Equal(typeof(int), HtbDataReaderExporter.GetColumnClrType(HtbDataType.Int32));
        Assert.Equal(typeof(float[]), HtbDataReaderExporter.GetColumnClrType(HtbDataType.FloatArray));
        Assert.Equal(typeof(object), HtbDataReaderExporter.GetColumnClrType(HtbDataType.Unknown));

        using var table = new DataTable();
        table.Columns.Add("Count", typeof(int));
        table.Columns.Add("", typeof(decimal));

        using IDataReader reader = table.CreateDataReader();
        var exporter = new HtbDataReaderExporter();
        HtbSchema inferred = exporter.ResolveSchema(reader, schema: null);

        Assert.Equal(2, inferred.Columns.Count);
        Assert.Equal("Count", inferred.Columns[0].Name);
        Assert.Equal(HtbDataType.Int32, inferred.Columns[0].DataType);
        Assert.Equal("Column1", inferred.Columns[1].Name);
        Assert.Equal(HtbDataType.Decimal, inferred.Columns[1].DataType);

        var mismatched = new HtbSchema([new HtbColumn("OnlyOne", HtbDataType.Int32, isNullable: true)]);
        var ex = Assert.Throws<HtbException>(() => exporter.ResolveSchema(reader, mismatched));
        Assert.Equal(HtbErrorCode.SerializationError, ex.ErrorCode);
    }

    [Fact]
    public void JsonlDataReaderValueWriter_SerializesAllSupportedTypes()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        var valueWriter = default(JsonlDataReaderValueWriter);

        writer.WriteStartObject();
        writer.WritePropertyName("nil");
        valueWriter.WriteValue(writer, null);
        writer.WritePropertyName("ch");
        valueWriter.WriteChar(writer, 'Z');
        writer.WritePropertyName("date");
        valueWriter.WriteValue(writer, new DateOnly(2026, 12, 6));
        writer.WritePropertyName("time");
        valueWriter.WriteValue(writer, new TimeOnly(9, 10, 11));
        writer.WritePropertyName("span");
        valueWriter.WriteValue(writer, TimeSpan.FromMinutes(90));
        writer.WritePropertyName("halfNan");
        valueWriter.WriteValue(writer, Half.NaN);
        writer.WritePropertyName("floats");
        valueWriter.WriteValue(writer, new[] { 1.5f, float.NaN });
        writer.WritePropertyName("big");
        valueWriter.WriteValue(writer, BigInteger.Parse("123456789012345678901234567890"));
        writer.WritePropertyName("uri");
        valueWriter.WriteValue(writer, new Uri("https://hero.dev/data", UriKind.Absolute));
        writer.WritePropertyName("bytes");
        valueWriter.WriteValue(writer, new byte[] { 1, 2, 3 });
        writer.WritePropertyName("custom");
        valueWriter.WriteValue(writer, new CustomSpanFormattable("ok"));
        writer.WriteEndObject();
        writer.Flush();

        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(buffer.WrittenSpan));
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Null, root.GetProperty("nil").ValueKind);
        Assert.Equal("Z", root.GetProperty("ch").GetString());
        Assert.Equal("2026-12-06", root.GetProperty("date").GetString());
        Assert.Equal("09:10:11", root.GetProperty("time").GetString());
        Assert.Equal("01:30:00", root.GetProperty("span").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("halfNan").ValueKind);
        Assert.Equal(1.5, root.GetProperty("floats")[0].GetDouble(), 4);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("floats")[1].ValueKind);
        Assert.Equal("123456789012345678901234567890", root.GetProperty("big").GetRawText());
        Assert.Equal("https://hero.dev/data", root.GetProperty("uri").GetString());
        Assert.Equal("AQID", root.GetProperty("bytes").GetString());
        Assert.Equal("ok", root.GetProperty("custom").GetString());

        using var emptyTable = new DataTable();
        emptyTable.Columns.Add("Dup", typeof(int));
        emptyTable.Columns.Add("Dup2", typeof(int));
        using IDataReader r = emptyTable.CreateDataReader();
        Assert.Equal(["Dup", "Dup2"], Array.ConvertAll(JsonlDataReaderExporter.EncodeColumnNames(r, 2, JsonlWriteOptions.Default), x => x.ToString()));
    }
}
