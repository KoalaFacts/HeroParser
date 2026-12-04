using System.Text;
using HeroParser.FixedWidths;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;

namespace HeroParser.Conversion;

/// <summary>
/// Defines a field in a fixed-width record for conversion purposes.
/// </summary>
/// <remarks>
/// Used by <see cref="CsvToFixedWidthConverter"/> and <see cref="FixedWidthToCsvConverter"/>
/// to describe the field layout for conversion between CSV and fixed-width formats.
/// </remarks>
public sealed class FixedWidthFieldDefinition
{
    /// <summary>
    /// Gets the column/field name (used for header matching).
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the field width in characters.
    /// </summary>
    public int Width { get; }

    /// <summary>
    /// Gets the field alignment.
    /// </summary>
    public FieldAlignment Alignment { get; }

    /// <summary>
    /// Gets the padding character.
    /// </summary>
    public char PadChar { get; }

    /// <summary>
    /// Creates a new field definition.
    /// </summary>
    /// <param name="name">The column name.</param>
    /// <param name="width">The field width in characters (must be positive).</param>
    /// <param name="alignment">The field alignment (default: Left).</param>
    /// <param name="padChar">The padding character (default: space).</param>
    public FixedWidthFieldDefinition(string name, int width, FieldAlignment alignment = FieldAlignment.Left, char padChar = ' ')
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);

        Name = name;
        Width = width;
        Alignment = alignment;
        PadChar = padChar;
    }
}

/// <summary>
/// Options for CSV-to-fixed-width conversion.
/// </summary>
public sealed record CsvToFixedWidthOptions
{
    /// <summary>
    /// Gets or sets the CSV delimiter character (default: comma).
    /// </summary>
    public char Delimiter { get; init; } = ',';

    /// <summary>
    /// Gets or sets whether to include a fixed-width header row (default: false).
    /// </summary>
    public bool IncludeHeader { get; init; }

    /// <summary>
    /// Gets or sets the newline sequence for output (default: CRLF).
    /// </summary>
    public string NewLine { get; init; } = "\r\n";

    /// <summary>
    /// Gets or sets whether header matching should be case-sensitive (default: false).
    /// </summary>
    public bool CaseSensitiveHeaders { get; init; }

    /// <summary>
    /// Gets the default options.
    /// </summary>
    public static CsvToFixedWidthOptions Default { get; } = new();
}

/// <summary>
/// Converts CSV data to fixed-width format.
/// </summary>
/// <remarks>
/// <para>
/// Maps CSV columns to fixed-width fields by matching column names from the CSV header
/// to the field definitions. Values are padded or truncated to fit the specified widths.
/// </para>
/// <para>
/// Thread-Safety: All methods are thread-safe as they operate on local state only.
/// </para>
/// </remarks>
public static class CsvToFixedWidthConverter
{
    /// <summary>
    /// Converts CSV data to fixed-width format.
    /// </summary>
    /// <param name="csvData">The CSV input data.</param>
    /// <param name="columns">The fixed-width field definitions.</param>
    /// <param name="options">Optional conversion options.</param>
    /// <returns>The fixed-width formatted output.</returns>
    public static string Convert(string csvData, IReadOnlyList<FixedWidthFieldDefinition> columns, CsvToFixedWidthOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(csvData);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
            throw new ArgumentException("At least one column definition is required.", nameof(columns));

        options ??= CsvToFixedWidthOptions.Default;

        var readOptions = new SeparatedValues.Core.CsvReadOptions { Delimiter = options.Delimiter };
        var reader = Csv.ReadFromText(csvData, readOptions);

        // Read header to build column index mapping
        if (!reader.MoveNext())
        {
            if (options.IncludeHeader)
            {
                var sbHeader = new System.Text.StringBuilder();
                WriteFixedWidthRow(sbHeader, columns, [.. columns.Select(c => c.Name)]);
                sbHeader.Append(options.NewLine);
                return sbHeader.ToString();
            }
            return "";
        }

        var headerRow = reader.Current;
        var headerNames = new string[headerRow.ColumnCount];
        for (int i = 0; i < headerRow.ColumnCount; i++)
            headerNames[i] = headerRow[i].UnquoteToString().Trim();

        // Map field definitions to CSV column indices
        var comparison = options.CaseSensitiveHeaders ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var columnMap = new int[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            var targetName = columns[i].Name.Trim();
            columnMap[i] = Array.FindIndex(headerNames, h => string.Equals(h, targetName, comparison));
        }

        int recordLength = 0;
        foreach (var col in columns)
            recordLength += col.Width;

        var sb = new System.Text.StringBuilder();

        // Optional header
        if (options.IncludeHeader)
        {
            WriteFixedWidthRow(sb, columns, [.. columns.Select(c => c.Name)]);
            sb.Append(options.NewLine);
        }

        // Data rows
        bool hasData = false;
        while (reader.MoveNext())
        {
            hasData = true;
            var row = reader.Current;
            var values = new string[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                var csvIndex = columnMap[i];
                values[i] = (csvIndex >= 0 && csvIndex < row.ColumnCount)
                    ? row[csvIndex].UnquoteToString()
                    : "";
            }

            WriteFixedWidthRow(sb, columns, values);
            sb.Append(options.NewLine);
        }

        return (hasData || options.IncludeHeader) ? sb.ToString() : "";
    }

