namespace HeroParser.Generators;

/// <summary>
/// Maps supported CLR member types to HTB binary types and emits strongly typed read/write calls.
/// </summary>
internal readonly struct HtbSerializationEmitter
{
    internal static HtbGeneratorDataType ResolveDataType(string baseTypeName)
    {
#pragma warning disable IDE0010
        return baseTypeName switch
        {
            "int" or "System.Int32" => HtbGeneratorDataType.Int32,
            "long" or "System.Int64" => HtbGeneratorDataType.Int64,
            "float" or "System.Single" => HtbGeneratorDataType.Float,
            "double" or "System.Double" => HtbGeneratorDataType.Double,
            "decimal" or "System.Decimal" => HtbGeneratorDataType.Decimal,
            "bool" or "System.Boolean" => HtbGeneratorDataType.Boolean,
            "System.DateTime" => HtbGeneratorDataType.DateTime,
            "string" or "System.String" => HtbGeneratorDataType.String,
            "System.Guid" => HtbGeneratorDataType.Guid,
            "float[]" or "System.Single[]" => HtbGeneratorDataType.FloatArray,
            "System.DateTimeOffset" => HtbGeneratorDataType.DateTimeOffset,
            "System.DateOnly" => HtbGeneratorDataType.DateOnly,
            "System.TimeOnly" => HtbGeneratorDataType.TimeOnly,
            "System.TimeSpan" => HtbGeneratorDataType.TimeSpan,
            "short" or "System.Int16" => HtbGeneratorDataType.Int16,
            "ushort" or "System.UInt16" => HtbGeneratorDataType.UInt16,
            "byte" or "System.Byte" => HtbGeneratorDataType.Byte,
            "sbyte" or "System.SByte" => HtbGeneratorDataType.SByte,
            "uint" or "System.UInt32" => HtbGeneratorDataType.UInt32,
            "ulong" or "System.UInt64" => HtbGeneratorDataType.UInt64,
            "char" or "System.Char" => HtbGeneratorDataType.Char,
            "System.Half" => HtbGeneratorDataType.Half,
            "System.Int128" => HtbGeneratorDataType.Int128,
            "System.UInt128" => HtbGeneratorDataType.UInt128,
            "byte[]" or "System.Byte[]" => HtbGeneratorDataType.ByteArray,
            "System.Numerics.BigInteger" => HtbGeneratorDataType.BigInteger,
            "System.Uri" => HtbGeneratorDataType.Uri,
            _ => HtbGeneratorDataType.Unknown
        };
#pragma warning restore IDE0010
    }

    internal static string GetHtbDataTypeName(string baseTypeName)
        => ResolveDataType(baseTypeName).ToString();

    internal void EmitReadCall(SourceBuilder builder, HtbMemberDescriptor member, bool isAsync)
    {
        var dataType = ResolveDataType(member.BaseTypeName);
        if (dataType == HtbGeneratorDataType.Unknown)
            return;

        var suffix = isAsync ? "Async()" : "()";
        var awaitPrefix = isAsync ? "await " : "";
        builder.AppendLine($"instance.{member.MemberName} = {awaitPrefix}reader.Read{dataType}{suffix};");
    }

    internal void EmitWriteCall(SourceBuilder builder, HtbMemberDescriptor member)
    {
        var dataType = ResolveDataType(member.BaseTypeName);
        if (dataType == HtbGeneratorDataType.Unknown)
            return;

        var accessValue = (member.IsNullable && !member.IsReferenceType)
            ? $"record.{member.MemberName}.Value"
            : $"record.{member.MemberName}";
        builder.AppendLine($"writer.Write{dataType}({accessValue});");
    }
}
