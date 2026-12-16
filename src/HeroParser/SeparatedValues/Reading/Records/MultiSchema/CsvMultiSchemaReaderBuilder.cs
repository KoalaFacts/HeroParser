using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using HeroParser.Internal;
using HeroParser.SeparatedValues.Core;
using HeroParser.SeparatedValues.Reading.Binders;
using HeroParser.SeparatedValues.Reading.Rows;

namespace HeroParser.SeparatedValues.Reading.Records.MultiSchema;

/// <summary>
/// Represents a mapping from a discriminator value to a record type.
/// </summary>
internal readonly struct DiscriminatorMapping
{
    public readonly string StringValue;
    public readonly DiscriminatorKey? PackedKey;
    public readonly Type RecordType;
    public readonly Func<CsvRecordOptions?, object> CharBinderFactory;
    public readonly Func<CsvRecordOptions?, object> ByteBinderFactory;

    public DiscriminatorMapping(
        string stringValue,
        DiscriminatorKey? packedKey,
        Type recordType,
        Func<CsvRecordOptions?, object> charBinderFactory,
        Func<CsvRecordOptions?, object> byteBinderFactory)
    {
        StringValue = stringValue;
        PackedKey = packedKey;
        RecordType = recordType;
        CharBinderFactory = charBinderFactory;
        ByteBinderFactory = byteBinderFactory;
    }
}

/// <summary>
/// Fluent builder for configuring multi-schema CSV reading where different rows
/// map to different record types based on a discriminator column value.
/// </summary>
/// <remarks>
/// <para>
/// Multi-schema CSV parsing is common in banking and financial formats like NACHA, BAI, and EDI,
/// where files contain header, detail, and trailer records identified by a record type code.
/// </para>
/// <para>
/// This builder provides a zero-allocation fast path for discriminators up to 8 ASCII characters,
/// which covers the vast majority of real-world banking formats.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// foreach (var record in Csv.Read()
///     .WithMultiSchema()
///     .WithDiscriminator("RecordType")
///     .MapRecord&lt;HeaderRecord&gt;("H")
///     .MapRecord&lt;DetailRecord&gt;("D")
///     .MapRecord&lt;TrailerRecord&gt;("T")
///     .AllowMissingColumns()
///     .FromText(csv))
/// {
///     switch (record)
///     {
///         case HeaderRecord h: // ...
///         case DetailRecord d: // ...
///         case TrailerRecord t: // ...
///     }
/// }
/// </code>
/// </example>
public sealed partial class CsvMultiSchemaReaderBuilder
{
    // Parser options (inherited from CsvRowReaderBuilder)
    private char delimiter = ',';
    private char quote = '"';
    private int maxColumnCount = 100;
    private int maxRowCount = 100_000;
    private bool useSimdIfAvailable = true;
    private bool allowNewlinesInQuotes = false;
    private bool enableQuotedFields = true;
    private char? commentCharacter = null;
    private bool trimFields = false;
    private int? maxFieldSize = null;
    private char? escapeCharacter = null;
    private int? maxRowSize = 512 * 1024;
    private bool trackSourceLineNumbers = false;

    // Record options
    private bool hasHeaderRow = true;
    private bool caseSensitiveHeaders = false;
    private bool allowMissingColumns = false;
    private IReadOnlyList<string>? nullValues = null;
    private CultureInfo culture = CultureInfo.InvariantCulture;
    private int skipRows = 0;
    private IProgress<CsvProgress>? progress = null;
    private int progressIntervalRows = 1000;

    // Multi-schema config
    private int? discriminatorIndex;
    private string? discriminatorColumnName;
    private bool caseInsensitiveDiscriminator = false;
    private UnmatchedRowBehavior unmatchedBehavior = UnmatchedRowBehavior.Skip;
    private readonly List<DiscriminatorMapping> mappings = [];

    internal CsvMultiSchemaReaderBuilder() { }

    internal CsvMultiSchemaReaderBuilder(CsvReadOptions parserOptions)
    {
        delimiter = parserOptions.Delimiter;
        quote = parserOptions.Quote;
        maxColumnCount = parserOptions.MaxColumnCount;
        maxRowCount = parserOptions.MaxRowCount;
        useSimdIfAvailable = parserOptions.UseSimdIfAvailable;
        allowNewlinesInQuotes = parserOptions.AllowNewlinesInsideQuotes;
        enableQuotedFields = parserOptions.EnableQuotedFields;
        commentCharacter = parserOptions.CommentCharacter;
        trimFields = parserOptions.TrimFields;
        maxFieldSize = parserOptions.MaxFieldSize;
        escapeCharacter = parserOptions.EscapeCharacter;
        maxRowSize = parserOptions.MaxRowSize;
        trackSourceLineNumbers = parserOptions.TrackSourceLineNumbers;
    }

}
