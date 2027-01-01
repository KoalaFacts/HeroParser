using System.Collections.Generic;
using System.Linq;

namespace HeroParser.Generators;

/// <summary>
/// Emits UTF-8 byte-based CSV inline source binder classes.
/// </summary>
internal readonly struct CsvByteBinderEmitter
{
    internal static void EmitInlineByteBinderClass(SourceBuilder builder, string fullyQualifiedName, string safeClassName, IReadOnlyList<CsvMemberDescriptor> members)
    {
        var binderClassName = $"CsvInlineByteSourceBinder_{safeClassName}";
        var allHaveExplicitIndex = members.All(m => m.AttributeIndex.HasValue);

        builder.AppendLine($"internal sealed class {binderClassName} : {CsvGeneratorTypes.BYTE_BINDER_INTERFACE_TYPE}{fullyQualifiedName}>");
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
        builder.AppendLine("private readonly byte[][]? _nullValuesUtf8;");
        bool hasStrings = members.Any(member => member.BaseTypeName == "string");
        if (hasStrings)
            builder.AppendLine("private readonly char[][]? _nullValuesChar;");
        builder.AppendLine();

        // Emit column index fields
        foreach (var member in members)
        {
            var defaultIndex = member.AttributeIndex?.ToString() ?? "-1";
            builder.AppendLine($"private int _{member.MemberName}Index = {defaultIndex};");
        }
        builder.AppendLine("private int _lastPlainIndex = int.MaxValue;");
        builder.AppendLine($"private bool _resolved = {(allHaveExplicitIndex ? "true" : "false")};");
        builder.AppendLine();

        // Emit constructor
        builder.AppendLine($"public {binderClassName}({CsvGeneratorTypes.OPTIONS_TYPE}? options)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("_culture = options?.Culture ?? CultureInfo.InvariantCulture;");
        builder.AppendLine("_caseSensitiveHeaders = options?.CaseSensitiveHeaders ?? false;");
        builder.AppendLine("_allowMissingColumns = options?.AllowMissingColumns ?? false;");
        builder.AppendLine("_nullValuesUtf8 = options?.NullValues is { Count: > 0 }");
        builder.AppendLine("    ? CreateNullValues(options.NullValues)");
        builder.AppendLine("    : null;");
        if (hasStrings)
        {
            builder.AppendLine("_nullValuesChar = options?.NullValues is { Count: > 0 }");
            builder.AppendLine("    ? CreateNullValuesChar(options.NullValues)");
            builder.AppendLine("    : null;");
        }
        if (allHaveExplicitIndex)
            builder.AppendLine("_lastPlainIndex = FindLastPlainIndex();");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        // Emit NeedsHeaderResolution property
        builder.AppendLine("public bool NeedsHeaderResolution => !_resolved;");
        builder.AppendLine();

        // Emit BindHeader method
        EmitByteBindHeaderMethod(builder, members);

        // Emit Bind method
        EmitByteBindMethod(builder, fullyQualifiedName, members);

        // Emit BindInto method (the hot path with inline code)
        EmitByteBindIntoMethod(builder, fullyQualifiedName, members);

        // Emit helper methods
        EmitByteFindHeaderIndexMethod(builder);
        EmitByteIsNullValueMethod(builder);
        EmitByteCreateParseExceptionMethod(builder);
        EmitByteIsAllAsciiWhiteSpaceMethod(builder);
        if (hasStrings)
        {
            CsvCharBinderEmitter.EmitCharIsNullValueMethod(builder, "CreateNullValuesChar");
            CsvCharBinderEmitter.EmitCharIsAllAsciiWhiteSpaceMethod(builder);
        }

        // Emit factory method for registration
        builder.AppendLine($"public static {CsvGeneratorTypes.BYTE_BINDER_INTERFACE_TYPE}{fullyQualifiedName}> Create({CsvGeneratorTypes.OPTIONS_TYPE}? options)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"return new {binderClassName}(options);");
        builder.Unindent();
        builder.AppendLine("}");

        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitByteBindHeaderMethod(SourceBuilder builder, IReadOnlyList<CsvMemberDescriptor> members)
    {
        builder.AppendLine($"public void BindHeader({CsvGeneratorTypes.BYTE_ROW_TYPE} headerRow, int rowNumber)");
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
        builder.AppendLine("_lastPlainIndex = FindLastPlainIndex();");
        builder.AppendLine("_resolved = true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }

    private static void EmitByteBindMethod(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<CsvMemberDescriptor> members)
    {
        bool coversRecord = CsvPlainFieldsEmitter.CoversRecord(members);
        if (coversRecord)
            CsvPlainFieldsEmitter.EmitTryBindPlainFields(builder, fullyQualifiedName, members);

        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"public bool TryBindByReference(ref readonly {CsvGeneratorTypes.BYTE_ROW_TYPE} row, int rowNumber, out {fullyQualifiedName} result, List<ValidationError>? errors)");
        builder.AppendLine("{");
        builder.Indent();
        if (coversRecord)
        {
            builder.AppendLine("if (row.TryGetPlainFields(_lastPlainIndex, out var fields) && TryBindPlainFields(fields, row.ColumnCount, -1, out result))");
            builder.AppendLine("    return true;");
        }
        builder.AppendLine($"result = new {fullyQualifiedName}();");
        builder.AppendLine("return BindFields(ref result, in row, rowNumber, errors);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine($"public bool TryBind({CsvGeneratorTypes.BYTE_ROW_TYPE} row, int rowNumber, out {fullyQualifiedName} result, List<ValidationError>? errors = null)");
        builder.AppendLine("    => TryBindByReference(in row, rowNumber, out result, errors);");
        builder.AppendLine();
        builder.AppendLine($"public bool BindInto(ref {fullyQualifiedName} instance, {CsvGeneratorTypes.BYTE_ROW_TYPE} row, int rowNumber, List<ValidationError>? errors = null)");
        builder.AppendLine("    => BindFields(ref instance, in row, rowNumber, errors);");
        builder.AppendLine();
    }

    private static void EmitByteBindIntoMethod(SourceBuilder builder, string fullyQualifiedName, IReadOnlyList<CsvMemberDescriptor> members)
    {
        bool anyValidation = members.Any(m => m.Validation.HasAnyRule);
        string parameters = $"(ref {fullyQualifiedName} instance, ref readonly {CsvGeneratorTypes.BYTE_ROW_TYPE} row, int rowNumber, List<ValidationError>? errors)";

        // Inlined, its locals would join the frame of the record loop, which clears them for every record.
        builder.AppendLine("[MethodImpl(MethodImplOptions.NoInlining)]");
        builder.AppendLine($"private bool BindFields{parameters}");
        builder.AppendLine("{");
        builder.Indent();
        if (anyValidation)
            builder.AppendLine("bool valid = true;");
        bool usesPlainFields = !CsvPlainFieldsEmitter.CoversRecord(members) && members.Any(CsvPlainFieldsEmitter.Covers);
        if (usesPlainFields)
        {
            builder.AppendLine("if (row.TryGetPlainFields(_lastPlainIndex, out var fields))");
            builder.AppendLine("{");
            builder.Indent();
            foreach (var member in members)
            {
                if (CsvPlainFieldsEmitter.Covers(member))
                    CsvPlainFieldsEmitter.EmitField(builder, member, member.IsNullable ? null : GetMemberCall(member));
                else
                    builder.AppendLine(GetMemberCall(member));
            }
            builder.AppendLine();
            builder.AppendLine(anyValidation ? "return valid;" : "return true;");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine();
        }
        foreach (var member in members)
            builder.AppendLine(GetMemberCall(member));
        builder.AppendLine();
        builder.AppendLine(anyValidation ? "return valid;" : "return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();

        // One method for each member keeps the locals of the general path out of the frame above.
        foreach (var member in members)
        {
            builder.AppendLine("[MethodImpl(MethodImplOptions.NoInlining)]");
            builder.AppendLine($"private {(member.Validation.HasAnyRule ? "bool" : "void")} Bind_{member.MemberName}{parameters}");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine("var columnCount = row.ColumnCount;");
            if (member.Validation.HasAnyRule)
                builder.AppendLine("bool valid = true;");
            if (member.BaseTypeName == "string")
                CsvCharBinderEmitter.EmitCharInlinePropertyBinding(builder, member);
            else
                EmitByteInlinePropertyBinding(builder, member);
            if (member.Validation.HasAnyRule)
                builder.AppendLine("return valid;");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine();
        }

        CsvPlainFieldsEmitter.EmitFindLastPlainIndex(builder, members);
    }

    private static string GetMemberCall(CsvMemberDescriptor member)
        => $"{(member.Validation.HasAnyRule ? "valid &= " : "")}Bind_{member.MemberName}(ref instance, in row, rowNumber, errors);";

    private static void EmitByteInlinePropertyBinding(SourceBuilder builder, CsvMemberDescriptor member)
    {
        var indexField = $"_{member.MemberName}Index";
        var isRequired = !member.IsNullable && member.BaseTypeName != "string";
        var validationEmitter = CsvGeneratorTypes.CreateValidationEmitter(member, isByte: true);

        builder.AppendLine($"if ((uint){indexField} < (uint)columnCount)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine($"var column = row.GetValue({indexField});");
        if (member.Validation.HasAnyRule || member.GetterFactory is not null || !CsvByteParsingEmitter.ParsesColumn(member))
            builder.AppendLine("var utf8 = column.Span;");
        builder.AppendLine("bool isNullVal = _nullValuesUtf8 is not null && IsNullValue(column.Span, _nullValuesUtf8);");

        if (member.Validation.NotNull || member.Validation.NotEmpty)
        {
            builder.AppendLine("if (isNullVal || IsAllAsciiWhiteSpace(utf8))");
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

        CsvByteParsingEmitter.EmitByteInlineParsingLogic(builder, member, useLocalForValidation);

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

    private static void EmitByteFindHeaderIndexMethod(SourceBuilder builder)
    {
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine($"private static int FindHeaderIndex({CsvGeneratorTypes.BYTE_ROW_TYPE} headerRow, string name, StringComparer comparer)");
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

    private static void EmitByteIsNullValueMethod(SourceBuilder builder)
    {
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine("private static byte[][] CreateNullValues(IReadOnlyList<string> nullValues)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("var encoded = new byte[nullValues.Count][];");
        builder.AppendLine("for (int i = 0; i < nullValues.Count; i++)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("encoded[i] = Encoding.UTF8.GetBytes(nullValues[i]);");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return encoded;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
        builder.AppendLine("[MethodImpl(MethodImplOptions.NoInlining)]");
        builder.AppendLine("private static bool IsNullValue(ReadOnlySpan<byte> value, byte[][] nullValues)");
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

    private static void EmitByteCreateParseExceptionMethod(SourceBuilder builder)
    {
        builder.AppendLine($"private static Exception CreateParseException(in {CsvGeneratorTypes.BYTE_ROW_TYPE} row, string columnName, int rowNumber, int columnIndex)");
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

    private static void EmitByteIsAllAsciiWhiteSpaceMethod(SourceBuilder builder)
    {
        builder.AppendLine("[MethodImpl(MethodImplOptions.AggressiveInlining)]");
        builder.AppendLine("private static bool IsAllAsciiWhiteSpace(ReadOnlySpan<byte> value)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("if (value.IsEmpty) return true;");
        builder.AppendLine("for (int i = 0; i < value.Length; i++)");
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("byte b = value[i];");
        builder.AppendLine("if (b != (byte)' ' && b != (byte)'\\t' && b != (byte)'\\r' && b != (byte)'\\n')");
        builder.AppendLine("    return false;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine("return true;");
        builder.Unindent();
        builder.AppendLine("}");
        builder.AppendLine();
    }
}
