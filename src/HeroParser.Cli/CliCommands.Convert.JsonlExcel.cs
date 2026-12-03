using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HeroParser.AI;
using HeroParser.Conversion;
using HeroParser.Excels.Reading.Data;
using HeroParser.Excels.Xlsx;
using HeroParser.FixedWidths;
using HeroParser.FixedWidths.Writing;
using HeroParser.Htbs.Records;
using HeroParser.JsonLines.Reading;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Detection;
using HeroParser.SeparatedValues.Validation;
using HeroParser.SeparatedValues.Writing;
using HeroParser.Cli.AI;
using AnsiConsole = HeroParser.Console.AnsiConsole;
using Color = HeroParser.Console.Color;
using Markup = HeroParser.Console.Markup;
using Panel = HeroParser.Console.Panel;
using Rule = HeroParser.Console.Rule;
using Style = HeroParser.Console.Style;
using Table = HeroParser.Console.Table;
using Text = HeroParser.Console.Text;
using ProgressBarColumn = HeroParser.Console.ProgressBarColumn;
using TaskDescriptionColumn = HeroParser.Console.TaskDescriptionColumn;
using PercentageColumn = HeroParser.Console.PercentageColumn;
using RemainingTimeColumn = HeroParser.Console.RemainingTimeColumn;
using SpinnerColumn = HeroParser.Console.SpinnerColumn;
using TableBorder = HeroParser.Console.TableBorder;
using BoxBorder = HeroParser.Console.BoxBorder;
using PanelHeader = HeroParser.Console.PanelHeader;
using SysConsole = System.Console;

namespace HeroParser.Cli;

