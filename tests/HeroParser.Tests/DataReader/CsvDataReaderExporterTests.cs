using System.Data;
using System.Text;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Writing;
using Xunit;

namespace HeroParser.Tests.DataReader;

[Trait("Category", "Unit")]
public class CsvDataReaderExporterTests
{
    private static DataTable CreateSampleTable()
    {
        var table = new DataTable();
        table.Columns.Add("Id", typeof(int));
        table.Columns.Add("Score", typeof(decimal));
        table.Columns.Add("Note", typeof(string));
        table.Rows.Add(1, 12.34m, "hello,world");
        table.Rows.Add(2, DBNull.Value, DBNull.Value);
        return table;
    }

    [Fact]
    public void WriteFromDataReaderToText_RespectsHeaderNullValueAndNumberFormat()
    {
        var table = CreateSampleTable();
        using var reader = new DataTableReader(table);

        var options = new CsvWriteOptions
        {
            WriteHeader = false,
            NullValue = "N/A",
            NumberFormat = "0.000",
            NewLine = "\n"
        };

        string csv = default(CsvDataReaderExporter).WriteFromDataReaderToText(reader, options);
        Assert.Equal("1.000,12.340,\"hello,world\"\n2.000,N/A,N/A\n", csv);
    }

    [Fact]
    public void WriteFromDataReader_ExceedingMaxRowCount_ThrowsCsvException()
    {
        var table = CreateSampleTable();
        using var reader = new DataTableReader(table);
        using var writer = new StringWriter();

        var ex = Assert.Throws<CsvException>(() =>
            default(CsvDataReaderExporter).WriteFromDataReader(
                writer,
                reader,
                new CsvWriteOptions { MaxRowCount = 1 },
                leaveOpen: true));

        Assert.Equal(CsvErrorCode.TooManyRows, ex.ErrorCode);
    }

    [Fact]
    public async Task WriteFromDataReaderAsync_WritesValidUtf8Csv()
    {
        var table = CreateSampleTable();
        using var reader = new DataTableReader(table);
        using var ms = new MemoryStream();

        await default(CsvDataReaderExporter).WriteFromDataReaderAsync(
            ms,
            reader,
            new CsvWriteOptions { NewLine = "\n", NullValue = "-" },
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            leaveOpen: true,
            TestContext.Current.CancellationToken);

        string csv = Encoding.UTF8.GetString(ms.ToArray());
        Assert.Equal("Id,Score,Note\n1,12.34,\"hello,world\"\n2,-,-\n", csv);
    }
}
