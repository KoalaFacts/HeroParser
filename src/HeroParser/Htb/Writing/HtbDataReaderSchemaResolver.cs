using System.Data;
using System.Numerics;
using HeroParser.Htbs.Records;

namespace HeroParser.Htbs.Writing;

/// <summary>
/// Resolves HTB schemas and maps CLR types for <see cref="IDataReader"/> export.
/// </summary>
internal readonly struct HtbDataReaderSchemaResolver
{
    internal static HtbSchema ResolveSchema(IDataReader reader, HtbSchema? schema)
    {
        if (schema is not null)
        {
            if (schema.Columns.Count != reader.FieldCount)
            {
                throw new HtbException(
                    HtbErrorCode.SerializationError,
                    $"Schema column count ({schema.Columns.Count}) does not match DataReader FieldCount ({reader.FieldCount}).");
            }
            return schema;
        }

        int fieldCount = reader.FieldCount;
        var columns = new HtbColumn[fieldCount];
        for (int i = 0; i < fieldCount; i++)
        {
            string name = reader.GetName(i);
            if (string.IsNullOrWhiteSpace(name))
                name = $"Column{i}";

            HtbDataType dataType = MapDataType(reader.GetFieldType(i));
            columns[i] = new HtbColumn(name, dataType, isNullable: true);
        }

        return new HtbSchema(columns);
    }

    internal static Type GetColumnClrType(HtbDataType dataType) => dataType switch
    {
        HtbDataType.Int32 => typeof(int),
        HtbDataType.Int64 => typeof(long),
        HtbDataType.Float => typeof(float),
        HtbDataType.Double => typeof(double),
        HtbDataType.Decimal => typeof(decimal),
        HtbDataType.Boolean => typeof(bool),
        HtbDataType.DateTime => typeof(DateTime),
        HtbDataType.String => typeof(string),
        HtbDataType.Guid => typeof(Guid),
        HtbDataType.FloatArray => typeof(float[]),
        HtbDataType.DateTimeOffset => typeof(DateTimeOffset),
        HtbDataType.DateOnly => typeof(DateOnly),
        HtbDataType.TimeOnly => typeof(TimeOnly),
        HtbDataType.TimeSpan => typeof(TimeSpan),
        HtbDataType.Int16 => typeof(short),
        HtbDataType.UInt16 => typeof(ushort),
        HtbDataType.Byte => typeof(byte),
        HtbDataType.SByte => typeof(sbyte),
        HtbDataType.UInt32 => typeof(uint),
        HtbDataType.UInt64 => typeof(ulong),
        HtbDataType.Char => typeof(char),
        HtbDataType.Half => typeof(Half),
        HtbDataType.Int128 => typeof(Int128),
        HtbDataType.UInt128 => typeof(UInt128),
        HtbDataType.ByteArray => typeof(byte[]),
        HtbDataType.BigInteger => typeof(BigInteger),
        HtbDataType.Uri => typeof(Uri),
        _ => typeof(object)
    };

    internal static HtbDataType MapDataType(Type type)
    {
        if (type == typeof(int))
            return HtbDataType.Int32;
        if (type == typeof(long))
            return HtbDataType.Int64;
        if (type == typeof(short))
            return HtbDataType.Int16;
        if (type == typeof(ushort))
            return HtbDataType.UInt16;
        if (type == typeof(byte))
            return HtbDataType.Byte;
        if (type == typeof(sbyte))
            return HtbDataType.SByte;
        if (type == typeof(uint))
            return HtbDataType.UInt32;
        if (type == typeof(ulong))
            return HtbDataType.UInt64;
        if (type == typeof(float))
            return HtbDataType.Float;
        if (type == typeof(double))
            return HtbDataType.Double;
        if (type == typeof(decimal))
            return HtbDataType.Decimal;
        if (type == typeof(bool))
            return HtbDataType.Boolean;
        if (type == typeof(char))
            return HtbDataType.Char;
        if (type == typeof(DateTime))
            return HtbDataType.DateTime;
        if (type == typeof(DateTimeOffset))
            return HtbDataType.DateTimeOffset;
        if (type == typeof(DateOnly))
            return HtbDataType.DateOnly;
        if (type == typeof(TimeOnly))
            return HtbDataType.TimeOnly;
        if (type == typeof(TimeSpan))
            return HtbDataType.TimeSpan;
        if (type == typeof(Guid))
            return HtbDataType.Guid;
        if (type == typeof(Half))
            return HtbDataType.Half;
        if (type == typeof(Int128))
            return HtbDataType.Int128;
        if (type == typeof(UInt128))
            return HtbDataType.UInt128;
        if (type == typeof(byte[]))
            return HtbDataType.ByteArray;
        if (type == typeof(BigInteger))
            return HtbDataType.BigInteger;
        if (type == typeof(Uri))
            return HtbDataType.Uri;
        if (type == typeof(float[]))
            return HtbDataType.FloatArray;
        return HtbDataType.String;
    }
}
