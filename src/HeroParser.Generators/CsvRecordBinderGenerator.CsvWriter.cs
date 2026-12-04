using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class CsvRecordBinderGenerator
{
    private static void EmitInlineSourceWriterClass(SourceBuilder builder, string fullyQualifiedName, string safeClassName, IReadOnlyList<MemberDescriptor> members, bool isValueType)
    {
        var writerClassName = $"CsvInlineSourceWriter_{safeClassName}";
        builder.AppendLine($"internal sealed class {writerClassName} : global::HeroParser.SeparatedValues.Writing.ICsvSourceWriter<{fullyQualifiedName}>");
        builder.AppendLine("{");
        builder.Indent();

        // WriteRecord
        builder.AppendLine($"public void WriteRecord(global::HeroParser.SeparatedValues.Writing.CsvStreamWriter writer, {fullyQualifiedName} record)");
        builder.AppendLine("{");
        builder.Indent();
        if (!isValueType)
        {
            builder.AppendLine("if (record is null) return;");
            builder.AppendLine();
        }

        foreach (var member in members)
        {
            EmitCsvWriteField(builder, member, isAsync: false);
        }

        builder.AppendLine("writer.EndRow();");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        // WriteRecordAsync
        builder.AppendLine($"public async global::System.Threading.Tasks.ValueTask WriteRecordAsync(global::HeroParser.SeparatedValues.Writing.CsvAsyncStreamWriter writer, {fullyQualifiedName} record, global::System.Threading.CancellationToken cancellationToken)");
        builder.AppendLine("{");
        builder.Indent();
        if (!isValueType)
        {
            builder.AppendLine("if (record is null) return;");
            builder.AppendLine();
        }

        foreach (var member in members)
        {
            EmitCsvWriteField(builder, member, isAsync: true);
        }

        builder.AppendLine("await writer.EndRowAsync(cancellationToken).ConfigureAwait(false);");
        builder.Unindent();
        builder.AppendLine("}");

        bool needsCustomSpanFormattableHelper = false;
        bool needsCustomFormattableHelper = false;
        foreach (var m in members)
        {
            if (m.IsEnum || IsBuiltInCsvWriteType(m.BaseTypeName))
                continue;
            if (m.IsSpanFormattable)
                needsCustomSpanFormattableHelper = true;
            else if (m.IsFormattable)
                needsCustomFormattableHelper = true;
        }

        if (needsCustomSpanFormattableHelper)
        {
            builder.AppendLine();
            builder.AppendLine("private static bool TryFormatSpan<TValue>(TValue value, global::System.Span<char> destination, out int written, string? format, global::System.IFormatProvider? provider)");
            builder.AppendLine("    where TValue : global::System.ISpanFormattable");
            builder.AppendLine("    => value.TryFormat(destination, out written, format, provider);");
            builder.AppendLine();
            builder.AppendLine("private static string FormatSpanToString<TValue>(TValue value, string? format, global::System.IFormatProvider? provider)");
            builder.AppendLine("    where TValue : global::System.ISpanFormattable");
            builder.AppendLine("    => ((global::System.IFormattable)value).ToString(format, provider);");
        }

        if (needsCustomFormattableHelper)
        {
            builder.AppendLine();
            builder.AppendLine("private static string FormatFormattable<TValue>(TValue value, string? format, global::System.IFormatProvider? provider)");
            builder.AppendLine("    where TValue : global::System.IFormattable");
            builder.AppendLine("    => value.ToString(format, provider);");
        }

        builder.Unindent();
        builder.AppendLine("}");
    }

    private static bool IsBuiltInCsvWriteType(string baseType) => baseType switch
    {
        "string" or "System.String"
            or "int" or "System.Int32"
            or "long" or "System.Int64"
            or "short" or "System.Int16"
            or "byte" or "System.Byte"
            or "uint" or "System.UInt32"
            or "ulong" or "System.UInt64"
            or "ushort" or "System.UInt16"
            or "sbyte" or "System.SByte"
            or "double" or "System.Double"
            or "float" or "System.Single"
            or "decimal" or "System.Decimal"
            or "bool" or "System.Boolean"
            or "char" or "System.Char"
            or "System.DateTime"
            or "System.DateTimeOffset"
            or "System.DateOnly"
            or "System.TimeOnly"
            or "System.TimeSpan"
            or "System.Guid"
            or "System.Half"
            or "System.Int128"
            or "System.UInt128"
            or "System.Numerics.BigInteger"
            or "System.Uri"
            or "byte[]" or "System.Byte[]" => true,
        _ => false
    };

    private static void EmitCsvWriteField(SourceBuilder builder, MemberDescriptor member, bool isAsync)
    {
        var baseType = member.BaseTypeName;
        var propertyName = member.MemberName;
        var isNullable = member.IsNullable;
        var format = member.WriteFormat ?? member.Format;

        var propExpr = $"record.{propertyName}";

        if (isNullable && !member.IsReferenceType)
        {
            var valueExpr = $"{propExpr}.Value";
            builder.AppendLine($"if ({propExpr}.HasValue)");
            builder.AppendLine("{");
            builder.Indent();
            EmitCsvWriteFieldCore(builder, valueExpr, baseType, member.IsEnum, member.IsSpanFormattable, member.IsFormattable, format, isAsync);
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else");
            builder.AppendLine("{");
            builder.Indent();
            if (isAsync)
                builder.AppendLine($"await writer.WriteFieldAsync((string?)null, cancellationToken).ConfigureAwait(false);");
            else
                builder.AppendLine($"writer.WriteField((string?)null);");
            builder.Unindent();
            builder.AppendLine("}");
        }
        else if (member.IsReferenceType)
        {
            var localVar = $"val_{propertyName}";
            builder.AppendLine($"var {localVar} = {propExpr};");
            builder.AppendLine($"if ({localVar} is null)");
            builder.AppendLine("{");
            builder.Indent();
            if (isAsync)
                builder.AppendLine($"await writer.WriteFieldAsync((string?)null, cancellationToken).ConfigureAwait(false);");
            else
                builder.AppendLine($"writer.WriteField((string?)null);");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else");
            builder.AppendLine("{");
            builder.Indent();
            if (baseType == "string")
            {
                if (isAsync)
                    builder.AppendLine($"await writer.WriteFieldAsync({localVar}, cancellationToken).ConfigureAwait(false);");
                else
                    builder.AppendLine($"writer.WriteField({localVar});");
            }
            else
            {
                EmitCsvWriteFieldCore(builder, localVar, baseType, member.IsEnum, member.IsSpanFormattable, member.IsFormattable, format, isAsync);
            }
            builder.Unindent();
            builder.AppendLine("}");
        }
        else
        {
            EmitCsvWriteFieldCore(builder, propExpr, baseType, member.IsEnum, member.IsSpanFormattable, member.IsFormattable, format, isAsync);
        }
    }

    private static void EmitCsvWriteFieldCore(SourceBuilder builder, string valueExpr, string baseType, bool isEnum, bool isCustomSpanFormattable, bool isCustomFormattable, string? format, bool isAsync)
    {
        // 1. Enums
        if (isEnum)
        {
            if (isAsync)
                builder.AppendLine($"await writer.WriteFieldAsync({valueExpr}.ToString(), cancellationToken).ConfigureAwait(false);");
            else
                builder.AppendLine($"writer.WriteField({valueExpr}.ToString());");
            return;
        }

        // 2. Reference / special built-in types that do not use TryFormat
        if (baseType is "char" or "System.Char")
        {
            if (isAsync)
                builder.AppendLine($"await writer.WriteFieldAsync({valueExpr}, cancellationToken).ConfigureAwait(false);");
            else
                builder.AppendLine($"writer.WriteField({valueExpr});");
            return;
        }

        if (baseType is "System.Uri")
        {
            if (isAsync)
                builder.AppendLine($"await writer.WriteFieldAsync({valueExpr}.OriginalString, cancellationToken).ConfigureAwait(false);");
            else
                builder.AppendLine($"writer.WriteField({valueExpr}.OriginalString);");
            return;
        }

        if (baseType is "byte[]" or "System.Byte[]")
        {
            if (isAsync)
                builder.AppendLine($"await writer.WriteBase64FieldAsync({valueExpr}, cancellationToken).ConfigureAwait(false);");
            else
                builder.AppendLine($"writer.WriteBase64Field({valueExpr});");
            return;
        }

        // 3. Direct non-boxing WriteField / WriteFieldAsync overloads when no per-property format override
        bool hasDirectOverload = baseType switch
        {
            "int" or "System.Int32" => true,
            "long" or "System.Int64" => true,
            "short" or "System.Int16" => true,
            "ushort" or "System.UInt16" => true,
            "byte" or "System.Byte" => true,
            "sbyte" or "System.SByte" => true,
            "uint" or "System.UInt32" => true,
            "ulong" or "System.UInt64" => true,
            "double" or "System.Double" => true,
            "float" or "System.Single" => true,
            "decimal" or "System.Decimal" => true,
            "bool" or "System.Boolean" => true,
            "System.DateTime" => true,
            "System.DateTimeOffset" => true,
            "System.DateOnly" => true,
            "System.TimeOnly" => true,
            "System.TimeSpan" => true,
            "System.Guid" => true,
            "System.Half" => true,
            "System.Int128" => true,
            "System.UInt128" => true,
            _ => false
        };

        if (hasDirectOverload && format == null)
        {
            if (isAsync)
                builder.AppendLine($"await writer.WriteFieldAsync({valueExpr}, cancellationToken).ConfigureAwait(false);");
            else
                builder.AppendLine($"writer.WriteField({valueExpr});");
            return;
        }

        // 4. Known ISpanFormattable types (when format != null or BigInteger without dedicated overload)
        bool isKnownSpanFormattable = baseType switch
        {
            "int" or "System.Int32" => true,
            "long" or "System.Int64" => true,
            "short" or "System.Int16" => true,
            "byte" or "System.Byte" => true,
            "uint" or "System.UInt32" => true,
            "ulong" or "System.UInt64" => true,
            "ushort" or "System.UInt16" => true,
            "sbyte" or "System.SByte" => true,
            "double" or "System.Double" => true,
            "float" or "System.Single" => true,
            "decimal" or "System.Decimal" => true,
            "System.DateTime" => true,
            "System.Guid" => true,
            "System.DateTimeOffset" => true,
            "System.DateOnly" => true,
            "System.TimeOnly" => true,
            "System.TimeSpan" => true,
            "System.Half" => true,
            "System.Int128" => true,
            "System.UInt128" => true,
            "System.Numerics.BigInteger" => true,
            _ => false
        };

        if (isKnownSpanFormattable)
        {
            var formatArg = format != null ? new CSharpStringLiteral(format).Quoted : "null";
            if (isAsync)
            {
                builder.AppendLine($"await writer.WriteFieldAsync({valueExpr}, {formatArg}, cancellationToken).ConfigureAwait(false);");
            }
            else
            {
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("global::System.Span<char> tmp = stackalloc char[128];");
                builder.AppendLine($"if ({valueExpr}.TryFormat(tmp, out int written, {formatArg}, writer.Culture))");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("writer.WriteField(tmp[..written]);");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"writer.WriteField({valueExpr}.ToString({formatArg}, writer.Culture));");
                builder.Unindent();
                builder.AppendLine("}");
                builder.Unindent();
                builder.AppendLine("}");
            }
            return;
        }

        // 5. Custom ISpanFormattable (uses generic helper on sync fallback and direct generic WriteFieldAsync on async)
        if (isCustomSpanFormattable)
        {
            var formatArg = format != null ? new CSharpStringLiteral(format).Quoted : "null";
            if (isAsync)
            {
                builder.AppendLine($"await writer.WriteFieldAsync({valueExpr}, {formatArg}, cancellationToken).ConfigureAwait(false);");
            }
            else
            {
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("global::System.Span<char> tmp = stackalloc char[128];");
                builder.AppendLine($"if (TryFormatSpan({valueExpr}, tmp, out int written, {formatArg}, writer.Culture))");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine("writer.WriteField(tmp[..written]);");
                builder.Unindent();
                builder.AppendLine("}");
                builder.AppendLine("else");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"writer.WriteField(FormatSpanToString({valueExpr}, {formatArg}, writer.Culture));");
                builder.Unindent();
                builder.AppendLine("}");
                builder.Unindent();
                builder.AppendLine("}");
            }
            return;
        }

        // 6. Custom IFormattable
        if (isCustomFormattable)
        {
            var formatArg = format != null ? new CSharpStringLiteral(format).Quoted : "null";
            if (isAsync)
                builder.AppendLine($"await writer.WriteFieldAsync(FormatFormattable({valueExpr}, {formatArg}, writer.Culture), cancellationToken).ConfigureAwait(false);");
            else
                builder.AppendLine($"writer.WriteField(FormatFormattable({valueExpr}, {formatArg}, writer.Culture));");
            return;
        }

        // 7. Default fallback: ToString()
        if (isAsync)
            builder.AppendLine($"await writer.WriteFieldAsync({valueExpr}.ToString(), cancellationToken).ConfigureAwait(false);");
        else
            builder.AppendLine($"writer.WriteField({valueExpr}.ToString());");
    }
}