internal sealed partial class CliCommands
{
    private static void ConvertJsonlToExcel(string inputPath, string outputPath, string sheetName)
    {
        var (headers, recordCount) = CollectJsonlHeaders(inputPath);
        if (recordCount > 0 && headers.Count == 0)
            throw new InvalidDataException("JSONL contains object records with no properties; cannot create a zero-column Excel worksheet.");

        WriteAtomically(outputPath, stagingPath =>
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

                using var inStream = OpenReadStream(inputPath, bufferSize: 4096, FileOptions.SequentialScan);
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

                        WriteExcelCellFromJson(sheetWriter, presentCells[i].ColIndex, presentCells[i].Value);
                    }
                    sheetWriter.EndRow();
                }
            }

            sheetWriter.Close();
        });
    }

    private static (List<string> Headers, int RecordCount) CollectJsonlHeaders(string inputPath)
    {
        List<string> headers = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        int recordCount = 0;

        using var inStream = OpenReadStream(inputPath, bufferSize: 4096, FileOptions.SequentialScan);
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
                    if (headers.Count >= EXCEL_MAX_COLUMNS)
                    {
                        throw new InvalidDataException(
                            $"JSONL contains more than {EXCEL_MAX_COLUMNS} distinct properties; Excel worksheets support at most {EXCEL_MAX_COLUMNS} columns.");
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

    private static void WriteExcelCellFromJson(XlsxWriter.SheetWriter sheetWriter, int columnIndex, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when TryGetLosslessExcelNumber(value, out double num):
                sheetWriter.WriteCellNumber(columnIndex, num);
                break;
            case JsonValueKind.True:
                sheetWriter.WriteCellBoolean(columnIndex, true);
                break;
            case JsonValueKind.False:
                sheetWriter.WriteCellBoolean(columnIndex, false);
                break;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                sheetWriter.WriteCellEmpty(columnIndex);
                break;
            case JsonValueKind.String:
                sheetWriter.WriteCellString(columnIndex, value.GetString() ?? string.Empty);
                break;
            case JsonValueKind.Object:
            case JsonValueKind.Array:
            case JsonValueKind.Number:
            default:
                sheetWriter.WriteCellString(columnIndex, value.GetRawText());
                break;
        }
    }

    private static bool TryGetLosslessExcelNumber(JsonElement value, out double number)
    {
        const long MAX_EXCEL_EXACT_INTEGER = 999_999_999_999_999L;
        const double MIN_NORMAL_DOUBLE = 2.2250738585072014e-308;

        string raw = value.GetRawText();
        if (!raw.AsSpan().ContainsAny('.', 'e', 'E'))
        {
            if (!(raw.Length >= 2 && raw[0] == '-' && raw[1] == '0') &&
                value.TryGetInt64(out long intVal) &&
                intVal is >= -MAX_EXCEL_EXACT_INTEGER and <= MAX_EXCEL_EXACT_INTEGER)
            {
                number = intVal;
                return true;
            }

            number = 0;
            return false;
        }

        if (!value.TryGetDouble(out double d) || !double.IsFinite(d))
        {
            number = 0;
            return false;
        }

        if (d != 0d && Math.Abs(d) < MIN_NORMAL_DOUBLE)
        {
            number = 0;
            return false;
        }

        Span<char> formatted = stackalloc char[64];
        if (!d.TryFormat(formatted, out int written, provider: CultureInfo.InvariantCulture))
        {
            number = 0;
            return false;
        }

        Span<char> rawSig = stackalloc char[15];
        Span<char> fmtSig = stackalloc char[15];
        if (!TryCanonicalizeDecimalNumber(raw.AsSpan(), rawSig, out int rawSigLen, out long rawExp10, out bool rawIsZero, out bool rawIsNeg) ||
            !TryCanonicalizeDecimalNumber(formatted[..written], fmtSig, out int fmtSigLen, out long fmtExp10, out bool fmtIsZero, out bool fmtIsNeg))
        {
            number = 0;
            return false;
        }

        if (rawIsZero != fmtIsZero || rawIsNeg != fmtIsNeg)
        {
            number = 0;
            return false;
        }

        if (!rawIsZero && (rawExp10 != fmtExp10 || !rawSig[..rawSigLen].SequenceEqual(fmtSig[..fmtSigLen])))
        {
            number = 0;
            return false;
        }

        number = d;
        return true;
    }

    private static bool TryCanonicalizeDecimalNumber(
        ReadOnlySpan<char> text,
        Span<char> sigDigits,
        out int sigLen,
        out long exp10,
        out bool isZero,
        out bool isNegative)
    {
        sigLen = 0;
        exp10 = 0;
        isZero = false;
        isNegative = false;

        if (text.IsEmpty)
            return false;

        int i = 0;
        if (text[i] == '-')
        {
            isNegative = true;
            i++;
        }
        else if (text[i] == '+')
        {
            i++;
        }

        bool seenDot = false;
        bool anyDigit = false;
        int firstNonZeroIdx = -1;
        int digitsBeforeDot = 0;
        int totalDigits = 0;
        int pendingZeros = 0;

        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (c is 'e' or 'E')
            {
                i++;
                break;
            }

            if (c == '.')
            {
                if (seenDot)
                    return false;
                seenDot = true;
                continue;
            }

            if (c < '0' || c > '9')
                return false;

            anyDigit = true;
            if (!seenDot)
                digitsBeforeDot++;

            if (firstNonZeroIdx < 0)
            {
                if (c != '0')
                {
                    if (sigDigits.Length == 0)
                        return false;
                    firstNonZeroIdx = totalDigits;
                    sigDigits[0] = c;
                    sigLen = 1;
                }
            }
            else if (c == '0')
            {
                pendingZeros++;
            }
            else
            {
                if (sigLen + pendingZeros + 1 > sigDigits.Length)
                    return false;
                for (int z = 0; z < pendingZeros; z++)
                    sigDigits[sigLen++] = '0';
                pendingZeros = 0;
                sigDigits[sigLen++] = c;
            }

            totalDigits++;
        }

        if (!anyDigit)
            return false;

        long explicitExp = 0;
        if (i < text.Length)
        {
            if (!long.TryParse(text[i..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out explicitExp))
                return false;
        }
        else if (text[^1] is 'e' or 'E')
        {
            return false;
        }

        if (firstNonZeroIdx < 0)
        {
            isZero = true;
            sigLen = 0;
            exp10 = 0;
            return true;
        }

        long baseExp = (long)digitsBeforeDot - 1 - firstNonZeroIdx;
        try
        {
            exp10 = checked(baseExp + explicitExp);
        }
        catch (OverflowException)
        {
            return false;
        }

        return true;
    }
}
