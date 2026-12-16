using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Binders;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.SeparatedValues.Reading.Records.MultiSchema;

public sealed partial class CsvMultiSchemaReaderBuilder
{
    /// <summary>Sets the field delimiter character (default is comma).</summary>
    public CsvMultiSchemaReaderBuilder WithDelimiter(char newDelimiter)
    {
        delimiter = newDelimiter;
        return this;
    }

    /// <summary>Sets the quote character (default is double quote).</summary>
    public CsvMultiSchemaReaderBuilder WithQuote(char newQuote)
    {
        quote = newQuote;
        return this;
    }

    /// <summary>Sets the maximum number of columns per row.</summary>
    public CsvMultiSchemaReaderBuilder WithMaxColumnCount(int count)
    {
        maxColumnCount = count;
        return this;
    }

    /// <summary>Sets the maximum number of rows to parse.</summary>
    public CsvMultiSchemaReaderBuilder WithMaxRows(int maxRows)
    {
        maxRowCount = maxRows;
        return this;
    }

    /// <summary>Enables or disables SIMD acceleration.</summary>
    public CsvMultiSchemaReaderBuilder UseSimd(bool enabled = true)
    {
        useSimdIfAvailable = enabled;
        return this;
    }

    /// <summary>Enables support for newlines inside quoted fields.</summary>
    public CsvMultiSchemaReaderBuilder AllowNewlinesInQuotes(bool allow = true)
    {
        allowNewlinesInQuotes = allow;
        return this;
    }

    /// <summary>Enables or disables quoted field handling.</summary>
    public CsvMultiSchemaReaderBuilder EnableQuotedFields(bool enabled = true)
    {
        enableQuotedFields = enabled;
        return this;
    }

    /// <summary>Sets the comment character for skipping lines.</summary>
    public CsvMultiSchemaReaderBuilder WithCommentCharacter(char? commentChar)
    {
        commentCharacter = commentChar;
        return this;
    }

    /// <summary>Enables trimming of whitespace from field values.</summary>
    public CsvMultiSchemaReaderBuilder TrimFields(bool trim = true)
    {
        trimFields = trim;
        return this;
    }

    /// <summary>Sets the maximum field size in characters.</summary>
    public CsvMultiSchemaReaderBuilder WithMaxFieldSize(int? maxSize)
    {
        maxFieldSize = maxSize;
        return this;
    }

    /// <summary>Sets the escape character for escaping special characters.</summary>
    public CsvMultiSchemaReaderBuilder WithEscapeCharacter(char? escapeChar)
    {
        escapeCharacter = escapeChar;
        return this;
    }

    /// <summary>Sets the maximum row size for streaming readers (characters for UTF-16, bytes for UTF-8).</summary>
    public CsvMultiSchemaReaderBuilder WithMaxRowSize(int? maxSize)
    {
        maxRowSize = maxSize;
        return this;
    }

    /// <summary>Enables tracking of source line numbers.</summary>
    public CsvMultiSchemaReaderBuilder TrackSourceLineNumbers(bool track = true)
    {
        trackSourceLineNumbers = track;
        return this;
    }

    /// <summary>Specifies whether the CSV has a header row (default is true).</summary>
    public CsvMultiSchemaReaderBuilder HasHeaderRow(bool hasHeader = true)
    {
        hasHeaderRow = hasHeader;
        return this;
    }

    /// <summary>Specifies that the CSV has no header row.</summary>
    public CsvMultiSchemaReaderBuilder NoHeaderRow()
    {
        hasHeaderRow = false;
        return this;
    }

    /// <summary>Makes header name matching case-sensitive.</summary>
    public CsvMultiSchemaReaderBuilder CaseSensitiveHeaders(bool caseSensitive = true)
    {
        caseSensitiveHeaders = caseSensitive;
        return this;
    }

    /// <summary>Allows missing columns without throwing an exception.</summary>
    public CsvMultiSchemaReaderBuilder AllowMissingColumns(bool allow = true)
    {
        allowMissingColumns = allow;
        return this;
    }

    /// <summary>Specifies values to treat as null during parsing.</summary>
    public CsvMultiSchemaReaderBuilder WithNullValues(params string[] values)
    {
        nullValues = values;
        return this;
    }

    /// <summary>Sets the culture for parsing culture-sensitive values.</summary>
    public CsvMultiSchemaReaderBuilder WithCulture(CultureInfo newCulture)
    {
        culture = newCulture;
        return this;
    }

    /// <summary>Skips the specified number of rows from the start.</summary>
    public CsvMultiSchemaReaderBuilder SkipRows(int count)
    {
        skipRows = count;
        return this;
    }

