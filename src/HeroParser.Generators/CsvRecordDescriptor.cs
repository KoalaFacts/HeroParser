using Microsoft.CodeAnalysis;
using System.Collections.Generic;

namespace HeroParser.Generators;

internal sealed record CsvTypeDescriptor(
    string FullyQualifiedName,
    string SafeClassName,
    IReadOnlyList<CsvMemberDescriptor> Members,
    IReadOnlyList<Diagnostic> Diagnostics,
    bool IsValueType);

internal sealed record CsvMemberDescriptor(
    string MemberName,
    string HeaderName,
    int? AttributeIndex,
    string TypeName,
    string TypeofTypeName,
    string? Format,
    string? SetterFactory,
    string? GetterFactory,
    string BaseTypeName,
    bool IsNullable,
    bool IsEnum,
    bool IsReferenceType,
    string UnderlyingTypeName,
    bool IsSpanParsable,
    bool IsUtf8SpanParsable,
    bool IsSpanFormattable,
    bool IsFormattable,
    bool IsReadOnlyMemoryChar,
    ParsedValidationRules Validation,
    string? WriteFormat,
    bool ExcludeIfAllEmpty);

/// <summary>
/// Shared constants and descriptor helpers for CSV source generation.
/// </summary>
internal readonly struct CsvGeneratorTypes
{
    internal const string GENERATED_BYTE_NAMESPACE = "HeroParser.SeparatedValues.Reading.Binding";
    internal const string BINDER_FACTORY_TYPE = "global::HeroParser.SeparatedValues.Reading.Binders.CsvRecordBinderFactory";
    internal const string BYTE_BINDER_INTERFACE_TYPE = "global::HeroParser.SeparatedValues.Reading.Binders.ICsvSourceBinder<byte, ";
    internal const string BYTE_ROW_TYPE = "global::HeroParser.SeparatedValues.Reading.Rows.CsvRow<byte>";
    internal const string PLAIN_FIELDS_TYPE = "global::HeroParser.SeparatedValues.Reading.Rows.CsvPlainFields";
    internal const string OPTIONS_TYPE = "global::HeroParser.SeparatedValues.Reading.Records.CsvRecordOptions";
    internal const string EXCEPTION_TYPE = "global::HeroParser.SeparatedValues.Core.CsvException";
    internal const string ERROR_CODE_TYPE = "global::HeroParser.SeparatedValues.Core.CsvErrorCode";
    internal const string WRITER_TYPE = "global::HeroParser.SeparatedValues.Writing.CsvRecordWriter";
    internal const string WRITER_FACTORY_TYPE = "global::HeroParser.SeparatedValues.Writing.CsvRecordWriterFactory";
    internal const string EXCEL_WRITER_TYPE = "global::HeroParser.Excels.Writing.ExcelRecordWriter";
    internal const string EXCEL_WRITER_FACTORY_TYPE = "global::HeroParser.Excels.Writing.ExcelRecordWriterFactory";

    internal static List<CsvMemberDescriptor> GetMembersWithSetters(IReadOnlyList<CsvMemberDescriptor> members)
    {
        var result = new List<CsvMemberDescriptor>(members.Count);
        foreach (var m in members)
        {
            if (m.SetterFactory != null)
                result.Add(m);
        }
        return result;
    }

    internal static List<CsvMemberDescriptor> GetMembersWithGetters(IReadOnlyList<CsvMemberDescriptor> members)
    {
        var result = new List<CsvMemberDescriptor>(members.Count);
        foreach (var m in members)
        {
            if (m.GetterFactory != null)
                result.Add(m);
        }
        return result;
    }

    internal static SpanValidationCodeEmitter CreateValidationEmitter(CsvMemberDescriptor member, bool isByte)
    {
        var indexField = $"_{member.MemberName}Index";
        var spanVar = isByte ? "utf8" : "span";
        var columnNameExpr = member.AttributeIndex.HasValue ? "null" : $"\"{member.HeaderName}\"";
        var memberExpr = member.GetterFactory is null ? $"_val_{member.MemberName}" : $"instance.{member.MemberName}";
        return new SpanValidationCodeEmitter(new SpanValidationEmitSpec(
            member.Validation,
            member.MemberName,
            member.BaseTypeName,
            memberExpr,
            spanVar,
            $"IsAllAsciiWhiteSpace({spanVar})",
            $"_pattern_{member.MemberName}",
            indexField,
            columnNameExpr,
            $"row[{indexField}].ToString()"));
    }
}
