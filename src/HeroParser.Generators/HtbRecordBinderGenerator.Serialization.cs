using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class HtbRecordBinderGenerator
{
    private static void EmitReadCall(SourceBuilder builder, MemberDescriptor member, bool isAsync)
    {
        var suffix = isAsync ? "Async()" : "()";
        var awaitPrefix = isAsync ? "await " : "";
        var baseType = member.BaseTypeName;
        var propertyName = member.MemberName;

#pragma warning disable IDE0010
        switch (baseType)
        {
            case "int":
            case "System.Int32":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadInt32{suffix};");
                break;
            case "long":
            case "System.Int64":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadInt64{suffix};");
                break;
            case "float":
            case "System.Single":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadFloat{suffix};");
                break;
            case "double":
            case "System.Double":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadDouble{suffix};");
                break;
            case "decimal":
            case "System.Decimal":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadDecimal{suffix};");
                break;
            case "bool":
            case "System.Boolean":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadBoolean{suffix};");
                break;
            case "System.DateTime":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadDateTime{suffix};");
                break;
            case "string":
            case "System.String":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadString{suffix};");
                break;
            case "System.Guid":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadGuid{suffix};");
                break;
            case "float[]":
            case "System.Single[]":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadFloatArray{suffix};");
                break;
            case "System.DateTimeOffset":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadDateTimeOffset{suffix};");
                break;
            case "System.DateOnly":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadDateOnly{suffix};");
                break;
            case "System.TimeOnly":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadTimeOnly{suffix};");
                break;
            case "System.TimeSpan":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadTimeSpan{suffix};");
                break;
            case "short":
            case "System.Int16":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadInt16{suffix};");
                break;
            case "ushort":
            case "System.UInt16":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadUInt16{suffix};");
                break;
            case "byte":
            case "System.Byte":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadByte{suffix};");
                break;
            case "sbyte":
            case "System.SByte":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadSByte{suffix};");
                break;
            case "uint":
            case "System.UInt32":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadUInt32{suffix};");
                break;
            case "ulong":
            case "System.UInt64":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadUInt64{suffix};");
                break;
            case "char":
            case "System.Char":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadChar{suffix};");
                break;
            case "System.Half":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadHalf{suffix};");
                break;
            case "System.Int128":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadInt128{suffix};");
                break;
            case "System.UInt128":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadUInt128{suffix};");
                break;
            case "byte[]":
            case "System.Byte[]":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadByteArray{suffix};");
                break;
            case "System.Numerics.BigInteger":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadBigInteger{suffix};");
                break;
            case "System.Uri":
                builder.AppendLine($"instance.{propertyName} = {awaitPrefix}reader.ReadUri{suffix};");
                break;
            default:
                break;
        }
#pragma warning restore IDE0010
    }

    private static void EmitWriteCall(SourceBuilder builder, MemberDescriptor member)
    {
        var baseType = member.BaseTypeName;
        var propertyName = member.MemberName;
        var accessValue = (member.IsNullable && !member.IsReferenceType) ? $"record.{propertyName}.Value" : $"record.{propertyName}";

#pragma warning disable IDE0010
        switch (baseType)
        {
            case "int":
            case "System.Int32":
                builder.AppendLine($"writer.WriteInt32({accessValue});");
                break;
            case "long":
            case "System.Int64":
                builder.AppendLine($"writer.WriteInt64({accessValue});");
                break;
            case "float":
            case "System.Single":
                builder.AppendLine($"writer.WriteFloat({accessValue});");
                break;
            case "double":
            case "System.Double":
                builder.AppendLine($"writer.WriteDouble({accessValue});");
                break;
            case "decimal":
            case "System.Decimal":
                builder.AppendLine($"writer.WriteDecimal({accessValue});");
                break;
            case "bool":
            case "System.Boolean":
                builder.AppendLine($"writer.WriteBoolean({accessValue});");
                break;
            case "System.DateTime":
                builder.AppendLine($"writer.WriteDateTime({accessValue});");
                break;
            case "string":
            case "System.String":
                builder.AppendLine($"writer.WriteString({accessValue});");
                break;
            case "System.Guid":
                builder.AppendLine($"writer.WriteGuid({accessValue});");
                break;
            case "float[]":
            case "System.Single[]":
                builder.AppendLine($"writer.WriteFloatArray({accessValue});");
                break;
            case "System.DateTimeOffset":
                builder.AppendLine($"writer.WriteDateTimeOffset({accessValue});");
                break;
            case "System.DateOnly":
                builder.AppendLine($"writer.WriteDateOnly({accessValue});");
                break;
            case "System.TimeOnly":
                builder.AppendLine($"writer.WriteTimeOnly({accessValue});");
                break;
            case "System.TimeSpan":
                builder.AppendLine($"writer.WriteTimeSpan({accessValue});");
                break;
            case "short":
            case "System.Int16":
                builder.AppendLine($"writer.WriteInt16({accessValue});");
                break;
            case "ushort":
            case "System.UInt16":
                builder.AppendLine($"writer.WriteUInt16({accessValue});");
                break;
            case "byte":
            case "System.Byte":
                builder.AppendLine($"writer.WriteByte({accessValue});");
                break;
            case "sbyte":
            case "System.SByte":
                builder.AppendLine($"writer.WriteSByte({accessValue});");
                break;
            case "uint":
            case "System.UInt32":
                builder.AppendLine($"writer.WriteUInt32({accessValue});");
                break;
            case "ulong":
            case "System.UInt64":
                builder.AppendLine($"writer.WriteUInt64({accessValue});");
                break;
            case "char":
            case "System.Char":
                builder.AppendLine($"writer.WriteChar({accessValue});");
                break;
            case "System.Half":
                builder.AppendLine($"writer.WriteHalf({accessValue});");
                break;
            case "System.Int128":
                builder.AppendLine($"writer.WriteInt128({accessValue});");
                break;
            case "System.UInt128":
                builder.AppendLine($"writer.WriteUInt128({accessValue});");
                break;
            case "byte[]":
            case "System.Byte[]":
                builder.AppendLine($"writer.WriteByteArray({accessValue});");
                break;
            case "System.Numerics.BigInteger":
                builder.AppendLine($"writer.WriteBigInteger({accessValue});");
                break;
            case "System.Uri":
                builder.AppendLine($"writer.WriteUri({accessValue});");
                break;
            default:
                break;
        }
#pragma warning restore IDE0010
    }
}