    /// <summary>Sets the progress reporter for tracking parsing progress.</summary>
    public CsvMultiSchemaReaderBuilder WithProgress(IProgress<CsvProgress> progressReporter, int intervalRows = 1000)
    {
        progress = progressReporter;
        progressIntervalRows = intervalRows;
        return this;
    }

    /// <summary>
    /// Specifies the discriminator column by zero-based index.
    /// </summary>
    /// <param name="columnIndex">The zero-based column index containing the record type code.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvMultiSchemaReaderBuilder WithDiscriminator(int columnIndex)
    {
        if (columnIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(columnIndex), "Column index must be non-negative.");

        discriminatorIndex = columnIndex;
        discriminatorColumnName = null;
        return this;
    }

    /// <summary>
    /// Specifies the discriminator column by header name.
    /// </summary>
    /// <param name="columnName">The header name of the column containing the record type code.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvMultiSchemaReaderBuilder WithDiscriminator(string columnName)
    {
        ArgumentNullException.ThrowIfNull(columnName);

        discriminatorColumnName = columnName;
        discriminatorIndex = null;
        return this;
    }

    /// <summary>
    /// Makes discriminator value matching case-insensitive.
    /// </summary>
    /// <returns>This builder for method chaining.</returns>
    public CsvMultiSchemaReaderBuilder CaseInsensitiveDiscriminator(bool caseInsensitive = true)
    {
        caseInsensitiveDiscriminator = caseInsensitive;
        return this;
    }

    /// <summary>
    /// Maps a string discriminator value to a record type.
    /// </summary>
    /// <typeparam name="T">The record type to create for rows with this discriminator value.</typeparam>
    /// <param name="discriminatorValue">The discriminator value that identifies this record type.</param>
    /// <returns>This builder for method chaining.</returns>
    public CsvMultiSchemaReaderBuilder MapRecord<T>(string discriminatorValue) where T : new()
    {
        ArgumentNullException.ThrowIfNull(discriminatorValue);

        // Try to create packed key for fast lookup
        var normalizedValue = caseInsensitiveDiscriminator
            ? discriminatorValue.ToLowerInvariant()
            : discriminatorValue;

        DiscriminatorKey? packedKey = null;
        if (DiscriminatorKey.TryCreate(normalizedValue.AsSpan(), out var key))
        {
            packedKey = key;
        }

        // Capture current delimiter for char binder factory
        var currentDelimiter = delimiter;
        mappings.Add(new DiscriminatorMapping(
            normalizedValue,
            packedKey,
            typeof(T),
            options => CsvRecordBinderFactory.GetCharBinder<T>(options, currentDelimiter),
            CsvRecordBinderFactory.GetByteBinder<T>));

        return this;
    }

    /// <summary>
    /// Maps an integer discriminator value to a record type.
    /// </summary>
    /// <typeparam name="T">The record type to create for rows with this discriminator value.</typeparam>
    /// <param name="discriminatorValue">The integer discriminator value that identifies this record type.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <remarks>
    /// This is a convenience overload for numeric discriminators common in formats like NACHA.
    /// The integer is converted to its invariant-culture string representation for matching.
    /// </remarks>
    public CsvMultiSchemaReaderBuilder MapRecord<T>(int discriminatorValue) where T : new()
    {
        // Format int to string without allocating via ToString()
        // Use stack buffer for common case (integers fit in 16 chars)
        Span<char> buffer = stackalloc char[16];
        if (!discriminatorValue.TryFormat(buffer, out int charsWritten, provider: CultureInfo.InvariantCulture))
        {
            // Should never happen for int32
            throw new InvalidOperationException("Failed to format integer discriminator.");
        }

        var formattedValue = buffer[..charsWritten];

        // Try to create packed key for fast lookup
        DiscriminatorKey? packedKey = null;
        string normalizedValue;

        if (caseInsensitiveDiscriminator)
        {
            // For case-insensitive, normalize to lowercase
            if (DiscriminatorKey.TryCreateLowercase(formattedValue, out var key))
            {
                packedKey = key;
            }
            normalizedValue = new string(formattedValue).ToLowerInvariant();
        }
        else
        {
            if (DiscriminatorKey.TryCreate(formattedValue, out var key))
            {
                packedKey = key;
            }
            normalizedValue = new string(formattedValue);
        }

        // Capture current delimiter for char binder factory
        var currentDelimiter = delimiter;
        mappings.Add(new DiscriminatorMapping(
            normalizedValue,
            packedKey,
            typeof(T),
            options => CsvRecordBinderFactory.GetCharBinder<T>(options, currentDelimiter),
            CsvRecordBinderFactory.GetByteBinder<T>));

        return this;
    }

}
