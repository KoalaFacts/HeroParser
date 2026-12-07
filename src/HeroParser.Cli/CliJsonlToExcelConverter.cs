using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using HeroParser.Excels.Xlsx;
using HeroParser.JsonLines.Reading;

namespace HeroParser.Cli;

/// <summary>Converts JSONL files to streaming Excel (.xlsx) worksheets.</summary>
internal sealed class CliJsonlToExcelConverter
{
    public void Convert(string inputPath, string outputPath, string sheetName)
    {
        var (headers, recordCount) = CollectHeaders(inputPath);
        if (recordCount > 0 && headers.Count == 0)
            throw new InvalidDataException("JSONL contains object records with no properties; cannot create a zero-column Excel worksheet.");

        AtomicFileWriter.Write(outputPath, stagingPath =>
        {
            using var outStream = new FileStream(stagingPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var xlsxWriter = XlsxWriter.CreateStreaming(outStream, leaveOpen: false);
            using var sheetWriter = xlsxWriter.StartSheet(sheetName);

            if (headers.Count > 0)
            {
                sheetWriter.WriteHeaderRow([.. headers]);
                Dictionary<string, int> headerColumns = new(headers.Count, StringComparer.Ordinal);
                for (int i = 0; i < headers.Count; i++)
                    headerColumns[headers[i]] = i + 1;

                List<(int ColIndex, int Order, JsonElement Value)> presentCells = [];
                int rowNum = 2;
                var cellWriter = new XlsxJsonCellWriter(sheetWriter);

                using var inStream = CliFileFormat.OpenReadStream(inputPath, bufferSize: 4096, FileOptions.SequentialScan);
                using var reader = OpenJsonlElementReader(inStream);
                foreach (JsonElement root in reader)
                {
                    if (root.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("JSONL line must be a JSON object.");

                    presentCells.Clear();
                    int lastColIndex = 0;
                    int order = 0;
                    bool needsSort = false;
                    foreach (JsonProperty prop in root.EnumerateObject())
                    {
                        int colIndex = headerColumns[prop.Name];
                        if (colIndex <= lastColIndex)
                            needsSort = true;
                        lastColIndex = colIndex;
                        presentCells.Add((colIndex, order++, prop.Value));
                    }

                    if (needsSort && presentCells.Count > 1)
                    {
                        presentCells.Sort(static (a, b) =>
                        {
                            int cmp = a.ColIndex.CompareTo(b.ColIndex);
                            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
                        });
                    }

                    sheetWriter.StartRow(rowNum++);
                    for (int i = 0; i < presentCells.Count; i++)
                    {
                        // Duplicate keys within a single JSON object collapse to the last occurrence so each cell reference is emitted at most once.
                        if (i + 1 < presentCells.Count && presentCells[i].ColIndex == presentCells[i + 1].ColIndex)
                            continue;

                        cellWriter.WriteCell(presentCells[i].ColIndex, presentCells[i].Value);
                    }
                    sheetWriter.EndRow();
                }
            }

            sheetWriter.Close();
        });
    }

    internal (List<string> Headers, int RecordCount) CollectHeaders(string inputPath)
    {
        List<string> headers = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        int recordCount = 0;

        using var inStream = CliFileFormat.OpenReadStream(inputPath, bufferSize: 4096, FileOptions.SequentialScan);
        using var reader = OpenJsonlElementReader(inStream);
        foreach (JsonElement root in reader)
        {
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("JSONL line must be a JSON object.");

            recordCount++;
            foreach (JsonProperty prop in root.EnumerateObject())
            {
                if (seen.Add(prop.Name))
                {
                    if (headers.Count >= CliFileFormat.EXCEL_MAX_COLUMNS)
                    {
                        throw new InvalidDataException(
                            $"JSONL contains more than {CliFileFormat.EXCEL_MAX_COLUMNS} distinct properties; Excel worksheets support at most {CliFileFormat.EXCEL_MAX_COLUMNS} columns.");
                    }

                    headers.Add(prop.Name);
                }
            }
        }

        return (headers, recordCount);
    }

    private static JsonlRecordReader<JsonElement> OpenJsonlElementReader(Stream stream)
        => new(
            stream,
            CliJsonElementContext.Default.JsonElement,
            new JsonlReadOptions
            {
                MaxLineSizeBytes = JsonlReadOptions.Default.MaxLineSizeBytes,
                MaxRowCount = int.MaxValue,
                SkipEmptyLines = true
            },
            leaveOpen: true);
}
