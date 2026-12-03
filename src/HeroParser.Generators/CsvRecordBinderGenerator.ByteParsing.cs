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
        var propertyName = member.MemberName;

        if (PrimitiveParseDescriptor.TryResolve(member.BaseTypeName, out var primitive))
        {
            switch (primitive.Category)
            {
                case PrimitiveParseCategory.String:
                    if (useLocalForValidation)
                    {
                        builder.AppendLine($"_val_{propertyName} = Encoding.UTF8.GetString(utf8);");
                        builder.AppendLine($"instance.{propertyName} = _val_{propertyName};");
                    }
                    else
                    {
                        builder.AppendLine($"instance.{propertyName} = Encoding.UTF8.GetString(utf8);");
                    }
                    return;

                case PrimitiveParseCategory.Integer:
                case PrimitiveParseCategory.Decimal:
                case PrimitiveParseCategory.Float:
                    EmitByteNumericParsing(builder, member, primitive.TryParseMethod, primitive.CsvPassesCulture, useLocalForValidation);
                    return;

                case PrimitiveParseCategory.Boolean:
                    EmitByteBooleanParsing(builder, member);
                    return;

                case PrimitiveParseCategory.DateTime:
                    EmitByteDateTimeParsing(builder, member, primitive.TryParseMethod);
                    return;

                case PrimitiveParseCategory.TimeSpan:
                    EmitDateTimeParsingWithFormat(builder, member, primitive.TryParseMethod, isByte: true);
                    return;

                case PrimitiveParseCategory.Guid:
                    EmitByteGuidParsing(builder, member);
                    return;

                case PrimitiveParseCategory.Char:
                    EmitTryParseScalar(builder, member, primitive.TryParseMethod, isByte: true);
                    return;

                case PrimitiveParseCategory.Uri:
                    EmitUriParsing(builder, member, isByte: true);
                    return;

                case PrimitiveParseCategory.ByteArray:
                    EmitBase64BytesParsing(builder, member, isByte: true);
                    return;

                default:
                    break;
            }
        }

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
    }

    private static void EmitByteNumericParsing(
        SourceBuilder builder,
        MemberDescriptor member,
        string parseMethod,
        bool passCulture,
        bool useLocalForValidation)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var isNullable = member.IsNullable;

        string tryCondition = passCulture
            ? $"column.{parseMethod}(out var parsed_{propertyName}, _culture)"
            : $"column.{parseMethod}(out var parsed_{propertyName})";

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
