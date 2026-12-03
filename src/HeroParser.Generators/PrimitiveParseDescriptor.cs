namespace HeroParser.Generators;

internal enum PrimitiveParseCategory
{
    String,
    Integer,
    Decimal,
    Float,
    Boolean,
    DateTime,
    TimeSpan,
    Guid,
    Char,
    Uri,
    ByteArray
}

/// <summary>
/// Canonical metadata for built-in CLR primitive types supported by generated CSV and fixed-width binders.
/// </summary>
internal readonly record struct PrimitiveParseDescriptor(
    PrimitiveParseCategory Category,
    string TryParseMethod,
    string CSharpTypeName,
    string ErrorTypeName,
    bool CsvPassesCulture = false,
    bool FixedWidthByteNullableAssignsDefault = false)
{
    internal bool IsNumericCategory
        => Category is PrimitiveParseCategory.Integer or PrimitiveParseCategory.Decimal or PrimitiveParseCategory.Float;

    internal static bool TryResolve(string baseTypeName, out PrimitiveParseDescriptor descriptor)
    {
        switch (baseTypeName)
        {
            case "string":
            case "System.String":
                descriptor = new(PrimitiveParseCategory.String, "", "string", "string");
                return true;

            case "int":
            case "System.Int32":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseInt32", "int", "int");
                return true;

            case "long":
            case "System.Int64":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseInt64", "long", "long");
                return true;

            case "short":
            case "System.Int16":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseInt16", "short", "short");
                return true;

            case "byte":
            case "System.Byte":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseByte", "byte", "byte");
                return true;

            case "uint":
            case "System.UInt32":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseUInt32", "uint", "uint");
                return true;

            case "ulong":
            case "System.UInt64":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseUInt64", "ulong", "ulong");
                return true;

            case "ushort":
            case "System.UInt16":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseUInt16", "ushort", "ushort");
                return true;

            case "sbyte":
            case "System.SByte":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseSByte", "sbyte", "sbyte");
                return true;

            case "decimal":
            case "System.Decimal":
                descriptor = new(PrimitiveParseCategory.Decimal, "TryParseDecimal", "decimal", "decimal", CsvPassesCulture: true);
                return true;

            case "double":
            case "System.Double":
                descriptor = new(PrimitiveParseCategory.Float, "TryParseDouble", "double", "double", CsvPassesCulture: true);
                return true;

            case "float":
            case "System.Single":
                descriptor = new(PrimitiveParseCategory.Float, "TryParseSingle", "float", "float", CsvPassesCulture: true);
                return true;

            case "System.Half":
                descriptor = new(PrimitiveParseCategory.Float, "TryParseHalf", "global::System.Half", "Half", CsvPassesCulture: true);
                return true;

            case "System.Int128":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseInt128", "global::System.Int128", "Int128", CsvPassesCulture: true);
                return true;

            case "System.UInt128":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseUInt128", "global::System.UInt128", "UInt128", CsvPassesCulture: true);
                return true;

            case "System.Numerics.BigInteger":
                descriptor = new(PrimitiveParseCategory.Integer, "TryParseBigInteger", "global::System.Numerics.BigInteger", "BigInteger", CsvPassesCulture: true);
                return true;

            case "bool":
            case "System.Boolean":
                descriptor = new(PrimitiveParseCategory.Boolean, "TryParseBoolean", "bool", "bool");
                return true;

            case "char":
            case "System.Char":
                descriptor = new(PrimitiveParseCategory.Char, "TryParseChar", "char", "char");
                return true;

            case "System.DateTime":
                descriptor = new(PrimitiveParseCategory.DateTime, "TryParseDateTime", "DateTime", "DateTime");
                return true;

            case "System.DateTimeOffset":
                descriptor = new(PrimitiveParseCategory.DateTime, "TryParseDateTimeOffset", "DateTimeOffset", "DateTimeOffset");
                return true;

            case "System.DateOnly":
                descriptor = new(PrimitiveParseCategory.DateTime, "TryParseDateOnly", "DateOnly", "DateOnly");
                return true;

            case "System.TimeOnly":
                descriptor = new(PrimitiveParseCategory.DateTime, "TryParseTimeOnly", "TimeOnly", "TimeOnly");
                return true;

            case "System.TimeSpan":
                descriptor = new(PrimitiveParseCategory.TimeSpan, "TryParseTimeSpan", "TimeSpan", "TimeSpan");
                return true;

            case "System.Guid":
                descriptor = new(PrimitiveParseCategory.Guid, "TryParseGuid", "Guid", "Guid");
                return true;

            case "System.Uri":
                descriptor = new(PrimitiveParseCategory.Uri, "TryParseUri", "Uri", "Uri", FixedWidthByteNullableAssignsDefault: true);
                return true;

            case "byte[]":
            case "System.Byte[]":
                descriptor = new(PrimitiveParseCategory.ByteArray, "TryParseBase64Chars", "byte[]", "byte[]", FixedWidthByteNullableAssignsDefault: true);
                return true;

            default:
                descriptor = default;
                return false;
        }
    }
}
