namespace HeroParser.Generators;

/// <summary>
/// Emits char-span parsing logic for fixed-width record descriptors and inline binders.
/// </summary>
internal readonly struct FixedWidthCharParsingEmitter
{
    internal static void EmitInlineParsingLogic(SourceBuilder builder, FixedWidthMemberDescriptor member)
        => EmitCharParsingSwitch(builder, member, "cultureLocal", honorValidationNotNull: true);

    internal static void EmitSetterParsingLogic(SourceBuilder builder, FixedWidthMemberDescriptor member)
        => EmitCharParsingSwitch(builder, member, "culture", honorValidationNotNull: false);

    internal static void EmitCharParsingSwitch(SourceBuilder builder, FixedWidthMemberDescriptor member, string cultureVar, bool honorValidationNotNull)
    {
        if (PrimitiveParseDescriptor.TryResolve(member.BaseTypeName, out var primitive))
        {
            switch (primitive.Category)
            {
                case PrimitiveParseCategory.String:
                    builder.AppendLine($"instance.{member.MemberName} = new string(span);");
                    return;

                case PrimitiveParseCategory.Integer:
                    EmitNumericParsing(builder, member, primitive.CSharpTypeName, "Integer", cultureVar, honorValidationNotNull);
                    return;

                case PrimitiveParseCategory.Decimal:
                    EmitNumericParsing(builder, member, "decimal", "Number", cultureVar, honorValidationNotNull);
                    return;

                case PrimitiveParseCategory.Float:
                    EmitFloatParsing(builder, member, primitive.CSharpTypeName, cultureVar, honorValidationNotNull);
                    return;

                case PrimitiveParseCategory.Boolean:
                    EmitBooleanParsing(builder, member, honorValidationNotNull);
                    return;

                case PrimitiveParseCategory.Char:
                    EmitCharParsing(builder, member, honorValidationNotNull);
                    return;

                case PrimitiveParseCategory.DateTime:
                    EmitDateTimeParsing(builder, member, primitive.ErrorTypeName, cultureVar, honorValidationNotNull);
                    return;

                case PrimitiveParseCategory.TimeSpan:
                    EmitTimeSpanParsing(builder, member, cultureVar, honorValidationNotNull);
                    return;

                case PrimitiveParseCategory.Guid:
                    EmitGuidParsing(builder, member, honorValidationNotNull);
                    return;

                case PrimitiveParseCategory.Uri:
                case PrimitiveParseCategory.ByteArray:
                    EmitSimpleCharParsing(builder, member, primitive.TryParseMethod, primitive.ErrorTypeName, honorValidationNotNull);
                    return;

                default:
                    break;
            }
        }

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
    }

    private static void EmitNumericParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string typeName, string numberStyle, string cultureVar, bool honorValidationNotNull)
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

    private static void EmitFloatParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string typeName, string cultureVar, bool honorValidationNotNull)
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

    private static void EmitBooleanParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, bool honorValidationNotNull)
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

    private static void EmitCharParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, bool honorValidationNotNull)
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

    private static void EmitDateTimeParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string typeName, string cultureVar, bool honorValidationNotNull)
    {
        var propertyName = member.MemberName;
        var format = member.Format is null ? null : new CSharpStringLiteral(member.Format).Quoted;
        // DateTime and DateOnly have a helper with a shortcut for fixed-width numeric formats.
        var parseExpression = typeName is "DateTime" or "DateOnly"
            ? $"FixedWidthUtf8BindingHelper.TryParse{typeName}(span, {cultureVar}, {format ?? "null"}, out {typeName} parsed_{propertyName})"
            : format is null
                ? $"{typeName}.TryParse(span, {cultureVar}, DateTimeStyles.None, out var parsed_{propertyName})"
                : $"{typeName}.TryParseExact(span, {format}, {cultureVar}, DateTimeStyles.None, out var parsed_{propertyName})";

        if (member.IsNullable)
        {
            builder.AppendLine("if (span.IsEmpty || span.IsWhiteSpace()) { /* null */ }");
            builder.AppendLine($"else if ({parseExpression})");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
        else
        {
            builder.AppendLine($"if ({parseExpression})");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (honorValidationNotNull && member.Validation.NotNull)
                builder.AppendLine("else if (!(span.IsEmpty || span.IsWhiteSpace()))");
            else
                builder.AppendLine("else");
            EmitThrowParseError(builder, propertyName, typeName);
        }
    }

    private static void EmitTimeSpanParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string cultureVar, bool honorValidationNotNull)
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

    private static void EmitGuidParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, bool honorValidationNotNull)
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

    private static void EmitSimpleCharParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string helperMethod, string typeName, bool honorValidationNotNull)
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

    private static void EmitSpanParsableParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string helperMethod, string cultureVar, bool honorValidationNotNull)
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

    private static void EmitEnumParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, bool honorValidationNotNull)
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

    private static void EmitThrowParseError(SourceBuilder builder, string propertyName, string typeName)
    {
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("throw new global::HeroParser.FixedWidths.FixedWidthException(");
        builder.AppendLine("    global::HeroParser.FixedWidths.FixedWidthErrorCode.ParseError,");
        builder.AppendLine($"    $\"Failed to parse '{{new string(span)}}' for property '{propertyName}' as {typeName}.\");");
        builder.Unindent();
        builder.AppendLine("}");
    }
}
