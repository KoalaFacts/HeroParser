using System.Buffers;
using System.Data;
using System.Numerics;
using System.Text;
using System.Text.Json;
using HeroParser.Conversion;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Writing;
using HeroParser.Htbs;
using HeroParser.Htbs.Records;
using HeroParser.Htbs.Writing;
using HeroParser.JsonLines.Writing;
using Xunit;

namespace HeroParser.Tests.DataReader;

[Trait("Category", "Unit")]
public class DataReaderExporterComponentsTests
{
    [Fact]
    public void FixedWidthReadPlan_MonotonicOrdinals_DoesNotRequireBuffering()
    {
        var plan = FixedWidthDataReaderReadPlan.Create([0, -1, 2, 5]);

        Assert.False(plan.NeedsBufferedRead);
        Assert.Empty(plan.UniqueOrdinals);
        Assert.Empty(plan.LayoutToSlot);
    }

    [Fact]
    public void FixedWidthReadPlan_ReorderedAndDuplicateOrdinals_BuildsDeduplicatedSlots()
    {
        var plan = FixedWidthDataReaderReadPlan.Create([3, -1, 1, 3]);

        Assert.True(plan.NeedsBufferedRead);
        Assert.Equal([1, 3], plan.UniqueOrdinals);
        Assert.Equal([1, -1, 0, 1], plan.LayoutToSlot);
    }

    [Fact]
    public void FixedWidthReadPlan_ValidateColumns_RejectsEmptyOrNullEntry()
    {
        Assert.Throws<ArgumentException>(() => FixedWidthDataReaderReadPlan.ValidateColumns([]));
        Assert.Throws<ArgumentException>(() => FixedWidthDataReaderReadPlan.ValidateColumns([null!]));
    }

    [Fact]
    public void FixedWidthReadPlan_ResolveColumnOrdinals_HandlesExactCaseInsensitiveMissingAndAmbiguous()
    {
        var table = new DataTable();
        table.Columns.Add("id", typeof(int));
        table.Columns.Add("ID", typeof(int));
        table.Columns.Add("Name", typeof(string));
        table.Columns.Add("score", typeof(int));
        table.Columns.Add("SCORE", typeof(int));

        using var reader = new DataTableReader(table);
        var validColumns = new[]
        {
            new FixedWidthFieldDefinition("ID", 5),
            new FixedWidthFieldDefinition("name", 10),
            new FixedWidthFieldDefinition("Missing", 5)
        };

        int[] ordinals = FixedWidthDataReaderReadPlan.ResolveColumnOrdinals(reader, validColumns);
        Assert.Equal([1, 2, -1], ordinals);

        var ambiguous = new[] { new FixedWidthFieldDefinition("Score", 5) };
        Assert.Throws<InvalidOperationException>(() =>
            FixedWidthDataReaderReadPlan.ResolveColumnOrdinals(reader, ambiguous));
    }

    [Theory]
    [InlineData(typeof(int), "Int32")]
    [InlineData(typeof(long), "Int64")]
    [InlineData(typeof(Half), "Half")]
    [InlineData(typeof(Int128), "Int128")]
    [InlineData(typeof(UInt128), "UInt128")]
    [InlineData(typeof(BigInteger), "BigInteger")]
    [InlineData(typeof(Uri), "Uri")]
    [InlineData(typeof(byte[]), "ByteArray")]
    [InlineData(typeof(float[]), "FloatArray")]
    [InlineData(typeof(DateOnly), "DateOnly")]
    [InlineData(typeof(TimeOnly), "TimeOnly")]
    [InlineData(typeof(object), "String")]
    public void HtbSchemaResolver_MapsClrTypesToExpectedHtbDataTypes(Type clrType, string expectedTypeName)
    {
        var expectedType = Enum.Parse<HtbDataType>(expectedTypeName);
        HtbDataType actual = HtbDataReaderSchemaResolver.MapDataType(clrType);
        Assert.Equal(expectedType, actual);

        if (clrType != typeof(object))
            Assert.Equal(clrType, HtbDataReaderSchemaResolver.GetColumnClrType(actual));
        else
            Assert.Equal(typeof(object), HtbDataReaderSchemaResolver.GetColumnClrType(HtbDataType.Unknown));
    }

    [Fact]
    public void HtbSchemaResolver_ResolveSchema_InfersColumnsAndValidatesExplicitCount()
    {
        using var reader = new BlankNameDataReader(
            ("", typeof(int)),
            ("Amount", typeof(decimal)));
        HtbSchema inferred = HtbDataReaderSchemaResolver.ResolveSchema(reader, schema: null);

        Assert.Equal(2, inferred.Columns.Count);
        Assert.Equal("Column0", inferred.Columns[0].Name);
        Assert.Equal(HtbDataType.Int32, inferred.Columns[0].DataType);
        Assert.True(inferred.Columns[0].IsNullable);
        Assert.Equal("Amount", inferred.Columns[1].Name);
        Assert.Equal(HtbDataType.Decimal, inferred.Columns[1].DataType);

        var mismatched = new HtbSchema([new HtbColumn("OnlyOne", HtbDataType.Int32, isNullable: true)]);
        var ex = Assert.Throws<HtbException>(() => HtbDataReaderSchemaResolver.ResolveSchema(reader, mismatched));
        Assert.Equal(HtbErrorCode.SerializationError, ex.ErrorCode);
    }

