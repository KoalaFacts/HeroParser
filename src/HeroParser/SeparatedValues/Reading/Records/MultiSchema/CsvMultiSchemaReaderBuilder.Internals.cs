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
    private void ValidateConfiguration()
    {
        if (discriminatorIndex is null && discriminatorColumnName is null)
        {
            throw new InvalidOperationException(
                "Discriminator column must be specified using WithDiscriminator().");
        }

        if (mappings.Count == 0)
        {
            throw new InvalidOperationException(
                "At least one record type must be mapped using MapRecord<T>().");
        }

        if (discriminatorColumnName is not null && !hasHeaderRow)
        {
            throw new InvalidOperationException(
                "Cannot use discriminator column name without a header row. " +
                "Either use WithDiscriminator(columnIndex) or enable HasHeaderRow().");
        }

        if (unmatchedBehavior == UnmatchedRowBehavior.CustomFactory)
        {
            throw new NotSupportedException(
                "UnmatchedRowBehavior.CustomFactory is not yet implemented. " +
                "Use UnmatchedRowBehavior.Skip or UnmatchedRowBehavior.Throw instead.");
        }
    }

    private CsvReadOptions GetParserOptions() => new()
    {
        Delimiter = delimiter,
        Quote = quote,
        MaxColumnCount = maxColumnCount,
        MaxRowCount = maxRowCount,
        UseSimdIfAvailable = useSimdIfAvailable,
        AllowNewlinesInsideQuotes = allowNewlinesInQuotes,
        EnableQuotedFields = enableQuotedFields,
        CommentCharacter = commentCharacter,
        TrimFields = trimFields,
        MaxFieldSize = maxFieldSize,
        EscapeCharacter = escapeCharacter,
        MaxRowSize = maxRowSize,
        TrackSourceLineNumbers = trackSourceLineNumbers
    };

    private CsvRecordOptions GetRecordOptions() => new()
    {
        HasHeaderRow = hasHeaderRow,
        CaseSensitiveHeaders = caseSensitiveHeaders,
        AllowMissingColumns = allowMissingColumns,
        NullValues = nullValues,
        Culture = culture,
        SkipRows = 0, // Handled separately
        Progress = null, // Handled separately
        ProgressIntervalRows = 1000
    };

    private CsvMultiSchemaBinder<char> CreateCharBinder(CsvRecordOptions recordOptions)
    {
        var packedLookup = new Dictionary<DiscriminatorKey, CsvMultiSchemaBinder<char>.BinderEntry>();
        Dictionary<string, CsvMultiSchemaBinder<char>.BinderEntry>? stringLookup = null;

        foreach (var mapping in mappings)
        {
            var binder = mapping.CharBinderFactory(recordOptions);
            var entry = CreateCharBinderEntry(binder, mapping.RecordType);

            if (mapping.PackedKey.HasValue)
            {
                packedLookup[mapping.PackedKey.Value] = entry;
            }
            else
            {
                stringLookup ??= new Dictionary<string, CsvMultiSchemaBinder<char>.BinderEntry>(
                    caseInsensitiveDiscriminator ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                stringLookup[mapping.StringValue] = entry;
            }
        }

        return new CsvMultiSchemaBinder<char>(
            discriminatorIndex,
            discriminatorColumnName,
            caseInsensitiveDiscriminator,
            unmatchedBehavior,
            packedLookup,
            stringLookup);
    }

    private CsvMultiSchemaBinder<byte> CreateByteBinder(CsvRecordOptions recordOptions)
    {
        var packedLookup = new Dictionary<DiscriminatorKey, CsvMultiSchemaBinder<byte>.BinderEntry>();
        Dictionary<string, CsvMultiSchemaBinder<byte>.BinderEntry>? stringLookup = null;

        foreach (var mapping in mappings)
        {
            var binder = mapping.ByteBinderFactory(recordOptions);
            var entry = CreateByteBinderEntry(binder, mapping.RecordType);

            if (mapping.PackedKey.HasValue)
            {
                packedLookup[mapping.PackedKey.Value] = entry;
            }
            else
            {
                stringLookup ??= new Dictionary<string, CsvMultiSchemaBinder<byte>.BinderEntry>(
                    caseInsensitiveDiscriminator ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                stringLookup[mapping.StringValue] = entry;
            }
        }

        return new CsvMultiSchemaBinder<byte>(
            discriminatorIndex,
            discriminatorColumnName,
            caseInsensitiveDiscriminator,
            unmatchedBehavior,
            packedLookup,
            stringLookup);
    }

    private static CsvMultiSchemaBinder<char>.BinderEntry CreateCharBinderEntry(object binder, Type recordType)
    {
        // Use reflection to create the properly typed entry
        var method = typeof(CsvMultiSchemaBinder<char>).GetMethod(
            "CreateEntry",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

        var genericMethod = method!.MakeGenericMethod(recordType);
        return (CsvMultiSchemaBinder<char>.BinderEntry)genericMethod.Invoke(null, [binder])!;
    }

    private static CsvMultiSchemaBinder<byte>.BinderEntry CreateByteBinderEntry(object binder, Type recordType)
    {
        var method = typeof(CsvMultiSchemaBinder<byte>).GetMethod(
            "CreateEntry",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

        var genericMethod = method!.MakeGenericMethod(recordType);
        return (CsvMultiSchemaBinder<byte>.BinderEntry)genericMethod.Invoke(null, [binder])!;
    }
}
