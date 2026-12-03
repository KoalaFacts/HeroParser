using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class CsvRecordBinderGenerator
{
    private static void EmitByteInlineParsingLogic(SourceBuilder builder, MemberDescriptor member, bool useLocalForValidation)
    {
        var baseType = member.BaseTypeName;
        var propertyName = member.MemberName;

        switch (baseType)
        {
            case "string":
                if (useLocalForValidation)
                {
                    builder.AppendLine($"_val_{propertyName} = Encoding.UTF8.GetString(utf8);");
                    builder.AppendLine($"instance.{propertyName} = _val_{propertyName};");
                }
                else
                {
                    builder.AppendLine($"instance.{propertyName} = Encoding.UTF8.GetString(utf8);");
                }
                break;

            case "int":
            case "System.Int32":
                EmitByteNumericParsing(builder, member, "TryParseInt32", useLocalForValidation);
                break;

            case "long":
            case "System.Int64":
                EmitByteNumericParsing(builder, member, "TryParseInt64", useLocalForValidation);
                break;

            case "short":
            case "System.Int16":
                EmitByteNumericParsing(builder, member, "TryParseInt16", useLocalForValidation);
                break;

            case "byte":
            case "System.Byte":
                EmitByteNumericParsing(builder, member, "TryParseByte", useLocalForValidation);
                break;

            case "uint":
            case "System.UInt32":
                EmitByteNumericParsing(builder, member, "TryParseUInt32", useLocalForValidation);
                break;

            case "ulong":
            case "System.UInt64":
                EmitByteNumericParsing(builder, member, "TryParseUInt64", useLocalForValidation);
                break;

            case "ushort":
            case "System.UInt16":
                EmitByteNumericParsing(builder, member, "TryParseUInt16", useLocalForValidation);
                break;

            case "sbyte":
            case "System.SByte":
                EmitByteNumericParsing(builder, member, "TryParseSByte", useLocalForValidation);
                break;

            case "decimal":
            case "System.Decimal":
                EmitByteNumericParsing(builder, member, "TryParseDecimal", useLocalForValidation);
                break;

            case "double":
            case "System.Double":
                EmitByteNumericParsing(builder, member, "TryParseDouble", useLocalForValidation);
                break;

            case "float":
            case "System.Single":
                EmitByteNumericParsing(builder, member, "TryParseSingle", useLocalForValidation);
                break;

            case "bool":
            case "System.Boolean":
                EmitByteBooleanParsing(builder, member);
                break;

            case "System.DateTime":
                EmitByteDateTimeParsing(builder, member, "TryParseDateTime");
                break;

            case "System.DateTimeOffset":
                EmitByteDateTimeParsing(builder, member, "TryParseDateTimeOffset");
                break;

            case "System.DateOnly":
                EmitByteDateTimeParsing(builder, member, "TryParseDateOnly");
                break;

            case "System.TimeOnly":
                EmitByteDateTimeParsing(builder, member, "TryParseTimeOnly");
                break;

            case "System.Guid":
                EmitByteGuidParsing(builder, member);
                break;

            case "char":
            case "System.Char":
                EmitTryParseScalar(builder, member, "TryParseChar", isByte: true);
                break;

            case "System.TimeSpan":
                EmitDateTimeParsingWithFormat(builder, member, "TryParseTimeSpan", isByte: true);
                break;

            case "System.Half":
                EmitByteNumericParsing(builder, member, "TryParseHalf", useLocalForValidation);
                break;

            case "System.Int128":
                EmitByteNumericParsing(builder, member, "TryParseInt128", useLocalForValidation);
                break;

            case "System.UInt128":
                EmitByteNumericParsing(builder, member, "TryParseUInt128", useLocalForValidation);
                break;

            case "System.Numerics.BigInteger":
                EmitByteNumericParsing(builder, member, "TryParseBigInteger", useLocalForValidation);
                break;

            case "System.Uri":
                EmitUriParsing(builder, member, isByte: true);
                break;

            case "byte[]":
            case "System.Byte[]":
                EmitBase64BytesParsing(builder, member, isByte: true);
                break;

            default:
                if (member.IsEnum)
                {
                    EmitByteEnumParsing(builder, member);
                }
                else if (member.IsUtf8SpanParsable || member.IsSpanParsable)
                {
                    EmitSpanParsableParsing(builder, member, isByte: true);
                }
                else if (useLocalForValidation)
                {
                    builder.AppendLine($"_val_{propertyName} = Encoding.UTF8.GetString(utf8);");
                    builder.AppendLine($"instance.{propertyName} = _val_{propertyName};");
                }
                else
                {
                    builder.AppendLine($"instance.{propertyName} = Encoding.UTF8.GetString(utf8);");
                }
                break;
        }
    }

    private static void EmitByteNumericParsing(SourceBuilder builder, MemberDescriptor member, string parseMethod, bool useLocalForValidation)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var isNullable = member.IsNullable;
        var baseType = member.BaseTypeName;

        string tryCondition = baseType switch
        {
            "decimal" or "System.Decimal" => $"column.TryParseDecimal(out var parsed_{propertyName}, _culture)",
            "double" or "System.Double" => $"column.TryParseDouble(out var parsed_{propertyName}, _culture)",
            "float" or "System.Single" => $"column.TryParseSingle(out var parsed_{propertyName}, _culture)",
            "System.Half" or "System.Int128" or "System.UInt128" or "System.Numerics.BigInteger" => $"column.{parseMethod}(out var parsed_{propertyName}, _culture)",
            _ => $"column.{parseMethod}(out var parsed_{propertyName})"
        };

        builder.AppendLine($"if ({tryCondition})");
        if (useLocalForValidation)
        {
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"_val_{propertyName} = parsed_{propertyName};");
            builder.AppendLine($"instance.{propertyName} = parsed_{propertyName};");
            builder.Unindent();
            builder.AppendLine("}");
        }
        else
        {
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        }
        if (!isNullable)
        {
            // When Validation.NotNull is set, let the NotNull validation handle empty/whitespace with a soft error;
            // otherwise throw a hard parse error for any failure including empty/whitespace values.
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitByteBooleanParsing(SourceBuilder builder, MemberDescriptor member)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var isNullable = member.IsNullable;

        builder.AppendLine($"if (column.TryParseBoolean(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitByteDateTimeParsing(SourceBuilder builder, MemberDescriptor member, string parseMethod)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var format = member.Format;
        var isNullable = member.IsNullable;

        if (format != null)
        {
            // Use format string with culture
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, \"{new CSharpStringLiteral(format).Escaped}\", _culture))");
        }
        else
        {
            // Use culture for parsing
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, _culture))");
        }
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitByteGuidParsing(SourceBuilder builder, MemberDescriptor member)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var isNullable = member.IsNullable;

        builder.AppendLine($"if (column.TryParseGuid(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitByteEnumParsing(SourceBuilder builder, MemberDescriptor member)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var enumType = member.UnderlyingTypeName;
        var isNullable = member.IsNullable;

        builder.AppendLine($"if (column.TryParseEnum<{enumType}>(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }
}
