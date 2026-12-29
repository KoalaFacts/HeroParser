using System.Collections.Generic;
using System.Linq;

namespace HeroParser.Generators;

/// <summary>
/// Emits char-based CSV inline source binder classes.
/// </summary>
internal readonly struct CsvCharBinderEmitter
{
    internal static void EmitInlineCharBinderClass(SourceBuilder builder, string fullyQualifiedName, string safeClassName, IReadOnlyList<CsvMemberDescriptor> members)
    {
        var binderClassName = $"CsvInlineCharSourceBinder_{safeClassName}";
        var allHaveExplicitIndex = members.All(m => m.AttributeIndex.HasValue);
        var charBinderInterface = "global::HeroParser.SeparatedValues.Reading.Binders.ICsvSourceBinder<char, ";

        builder.AppendLine($"internal sealed class {binderClassName} : {charBinderInterface}{fullyQualifiedName}>");
        builder.AppendLine("{");
        builder.Indent();

        // Emit static Regex fields for Pattern validation
        foreach (var member in members)
        {
            if (member.Validation.Pattern != null)
            {
                var escapedPattern = new CSharpStringLiteral(member.Validation.Pattern).Escaped;
                builder.AppendLine($"private static readonly System.Text.RegularExpressions.Regex _pattern_{member.MemberName} = new(\"{escapedPattern}\", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds({member.Validation.PatternTimeoutMs}));");
            }
        }

        // Emit fields
        builder.AppendLine("private readonly CultureInfo _culture;");
        builder.AppendLine("private readonly bool _caseSensitiveHeaders;");
        builder.AppendLine("private readonly bool _allowMissingColumns;");
        builder.AppendLine("private readonly char[][]? _nullValuesChar;");
        builder.AppendLine();

        // Emit column index fields
        foreach (var member in members)
        {
            var defaultIndex = member.AttributeIndex?.ToString() ?? "-1";
            builder.AppendLine($"private int _{member.MemberName}Index = {defaultIndex};");
        }
        builder.AppendLine($"private bool _resolved = {(allHaveExplicitIndex ? "true" : "false")};");
        builder.AppendLine();

        // Emit constructor
        builder.AppendLine($"public {binderClassName}({CsvGeneratorTypes.OPTIONS_TYPE}? options)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("_culture = options?.Culture ?? CultureInfo.InvariantCulture;");
        builder.AppendLine("_caseSensitiveHeaders = options?.CaseSensitiveHeaders ?? false;");
        builder.AppendLine("_allowMissingColumns = options?.AllowMissingColumns ?? false;");
        builder.AppendLine("_nullValuesChar = options?.NullValues is { Count: > 0 }");
        builder.AppendLine("    ? CreateNullValues(options.NullValues)");
        builder.AppendLine("    : null;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        // Emit NeedsHeaderResolution property
        builder.AppendLine("public bool NeedsHeaderResolution => !_resolved;");
        builder.AppendLine();

        // Emit BindHeader method
        EmitCharBindHeaderMethod(builder, members);

        // Emit Bind method
        EmitCharBindMethod(builder, fullyQualifiedName);

        // Emit BindInto method (the hot path with inline code)
        EmitCharBindIntoMethod(builder, fullyQualifiedName, members);

        // Emit helper methods
        EmitCharFindHeaderIndexMethod(builder);
        EmitCharIsNullValueMethod(builder);
        EmitCharCreateParseExceptionMethod(builder);
        EmitCharIsAllAsciiWhiteSpaceMethod(builder);

        // Emit factory method for registration
        builder.AppendLine($"public static {charBinderInterface}{fullyQualifiedName}> Create({CsvGeneratorTypes.OPTIONS_TYPE}? options)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"return new {binderClassName}(options);");
        builder.Unindent();
        builder.AppendLine("}");

        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    internal static void EmitCharInlinePropertyBinding(SourceBuilder builder, CsvMemberDescriptor member)
    {
        var indexField = $"_{member.MemberName}Index";
        var isRequired = !member.IsNullable && member.BaseTypeName != "string";
        var validationEmitter = CsvGeneratorTypes.CreateValidationEmitter(member, isByte: false);

        builder.AppendLine($"if ((uint){indexField} < (uint)columnCount)");
        builder.AppendLine("{");
        builder.Indent();
        if (member.BaseTypeName == "string")
        {
            builder.AppendLine($"var text = row.GetValueString({indexField});");
            builder.AppendLine("var span = text.AsSpan();");
        }
        else
        {
            builder.AppendLine($"var column = row.GetValue({indexField});");
            builder.AppendLine("var span = column.Span;");
        }
        builder.AppendLine("bool isNullVal = _nullValuesChar is not null && IsNullValue(span, _nullValuesChar);");

        if (member.Validation.NotNull || member.Validation.NotEmpty)
        {
            builder.AppendLine("if (isNullVal || IsAllAsciiWhiteSpace(span))");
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

        // Emit inline parsing logic
        bool useLocalForValidation = member.GetterFactory is null && member.Validation.HasAny(excludeNotNull: true);
        if (useLocalForValidation)
            builder.AppendLine($"{member.TypeName} _val_{member.MemberName} = default!;");

        CsvCharParsingEmitter.EmitCharInlineParsingLogic(builder, member, useLocalForValidation);

        // Emit validation checks after parsing
        if (member.Validation.HasAny(excludeNotNull: true))
        {
            validationEmitter.EmitChecks(builder, excludeNotNull: true);
        }

        builder.Unindent();
        builder.AppendLine("}");
        builder.Unindent();
        builder.AppendLine("}");

        // Required column check for missing data
        if (isRequired)
        {
            builder.AppendLine($"else if ({indexField} >= 0 && !_allowMissingColumns)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"throw CreateMissingColumnException(columnCount, \"{member.HeaderName}\", rowNumber, {indexField});");
            builder.Unindent();
            builder.AppendLine("}");
        }
        builder.AppendLine();
    }

    internal static void EmitCharIsNullValueMethod(SourceBuilder builder, string factoryName = "CreateNullValues")
    {
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"private static char[][] {factoryName}(IReadOnlyList<string> nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("var encoded = new char[nullValues.Count][];");
        builder.AppendLine("for (int i = 0; i < nullValues.Count; i++)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("encoded[i] = nullValues[i].ToCharArray();");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return encoded;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("[MethodImpl(MethodImplOptions.NoInlining)]");
        builder.AppendLine("private static bool IsNullValue(ReadOnlySpan<char> value, char[][] nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("for (int i = 0; i < nullValues.Length; i++)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (value.SequenceEqual(nullValues[i]))");
        builder.AppendLine("    return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return false;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    internal static void EmitCharIsAllAsciiWhiteSpaceMethod(SourceBuilder builder)
    {
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine("private static bool IsAllAsciiWhiteSpace(ReadOnlySpan<char> value)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (value.IsEmpty) return true;");
        builder.AppendLine("for (int i = 0; i < value.Length; i++)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("char c = value[i];");
        builder.AppendLine("if (c != ' ' && c != '\\t' && c != '\\r' && c != '\\n')");
        builder.AppendLine("    return false;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitCharBindHeaderMethod(SourceBuilder builder, IReadOnlyList<CsvMemberDescriptor> members)
    {
        builder.AppendLine($"public void BindHeader(global::HeroParser.SeparatedValues.Reading.Rows.CsvRow<char> headerRow, int rowNumber)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (_resolved) return;");
        builder.AppendLine();
        builder.AppendLine("var comparer = _caseSensitiveHeaders ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;");
        builder.AppendLine();

        foreach (var member in members)
        {
            builder.AppendLine($"_{member.MemberName}Index = FindHeaderIndex(headerRow, \"{member.HeaderName}\", comparer);");
        }
        builder.AppendLine();

        // Validate required columns
        foreach (var member in members)
        {
            var isRequired = !member.IsNullable && member.BaseTypeName != "string";
            if (isRequired)
            {
                builder.AppendLine($"if (_{member.MemberName}Index < 0 && !_allowMissingColumns)");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"throw new {CsvGeneratorTypes.EXCEPTION_TYPE}({CsvGeneratorTypes.ERROR_CODE_TYPE}.ParseError, \"Required column '{member.HeaderName}' not found in header row.\", rowNumber, 0);");
                builder.Unindent();
                builder.AppendLine("}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("_resolved = true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitCharBindMethod(SourceBuilder builder, string fullyQualifiedName)
    {
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"public bool TryBindByReference(ref readonly global::HeroParser.SeparatedValues.Reading.Rows.CsvRow<char> row, int rowNumber, out {fullyQualifiedName} result, List<ValidationError>? errors)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"result = new {fullyQualifiedName}();");
        builder.AppendLine("return BindFields(ref result, in row, rowNumber, errors);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine($"public bool TryBind(global::HeroParser.SeparatedValues.Reading.Rows.CsvRow<char> row, int rowNumber, out {fullyQualifiedName} result, List<ValidationError>? errors = null)");
        builder.AppendLine("    => TryBindByReference(in row, rowNumber, out result, errors);");
        builder.AppendLine();
        builder.AppendLine($"public bool BindInto(ref {fullyQualifiedName} instance, global::HeroParser.SeparatedValues.Reading.Rows.CsvRow<char> row, int rowNumber, List<ValidationError>? errors = null)");
        builder.AppendLine("    => BindFields(ref instance, in row, rowNumber, errors);");
        builder.AppendLine();
    }

    private static void EmitCharBindIntoMethod(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<CsvMemberDescriptor> members)
    {
        bool anyValidation = members.Any(m => m.Validation.HasAnyRule);

        // Inlined, its locals would join the frame of the record loop, which clears them for every record.
        builder.AppendLine("[MethodImpl(MethodImplOptions.NoInlining)]");
        builder.AppendLine($"private bool BindFields(ref {fullyQualifiedName} instance, ref readonly global::HeroParser.SeparatedValues.Reading.Rows.CsvRow<char> row, int rowNumber, List<ValidationError>? errors)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("var columnCount = row.ColumnCount;");
        builder.AppendLine();

        if (anyValidation)
        {
            builder.AppendLine("bool valid = true;");
            builder.AppendLine();
        }

        foreach (var member in members)
        {
            EmitCharInlinePropertyBinding(builder, member);
        }

        builder.AppendLine(anyValidation ? "return valid;" : "return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitCharFindHeaderIndexMethod(SourceBuilder builder)
    {
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"private static int FindHeaderIndex(global::HeroParser.SeparatedValues.Reading.Rows.CsvRow<char> headerRow, string name, StringComparer comparer)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("var count = headerRow.ColumnCount;");
        builder.AppendLine("for (int i = 0; i < count; i++)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (comparer.Equals(headerRow.GetValueString(i), name))");
        builder.AppendLine("    return i;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return -1;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitCharCreateParseExceptionMethod(SourceBuilder builder)
    {
        builder.AppendLine($"private static Exception CreateParseException(in global::HeroParser.SeparatedValues.Reading.Rows.CsvRow<char> row, string columnName, int rowNumber, int columnIndex)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("var str = row[columnIndex].ToString();");
        builder.AppendLine("var fieldValue = str.Length > 100 ? str[..100] + \"...\" : str;");
        builder.AppendLine($"return new {CsvGeneratorTypes.EXCEPTION_TYPE}({CsvGeneratorTypes.ERROR_CODE_TYPE}.ParseError, $\"Failed to parse column '{{columnName}}'.\", rowNumber, columnIndex + 1, fieldValue);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
        // Kept apart from BindInto: the string interpolation would enlarge the stack frame that it clears for every record.
        builder.AppendLine("private static Exception CreateMissingColumnException(int columnCount, string columnName, int rowNumber, int columnIndex)");
        builder.AppendLine($"    => new {CsvGeneratorTypes.EXCEPTION_TYPE}({CsvGeneratorTypes.ERROR_CODE_TYPE}.ParseError, $\"Row has only {{columnCount}} columns but '{{columnName}}' expects index {{columnIndex}}.\", rowNumber, columnIndex + 1);");
        builder.AppendLine();
    }
}