    private sealed class BlankNameDataReader(params (string Name, Type Type)[] columns) : IDataReader
    {
        public int FieldCount => columns.Length;
        public string GetName(int i) => columns[i].Name;
        public Type GetFieldType(int i) => columns[i].Type;
        public object this[int i] => throw new NotSupportedException();
        public object this[string name] => throw new NotSupportedException();
        public int Depth => 0;
        public bool IsClosed => false;
        public int RecordsAffected => 0;
        public void Close() { }
        public void Dispose() { }
        public bool GetBoolean(int i) => throw new NotSupportedException();
        public byte GetByte(int i) => throw new NotSupportedException();
        public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();
        public char GetChar(int i) => throw new NotSupportedException();
        public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();
        public IDataReader GetData(int i) => throw new NotSupportedException();
        public string GetDataTypeName(int i) => columns[i].Type.Name;
        public DateTime GetDateTime(int i) => throw new NotSupportedException();
        public decimal GetDecimal(int i) => throw new NotSupportedException();
        public double GetDouble(int i) => throw new NotSupportedException();
        public float GetFloat(int i) => throw new NotSupportedException();
        public Guid GetGuid(int i) => throw new NotSupportedException();
        public short GetInt16(int i) => throw new NotSupportedException();
        public int GetInt32(int i) => throw new NotSupportedException();
        public long GetInt64(int i) => throw new NotSupportedException();
        public int GetOrdinal(string name) => throw new NotSupportedException();
        public DataTable? GetSchemaTable() => null;
        public string GetString(int i) => throw new NotSupportedException();
        public object GetValue(int i) => throw new NotSupportedException();
        public int GetValues(object[] values) => throw new NotSupportedException();
        public bool IsDBNull(int i) => true;
        public bool NextResult() => false;
        public bool Read() => false;
    }

    [Fact]
    public void JsonlValueWriter_WritesDiverseAndNonFiniteValuesAsExpectedJson()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            var valueWriter = default(JsonlDataReaderValueWriter);
            writer.WriteStartObject();
            writer.WritePropertyName("nil");
            valueWriter.WriteValue(writer, DBNull.Value);
            writer.WritePropertyName("ch");
            valueWriter.WriteChar(writer, 'Z');
            writer.WritePropertyName("nan");
            valueWriter.WriteValue(writer, double.NaN);
            writer.WritePropertyName("halfInf");
            valueWriter.WriteValue(writer, Half.PositiveInfinity);
            writer.WritePropertyName("d");
            valueWriter.WriteValue(writer, new DateOnly(2026, 12, 7));
            writer.WritePropertyName("t");
            valueWriter.WriteValue(writer, new TimeOnly(14, 5, 9));
            writer.WritePropertyName("ts");
            valueWriter.WriteValue(writer, TimeSpan.FromMinutes(90));
            writer.WritePropertyName("i128");
            valueWriter.WriteValue(writer, Int128.Parse("123456789012345678901"));
            writer.WritePropertyName("uri");
            valueWriter.WriteValue(writer, new Uri("https://example.test/a"));
            writer.WritePropertyName("floats");
            valueWriter.WriteValue(writer, new[] { 1.5f, float.NaN });
            writer.WritePropertyName("bytes");
            valueWriter.WriteValue(writer, new byte[] { 1, 2, 3 });
            writer.WriteEndObject();
            writer.Flush();
        }

        string json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        Assert.Equal(JsonValueKind.Null, root.GetProperty("nil").ValueKind);
        Assert.Equal("Z", root.GetProperty("ch").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("nan").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("halfInf").ValueKind);
        Assert.Equal("2026-12-07", root.GetProperty("d").GetString());
        Assert.Equal("14:05:09", root.GetProperty("t").GetString());
        Assert.Equal("01:30:00", root.GetProperty("ts").GetString());
        Assert.Equal("123456789012345678901", root.GetProperty("i128").GetRawText());
        Assert.Equal("https://example.test/a", root.GetProperty("uri").GetString());
        Assert.Equal(1.5f, root.GetProperty("floats")[0].GetSingle());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("floats")[1].ValueKind);
        Assert.Equal(Convert.ToBase64String(new byte[] { 1, 2, 3 }), root.GetProperty("bytes").GetString());
    }
}
