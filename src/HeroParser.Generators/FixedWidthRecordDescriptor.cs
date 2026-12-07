using Microsoft.CodeAnalysis;
using System.Collections.Generic;
using System.Globalization;

namespace HeroParser.Generators;

internal sealed record FixedWidthTypeDescriptor(
    string FullyQualifiedName,
    string SafeClassName,
    IReadOnlyList<FixedWidthMemberDescriptor> Members,
    IReadOnlyList<Diagnostic> Diagnostics,
    bool IsValueType);

internal sealed record FixedWidthMemberDescriptor(
    string MemberName,
    int Start,
    int Length,
    char PadChar,
    string Alignment,
    string TypeName,
    string TypeofTypeName,
    string? Format,
    string? WriteFormat,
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
    ParsedValidationRules Validation);

/// <summary>
/// Shared constants and descriptor helpers for fixed-width source generation.
/// </summary>
internal readonly struct FixedWidthGeneratorTypes
{
    internal const string GENERATED_NAMESPACE = "HeroParser.FixedWidths.Records.Binding";
    internal const string BINDER_FACTORY_TYPE = "global::HeroParser.FixedWidths.Records.Binding.FixedWidthRecordBinderFactory";
    internal const string WRITER_TYPE = "global::HeroParser.FixedWidths.Writing.FixedWidthRecordWriter";
    internal const string WRITER_FACTORY_TYPE = "global::HeroParser.FixedWidths.Writing.FixedWidthRecordWriterFactory";
    internal const string FIELD_ALIGNMENT_TYPE = "global::HeroParser.FieldAlignment";
    internal const string DESCRIPTOR_TYPE = "global::HeroParser.FixedWidths.Records.Binding.FixedWidthRecordDescriptor";
    internal const string PROPERTY_DESCRIPTOR_TYPE = "global::HeroParser.FixedWidths.Records.Binding.FixedWidthPropertyDescriptor";
    internal const string BINDER_INTERFACE_TYPE = "global::HeroParser.FixedWidths.Records.Binding.IFixedWidthSourceBinder";
    internal const string BYTE_BINDER_INTERFACE_TYPE = "global::HeroParser.FixedWidths.Records.Binding.IFixedWidthByteSourceBinder";

    internal static List<FixedWidthMemberDescriptor> GetMembersWithSetters(IReadOnlyList<FixedWidthMemberDescriptor> members)
    {
        var result = new List<FixedWidthMemberDescriptor>(members.Count);
        foreach (var m in members)
        {
            if (m.SetterFactory != null)
                result.Add(m);
        }
        return result;
    }

    internal static List<FixedWidthMemberDescriptor> GetMembersWithGetters(IReadOnlyList<FixedWidthMemberDescriptor> members)
    {
        var result = new List<FixedWidthMemberDescriptor>(members.Count);
        foreach (var m in members)
        {
            if (m.GetterFactory != null)
                result.Add(m);
        }
        return result;
    }

    internal static string GetAlignmentName(int value)
    {
        return value switch
        {
            0 => "Left",
            1 => "Right",
            2 => "Center",
            3 => "None",
            _ => "Left"
        };
    }

    internal static bool IsBuiltInFixedWidthType(FixedWidthMemberDescriptor member)
    {
        if (member.IsEnum)
            return true;

        return member.BaseTypeName switch
        {
            "string" or
            "int" or "System.Int32" or
            "long" or "System.Int64" or
            "short" or "System.Int16" or
            "byte" or "System.Byte" or
            "uint" or "System.UInt32" or
            "ulong" or "System.UInt64" or
            "ushort" or "System.UInt16" or
            "sbyte" or "System.SByte" or
            "System.Int128" or
            "System.UInt128" or
            "System.Numerics.BigInteger" or
            "decimal" or "System.Decimal" or
            "double" or "System.Double" or
            "float" or "System.Single" or
            "System.Half" or
            "bool" or "System.Boolean" or
            "char" or "System.Char" or
            "System.DateTime" or
            "System.DateTimeOffset" or
            "System.DateOnly" or
            "System.TimeOnly" or
            "System.TimeSpan" or
            "System.Guid" or
            "System.Uri" or
            "byte[]" or "System.Byte[]" => true,
            _ => false
        };
    }

    internal static SpanValidationCodeEmitter CreateValidationEmitter(FixedWidthMemberDescriptor member, bool isByte)
    {
        var spanVar = isByte ? "utf8" : "span";
        var nullOrWs = isByte
            ? "utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8)"
            : "span.IsEmpty || span.IsWhiteSpace()";
        var patternField = isByte
            ? $"_byte_pattern_{member.MemberName}"
            : $"_pattern_{member.MemberName}";
        var rawValue = isByte
            ? "FixedWidthUtf8BindingHelper.Decode(utf8)"
            : "new string(span)";

        return new SpanValidationCodeEmitter(new SpanValidationEmitSpec(
            member.Validation,
            member.MemberName,
            member.BaseTypeName,
            $"instance.{member.MemberName}",
            spanVar,
            nullOrWs,
            patternField,
            member.Start.ToString(CultureInfo.InvariantCulture),
            "null",
            rawValue));
    }
}
