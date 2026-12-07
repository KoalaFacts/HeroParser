using System.Data;
using HeroParser.Excels.Core;
using HeroParser.Excels.Writing;
using HeroParser.Excels.Xlsx;
using HeroParser.Internal;
using Xunit;

namespace HeroParser.Tests.DataReader;

[Trait("Category", "Unit")]
public class ExcelDataReaderExporterTests
{
    private sealed class ThrowingColumnReader(DataTable table, int throwingOrdinal) : IDataReader
    {
        private readonly DataTableReader inner = new(table);

        public object this[int i] => inner[i];
        public object this[string name] => inner[name];
        public int Depth => inner.Depth;
        public bool IsClosed => inner.IsClosed;
        public int RecordsAffected => inner.RecordsAffected;
        public int FieldCount => inner.FieldCount;
        public void Close() => inner.Close();
        public void Dispose() => inner.Dispose();
        public bool GetBoolean(int i) => inner.GetBoolean(i);
        public byte GetByte(int i) => inner.GetByte(i);
        public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length)
            => inner.GetBytes(i, fieldOffset, buffer, bufferoffset, length);
        public char GetChar(int i) => inner.GetChar(i);
        public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length)
            => inner.GetChars(i, fieldoffset, buffer, bufferoffset, length);
        public IDataReader GetData(int i) => inner.GetData(i);
        public string GetDataTypeName(int i) => inner.GetDataTypeName(i);
        public DateTime GetDateTime(int i) => inner.GetDateTime(i);
        public decimal GetDecimal(int i) => inner.GetDecimal(i);
        public double GetDouble(int i) => inner.GetDouble(i);
        public Type GetFieldType(int i) => inner.GetFieldType(i);
        public float GetFloat(int i) => inner.GetFloat(i);
        public Guid GetGuid(int i) => inner.GetGuid(i);
        public short GetInt16(int i) => inner.GetInt16(i);

        public int GetInt32(int ordinal)
        {
            int val = inner.GetInt32(ordinal);
            if (ordinal == throwingOrdinal && val == -999)
                throw new InvalidOperationException("Boom");
            return val;
        }

        public long GetInt64(int i) => inner.GetInt64(i);
        public string GetName(int i) => inner.GetName(i);
        public int GetOrdinal(string name) => inner.GetOrdinal(name);
        public DataTable? GetSchemaTable() => inner.GetSchemaTable();
        public string GetString(int i) => inner.GetString(i);

        public object GetValue(int ordinal)
        {
            object val = inner.GetValue(ordinal);
            if (ordinal == throwingOrdinal && Equals(val, -999))
                throw new InvalidOperationException("Boom");
            return val;
        }

        public int GetValues(object[] values) => inner.GetValues(values);
        public bool IsDBNull(int i) => inner.IsDBNull(i);
        public bool NextResult() => inner.NextResult();
        public bool Read() => inner.Read();
    }

    private static DataTable CreateSampleTable()
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(long));
        table.Columns.Add("When", typeof(DateTime));
        table.Columns.Add("Score", typeof(double));
        table.Columns.Add("Note", typeof(string));
        table.Columns.Add("Payload", typeof(object));
        table.Rows.Add(999_999_999_999_999L, new DateTime(1899, 12, 31), 0d, DBNull.Value, new byte[] { 1, 2 });
        table.Rows.Add(1_000_000_000_000_000L, new DateTime(2026, 3, 1, 10, 20, 30), double.NaN, "ok", new Uri("https://example.com"));
        return table;
    }

    [Fact]
    public void RowWriter_And_RowStager_HandleSpecialValuesAndErrors()
    {
        var table = CreateSampleTable();
        using var stream = new MemoryStream();
        using (var xlsx = XlsxWriter.CreateStreaming(stream, leaveOpen: true))
        {
            using var sheet = xlsx.StartSheet("Data");
            using var reader = new DataTableReader(table);
            var plan = new DataReaderColumnPlan(reader);
            var rowWriter = default(ExcelDataReaderRowWriter);
            var options = new ExcelWriteOptions { NullValue = "NULL" };

            int rowNumber = 1;
            while (reader.Read())
                rowWriter.WriteRow(reader, sheet, reader.FieldCount, rowNumber++, options, plan);
            sheet.Close();
        }

        stream.Position = 0;
        using var workbook = new XlsxReader(stream, leaveOpen: true);
        using var sheetReader = workbook.OpenSheet(workbook.Workbook.Sheets[0]);
        var r1 = sheetReader.ReadNextRow();
        var r2 = sheetReader.ReadNextRow();
        Assert.NotNull(r1);
        Assert.NotNull(r2);
        Assert.Equal("1899-12-31T00:00:00.0000000", r1[1]);
        Assert.Equal("NULL", r1[3]);
        Assert.Equal("AQI=", r1[4]);
        Assert.Equal("1000000000000000", r2[0]);
        Assert.Equal("NaN", r2[2]);
        Assert.Equal("https://example.com", r2[4]);
    }

    [Fact]
    public void RowStager_SkipRow_SkipsFailingRowsAtomically()
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(int));
        table.Columns.Add("Name", typeof(string));
        table.Rows.Add(1, "Good");
        table.Rows.Add(-999, "Bad");
        table.Rows.Add(2, "AlsoGood");

        using var reader = new ThrowingColumnReader(table, throwingOrdinal: 0);
        var options = new ExcelWriteOptions
        {
            OnSerializeError = _ => ExcelSerializeErrorAction.SkipRow
        };

        byte[] bytes = default(ExcelDataReaderExporter).WriteFromDataReaderToBytes(reader, options, "Filtered");
        using var ms = new MemoryStream(bytes);
        using var workbook = new XlsxReader(ms);
        using var sheetReader = workbook.OpenSheet(workbook.Workbook.Sheets.Single(s => s.Name == "Filtered"));

        var header = sheetReader.ReadNextRow();
        var row1 = sheetReader.ReadNextRow();
        var row2 = sheetReader.ReadNextRow();
        Assert.NotNull(header);
        Assert.NotNull(row1);
        Assert.NotNull(row2);
        Assert.Equal("Good", row1[1]);
        Assert.Equal("AlsoGood", row2[1]);
        Assert.Null(sheetReader.ReadNextRow());
    }

    [Fact]
    public async Task Exporter_AsyncAndLimits_WorkAsConfigured()
    {
        var table = CreateSampleTable();
        int reported = 0;
        var progress = new Progress<ExcelWriteProgress>(p => reported = Math.Max(reported, p.RowsWritten));

        using (var reader = new DataTableReader(table))
        {
            byte[] limited = await default(ExcelDataReaderExporter).WriteFromDataReaderToBytesAsync(
                reader,
                new ExcelWriteOptions { MaxRowCount = 1, WriteProgress = progress },
                "LimitSheet",
                TestContext.Current.CancellationToken);

            using var ms = new MemoryStream(limited);
            using var workbook = new XlsxReader(ms);
            using var sheetReader = workbook.OpenSheet(workbook.Workbook.Sheets.Single(s => s.Name == "LimitSheet"));
            Assert.NotNull(sheetReader.ReadNextRow()); // header
            Assert.NotNull(sheetReader.ReadNextRow()); // 1 data row
            Assert.Null(sheetReader.ReadNextRow());
        }

        using var overReader = new DataTableReader(table);
        Assert.Throws<ExcelException>(() =>
            default(ExcelDataReaderExporter).WriteFromDataReaderToBytes(
                overReader,
                new ExcelWriteOptions { MaxOutputSize = 10 },
                "Sheet1"));
    }
}
