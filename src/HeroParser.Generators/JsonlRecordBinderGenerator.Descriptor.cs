using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace HeroParser.Generators;

public sealed partial class JsonlRecordBinderGenerator
{
    private static TypeDescriptor? BuildDescriptor(RecordTypeTarget target, CancellationToken ct)
    {
        var type = target.Symbol;
        var members = new List<MemberDescriptor>();
        var diagnostics = new List<Diagnostic>();
        bool canGenerateBinder = true;
        bool canRegisterValidator = true;

        foreach (var iface in type.AllInterfaces)
        {
            ct.ThrowIfCancellationRequested();
            var ifaceName = iface.ToDisplayString();
            if (ifaceName is "System.Text.Json.Serialization.IJsonOnDeserializing" or "System.Text.Json.Serialization.IJsonOnDeserialized")
            {
                canGenerateBinder = false;
                break;
            }
        }

        bool hasPublicParameterlessCtor = type.IsValueType;
        foreach (var ctor in type.InstanceConstructors)
        {
            ct.ThrowIfCancellationRequested();
            if (ctor.DeclaredAccessibility == Accessibility.Public && ctor.Parameters.Length == 0)
                hasPublicParameterlessCtor = true;

            if (new SymbolAttributes(ctor).FindFirst("System.Text.Json.Serialization.JsonConstructorAttribute") is not null)
                canGenerateBinder = false;
        }
        if (!hasPublicParameterlessCtor)
            canGenerateBinder = false;

        // Fields and properties share one name set so a derived member hiding a base member of the same name is validated once.
        var seenMembers = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? current = type;
             current is not null && current.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);
             current = current.BaseType)
        {
            ct.ThrowIfCancellationRequested();
            if (new SymbolAttributes(current).FindFirst(jsonTypeContractAttributeNames) is not null)
                canGenerateBinder = false;

            bool sameAssembly = SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, type.ContainingAssembly);
            foreach (var rawMember in current.GetMembers())
            {
                if (rawMember.IsStatic)
                    continue;

                if (rawMember is IFieldSymbol or IPropertySymbol &&
                    new SymbolAttributes(rawMember).FindFirst(jsonMemberContractAttributeNames) is not null)
                {
                    canGenerateBinder = false;
                }
            }

            foreach (var field in current.GetMembers().OfType<IFieldSymbol>())
            {
                ct.ThrowIfCancellationRequested();
                if (field.IsStatic || field.IsImplicitlyDeclared || seenMembers.Contains(field.Name))
                    continue;

                bool accessible = field.DeclaredAccessibility == Accessibility.Public
                    || (sameAssembly && field.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal);
                var fieldAttrs = new SymbolAttributes(field);
                bool hasJsonInclude = fieldAttrs.FindFirst("System.Text.Json.Serialization.JsonIncludeAttribute") is not null;
                if (!hasJsonInclude)
                    continue;

                string? fieldIgnoreCondition = GetJsonIgnoreConditionName(fieldAttrs);
                if (fieldIgnoreCondition == "Always")
                {
                    if (accessible)
                        seenMembers.Add(field.Name);
                    continue;
                }

                var fieldValidation = ParsedValidationRules.ExtractWithoutDiagnostics(field);
                if (!HasAnyValidationRules(fieldValidation))
                {
                    if (accessible)
                        seenMembers.Add(field.Name);
                    continue;
                }

                seenMembers.Add(field.Name);
                if (fieldIgnoreCondition is "WhenReading" or "WhenWriting" or "WhenWritingDefault" or "WhenWritingNull")
                {
                    canRegisterValidator = false;
                    continue;
                }

                var fieldMeta = new TypeMetadata(field.Type);
                if (accessible && IsJsonlSupportedType(fieldMeta))
                {
                    var (headerName, customJsonName) = ExtractMemberNames(fieldAttrs);
                    var parsedAttrs = ParsedPropertyAttributes.Extract(field);
                    members.Add(new MemberDescriptor(
                        field.Name,
                        headerName,
                        fieldMeta.FullyQualifiedName,
                        field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        fieldMeta.BaseTypeName,
                        fieldMeta.IsNullable,
                        fieldMeta.IsEnum,
                        fieldMeta.EnumUnderlyingReaderMethod,
                        field.Type.IsReferenceType,
                        fieldMeta.UnderlyingFullyQualifiedName,
                        fieldMeta.IsSpanParsable,
                        fieldMeta.IsUtf8SpanParsable,
                        customJsonName,
                        HasSetter: false,
                        HasGetter: true,
                        parsedAttrs.ParseFormat,
                        fieldValidation));
                }
                else
                {
                    canRegisterValidator = false;
                }
            }

            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                ct.ThrowIfCancellationRequested();

                if (property.IsStatic || property.IsIndexer)
                    continue;

                if (!seenMembers.Add(property.Name))
                    continue;

                var attrs = new SymbolAttributes(property);
                string? ignoreCondition = GetJsonIgnoreConditionName(attrs);
                if (ignoreCondition == "Always")
                    continue;

                bool isJsonIgnoredOnRead = ignoreCondition == "WhenReading";
                bool hasAsymmetricIgnore = ignoreCondition is "WhenReading" or "WhenWriting" or "WhenWritingDefault" or "WhenWritingNull";

                var hasSetter = property.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };
                var hasInitSetter = property.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: true };
                var hasGetter = property.GetMethod is { DeclaredAccessibility: Accessibility.Public };
                var hasAccessibleGetter = hasGetter
                    || (sameAssembly && property.GetMethod is { DeclaredAccessibility: Accessibility.Internal or Accessibility.ProtectedOrInternal });

                if (!hasSetter && !hasGetter && !hasInitSetter)
                {
                    var hiddenValidation = ParsedValidationRules.ExtractWithoutDiagnostics(property);
                    if (HasAnyValidationRules(hiddenValidation))
                    {
                        if (hasAsymmetricIgnore)
                        {
                            canRegisterValidator = false;
                            continue;
                        }

                        var hiddenMeta = new TypeMetadata(property.Type);
                        if (hasAccessibleGetter && IsJsonlSupportedType(hiddenMeta))
                        {
                            var (hiddenHeaderName, hiddenCustomJsonName) = ExtractMemberNames(attrs);
                            var hiddenParsedAttrs = ParsedPropertyAttributes.Extract(property);
                            members.Add(new MemberDescriptor(
                                property.Name,
                                hiddenHeaderName,
                                hiddenMeta.FullyQualifiedName,
                                property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                                hiddenMeta.BaseTypeName,
                                hiddenMeta.IsNullable,
                                hiddenMeta.IsEnum,
                                hiddenMeta.EnumUnderlyingReaderMethod,
                                property.Type.IsReferenceType,
                                hiddenMeta.UnderlyingFullyQualifiedName,
                                hiddenMeta.IsSpanParsable,
                                hiddenMeta.IsUtf8SpanParsable,
                                hiddenCustomJsonName,
                                HasSetter: false,
                                HasGetter: true,
                                hiddenParsedAttrs.ParseFormat,
                                hiddenValidation));
                        }
                        else
                        {
                            canRegisterValidator = false;
                        }
                    }
                    continue;
                }

                if (!isJsonIgnoredOnRead &&
                    (hasInitSetter || property.IsRequired || attrs.FindFirst(jsonPropertyContractAttributeNames) is not null))
                {
                    canGenerateBinder = false;
                }

                var (headerName, customJsonName) = ExtractMemberNames(attrs);

                bool binderSetter = !isJsonIgnoredOnRead && hasSetter;
                var typeMeta = new TypeMetadata(property.Type);
                if (!isJsonIgnoredOnRead && HasTypeJsonConverterAttribute(typeMeta.UnderlyingSymbol))
                {
                    canGenerateBinder = false;
                }
                var propertyValidation = ParsedValidationRules.ExtractWithoutDiagnostics(property);
                if (hasAsymmetricIgnore && HasAnyValidationRules(propertyValidation))
                    canRegisterValidator = false;

                if (!IsJsonlSupportedType(typeMeta))
                {
                    if (HasAnyValidationRules(propertyValidation))
                        canRegisterValidator = false;

                    if (!isJsonIgnoredOnRead)
                    {
                        diagnostics.Add(Diagnostic.Create(
                            unsupportedPropertyTypeDiagnostic,
                            property.Locations.FirstOrDefault() ?? Location.None,
                            property.Name,
                            property.Type.ToDisplayString()));
                        if (binderSetter)
                            canGenerateBinder = false;
                    }
                    continue;
                }

                var typeName = typeMeta.FullyQualifiedName;
                var typeofTypeName = property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                var parsedAttrs = ParsedPropertyAttributes.Extract(property);

                members.Add(new MemberDescriptor(
                    property.Name,
                    headerName,
                    typeName,
                    typeofTypeName,
                    typeMeta.BaseTypeName,
                    typeMeta.IsNullable,
                    typeMeta.IsEnum,
                    typeMeta.EnumUnderlyingReaderMethod,
                    property.Type.IsReferenceType,
                    typeMeta.UnderlyingFullyQualifiedName,
                    typeMeta.IsSpanParsable,
                    typeMeta.IsUtf8SpanParsable,
                    customJsonName,
                    binderSetter,
                    hasAccessibleGetter,
                    parsedAttrs.ParseFormat,
                    propertyValidation));
            }
        }

        if (members.Count == 0 && diagnostics.Count == 0 && canRegisterValidator)
            return null;

        return new TypeDescriptor(target.FullyQualifiedName, target.SafeClassName, type.IsValueType, canGenerateBinder, canRegisterValidator, members, diagnostics);
    }

    private static (string? HeaderName, string? CustomJsonName) ExtractMemberNames(SymbolAttributes attrs)
    {
        var mapAttribute = attrs.FindFirst(columnAttributeNames);
        string? headerName = null;
        if (mapAttribute is not null)
        {
            foreach (var arg in mapAttribute.NamedArguments)
            {
                if (arg.Key == "Name" && arg.Value.Value is string s && !string.IsNullOrWhiteSpace(s))
                {
                    headerName = s;
                }
            }
        }

        var jsonPropertyAttribute = attrs.FindFirst(jsonPropertyAttributeNames);
        string? customJsonName = null;
        if (jsonPropertyAttribute is not null)
        {
            if (jsonPropertyAttribute.ConstructorArguments.Length > 0 && jsonPropertyAttribute.ConstructorArguments[0].Value is string s)
            {
                customJsonName = s;
            }
        }

        return (headerName, customJsonName);
    }

    private static bool HasAnyValidationRules(ParsedValidationRules validation)
        => validation.NotNull
            || validation.NotEmpty
            || validation.MaxLength >= 0
            || validation.MinLength >= 0
            || validation.HasRange
            || validation.Pattern != null;

    private static string? GetJsonIgnoreConditionName(SymbolAttributes attrs)
    {
        var ignoreAttr = attrs.FindFirst("System.Text.Json.Serialization.JsonIgnoreAttribute");
        if (ignoreAttr is null)
            return null;

        foreach (var arg in ignoreAttr.NamedArguments)
        {
            if (arg.Key == "Condition")
            {
                if (arg.Value.Type is INamedTypeSymbol enumType)
                {
                    foreach (var enumField in enumType.GetMembers().OfType<IFieldSymbol>())
                    {
                        if (enumField.HasConstantValue && Equals(enumField.ConstantValue, arg.Value.Value))
                            return enumField.Name;
                    }
                }

                return arg.Value.Value is int condition ? (condition == 1 ? "Always" : null) : null;
            }
        }

        return "Always";
    }

    private static bool HasTypeJsonConverterAttribute(ITypeSymbol typeSymbol)
    {
        for (ITypeSymbol? current = typeSymbol;
             current is not null && current.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType);
             current = current.BaseType)
        {
            if (new SymbolAttributes(current).FindFirst("System.Text.Json.Serialization.JsonConverterAttribute") is not null)
                return true;
        }
        return false;
    }

    private static bool IsJsonlSupportedType(TypeMetadata typeMeta)
        => typeMeta.IsSupported || IsFloatArray(typeMeta.UnderlyingSymbol);

    private static bool IsFloatArray(ITypeSymbol type)
        => type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Single };

    private static bool NeedsCharDecodeHelper(IReadOnlyList<MemberDescriptor> members)
    {
        foreach (var m in members)
        {
            if (m.IsEnum)
                return true;
            if ((m.BaseTypeName is "System.DateTime" or "System.DateTimeOffset" or "System.Guid") && m.ParseFormat is not null)
                return true;
            if (m.BaseTypeName is "System.DateOnly" or "System.TimeOnly" or "System.TimeSpan" or "System.Numerics.BigInteger")
                return true;
        }
        return false;
    }

    private static bool IsCustomParsable(MemberDescriptor member)
        => !member.IsEnum
           && (member.IsSpanParsable || member.IsUtf8SpanParsable)
           && !IsExplicitlyHandledType(member.BaseTypeName);

    private static bool IsExplicitlyHandledType(string baseTypeName)
        => baseTypeName is "string" or "System.String"
            or "int" or "System.Int32"
            or "long" or "System.Int64"
            or "short" or "System.Int16"
            or "byte" or "System.Byte"
            or "sbyte" or "System.SByte"
            or "uint" or "System.UInt32"
            or "ulong" or "System.UInt64"
            or "ushort" or "System.UInt16"
            or "double" or "System.Double"
            or "float" or "System.Single"
            or "decimal" or "System.Decimal"
            or "bool" or "System.Boolean"
            or "float[]" or "System.Single[]"
            or "System.DateTime" or "System.DateTimeOffset" or "System.Guid"
            or "System.DateOnly" or "System.TimeOnly"
            or "char" or "System.Char"
            or "System.TimeSpan" or "System.Half" or "System.Int128" or "System.UInt128"
            or "System.Numerics.BigInteger" or "System.Uri"
            or "byte[]" or "System.Byte[]";

    private static string JsonCamelCase(string s)
    {
        if (string.IsNullOrEmpty(s) || !char.IsUpper(s[0]))
            return s;

        char[] chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
                break;

            bool hasNext = (i + 1 < chars.Length);
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
                break;

            chars[i] = char.ToLowerInvariant(chars[i]);
        }
        return new string(chars);
    }
}
