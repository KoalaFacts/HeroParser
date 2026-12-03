using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class FixedWidthRecordBinderGenerator
{
    private static void EmitGeneratedByteBinderClass(SourceBuilder builder, string fullyQualifiedName, string safeClassName, IReadOnlyList<MemberDescriptor> members)
    {
        var binderClassName = $"FixedWidthInlineByteSourceBinder_{safeClassName}";

        builder.AppendLine($"internal sealed class {binderClassName} : {BYTE_BINDER_INTERFACE_TYPE}<{fullyQualifiedName}>");
        builder.AppendLine("{");
        builder.Indent();

        foreach (var member in members)
        {
            if (member.Validation.Pattern != null)
            {
                var escapedPattern = new CSharpStringLiteral(member.Validation.Pattern).Escaped;
                builder.AppendLine($"private static readonly global::System.Text.RegularExpressions.Regex _byte_pattern_{member.MemberName} = new(\"{escapedPattern}\", global::System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds({member.Validation.PatternTimeoutMs}));");
            }
        }

        builder.AppendLine("private readonly CultureInfo _culture;");
        builder.AppendLine("private readonly byte[][]? _nullValues;");
        builder.AppendLine();

        builder.AppendLine($"public {binderClassName}(CultureInfo? culture, IReadOnlyList<string>? nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("_culture = culture ?? CultureInfo.InvariantCulture;");
        builder.AppendLine("_nullValues = nullValues is { Count: > 0 }");
        builder.AppendLine("    ? CreateNullValuesUtf8(nullValues)");
        builder.AppendLine("    : null;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"public bool TryBind(global::HeroParser.FixedWidths.FixedWidthByteSpanRow row, out {fullyQualifiedName} result, List<ValidationError>? errors = null)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"result = new {fullyQualifiedName}();");
        builder.AppendLine("return BindInto(ref result, row, errors);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        EmitGeneratedByteBindIntoMethod(builder, fullyQualifiedName, members);

        builder.AppendLine($"public static {BYTE_BINDER_INTERFACE_TYPE}<{fullyQualifiedName}> Create(CultureInfo? culture, IReadOnlyList<string>? nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"return new {binderClassName}(culture, nullValues);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine("private static bool IsNullValue(ReadOnlySpan<byte> value, byte[][] nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("foreach (var nullValue in nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (value.SequenceEqual(nullValue))");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return false;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        builder.AppendLine("private static byte[][] CreateNullValuesUtf8(IReadOnlyList<string> nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("var encoded = new byte[nullValues.Count][];");
        builder.AppendLine("for (int i = 0; i < nullValues.Count; i++)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("encoded[i] = System.Text.Encoding.UTF8.GetBytes(nullValues[i]);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return encoded;");
        builder.Unindent();
        builder.AppendLine("}");

        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static SpanValidationCodeEmitter CreateFixedWidthValidationEmitter(MemberDescriptor member, bool isByte)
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
            member.Start.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "null",
            rawValue));
    }

    private static void EmitGeneratedByteBindIntoMethod(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<MemberDescriptor> members)
    {
        bool anyValidation = members.Any(m => m.Validation.HasAnyRule);

        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"public bool BindInto(ref {fullyQualifiedName} instance, global::HeroParser.FixedWidths.FixedWidthByteSpanRow row, List<ValidationError>? errors = null)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("var cultureLocal = _culture;");
        builder.AppendLine("var nullVals = _nullValues;");
        builder.AppendLine("var rowNumber = row.RecordNumber;");

        if (anyValidation)
        {
            builder.AppendLine("bool valid = true;");
        }

        builder.AppendLine();

        foreach (var member in members)
        {
            EmitGeneratedBytePropertyBinding(builder, member);
        }

        builder.AppendLine(anyValidation ? "return valid;" : "return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitGeneratedBytePropertyBinding(SourceBuilder builder, MemberDescriptor member)
    {
        var validationEmitter = CreateFixedWidthValidationEmitter(member, isByte: true);

        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"var field = row.GetField({member.Start}, {member.Length}, (byte){new CSharpCharLiteral(member.PadChar).Quoted}, {FIELD_ALIGNMENT_TYPE}.{member.Alignment});");
        builder.AppendLine("var utf8 = field.ByteSpan;");
        builder.AppendLine();
        builder.AppendLine("bool isNullVal = nullVals is not null && IsNullValue(utf8, nullVals);");

        if (member.Validation.NotNull || member.Validation.NotEmpty)
        {
            builder.AppendLine("if (isNullVal || utf8.IsEmpty || FixedWidthUtf8BindingHelper.IsNullOrWhiteSpace(utf8))");
            builder.AppendLine("{");
            builder.Indent();
            if (member.Validation.NotNull)
            {
                validationEmitter.EmitAddError(builder, "NotNull", "Value is required");
            }
            else
            {
                validationEmitter.EmitAddError(builder, "NotEmpty", "Value must not be empty or whitespace");
            }
            builder.AppendLine("valid = false;");
            builder.Unindent();
            builder.AppendLine("}");
        }

        builder.AppendLine("if (!isNullVal)");
        builder.AppendLine("{");
        builder.Indent();

        EmitByteInlineParsingLogic(builder, member);

        if (member.Validation.HasAny(excludeNotNull: true))
        {
            validationEmitter.EmitChecks(builder, excludeNotNull: true);
        }

        builder.Unindent();
        builder.AppendLine("}");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitByteThrowParseError(SourceBuilder builder, string propertyName, string typeName)
    {
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("throw new global::HeroParser.FixedWidths.FixedWidthException(");
        builder.AppendLine("    global::HeroParser.FixedWidths.FixedWidthErrorCode.ParseError,");
        builder.AppendLine($"    $\"Failed to parse '{{FixedWidthUtf8BindingHelper.Decode(utf8)}}' for property '{propertyName}' as {typeName}.\");");
        builder.Unindent();
        builder.AppendLine("}");
    }
}