    /// <summary>
    /// Converts a CSV file to a fixed-width file, supporting transparent <c>.gz</c>, <c>.br</c>, and <c>.zst</c>/<c>.zstd</c> compression.
    /// </summary>
    /// <param name="csvPath">The source CSV file path.</param>
    /// <param name="fixedWidthPath">The destination fixed-width file path.</param>
    /// <param name="columns">The fixed-width field definitions.</param>
    /// <param name="options">Optional conversion options.</param>
    public static void ConvertFile(
        string csvPath,
        string fixedWidthPath,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        CsvToFixedWidthOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(csvPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fixedWidthPath);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
            throw new ArgumentException("At least one column definition is required.", nameof(columns));

        using var inputStream = new CompressedFile(csvPath).OpenRead(
            bufferSize: 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var outputStream = new CompressedFile(fixedWidthPath).OpenWrite();
        ConvertAsync(inputStream, outputStream, columns, options).AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Asynchronously converts a CSV stream to fixed-width format written into an output stream, leaving both streams open.
    /// </summary>
    /// <param name="csvStream">The readable UTF-8 CSV input stream.</param>
    /// <param name="fixedWidthStream">The writable fixed-width output stream.</param>
    /// <param name="columns">The fixed-width field definitions.</param>
    /// <param name="options">Optional conversion options.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public static async ValueTask ConvertAsync(
        Stream csvStream,
        Stream fixedWidthStream,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        CsvToFixedWidthOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(csvStream);
        ArgumentNullException.ThrowIfNull(fixedWidthStream);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
            throw new ArgumentException("At least one column definition is required.", nameof(columns));

        options ??= CsvToFixedWidthOptions.Default;

        var readOptions = new CsvReadOptions { Delimiter = options.Delimiter };
        await using var reader = Csv.CreateAsyncStreamReader(csvStream, readOptions, leaveOpen: true);
        await using var writer = new StreamWriter(
            fixedWidthStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 16 * 1024,
            leaveOpen: true);

        var sb = new StringBuilder();

        if (!await reader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            if (options.IncludeHeader)
            {
                WriteFixedWidthRow(sb, columns, [.. columns.Select(c => c.Name)]);
                sb.Append(options.NewLine);
                await writer.WriteAsync(sb.ToString().AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        var headerRow = reader.Current;
        var headerNames = new string[headerRow.ColumnCount];
        for (int i = 0; i < headerRow.ColumnCount; i++)
            headerNames[i] = headerRow[i].UnquoteToString().Trim();

        var comparison = options.CaseSensitiveHeaders ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var columnMap = new int[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            var targetName = columns[i].Name.Trim();
            columnMap[i] = Array.FindIndex(headerNames, h => string.Equals(h, targetName, comparison));
        }

        if (options.IncludeHeader)
        {
            WriteFixedWidthRow(sb, columns, [.. columns.Select(c => c.Name)]);
            sb.Append(options.NewLine);
            await writer.WriteAsync(sb.ToString().AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        var values = new string[columns.Count];
        while (await reader.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = reader.Current;
            for (int i = 0; i < columns.Count; i++)
            {
                int csvIndex = columnMap[i];
                values[i] = (csvIndex >= 0 && csvIndex < row.ColumnCount)
                    ? row[csvIndex].UnquoteToString()
                    : "";
            }

            sb.Clear();
            WriteFixedWidthRow(sb, columns, values);
            sb.Append(options.NewLine);
            await writer.WriteAsync(sb.ToString().AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously converts a CSV file to a fixed-width file, supporting transparent <c>.gz</c>, <c>.br</c>, and <c>.zst</c>/<c>.zstd</c> compression.
    /// </summary>
    /// <param name="csvPath">The source CSV file path.</param>
    /// <param name="fixedWidthPath">The destination fixed-width file path.</param>
    /// <param name="columns">The fixed-width field definitions.</param>
    /// <param name="options">Optional conversion options.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    public static async ValueTask ConvertFileAsync(
        string csvPath,
        string fixedWidthPath,
        IReadOnlyList<FixedWidthFieldDefinition> columns,
        CsvToFixedWidthOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(csvPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(fixedWidthPath);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
            throw new ArgumentException("At least one column definition is required.", nameof(columns));

        await using var inputStream = new CompressedFile(csvPath).OpenRead(
            bufferSize: 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var outputStream = new CompressedFile(fixedWidthPath).OpenWrite();
        await ConvertAsync(inputStream, outputStream, columns, options, cancellationToken).ConfigureAwait(false);
    }

    private static void WriteFixedWidthRow(System.Text.StringBuilder sb, IReadOnlyList<FixedWidthFieldDefinition> columns, string[] values)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            var value = i < values.Length ? values[i] : "";

            // Truncate if too long
            if (value.Length > col.Width)
                value = value[..col.Width];

            switch (col.Alignment)
            {
                case FieldAlignment.Right:
                    sb.Append(new string(col.PadChar, col.Width - value.Length));
                    sb.Append(value);
                    break;
                case FieldAlignment.Center:
                    int leftPad = (col.Width - value.Length) / 2;
                    int rightPad = col.Width - value.Length - leftPad;
                    sb.Append(new string(col.PadChar, leftPad));
                    sb.Append(value);
                    sb.Append(new string(col.PadChar, rightPad));
                    break;
                case FieldAlignment.Left:
                case FieldAlignment.None:
                default:
                    sb.Append(value);
                    sb.Append(new string(col.PadChar, col.Width - value.Length));
                    break;
            }
        }
    }
}
