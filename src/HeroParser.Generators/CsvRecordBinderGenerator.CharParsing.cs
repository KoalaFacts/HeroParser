using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class CsvRecordBinderGenerator
{
    private static void EmitCharInlineParsingLogic(SourceBuilder builder, MemberDescriptor member, bool useLocalForValidation)
    {
        var baseType = member.BaseTypeName;
        var propertyName = member.MemberName;

        switch (baseType)
        {
            case "string":
                if (useLocalForValidation)
                {
                    builder.AppendLine($"_val_{propertyName} = text;");
                    builder.AppendLine($"instance.{propertyName} = _val_{propertyName};");
                }
                else
                {
                    builder.AppendLine($"instance.{propertyName} = text;");
                }
                break;

            case "int":
            case "System.Int32":
                EmitCharNumericParsing(builder, member, "TryParseInt32", useLocalForValidation);
                break;

            case "long":
            case "System.Int64":
                EmitCharNumericParsing(builder, member, "TryParseInt64", useLocalForValidation);
                break;

            case "short":
            case "System.Int16":
                EmitCharNumericParsing(builder, member, "TryParseInt16", useLocalForValidation);
                break;

            case "byte":
            case "System.Byte":
                EmitCharNumericParsing(builder, member, "TryParseByte", useLocalForValidation);
                break;

            case "uint":
            case "System.UInt32":
                EmitCharNumericParsing(builder, member, "TryParseUInt32", useLocalForValidation);
                break;

            case "ulong":
            case "System.UInt64":
                EmitCharNumericParsing(builder, member, "TryParseUInt64", useLocalForValidation);
                break;

            case "ushort":
            case "System.UInt16":
                EmitCharNumericParsing(builder, member, "TryParseUInt16", useLocalForValidation);
                break;

            case "sbyte":
            case "System.SByte":
                EmitCharNumericParsing(builder, member, "TryParseSByte", useLocalForValidation);
                break;

            case "decimal":
            case "System.Decimal":
                EmitCharNumericParsing(builder, member, "TryParseDecimal", useLocalForValidation);
                break;

            case "double":
            case "System.Double":
                EmitCharNumericParsing(builder, member, "TryParseDouble", useLocalForValidation);
                break;

            case "float":
            case "System.Single":
                EmitCharNumericParsing(builder, member, "TryParseSingle", useLocalForValidation);
                break;

            case "bool":
            case "System.Boolean":
                EmitCharBooleanParsing(builder, member);
                break;

            case "System.DateTime":
                EmitCharDateTimeParsing(builder, member, "TryParseDateTime");
                break;

            case "System.DateTimeOffset":
                EmitCharDateTimeParsing(builder, member, "TryParseDateTimeOffset");
                break;

            case "System.DateOnly":
                EmitCharDateTimeParsing(builder, member, "TryParseDateOnly");
                break;

            case "System.TimeOnly":
                EmitCharDateTimeParsing(builder, member, "TryParseTimeOnly");
                break;

            case "System.Guid":
                EmitCharGuidParsing(builder, member);
                break;

            case "char":
            case "System.Char":
                EmitTryParseScalar(builder, member, "TryParseChar", isByte: false);
                break;

            case "System.TimeSpan":
                EmitDateTimeParsingWithFormat(builder, member, "TryParseTimeSpan", isByte: false);
                break;

            case "System.Half":
                EmitCharNumericParsing(builder, member, "TryParseHalf", useLocalForValidation);
                break;

            case "System.Int128":
                EmitCharNumericParsing(builder, member, "TryParseInt128", useLocalForValidation);
                break;

            case "System.UInt128":
                EmitCharNumericParsing(builder, member, "TryParseUInt128", useLocalForValidation);
                break;

            case "System.Numerics.BigInteger":
                EmitCharNumericParsing(builder, member, "TryParseBigInteger", useLocalForValidation);
                break;

            case "System.Uri":
                EmitUriParsing(builder, member, isByte: false);
                break;

            case "byte[]":
            case "System.Byte[]":
                EmitBase64BytesParsing(builder, member, isByte: false);
                break;

            default:
                if (member.IsEnum)
                {
                    EmitCharEnumParsing(builder, member);
                }
                else if (member.IsSpanParsable || member.IsUtf8SpanParsable)
                {
                    EmitSpanParsableParsing(builder, member, isByte: false);
                }
                else if (useLocalForValidation)
                {
                    builder.AppendLine($"_val_{propertyName} = new string(span);");
                    builder.AppendLine($"instance.{propertyName} = _val_{propertyName};");
                }
                else
                {
                    builder.AppendLine($"instance.{propertyName} = new string(span);");
                }
                break;
        }
    }

    private static void EmitCharNumericParsing(SourceBuilder builder, MemberDescriptor member, string parseMethod, bool useLocalForValidation)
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
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitTryParseScalar(SourceBuilder builder, MemberDescriptor member, string parseMethod, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";

        builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!member.IsNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitDateTimeParsingWithFormat(SourceBuilder builder, MemberDescriptor member, string parseMethod, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";

        if (member.Format != null)
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, \"{new CSharpStringLiteral(member.Format).Escaped}\", _culture))");
        else
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, _culture))");

        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!member.IsNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitUriParsing(SourceBuilder builder, MemberDescriptor member, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";

        if (member.IsNullable)
        {
            builder.AppendLine($"if (IsAllAsciiWhiteSpace({wsVar}))");
            builder.AppendLine($"    instance.{propertyName} = null;");
            builder.AppendLine($"else if (column.TryParseUri(out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
        else
        {
            builder.AppendLine($"if (column.TryParseUri(out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitBase64BytesParsing(SourceBuilder builder, MemberDescriptor member, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";

        if (member.IsNullable)
        {
            builder.AppendLine($"if (IsAllAsciiWhiteSpace({wsVar}))");
            builder.AppendLine($"    instance.{propertyName} = null;");
            builder.AppendLine($"else if (column.TryParseBase64Bytes(out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
        else
        {
            builder.AppendLine($"if (column.TryParseBase64Bytes(out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitSpanParsableParsing(SourceBuilder builder, MemberDescriptor member, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";
        var call = (isByte && member.IsUtf8SpanParsable) || (!isByte && !member.IsSpanParsable && member.IsUtf8SpanParsable)
            ? $"column.TryParseUtf8<{member.UnderlyingTypeName}>(out var parsed_{propertyName}, _culture)"
            : $"column.TryParse<{member.UnderlyingTypeName}>(out var parsed_{propertyName}, _culture)";
        var assignCond = member.IsReferenceType ? $"{call} && parsed_{propertyName} is not null" : call;

        if (member.IsNullable)
        {
            if (member.IsReferenceType)
            {
                builder.AppendLine($"if (IsAllAsciiWhiteSpace({wsVar}))");
                builder.AppendLine($"    instance.{propertyName} = null;");
                builder.AppendLine($"else if ({assignCond})");
                builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
                builder.AppendLine("else");
                builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
            }
            else
            {
                builder.AppendLine($"if (!IsAllAsciiWhiteSpace({wsVar}))");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"if ({assignCond})");
                builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
                builder.AppendLine("else");
                builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
                builder.Unindent();
                builder.AppendLine("}");
            }
        }
        else
        {
            builder.AppendLine($"if ({assignCond})");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharBooleanParsing(SourceBuilder builder, MemberDescriptor member)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var isNullable = member.IsNullable;

        builder.AppendLine($"if (column.TryParseBoolean(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharDateTimeParsing(SourceBuilder builder, MemberDescriptor member, string parseMethod)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var format = member.Format;
        var isNullable = member.IsNullable;

        if (format != null)
        {
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, \"{new CSharpStringLiteral(format).Escaped}\", _culture))");
        }
        else
        {
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, _culture))");
        }
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharGuidParsing(SourceBuilder builder, MemberDescriptor member)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var isNullable = member.IsNullable;

        builder.AppendLine($"if (column.TryParseGuid(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharEnumParsing(SourceBuilder builder, MemberDescriptor member)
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
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }
}
