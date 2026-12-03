using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class FixedWidthRecordBinderGenerator
{
    private static void EmitInlineParsingLogic(SourceBuilder builder, MemberDescriptor member)
        => EmitCharParsingSwitch(builder, member, "cultureLocal", honorValidationNotNull: true);

    private static void EmitCharParsingSwitch(SourceBuilder builder, MemberDescriptor member, string cultureVar, bool honorValidationNotNull)
    {
        var baseType = member.BaseTypeName;

#pragma warning disable IDE0010 // Populate switch - intentionally not exhaustive
        switch (baseType)
        {
            case "string":
                builder.AppendLine($"instance.{member.MemberName} = new string(span);");
                break;

            case "int":
            case "System.Int32":
                EmitNumericParsing(builder, member, "int", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "long":
            case "System.Int64":
                EmitNumericParsing(builder, member, "long", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "short":
            case "System.Int16":
                EmitNumericParsing(builder, member, "short", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "byte":
            case "System.Byte":
                EmitNumericParsing(builder, member, "byte", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "uint":
            case "System.UInt32":
                EmitNumericParsing(builder, member, "uint", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "ulong":
            case "System.UInt64":
                EmitNumericParsing(builder, member, "ulong", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "ushort":
            case "System.UInt16":
                EmitNumericParsing(builder, member, "ushort", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "sbyte":
            case "System.SByte":
                EmitNumericParsing(builder, member, "sbyte", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "System.Int128":
                EmitNumericParsing(builder, member, "global::System.Int128", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "System.UInt128":
                EmitNumericParsing(builder, member, "global::System.UInt128", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "System.Numerics.BigInteger":
                EmitNumericParsing(builder, member, "global::System.Numerics.BigInteger", "Integer", cultureVar, honorValidationNotNull);
                break;

            case "decimal":
            case "System.Decimal":
                EmitNumericParsing(builder, member, "decimal", "Number", cultureVar, honorValidationNotNull);
                break;

            case "double":
            case "System.Double":
                EmitFloatParsing(builder, member, "double", cultureVar, honorValidationNotNull);
                break;

            case "float":
            case "System.Single":
                EmitFloatParsing(builder, member, "float", cultureVar, honorValidationNotNull);
                break;

            case "System.Half":
                EmitFloatParsing(builder, member, "global::System.Half", cultureVar, honorValidationNotNull);
                break;

            case "bool":
            case "System.Boolean":
                EmitBooleanParsing(builder, member, honorValidationNotNull);
                break;

            case "char":
            case "System.Char":
                EmitCharParsing(builder, member, honorValidationNotNull);
                break;

            case "System.DateTime":
                EmitDateTimeParsing(builder, member, "DateTime", cultureVar, honorValidationNotNull);
                break;

            case "System.DateTimeOffset":
                EmitDateTimeParsing(builder, member, "DateTimeOffset", cultureVar, honorValidationNotNull);
                break;

            case "System.DateOnly":
                EmitDateTimeParsing(builder, member, "DateOnly", cultureVar, honorValidationNotNull);
                break;

            case "System.TimeOnly":
                EmitDateTimeParsing(builder, member, "TimeOnly", cultureVar, honorValidationNotNull);
                break;

            case "System.TimeSpan":
                EmitTimeSpanParsing(builder, member, cultureVar, honorValidationNotNull);
                break;

            case "System.Guid":
                EmitGuidParsing(builder, member, honorValidationNotNull);
                break;

            case "System.Uri":
                EmitSimpleCharParsing(builder, member, "TryParseUri", "Uri", honorValidationNotNull);
                break;

            case "byte[]":
            case "System.Byte[]":
                EmitSimpleCharParsing(builder, member, "TryParseBase64Chars", "byte[]", honorValidationNotNull);
                break;

            default:
                if (member.IsEnum)
                {
                    EmitEnumParsing(builder, member, honorValidationNotNull);
                }
                else if (member.IsSpanParsable)
                {
                    EmitSpanParsableParsing(builder, member, "TryParseSpan", cultureVar, honorValidationNotNull);
                }
                else if (member.IsUtf8SpanParsable)
                {
                    EmitSpanParsableParsing(builder, member, "TryParseUtf8Span", cultureVar, honorValidationNotNull);
                }
                else
                {
                    builder.AppendLine($"instance.{member.MemberName} = new string(span);");
                }
                break;
        }
#pragma warning restore IDE0010
    }

    private static void EmitNumericParsing(SourceBuilder builder, MemberDescriptor member, string typeName, string numberStyle, string cultureVar, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;
        var styles = numberStyle == "Integer" ? "NumberStyles.Integer" : "NumberStyles.Number";

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            builder.AppendLine($"else if (FixedWidthUtf8BindingHelper.TryParseNumber(span, {styles}, {cultureVar}, out {typeName} parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
        else
        {
            builder.AppendLine($"if (FixedWidthUtf8BindingHelper.TryParseNumber(span, {styles}, {cultureVar}, out {typeName} parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
    }

    private static void EmitFloatParsing(SourceBuilder builder, MemberDescriptor member, string typeName, string cultureVar, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;
        const string STYLES = "NumberStyles.Float | NumberStyles.AllowThousands";

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            builder.AppendLine($"else if (FixedWidthUtf8BindingHelper.TryParseNumber(span, {STYLES}, {cultureVar}, out {typeName} parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
        else
        {
            builder.AppendLine($"if (FixedWidthUtf8BindingHelper.TryParseNumber(span, {STYLES}, {cultureVar}, out {typeName} parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
    }

    private static void EmitBooleanParsing(SourceBuilder builder, MemberDescriptor member, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            builder.AppendLine($"else if (bool.TryParse(span, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else if (span.Length == 1)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"var c_{propertyName} = span[0];");
            builder.AppendLine($"if (c_{propertyName} is '1' or 'Y' or 'y' or 'T' or 't') instance.{propertyName} = true;");
            builder.AppendLine($"else if (c_{propertyName} is '0' or 'N' or 'n' or 'F' or 'f') instance.{propertyName} = false;");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "bool");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "bool");
        }
        else
        {
            builder.AppendLine($"if (bool.TryParse(span, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else if (span.Length == 1)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"var c_{propertyName} = span[0];");
            builder.AppendLine($"if (c_{propertyName} is '1' or 'Y' or 'y' or 'T' or 't') instance.{propertyName} = true;");
            builder.AppendLine($"else if (c_{propertyName} is '0' or 'N' or 'n' or 'F' or 'f') instance.{propertyName} = false;");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "bool");
            builder.Unindent();
            builder.AppendLine("}");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "bool");
        }
    }

    private static void EmitCharParsing(SourceBuilder builder, MemberDescriptor member, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            builder.AppendLine("else if (span.Length == 1)");
            builder.AppendLine($"    instance.{propertyName} = span[0];");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "char");
        }
        else
        {
            builder.AppendLine("if (span.Length == 1)");
            builder.AppendLine($"    instance.{propertyName} = span[0];");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "char");
        }
    }

    private static void EmitDateTimeParsing(SourceBuilder builder, MemberDescriptor member, string typeName, string cultureVar, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;
        var format = member.Format;

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            if (format != null)
                builder.AppendLine($"else if ({typeName}.TryParseExact(span, \"{new CSharpStringLiteral(format).Escaped}\", {cultureVar}, DateTimeStyles.None, out var parsed_{propertyName}))");
            else
                builder.AppendLine($"else if ({typeName}.TryParse(span, {cultureVar}, DateTimeStyles.None, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
        else
        {
            if (format != null)
                builder.AppendLine($"if ({typeName}.TryParseExact(span, \"{new CSharpStringLiteral(format).Escaped}\", {cultureVar}, DateTimeStyles.None, out var parsed_{propertyName}))");
            else
                builder.AppendLine($"if ({typeName}.TryParse(span, {cultureVar}, DateTimeStyles.None, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
    }

    private static void EmitTimeSpanParsing(SourceBuilder builder, MemberDescriptor member, string cultureVar, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;
        var format = member.Format;

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            if (format != null)
                builder.AppendLine($"else if (TimeSpan.TryParseExact(span, \"{new CSharpStringLiteral(format).Escaped}\", {cultureVar}, out var parsed_{propertyName}))");
            else
                builder.AppendLine($"else if (TimeSpan.TryParse(span, {cultureVar}, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "TimeSpan");
        }
        else
        {
            if (format != null)
                builder.AppendLine($"if (TimeSpan.TryParseExact(span, \"{new CSharpStringLiteral(format).Escaped}\", {cultureVar}, out var parsed_{propertyName}))");
            else
                builder.AppendLine($"if (TimeSpan.TryParse(span, {cultureVar}, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "TimeSpan");
        }
    }

    private static void EmitGuidParsing(SourceBuilder builder, MemberDescriptor member, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            builder.AppendLine($"else if (Guid.TryParse(span, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "Guid");
        }
        else
        {
            builder.AppendLine($"if (Guid.TryParse(span, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, "Guid");
        }
    }

    private static void EmitSimpleCharParsing(SourceBuilder builder, MemberDescriptor member, string helperMethod, string typeName, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace())");
            builder.AppendLine($"    instance.{propertyName} = default;");
            builder.AppendLine($"else if ({helperMethod}(span, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
        else
        {
            builder.AppendLine($"if ({helperMethod}(span, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
    }

    private static void EmitSpanParsableParsing(SourceBuilder builder, MemberDescriptor member, string helperMethod, string cultureVar, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;
        var typeName = member.UnderlyingTypeName;
        var errorTypeName = new CSharpStringLiteral(member.BaseTypeName).Escaped;

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace())");
            builder.AppendLine($"    instance.{propertyName} = default;");
            builder.AppendLine($"else if ({helperMethod}<{typeName}>(span, {cultureVar}, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, errorTypeName);
        }
        else
        {
            builder.AppendLine($"if ({helperMethod}<{typeName}>(span, {cultureVar}, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, errorTypeName);
        }
    }

    private static void EmitEnumParsing(SourceBuilder builder, MemberDescriptor member, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;
        var enumType = member.UnderlyingTypeName;

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            builder.AppendLine($"else if (Enum.TryParse<{enumType}>(span, ignoreCase: true, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, enumType);
        }
        else
        {
            builder.AppendLine($"if (Enum.TryParse<{enumType}>(span, ignoreCase: true, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, enumType);
        }
    }
}
