namespace HeroParser.Generators;

/// <summary>
/// Emits UTF-8 byte-span parsing logic for fixed-width inline byte binders.
/// </summary>
internal readonly struct FixedWidthByteParsingEmitter
{
    internal static void EmitByteInlineParsingLogic(SourceBuilder builder, FixedWidthMemberDescriptor member)
    {
        if (PrimitiveParseDescriptor.TryResolve(member.BaseTypeName, out var primitive))
        {
            switch (primitive.Category)
            {
                case PrimitiveParseCategory.String:
                    builder.AppendLine($"instance.{member.MemberName} = FixedWidthUtf8BindingHelper.Decode(utf8);");
                    return;

                case PrimitiveParseCategory.Integer:
                case PrimitiveParseCategory.Decimal:
                case PrimitiveParseCategory.Float:
                    EmitByteNumericParsing(builder, member, primitive.TryParseMethod, primitive.ErrorTypeName);
                    return;

                case PrimitiveParseCategory.Boolean:
                    EmitByteBooleanParsing(builder, member);
                    return;

                case PrimitiveParseCategory.DateTime:
                case PrimitiveParseCategory.TimeSpan:
                    EmitByteDateTimeParsing(builder, member, primitive.ErrorTypeName);
                    return;

                case PrimitiveParseCategory.Char:
                case PrimitiveParseCategory.Guid:
                case PrimitiveParseCategory.Uri:
                case PrimitiveParseCategory.ByteArray:
                    var helperMethod = primitive.Category == PrimitiveParseCategory.ByteArray
                        ? "TryParseBase64Bytes"
                        : primitive.TryParseMethod;
                    EmitByteSimpleParsing(builder, member, helperMethod, primitive.ErrorTypeName, primitive.FixedWidthByteNullableAssignsDefault);
                    return;

                default:
                    break;
            }
        }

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
    }

    private static void EmitByteNumericParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string helperMethod, string typeName)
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

    private static void EmitByteBooleanParsing(SourceBuilder builder, FixedWidthMemberDescriptor member)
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

    private static void EmitByteDateTimeParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string typeName)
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

    private static void EmitByteSimpleParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string helperMethod, string typeName, bool nullableAssignsDefault)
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

    private static void EmitByteSpanParsableParsing(SourceBuilder builder, FixedWidthMemberDescriptor member, string helperMethod)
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

    private static void EmitByteEnumParsing(SourceBuilder builder, FixedWidthMemberDescriptor member)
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
