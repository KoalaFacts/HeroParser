namespace HeroParser.Generators;

/// <summary>
/// Emits inline char-span property parsing statements for CSV record binders.
/// </summary>
internal readonly struct CsvCharParsingEmitter
{
    internal static void EmitCharInlineParsingLogic(SourceBuilder builder, CsvMemberDescriptor member, bool useLocalForValidation)
    {
        var propertyName = member.MemberName;

        if (PrimitiveParseDescriptor.TryResolve(member.BaseTypeName, out var primitive))
        {
            switch (primitive.Category)
            {
                case PrimitiveParseCategory.String:
                    if (useLocalForValidation)
                    {
                        builder.AppendLine($"_val_{propertyName} = text;");
                        builder.AppendLine($"instance.{propertyName} = _val_{propertyName};");
                    }
                    else
                    {
                        builder.AppendLine($"instance.{propertyName} = text;");
                    }
                    return;

                case PrimitiveParseCategory.Integer:
                case PrimitiveParseCategory.Decimal:
                case PrimitiveParseCategory.Float:
                    EmitCharNumericParsing(builder, member, primitive.TryParseMethod, primitive.CsvPassesCulture, useLocalForValidation);
                    return;

                case PrimitiveParseCategory.Boolean:
                    EmitCharBooleanParsing(builder, member);
                    return;

                case PrimitiveParseCategory.DateTime:
                    EmitCharDateTimeParsing(builder, member, primitive.TryParseMethod);
                    return;

                case PrimitiveParseCategory.TimeSpan:
                    EmitDateTimeParsingWithFormat(builder, member, primitive.TryParseMethod, isByte: false);
                    return;

                case PrimitiveParseCategory.Guid:
                    EmitCharGuidParsing(builder, member);
                    return;

                case PrimitiveParseCategory.Char:
                    EmitTryParseScalar(builder, member, primitive.TryParseMethod, isByte: false);
                    return;

                case PrimitiveParseCategory.Uri:
                    EmitUriParsing(builder, member, isByte: false);
                    return;

                case PrimitiveParseCategory.ByteArray:
                    EmitBase64BytesParsing(builder, member, isByte: false);
                    return;

                default:
                    break;
            }
        }

        if (member.IsEnum)
        {
            EmitCharEnumParsing(builder, member);
        }
        else if (member.IsSpanParsable || member.IsUtf8SpanParsable)
        {
            EmitSpanParsableParsing(builder, member, isByte: false);
        }
        else if (useLocalForValidation)
        {
            builder.AppendLine($"_val_{propertyName} = new string(span);");
            builder.AppendLine($"instance.{propertyName} = _val_{propertyName};");
        }
        else
        {
            builder.AppendLine($"instance.{propertyName} = new string(span);");
        }
    }

    internal static void EmitTryParseScalar(SourceBuilder builder, CsvMemberDescriptor member, string parseMethod, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";

        builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!member.IsNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    internal static void EmitDateTimeParsingWithFormat(SourceBuilder builder, CsvMemberDescriptor member, string parseMethod, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";

        if (member.Format != null)
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, \"{new CSharpStringLiteral(member.Format).Escaped}\", _culture))");
        else
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, _culture))");

        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!member.IsNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    internal static void EmitUriParsing(SourceBuilder builder, CsvMemberDescriptor member, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";

        if (member.IsNullable)
        {
            builder.AppendLine($"if (IsAllAsciiWhiteSpace({wsVar}))");
            builder.AppendLine($"    instance.{propertyName} = null;");
            builder.AppendLine($"else if (column.TryParseUri(out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
        else
        {
            builder.AppendLine($"if (column.TryParseUri(out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    internal static void EmitBase64BytesParsing(SourceBuilder builder, CsvMemberDescriptor member, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";

        if (member.IsNullable)
        {
            builder.AppendLine($"if (IsAllAsciiWhiteSpace({wsVar}))");
            builder.AppendLine($"    instance.{propertyName} = null;");
            builder.AppendLine($"else if (column.TryParseBase64Bytes(out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
        else
        {
            builder.AppendLine($"if (column.TryParseBase64Bytes(out var parsed_{propertyName}))");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    internal static void EmitSpanParsableParsing(SourceBuilder builder, CsvMemberDescriptor member, bool isByte)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var wsVar = isByte ? "utf8" : "span";
        var call = (isByte && member.IsUtf8SpanParsable) || (!isByte && !member.IsSpanParsable && member.IsUtf8SpanParsable)
            ? $"column.TryParseUtf8<{member.UnderlyingTypeName}>(out var parsed_{propertyName}, _culture)"
            : $"column.TryParse<{member.UnderlyingTypeName}>(out var parsed_{propertyName}, _culture)";
        var assignCond = member.IsReferenceType ? $"{call} && parsed_{propertyName} is not null" : call;

        if (member.IsNullable)
        {
            if (member.IsReferenceType)
            {
                builder.AppendLine($"if (IsAllAsciiWhiteSpace({wsVar}))");
                builder.AppendLine($"    instance.{propertyName} = null;");
                builder.AppendLine($"else if ({assignCond})");
                builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
                builder.AppendLine("else");
                builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
            }
            else
            {
                builder.AppendLine($"if (!IsAllAsciiWhiteSpace({wsVar}))");
                builder.AppendLine("{");
                builder.Indent();
                builder.AppendLine($"if ({assignCond})");
                builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
                builder.AppendLine("else");
                builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
                builder.Unindent();
                builder.AppendLine("}");
            }
        }
        else
        {
            builder.AppendLine($"if ({assignCond})");
            builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
            if (member.Validation.NotNull)
                builder.AppendLine($"else if (!IsAllAsciiWhiteSpace({wsVar}))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharNumericParsing(
        SourceBuilder builder,
        CsvMemberDescriptor member,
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
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharBooleanParsing(SourceBuilder builder, CsvMemberDescriptor member)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var isNullable = member.IsNullable;

        builder.AppendLine($"if (column.TryParseBoolean(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharDateTimeParsing(SourceBuilder builder, CsvMemberDescriptor member, string parseMethod)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var format = member.Format;
        var isNullable = member.IsNullable;

        if (format != null)
        {
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, \"{new CSharpStringLiteral(format).Escaped}\", _culture))");
        }
        else
        {
            builder.AppendLine($"if (column.{parseMethod}(out var parsed_{propertyName}, _culture))");
        }
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharGuidParsing(SourceBuilder builder, CsvMemberDescriptor member)
    {
        var propertyName = member.MemberName;
        var indexField = $"_{propertyName}Index";
        var isNullable = member.IsNullable;

        builder.AppendLine($"if (column.TryParseGuid(out var parsed_{propertyName}))");
        builder.AppendLine($"    instance.{propertyName} = parsed_{propertyName};");
        if (!isNullable)
        {
            if (member.Validation.NotNull)
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }

    private static void EmitCharEnumParsing(SourceBuilder builder, CsvMemberDescriptor member)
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
                builder.AppendLine("else if (!IsAllAsciiWhiteSpace(span))");
            else
                builder.AppendLine("else");
            builder.AppendLine($"    throw CreateParseException(row[{indexField}].Span, \"{member.HeaderName}\", rowNumber, {indexField});");
        }
    }
}
