using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class FixedWidthRecordBinderGenerator
{
    private static void EmitByteInlineParsingLogic(SourceBuilder builder, MemberDescriptor member)
    {
        var baseType = member.BaseTypeName;

#pragma warning disable IDE0010 // Populate switch - intentionally not exhaustive
        switch (baseType)
        {
            case "string":
                builder.AppendLine($"instance.{member.MemberName} = FixedWidthUtf8BindingHelper.Decode(utf8);");
                break;

            case "int":
            case "System.Int32":
                EmitByteNumericParsing(builder, member, "TryParseInt32", "int");
                break;

            case "long":
            case "System.Int64":
                EmitByteNumericParsing(builder, member, "TryParseInt64", "long");
                break;

            case "short":
            case "System.Int16":
                EmitByteNumericParsing(builder, member, "TryParseInt16", "short");
                break;

            case "byte":
            case "System.Byte":
                EmitByteNumericParsing(builder, member, "TryParseByte", "byte");
                break;

            case "uint":
            case "System.UInt32":
                EmitByteNumericParsing(builder, member, "TryParseUInt32", "uint");
                break;

            case "ulong":
            case "System.UInt64":
                EmitByteNumericParsing(builder, member, "TryParseUInt64", "ulong");
                break;

            case "ushort":
            case "System.UInt16":
                EmitByteNumericParsing(builder, member, "TryParseUInt16", "ushort");
                break;

            case "sbyte":
            case "System.SByte":
                EmitByteNumericParsing(builder, member, "TryParseSByte", "sbyte");
                break;

            case "decimal":
            case "System.Decimal":
                EmitByteNumericParsing(builder, member, "TryParseDecimal", "decimal");
                break;

            case "double":
            case "System.Double":
                EmitByteNumericParsing(builder, member, "TryParseDouble", "double");
                break;

            case "float":
            case "System.Single":
                EmitByteNumericParsing(builder, member, "TryParseSingle", "float");
                break;

            case "System.Half":
                EmitByteNumericParsing(builder, member, "TryParseHalf", "Half");
                break;

            case "System.Int128":
                EmitByteNumericParsing(builder, member, "TryParseInt128", "Int128");
                break;

            case "System.UInt128":
                EmitByteNumericParsing(builder, member, "TryParseUInt128", "UInt128");
                break;

            case "System.Numerics.BigInteger":
                EmitByteNumericParsing(builder, member, "TryParseBigInteger", "BigInteger");
                break;

            case "bool":
            case "System.Boolean":
                EmitByteBooleanParsing(builder, member);
                break;

            case "char":
            case "System.Char":
                EmitByteSimpleParsing(builder, member, "TryParseChar", "char", nullableAssignsDefault: false);
                break;

            case "System.DateTime":
                EmitByteDateTimeParsing(builder, member, "DateTime");
                break;

            case "System.DateTimeOffset":
                EmitByteDateTimeParsing(builder, member, "DateTimeOffset");
                break;

            case "System.DateOnly":
                EmitByteDateTimeParsing(builder, member, "DateOnly");
                break;

            case "System.TimeOnly":
                EmitByteDateTimeParsing(builder, member, "TimeOnly");
                break;

            case "System.TimeSpan":
                EmitByteDateTimeParsing(builder, member, "TimeSpan");
                break;

            case "System.Guid":
                EmitByteSimpleParsing(builder, member, "TryParseGuid", "Guid", nullableAssignsDefault: false);
                break;

            case "System.Uri":
                EmitByteSimpleParsing(builder, member, "TryParseUri", "Uri", nullableAssignsDefault: true);
                break;

            case "byte[]":
            case "System.Byte[]":
                EmitByteSimpleParsing(builder, member, "TryParseBase64Bytes", "byte[]", nullableAssignsDefault: true);
                break;

            default:
                if (member.IsEnum)
                {
                    EmitByteEnumParsing(builder, member);
                }
                else if (member.IsUtf8SpanParsable)
                {
                    EmitByteSpanParsableParsing(builder, member, "TryParseUtf8Isomorphic");
                }
                else if (member.IsSpanParsable)
                {
                    EmitByteSpanParsableParsing(builder, member, "TryParseIsomorphic");
                }
                else
                {
                    builder.AppendLine($"instance.{member.MemberName} = FixedWidthUtf8BindingHelper.Decode(utf8);");
                }
                break;
        }
#pragma warning restore IDE0010
    }

    private static void EmitByteNumericParsing(SourceBuilder builder, MemberDescriptor member, string helperMethod, string typeName)
    {
        var propertyName = member.MemberName;

        if (member.IsNullable)
        {
            builder.AppendLine("if (utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8)) { /* null */ }");
            builder.AppendLine($"else if (FixedWidthUtf8BindingHelper.{helperMethod}(utf8, cultureLocal, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, typeName);
        }
        else
        {
            builder.AppendLine($"if (FixedWidthUtf8BindingHelper.{helperMethod}(utf8, cultureLocal, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, typeName);
        }
    }

    private static void EmitByteBooleanParsing(SourceBuilder builder, MemberDescriptor member)
    {
        var propertyName = member.MemberName;

        if (member.IsNullable)
        {
            builder.AppendLine("if (utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8)) { /* null */ }");
            builder.AppendLine($"else if (FixedWidthUtf8BindingHelper.TryParseBoolean(utf8, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, "bool");
        }
        else
        {
            builder.AppendLine($"if (FixedWidthUtf8BindingHelper.TryParseBoolean(utf8, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, "bool");
        }
    }

    private static void EmitByteDateTimeParsing(SourceBuilder builder, MemberDescriptor member, string typeName)
    {
        var propertyName = member.MemberName;
        var formatExpression = member.Format is null ? "null" : new CSharpStringLiteral(member.Format).Quoted;

        if (member.IsNullable)
        {
            builder.AppendLine("if (utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8)) { /* null */ }");
            builder.AppendLine($"else if (FixedWidthUtf8BindingHelper.TryParse{typeName}(utf8, cultureLocal, {formatExpression}, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, typeName);
        }
        else
        {
            builder.AppendLine($"if (FixedWidthUtf8BindingHelper.TryParse{typeName}(utf8, cultureLocal, {formatExpression}, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, typeName);
        }
    }

    private static void EmitByteSimpleParsing(SourceBuilder builder, MemberDescriptor member, string helperMethod, string typeName, bool nullableAssignsDefault)
    {
        var propertyName = member.MemberName;

        if (member.IsNullable)
        {
            if (nullableAssignsDefault)
            {
                builder.AppendLine("if (utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
                builder.AppendLine($"    instance.{propertyName} = default;");
            }
            else
            {
                builder.AppendLine("if (utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8)) { /* null */ }");
            }
            builder.AppendLine($"else if (FixedWidthUtf8BindingHelper.{helperMethod}(utf8, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, typeName);
        }
        else
        {
            builder.AppendLine($"if (FixedWidthUtf8BindingHelper.{helperMethod}(utf8, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, typeName);
        }
    }

    private static void EmitByteSpanParsableParsing(SourceBuilder builder, MemberDescriptor member, string helperMethod)
    {
        var propertyName = member.MemberName;
        var typeName = member.UnderlyingTypeName;
        var errorTypeName = new CSharpStringLiteral(member.BaseTypeName).Escaped;

        if (member.IsNullable)
        {
            builder.AppendLine("if (utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            builder.AppendLine($"    instance.{propertyName} = default;");
            builder.AppendLine($"else if (FixedWidthUtf8BindingHelper.{helperMethod}<{typeName}>(utf8, cultureLocal, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, errorTypeName);
        }
        else
        {
            builder.AppendLine($"if (FixedWidthUtf8BindingHelper.{helperMethod}<{typeName}>(utf8, cultureLocal, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, errorTypeName);
        }
    }

    private static void EmitByteEnumParsing(SourceBuilder builder, MemberDescriptor member)
    {
        var propertyName = member.MemberName;
        var enumType = member.UnderlyingTypeName;

        if (member.IsNullable)
        {
            builder.AppendLine("if (utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8)) { /* null */ }");
            builder.AppendLine($"else if (FixedWidthUtf8BindingHelper.TryParseEnum<{enumType}>(utf8, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, enumType);
        }
        else
        {
            builder.AppendLine($"if (FixedWidthUtf8BindingHelper.TryParseEnum<{enumType}>(utf8, out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            else
                builder.AppendLine("else");
            EmitByteThrowParseError(builder, propertyName, enumType);
        }
    }
}
