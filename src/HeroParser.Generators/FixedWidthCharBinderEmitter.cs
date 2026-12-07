using System.Collections.Generic;
using System.Linq;

namespace HeroParser.Generators;

/// <summary>
/// Emits fixed-width property descriptor classes and char-based inline source binder classes.
/// </summary>
internal readonly struct FixedWidthCharBinderEmitter
{
    internal static void EmitDescriptorClass(SourceBuilder builder, string fullyQualifiedName, string safeClassName, IReadOnlyList<FixedWidthMemberDescriptor> members)
    {
        var descriptorClassName = $"FixedWidthDescriptor_{safeClassName}";

        builder.AppendLine($"internal static class {descriptorClassName}");
        builder.AppendLine("{");
        builder.Indent();

        // Emit static setter methods for each property
        foreach (var member in members)
        {
            EmitPropertySetterMethod(builder, fullyQualifiedName, member);
        }
        builder.AppendLine();

        // Emit static descriptor instance using Lazy<T> for thread-safe initialization
        builder.AppendLine($"private static readonly global::System.Lazy<{FixedWidthGeneratorTypes.DESCRIPTOR_TYPE}<{fullyQualifiedName}>> _instance = new(CreateDescriptor);");
        builder.AppendLine();

        // Emit GetDescriptor method that returns the cached descriptor
        builder.AppendLine($"public static {FixedWidthGeneratorTypes.DESCRIPTOR_TYPE}<{fullyQualifiedName}> GetDescriptor() => _instance.Value;");
        builder.AppendLine();

        // Emit CreateDescriptor method that builds the descriptor
        builder.AppendLine($"private static {FixedWidthGeneratorTypes.DESCRIPTOR_TYPE}<{fullyQualifiedName}> CreateDescriptor()");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"var properties = new {FixedWidthGeneratorTypes.PROPERTY_DESCRIPTOR_TYPE}<{fullyQualifiedName}>[]");
        builder.AppendLine("{");
        builder.Indent();

        foreach (var member in members)
        {
            var isRequired = !member.IsNullable && !member.IsReferenceType;
            builder.AppendLine($"new {FixedWidthGeneratorTypes.PROPERTY_DESCRIPTOR_TYPE}<{fullyQualifiedName}>(" +
                $"\"{member.MemberName}\", " +
                $"{member.Start}, " +
                $"{member.Length}, " +
                $"{new CSharpCharLiteral(member.PadChar).Quoted}, " +
                $"{FixedWidthGeneratorTypes.FIELD_ALIGNMENT_TYPE}.{member.Alignment}, " +
                $"Set_{member.MemberName}, " +
                $"{(isRequired ? "true" : "false")}),");
        }

        builder.Unindent();
        builder.AppendLine("};");
        builder.AppendLine($"return new {FixedWidthGeneratorTypes.DESCRIPTOR_TYPE}<{fullyQualifiedName}>(properties);");
        builder.Unindent();
        builder.AppendLine("}");

        EmitCharParsingHelpers(builder, members);

        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    internal static void EmitGeneratedBinderClass(SourceBuilder builder, string fullyQualifiedName, string safeClassName, IReadOnlyList<FixedWidthMemberDescriptor> members)
    {
        var binderClassName = $"FixedWidthInlineCharSourceBinder_{safeClassName}";

        builder.AppendLine($"internal sealed class {binderClassName} : {FixedWidthGeneratorTypes.BINDER_INTERFACE_TYPE}<{fullyQualifiedName}>");
        builder.AppendLine("{");
        builder.Indent();

        // Emit static Regex fields for Pattern validation
        foreach (var member in members)
        {
            if (member.Validation.Pattern != null)
            {
                var escapedPattern = new CSharpStringLiteral(member.Validation.Pattern).Escaped;
                builder.AppendLine($"private static readonly global::System.Text.RegularExpressions.Regex _pattern_{member.MemberName} = new(\"{escapedPattern}\", global::System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds({member.Validation.PatternTimeoutMs}));");
            }
        }

        // Fields
        builder.AppendLine("private readonly CultureInfo _culture;");
        builder.AppendLine("private readonly HashSet<string>? _nullValues;");
        builder.AppendLine();

        // Constructor
        builder.AppendLine($"public {binderClassName}(CultureInfo? culture, IReadOnlyList<string>? nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("_culture = culture ?? CultureInfo.InvariantCulture;");
        builder.AppendLine("_nullValues = nullValues is { Count: > 0 }");
        builder.AppendLine("    ? new HashSet<string>(nullValues, StringComparer.Ordinal)");
        builder.AppendLine("    : null;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        // TryBind method
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"public bool TryBind(global::HeroParser.FixedWidths.FixedWidthCharSpanRow row, out {fullyQualifiedName} result, List<ValidationError>? errors = null)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"result = new {fullyQualifiedName}();");
        builder.AppendLine("return BindInto(ref result, row, errors);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        // BindInto method with inline parsing + validation
        EmitGeneratedBindIntoMethod(builder, fullyQualifiedName, members);

        // Factory method
        builder.AppendLine($"public static {FixedWidthGeneratorTypes.BINDER_INTERFACE_TYPE}<{fullyQualifiedName}> Create(CultureInfo? culture, IReadOnlyList<string>? nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"return new {binderClassName}(culture, nullValues);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        // IsNullValue helper
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine("private static bool IsNullValue(ReadOnlySpan<char> value, HashSet<string> nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("return nullValues.Contains(new string(value));");
        builder.Unindent();
        builder.AppendLine("}");

        EmitCharParsingHelpers(builder, members);

        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitPropertySetterMethod(SourceBuilder builder, string fullyQualifiedName, FixedWidthMemberDescriptor member)
    {
        builder.AppendLine($"private static void Set_{member.MemberName}(ref {fullyQualifiedName} instance, ReadOnlySpan<char> span, CultureInfo culture)");
        builder.AppendLine("{");
        builder.Indent();

        // Emit parsing logic based on type
        FixedWidthCharParsingEmitter.EmitSetterParsingLogic(builder, member);

        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitGeneratedBindIntoMethod(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<FixedWidthMemberDescriptor> members)
    {
        bool anyValidation = members.Any(m => m.Validation.HasAnyRule);

        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"public bool BindInto(ref {fullyQualifiedName} instance, global::HeroParser.FixedWidths.FixedWidthCharSpanRow row, List<ValidationError>? errors = null)");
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
            EmitGeneratedPropertyBinding(builder, member);
        }

        builder.AppendLine(anyValidation ? "return valid;" : "return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitGeneratedPropertyBinding(SourceBuilder builder, FixedWidthMemberDescriptor member)
    {
        var validationEmitter = FixedWidthGeneratorTypes.CreateValidationEmitter(member, isByte: false);

        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"var field = row.GetField({member.Start}, {member.Length}, {new CSharpCharLiteral(member.PadChar).Quoted}, {FixedWidthGeneratorTypes.FIELD_ALIGNMENT_TYPE}.{member.Alignment});");
        builder.AppendLine("var span = field.CharSpan;");
        builder.AppendLine();
        builder.AppendLine("bool isNullVal = nullVals is not null && IsNullValue(span, nullVals);");

        if (member.Validation.NotNull || member.Validation.NotEmpty)
        {
            builder.AppendLine("if (isNullVal || span.IsEmpty || span.IsWhiteSpace())");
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

        // Emit inline parsing (same logic as setter methods but inline)
        FixedWidthCharParsingEmitter.EmitInlineParsingLogic(builder, member);

        // Emit validation checks after parsing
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

    private static void EmitCharParsingHelpers(SourceBuilder builder, IReadOnlyList<FixedWidthMemberDescriptor> members)
    {
        bool needsBase64 = members.Any(m => m.BaseTypeName is "byte[]" or "System.Byte[]");
        bool needsUri = members.Any(m => m.BaseTypeName == "System.Uri");
        bool needsSpanParsable = members.Any(m => !FixedWidthGeneratorTypes.IsBuiltInFixedWidthType(m) && m.IsSpanParsable);
        bool needsUtf8SpanParsable = members.Any(m => !FixedWidthGeneratorTypes.IsBuiltInFixedWidthType(m) && !m.IsSpanParsable && m.IsUtf8SpanParsable);

        if (needsBase64)
        {
            builder.AppendLine();
            builder.AppendLine("private static bool TryParseBase64Chars(global::System.ReadOnlySpan<char> source, [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? value)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("source = source.Trim();");
            builder.AppendLine("if (source.IsEmpty || source.SequenceEqual(\"base64:\".AsSpan()))");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("value = global::System.Array.Empty<byte>();");
            builder.AppendLine("return true;");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("int maxDecodedLength = ((source.Length + 3) / 4) * 3;");
            builder.AppendLine("byte[]? rented = maxDecodedLength > 256 ? global::System.Buffers.ArrayPool<byte>.Shared.Rent(maxDecodedLength) : null;");
            builder.AppendLine("global::System.Span<byte> buffer = rented is null ? stackalloc byte[256] : (global::System.Span<byte>)rented;");
            builder.AppendLine("try");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("if (global::System.Convert.TryFromBase64Chars(source, buffer, out int bytesWritten))");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("value = buffer.Slice(0, bytesWritten).ToArray();");
            builder.AppendLine("return true;");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("value = null;");
            builder.AppendLine("return false;");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("finally");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("if (rented is not null)");
            builder.AppendLine("    global::System.Buffers.ArrayPool<byte>.Shared.Return(rented);");
            builder.Unindent();
            builder.AppendLine("}");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (needsUri)
        {
            builder.AppendLine();
            builder.AppendLine("private static bool TryParseUri(global::System.ReadOnlySpan<char> source, [global::System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out global::System.Uri? value)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("source = source.Trim();");
            builder.AppendLine("if (source.IsEmpty)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("value = null;");
            builder.AppendLine("return false;");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("return global::System.Uri.TryCreate(new string(source), global::System.UriKind.RelativeOrAbsolute, out value);");
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (needsSpanParsable)
        {
            builder.AppendLine();
            builder.AppendLine("private static bool TryParseSpan<TValue>(global::System.ReadOnlySpan<char> source, global::System.IFormatProvider? provider, [global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TValue value)");
            builder.AppendLine("    where TValue : global::System.ISpanParsable<TValue>");
            builder.AppendLine("    => TValue.TryParse(source, provider, out value);");
        }

        if (needsUtf8SpanParsable)
        {
            builder.AppendLine();
            builder.AppendLine("private static bool TryParseUtf8Span<TValue>(global::System.ReadOnlySpan<char> source, global::System.IFormatProvider? provider, [global::System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TValue value)");
            builder.AppendLine("    where TValue : global::System.IUtf8SpanParsable<TValue>");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("int maxByteCount = global::System.Text.Encoding.UTF8.GetMaxByteCount(source.Length);");
            builder.AppendLine("byte[]? rented = maxByteCount > 256 ? global::System.Buffers.ArrayPool<byte>.Shared.Rent(maxByteCount) : null;");
            builder.AppendLine("global::System.Span<byte> utf8 = rented is null ? stackalloc byte[256] : (global::System.Span<byte>)rented;");
            builder.AppendLine("try");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("int bytesWritten = global::System.Text.Encoding.UTF8.GetBytes(source, utf8);");
            builder.AppendLine("return TValue.TryParse(utf8.Slice(0, bytesWritten), provider, out value);");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("finally");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("if (rented is not null)");
            builder.AppendLine("    global::System.Buffers.ArrayPool<byte>.Shared.Return(rented);");
            builder.Unindent();
            builder.AppendLine("}");
            builder.Unindent();
            builder.AppendLine("}");
        }
    }
}
