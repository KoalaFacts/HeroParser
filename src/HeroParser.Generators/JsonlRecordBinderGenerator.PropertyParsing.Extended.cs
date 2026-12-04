using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class JsonlRecordBinderGenerator
{
    private static void EmitFloatArrayPropertyParsing(SourceBuilder builder, string targetExpr, bool handlesNullUpfront)
    {
        if (!handlesNullUpfront)
        {
            builder.AppendLine("if (reader.TokenType == JsonTokenType.Null)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"{targetExpr} = null!;");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else if (reader.TokenType == JsonTokenType.StartArray)");
        }
        else
        {
            builder.AppendLine("if (reader.TokenType == JsonTokenType.StartArray)");
        }
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("var pool = global::System.Buffers.ArrayPool<float>.Shared;");
        builder.AppendLine("float[] buf = pool.Rent(64);");
        builder.AppendLine("int count = 0;");
        builder.AppendLine("try");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (count == buf.Length)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("float[] grown = pool.Rent(buf.Length * 2);");
        builder.AppendLine("global::System.Array.Copy(buf, grown, count);");
        builder.AppendLine("pool.Return(buf);");
        builder.AppendLine("buf = grown;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("buf[count++] = reader.GetSingle();");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("if (reader.TokenType != JsonTokenType.EndArray)");
        builder.AppendLine("    throw new JsonException(\"Unterminated JSON array.\");");
        builder.AppendLine($"{targetExpr} = count == 0 ? global::System.Array.Empty<float>() : global::System.MemoryExtensions.AsSpan(buf, 0, count).ToArray();");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("finally");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("pool.Return(buf);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("else");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("throw new JsonException(\"Expected JSON array for float[] property.\");");
        builder.Unindent();
        builder.AppendLine("}");
    }

    private static void EmitTemporalOrCharPropertyParsing(SourceBuilder builder, MemberDescriptor member, string targetExpr, string baseType)
    {
        var propertyName = member.MemberName;
        switch (baseType)
        {
            case "System.DateTime":
                if (member.ParseFormat is { } dtFormat)
                {
                    var escapedDtFormat = new CSharpStringLiteral(dtFormat).Escaped;
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine("if (TryDecodeUnescapedChars(ref reader, chars, out int written))");
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine($"{targetExpr} = global::System.DateTime.ParseExact(chars[..written], \"{escapedDtFormat}\", global::System.Globalization.CultureInfo.InvariantCulture);");
                    builder.Unindent();
                    builder.AppendLine("}");
                    builder.AppendLine("else");
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine("string? s = reader.GetString();");
                    builder.AppendLine($"{targetExpr} = s is not null ? global::System.DateTime.ParseExact(s, \"{escapedDtFormat}\", global::System.Globalization.CultureInfo.InvariantCulture) : default;");
                    builder.Unindent();
                    builder.AppendLine("}");
                    builder.Unindent();
                    builder.AppendLine("}");
                }
                else
                {
                    builder.AppendLine($"{targetExpr} = reader.GetDateTime();");
                }
                break;

            case "System.DateTimeOffset":
                if (member.ParseFormat is { } dtoFormat)
                {
                    var escapedDtoFormat = new CSharpStringLiteral(dtoFormat).Escaped;
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine("if (TryDecodeUnescapedChars(ref reader, chars, out int written))");
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine($"{targetExpr} = global::System.DateTimeOffset.ParseExact(chars[..written], \"{escapedDtoFormat}\", global::System.Globalization.CultureInfo.InvariantCulture);");
                    builder.Unindent();
                    builder.AppendLine("}");
                    builder.AppendLine("else");
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine("string? s = reader.GetString();");
                    builder.AppendLine($"{targetExpr} = s is not null ? global::System.DateTimeOffset.ParseExact(s, \"{escapedDtoFormat}\", global::System.Globalization.CultureInfo.InvariantCulture) : default;");
                    builder.Unindent();
                    builder.AppendLine("}");
                    builder.Unindent();
                    builder.AppendLine("}");
                }
                else
                {
                    builder.AppendLine($"{targetExpr} = reader.GetDateTimeOffset();");
                }
                break;

            case "System.Guid":
                if (member.ParseFormat is { } guidFormat)
                {
                    var escapedGuidFormat = new CSharpStringLiteral(guidFormat).Escaped;
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine("if (TryDecodeUnescapedChars(ref reader, chars, out int written))");
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine($"{targetExpr} = global::System.Guid.ParseExact(chars[..written], \"{escapedGuidFormat}\");");
                    builder.Unindent();
                    builder.AppendLine("}");
                    builder.AppendLine("else");
                    builder.AppendLine("{");
                    builder.Indent();
                    builder.AppendLine("string? s = reader.GetString();");
                    builder.AppendLine($"{targetExpr} = s is not null ? global::System.Guid.ParseExact(s, \"{escapedGuidFormat}\") : default;");
                    builder.Unindent();
                    builder.AppendLine("}");
                    builder.Unindent();
                    builder.AppendLine("}");
                }
                else
                {
                    builder.AppendLine($"{targetExpr} = reader.GetGuid();");
                }
                break;

            case "System.DateOnly":
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("if (TryDecodeUnescapedChars(ref reader, chars, out int written))");
                builder.AppendLine("{");
                builder.Indent();
                if (member.ParseFormat is { } dateOnlySpanFormat)
                {
                    var escapedDateOnlyFormat = new CSharpStringLiteral(dateOnlySpanFormat).Escaped;
                    builder.AppendLine($"{targetExpr} = DateOnly.ParseExact(chars[..written], \"{escapedDateOnlyFormat}\", global::System.Globalization.CultureInfo.InvariantCulture);");
                }
                else
                {
                    builder.AppendLine($"{targetExpr} = DateOnly.Parse(chars[..written], global::System.Globalization.CultureInfo.InvariantCulture);");
                }
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("string? s = reader.GetString();");
                if (member.ParseFormat is { } dateOnlyFormat)
                {
                    builder.AppendLine($"{targetExpr} = s is not null ? DateOnly.ParseExact(s, \"{new CSharpStringLiteral(dateOnlyFormat).Escaped}\", global::System.Globalization.CultureInfo.InvariantCulture) : default;");
                }
                else
                {
                    builder.AppendLine($"{targetExpr} = s is not null ? DateOnly.Parse(s, global::System.Globalization.CultureInfo.InvariantCulture) : default;");
                }
                builder.Unindent();
                builder.AppendLine("}");
                builder.Unindent();
                builder.AppendLine("}");
                break;

            case "System.TimeOnly":
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("if (TryDecodeUnescapedChars(ref reader, chars, out int written))");
                builder.AppendLine("{");
                builder.Indent();
                if (member.ParseFormat is { } timeOnlySpanFormat)
                {
                    var escapedTimeOnlyFormat = new CSharpStringLiteral(timeOnlySpanFormat).Escaped;
                    builder.AppendLine($"{targetExpr} = TimeOnly.ParseExact(chars[..written], \"{escapedTimeOnlyFormat}\", global::System.Globalization.CultureInfo.InvariantCulture);");
                }
                else
                {
                    builder.AppendLine($"{targetExpr} = TimeOnly.Parse(chars[..written], global::System.Globalization.CultureInfo.InvariantCulture);");
                }
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("string? s = reader.GetString();");
                if (member.ParseFormat is { } timeOnlyFormat)
                {
                    builder.AppendLine($"{targetExpr} = s is not null ? TimeOnly.ParseExact(s, \"{new CSharpStringLiteral(timeOnlyFormat).Escaped}\", global::System.Globalization.CultureInfo.InvariantCulture) : default;");
                }
                else
                {
                    builder.AppendLine($"{targetExpr} = s is not null ? TimeOnly.Parse(s, global::System.Globalization.CultureInfo.InvariantCulture) : default;");
                }
                builder.Unindent();
                builder.AppendLine("}");
                builder.Unindent();
                builder.AppendLine("}");
                break;

            case "char":
            case "System.Char":
                builder.AppendLine("if (reader.TokenType == JsonTokenType.String && !reader.HasValueSequence && !reader.ValueIsEscaped && reader.ValueSpan.Length == 1 && reader.ValueSpan[0] < 0x80)");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"{targetExpr} = (char)reader.ValueSpan[0];");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("string? s = reader.GetString();");
                builder.AppendLine("if (s is null || s.Length != 1)");
                builder.AppendLine("    throw new JsonException(\"Expected a single-character JSON string.\");");
                builder.AppendLine($"{targetExpr} = s[0];");
                builder.Unindent();
                builder.AppendLine("}");
                break;

            case "System.TimeSpan":
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("if (TryDecodeUnescapedChars(ref reader, chars, out int written))");
                builder.AppendLine("{");
                builder.Indent();
                if (member.ParseFormat is { } timeSpanSpanFormat)
                {
                    builder.AppendLine($"if (!global::System.TimeSpan.TryParseExact(chars[..written], \"{new CSharpStringLiteral(timeSpanSpanFormat).Escaped}\", global::System.Globalization.CultureInfo.InvariantCulture, out var ts_{propertyName}))");
                }
                else
                {
                    builder.AppendLine($"if (!global::System.TimeSpan.TryParse(chars[..written], global::System.Globalization.CultureInfo.InvariantCulture, out var ts_{propertyName}))");
                }
                builder.AppendLine("    throw new JsonException(\"Failed to parse TimeSpan value.\");");
                builder.AppendLine($"{targetExpr} = ts_{propertyName};");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("string? s = reader.GetString();");
                if (member.ParseFormat is { } timeSpanFormat)
                {
                    builder.AppendLine($"if (s is null || !global::System.TimeSpan.TryParseExact(s, \"{new CSharpStringLiteral(timeSpanFormat).Escaped}\", global::System.Globalization.CultureInfo.InvariantCulture, out var ts_{propertyName}))");
                }
                else
                {
                    builder.AppendLine($"if (s is null || !global::System.TimeSpan.TryParse(s, global::System.Globalization.CultureInfo.InvariantCulture, out var ts_{propertyName}))");
                }
                builder.AppendLine("    throw new JsonException(\"Failed to parse TimeSpan value.\");");
                builder.AppendLine($"{targetExpr} = ts_{propertyName};");
                builder.Unindent();
                builder.AppendLine("}");
                builder.Unindent();
                builder.AppendLine("}");
                break;

            default:
                break;
        }
    }

    private static void EmitExtendedNumericPropertyParsing(SourceBuilder builder, string targetExpr, string baseType)
    {
        switch (baseType)
        {
            case "System.Half":
                builder.AppendLine("if (reader.TokenType == JsonTokenType.Number && global::System.Half.TryParse(reader.ValueSpan, global::System.Globalization.NumberStyles.Float | global::System.Globalization.NumberStyles.AllowThousands, global::System.Globalization.CultureInfo.InvariantCulture, out var halfNum))");
                builder.AppendLine($"    {targetExpr} = halfNum;");
                builder.AppendLine("else if (reader.TokenType == JsonTokenType.String && !reader.HasValueSequence && !reader.ValueIsEscaped && global::System.Half.TryParse(reader.ValueSpan, global::System.Globalization.NumberStyles.Float | global::System.Globalization.NumberStyles.AllowThousands, global::System.Globalization.CultureInfo.InvariantCulture, out var halfSpanStr))");
                builder.AppendLine($"    {targetExpr} = halfSpanStr;");
                builder.AppendLine("else if (reader.TokenType == JsonTokenType.String && global::System.Half.TryParse(reader.GetString(), global::System.Globalization.NumberStyles.Float | global::System.Globalization.NumberStyles.AllowThousands, global::System.Globalization.CultureInfo.InvariantCulture, out var halfStr))");
                builder.AppendLine($"    {targetExpr} = halfStr;");
                builder.AppendLine("else");
                builder.AppendLine("    throw new JsonException(\"Expected numeric or string value for Half property.\");");
                break;

            case "System.Int128":
                builder.AppendLine("if (reader.TokenType == JsonTokenType.Number && global::System.Int128.TryParse(reader.ValueSpan, global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var i128Num))");
                builder.AppendLine($"    {targetExpr} = i128Num;");
                builder.AppendLine("else if (reader.TokenType == JsonTokenType.String && !reader.HasValueSequence && !reader.ValueIsEscaped && global::System.Int128.TryParse(reader.ValueSpan, global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var i128SpanStr))");
                builder.AppendLine($"    {targetExpr} = i128SpanStr;");
                builder.AppendLine("else if (reader.TokenType == JsonTokenType.String && global::System.Int128.TryParse(reader.GetString(), global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var i128Str))");
                builder.AppendLine($"    {targetExpr} = i128Str;");
                builder.AppendLine("else");
                builder.AppendLine("    throw new JsonException(\"Expected numeric or string value for Int128 property.\");");
                break;

            case "System.UInt128":
                builder.AppendLine("if (reader.TokenType == JsonTokenType.Number && global::System.UInt128.TryParse(reader.ValueSpan, global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var u128Num))");
                builder.AppendLine($"    {targetExpr} = u128Num;");
                builder.AppendLine("else if (reader.TokenType == JsonTokenType.String && !reader.HasValueSequence && !reader.ValueIsEscaped && global::System.UInt128.TryParse(reader.ValueSpan, global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var u128SpanStr))");
                builder.AppendLine($"    {targetExpr} = u128SpanStr;");
                builder.AppendLine("else if (reader.TokenType == JsonTokenType.String && global::System.UInt128.TryParse(reader.GetString(), global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var u128Str))");
                builder.AppendLine($"    {targetExpr} = u128Str;");
                builder.AppendLine("else");
                builder.AppendLine("    throw new JsonException(\"Expected numeric or string value for UInt128 property.\");");
                break;

            case "System.Numerics.BigInteger":
                builder.AppendLine("if (reader.TokenType == JsonTokenType.Number)");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("if (!reader.HasValueSequence && reader.ValueSpan.Length <= 128)");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("int written = global::System.Text.Encoding.UTF8.GetChars(reader.ValueSpan, chars);");
                builder.AppendLine("if (global::System.Numerics.BigInteger.TryParse(chars[..written], global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var biNumSpan))");
                builder.AppendLine($"    {targetExpr} = biNumSpan;");
                builder.AppendLine("else");
                builder.AppendLine("    throw new JsonException(\"Expected numeric or string value for BigInteger property.\");");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else if (global::System.Numerics.BigInteger.TryParse(global::System.Text.Encoding.UTF8.GetString(reader.ValueSpan), global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var biNum))");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"{targetExpr} = biNum;");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("throw new JsonException(\"Expected numeric or string value for BigInteger property.\");");
                builder.Unindent();
                builder.AppendLine("}");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("if (TryDecodeUnescapedChars(ref reader, chars, out int written))");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("if (global::System.Numerics.BigInteger.TryParse(chars[..written], global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var biStrSpan))");
                builder.AppendLine($"    {targetExpr} = biStrSpan;");
                builder.AppendLine("else");
                builder.AppendLine("    throw new JsonException(\"Expected numeric or string value for BigInteger property.\");");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else if (reader.TokenType == JsonTokenType.String && global::System.Numerics.BigInteger.TryParse(reader.GetString(), global::System.Globalization.NumberStyles.Integer, global::System.Globalization.CultureInfo.InvariantCulture, out var biStr))");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"{targetExpr} = biStr;");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("throw new JsonException(\"Expected numeric or string value for BigInteger property.\");");
                builder.Unindent();
                builder.AppendLine("}");
                builder.Unindent();
                builder.AppendLine("}");
                break;

            default:
                break;
        }
    }

    private static void EmitDefaultPropertyParsing(SourceBuilder builder, MemberDescriptor member, string targetExpr)
    {
        var propertyName = member.MemberName;
        if (member.IsEnum)
        {
            var enumType = member.UnderlyingTypeName;
            var getMethod = member.EnumUnderlyingReaderMethod ?? "GetInt32";
            builder.AppendLine("if (reader.TokenType == JsonTokenType.Number)");
            builder.AppendLine($"    {targetExpr} = ({enumType})reader.{getMethod}();");
            builder.AppendLine("else if (reader.TokenType == JsonTokenType.String)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("if (TryDecodeUnescapedChars(ref reader, chars, out int written))");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"if (Enum.TryParse<{enumType}>(chars[..written], ignoreCase: true, out var enumVal))");
            builder.AppendLine($"    {targetExpr} = enumVal;");
            builder.AppendLine("else");
            builder.AppendLine($"    throw new JsonException($\"Failed to parse value '{{chars[..written].ToString()}}' as enum {enumType}.\");");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("string s = reader.GetString()!;");
            builder.AppendLine($"if (Enum.TryParse<{enumType}>(s, ignoreCase: true, out var enumVal))");
            builder.AppendLine($"    {targetExpr} = enumVal;");
            builder.AppendLine("else");
            builder.AppendLine($"    throw new JsonException($\"Failed to parse value '{{s}}' as enum {enumType}.\");");
            builder.Unindent();
            builder.AppendLine("}");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else");
            builder.AppendLine($"    throw new JsonException(\"Expected numeric or string value for enum {enumType}.\");");
        }
        else if (member.IsSpanParsable || member.IsUtf8SpanParsable)
        {
            builder.AppendLine("if (reader.TokenType != JsonTokenType.String)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("result = default!;");
            builder.AppendLine("return false;");
            builder.Unindent();
            builder.AppendLine("}");
            var parseCall = member.IsSpanParsable
                ? $"TryParseSpan<{member.UnderlyingTypeName}>(ref reader, out var parsed_{propertyName})"
                : $"TryParseUtf8Span<{member.UnderlyingTypeName}>(ref reader, out var parsed_{propertyName})";
            var cond = member.IsReferenceType ? $"{parseCall} && parsed_{propertyName} is not null" : parseCall;
            builder.AppendLine($"if ({cond})");
            builder.AppendLine($"    {targetExpr} = parsed_{propertyName};");
            builder.AppendLine("else");
            builder.AppendLine($"    throw new JsonException(\"Failed to parse value for property '{propertyName}'.\");");
        }
        else
        {
            builder.AppendLine($"{targetExpr} = reader.GetString()!;");
        }
    }
}
