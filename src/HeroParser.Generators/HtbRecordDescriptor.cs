using Microsoft.CodeAnalysis;
using System.Collections.Generic;

namespace HeroParser.Generators;

internal enum HtbGeneratorDataType : byte
{
    Unknown = 0,
    Int32 = 1,
    Int64 = 2,
    Float = 3,
    Double = 4,
    Decimal = 5,
    Boolean = 6,
    DateTime = 7,
    String = 8,
    Guid = 9,
    FloatArray = 10,
    DateTimeOffset = 11,
    DateOnly = 12,
    TimeOnly = 13,
    TimeSpan = 14,
    Int16 = 15,
    UInt16 = 16,
    Byte = 17,
    SByte = 18,
    UInt32 = 19,
    UInt64 = 20,
    Char = 21,
    Half = 22,
    Int128 = 23,
    UInt128 = 24,
    ByteArray = 25,
    BigInteger = 26,
    Uri = 27
}

internal sealed record HtbTypeDescriptor(
    string FullyQualifiedName,
    string SafeClassName,
    bool IsValueType,
    IReadOnlyList<HtbMemberDescriptor> Members,
    IReadOnlyList<Diagnostic> Diagnostics);

internal sealed record HtbMemberDescriptor(
    string MemberName,
    string HeaderName,
    int? AttributeIndex,
    string TypeName,
    string TypeOfTypeName,
    string BaseTypeName,
    bool IsNullable,
    bool IsReferenceType,
    bool HasSetter,
    bool HasGetter,
    ParsedValidationRules Validation);
