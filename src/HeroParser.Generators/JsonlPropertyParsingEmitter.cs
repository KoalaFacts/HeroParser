namespace HeroParser.Generators;

/// <summary>
/// Emits primary JSONL property parsing statements for primitives and delegates extended types.
/// </summary>
internal readonly struct JsonlPropertyParsingEmitter
{
    internal static void EmitPropertyParsing(SourceBuilder builder, JsonlMemberDescriptor member, bool useLocalForValidation)
    {
        var propertyName = member.MemberName;
        var baseType = member.BaseTypeName;
        string targetExpr = useLocalForValidation ? $"_val_{propertyName}" : $"record.{propertyName}";
        bool tracksPresence = JsonlValidationEmitter.RequiresValueTypePresenceFlag(member);
        bool handlesNullUpfront = member.IsNullable || member.IsReferenceType || member.Validation.NotNull;

        if (handlesNullUpfront)
        {
            builder.AppendLine("if (reader.TokenType == JsonTokenType.Null)");
            builder.AppendLine("{");
            builder.Indent();
            if (member.IsNullable)
            {
                builder.AppendLine($"{targetExpr} = null;");
            }
            else if (member.IsReferenceType)
            {
                builder.AppendLine($"{targetExpr} = null!;");
            }
            else
            {
                builder.AppendLine($"{targetExpr} = default;");
                if (tracksPresence)
                {
                    builder.AppendLine($"_has_{propertyName} = false;");
                }
            }
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else");
            builder.AppendLine("{");
            builder.Indent();
        }

        switch (baseType)
        {
            case "string":
            case "System.String":
                builder.AppendLine($"{targetExpr} = reader.GetString()!;");
                break;

            case "int":
            case "System.Int32":
                builder.AppendLine($"{targetExpr} = reader.GetInt32();");
                break;

            case "long":
            case "System.Int64":
                builder.AppendLine($"{targetExpr} = reader.GetInt64();");
                break;

            case "short":
            case "System.Int16":
                builder.AppendLine($"{targetExpr} = reader.GetInt16();");
                break;

            case "byte":
            case "System.Byte":
                builder.AppendLine($"{targetExpr} = reader.GetByte();");
                break;

            case "sbyte":
            case "System.SByte":
                builder.AppendLine($"{targetExpr} = reader.GetSByte();");
                break;

            case "uint":
            case "System.UInt32":
                builder.AppendLine($"{targetExpr} = reader.GetUInt32();");
                break;

            case "ulong":
            case "System.UInt64":
                builder.AppendLine($"{targetExpr} = reader.GetUInt64();");
                break;

            case "ushort":
            case "System.UInt16":
                builder.AppendLine($"{targetExpr} = reader.GetUInt16();");
                break;

            case "double":
            case "System.Double":
                builder.AppendLine($"{targetExpr} = reader.GetDouble();");
                break;

            case "float":
            case "System.Single":
                builder.AppendLine($"{targetExpr} = reader.GetSingle();");
                break;

            case "decimal":
            case "System.Decimal":
                builder.AppendLine($"{targetExpr} = reader.GetDecimal();");
                break;

            case "bool":
            case "System.Boolean":
                builder.AppendLine($"{targetExpr} = reader.GetBoolean();");
                break;

            case "float[]":
            case "System.Single[]":
                JsonlSpecializedTypeParsingEmitter.EmitFloatArrayPropertyParsing(builder, targetExpr, handlesNullUpfront);
                break;

            case "System.DateTime":
            case "System.DateTimeOffset":
            case "System.Guid":
            case "System.DateOnly":
            case "System.TimeOnly":
            case "char":
            case "System.Char":
            case "System.TimeSpan":
                JsonlSpecializedTypeParsingEmitter.EmitTemporalOrCharPropertyParsing(builder, member, targetExpr, baseType);
                break;

            case "System.Half":
            case "System.Int128":
            case "System.UInt128":
            case "System.Numerics.BigInteger":
                JsonlSpecializedTypeParsingEmitter.EmitExtendedNumericPropertyParsing(builder, targetExpr, baseType);
                break;

            case "System.Uri":
                EmitUriPropertyParsing(builder, targetExpr, handlesNullUpfront);
                break;

            case "byte[]":
            case "System.Byte[]":
                builder.AppendLine($"{targetExpr} = reader.GetBytesFromBase64();");
                break;

            default:
                JsonlSpecializedTypeParsingEmitter.EmitDefaultPropertyParsing(builder, member, targetExpr);
                break;
        }

        if (tracksPresence)
        {
            builder.AppendLine($"_has_{propertyName} = true;");
        }

        if (handlesNullUpfront)
        {
            builder.Unindent();
            builder.AppendLine("}");
        }

        if (useLocalForValidation)
        {
            builder.AppendLine($"record.{propertyName} = {targetExpr};");
        }
    }

    private static void EmitUriPropertyParsing(SourceBuilder builder, string targetExpr, bool handlesNullUpfront)
    {
        if (!handlesNullUpfront)
        {
            builder.AppendLine("if (reader.TokenType == JsonTokenType.Null)");
            builder.AppendLine("{");
            builder.Indent();
            builder.AppendLine($"{targetExpr} = null!;");
            builder.Unindent();
            builder.AppendLine("}");
            builder.AppendLine("else");
            builder.AppendLine("{");
            builder.Indent();
        }
        builder.AppendLine("{");
        builder.Indent();
        builder.AppendLine("string? s = reader.GetString();");
        builder.AppendLine("if (s is null || !global::System.Uri.TryCreate(s, global::System.UriKind.RelativeOrAbsolute, out var parsedUri))");
        builder.AppendLine("    throw new JsonException(\"Failed to parse Uri value.\");");
        builder.AppendLine($"{targetExpr} = parsedUri;");
        builder.Unindent();
        builder.AppendLine("}");
        if (!handlesNullUpfront)
        {
            builder.Unindent();
            builder.AppendLine("}");
        }
    }
}
